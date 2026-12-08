namespace Cerebral.Worker;

/// <summary>Worker-default-context coordination for held physical resources.
/// Host registration and dispatch metadata convey no user grant. Provider and ALC
/// disposal precede native finalization in a later host integration.</summary>
internal sealed class HostPhysicalResourceOwnership
{
    internal enum OwnerState { Open, Closing, Retired, CloseUncertain }
    internal enum ResourceState { Live, Ready, Finalized, Quarantined }

    // A first selected existing-file probe can refuse before this registry owns any
    // observation. Only that prebinding native sharing failure is ordinary unavailable.
    internal sealed class ExistingFileUnavailableException(IOException cause)
        : IOException("The selected existing file is in use before binding.", cause);

    internal sealed class CoownerGroup
    {
        private CoownerGroup() { }
        internal static CoownerGroup Issue() => new();
    }

    internal sealed class Resource
    {
        internal readonly List<HostPhysicalResourceCustody> Custody = [];
        internal readonly HashSet<Owner> Members = [];
        internal readonly Dictionary<Owner, List<HostPhysicalResourceCustody>> Observations = [];
        internal readonly HashSet<string> PoolKeys = new(StringComparer.Ordinal);
        internal ResourceState State = ResourceState.Live;
        internal FinalizationTicket? Ticket;
        internal Resource(HostPhysicalResourceCustody initial) { Custody.Add(initial); }
    }

    internal sealed class Owner
    {
        internal Guid Id { get; } = Guid.NewGuid();
        internal HostPhysicalResourceOwnership Issuer { get; }
        internal string PackageId { get; }
        internal string Generation { get; }
        internal CoownerGroup Group { get; }
        internal OwnerState State { get; set; }
        internal readonly List<Resource> Resources = [];
        internal int Active;
        internal readonly TaskCompletionSource Drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CloseTicket? Close;
        private Owner(HostPhysicalResourceOwnership issuer, string packageId, string generation, CoownerGroup group)
        { Issuer = issuer; PackageId = packageId; Generation = generation; Group = group; }
        internal static Owner Issue(HostPhysicalResourceOwnership issuer, string packageId,
            string generation, CoownerGroup group) => new(issuer, packageId, generation, group);
    }

    internal sealed class Operation
    {
        private readonly HostPhysicalResourceOwnership registry;
        internal long Id { get; }
        internal Owner Owner { get; }
        internal Resource Resource { get; }
        internal int Depth { get; }
        internal HashSet<string> Purposes { get; }
        internal Func<Operation, Task>? Callback;
        internal Task? Original;
        internal bool Completed;
        internal readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Operation(HostPhysicalResourceOwnership registry, long id, Owner owner, Resource resource,
            int depth, HashSet<string> purposes, Func<Operation, Task> callback)
        { this.registry = registry; Id = id; Owner = owner; Resource = resource; Depth = depth;
          Purposes = purposes; Callback = callback; }
        internal Task RunNestedAsync(string purpose, Func<Operation, Task> original) =>
            registry.StartNested(this, purpose, original);
    }

    internal sealed class CloseTicket
    {
        private readonly HostPhysicalResourceOwnership registry;
        private readonly Owner owner;
        internal CloseTicket(HostPhysicalResourceOwnership registry, Owner owner)
        { this.registry = registry; this.owner = owner; }
        internal Task DrainAsync(CancellationToken waiter = default)
        {
            lock (registry.gate)
                registry.RefuseOwnActiveCallback(owner);
            return owner.Drained.Task.WaitAsync(waiter);
        }
        internal IReadOnlyList<FinalizationTicket> RetireOwner() => registry.Retire(owner);
        internal void ReportFailure() => registry.Fail(owner);
    }

    /// <summary>One host-issued attempt after the last physical coowner retires.
    /// It is not proof that a provider, pool or load context has been disposed.</summary>
    internal sealed class FinalizationTicket
    {
        private readonly HostPhysicalResourceOwnership registry;
        private readonly Resource resource;
        internal IReadOnlyList<string> ExactPoolKeys { get; }
        internal FinalizationTicket(HostPhysicalResourceOwnership registry, Resource resource)
        {
            this.registry = registry; this.resource = resource;
            ExactPoolKeys = resource.PoolKeys.Order(StringComparer.Ordinal).ToArray();
        }
        internal void FinalizeNative() => registry.FinalizeNative(this, resource);
        internal void ReportFailure() => registry.Quarantine(resource);
    }

    internal static HostPhysicalResourceOwnership Shared { get; } = new();
    private HostPhysicalResourceOwnership() { }
    private readonly object gate = new();
    private readonly List<Owner> owners = [];
    private readonly List<Resource> resources = [];
    private readonly Dictionary<long, Operation> operations = [];
    private readonly AsyncLocal<long> currentOperation = new();
    private long nextOperation;

    internal CoownerGroup IssueCoownerGroup() => CoownerGroup.Issue();

    internal Owner RegisterHostOwner(string packageId, string generation, CoownerGroup? group = null)
    {
        if (string.IsNullOrWhiteSpace(packageId) || packageId.Length > 128 || packageId.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(generation) || generation.Length > 128 || generation.Any(char.IsControl))
            throw new ArgumentException("Bounded host package and generation identities are required.");
        lock (gate)
        {
            var owner = Owner.Issue(this, packageId, generation, group ?? CoownerGroup.Issue());
            owners.Add(owner);
            return owner;
        }
    }

    internal void Bind(Owner owner, HostPhysicalResourceCustody custody) =>
        BindCore(owner, custody, checkFirstExisting: false);

    internal void BindSelectedExisting(Owner owner, HostPhysicalResourceCustody custody) =>
        BindCore(owner, custody, checkFirstExisting: true);

    private void BindCore(Owner owner, HostPhysicalResourceCustody custody, bool checkFirstExisting)
    {
        ArgumentNullException.ThrowIfNull(custody);
        lock (gate)
        {
            RequireRegistered(owner);
            if (owner.State != OwnerState.Open) throw new InvalidOperationException("The owner is closing.");
            custody.RequireHeld();
            if (checkFirstExisting && custody.FileId is null)
                throw new InvalidOperationException("Checked existing binding requires a held existing file.");
            var overlap = resources.Where(resource => resource.State != ResourceState.Finalized &&
                resource.Custody.Any(existing => Overlaps(existing, custody))).ToArray();
            if (overlap.Length > 1) throw new InvalidOperationException("Conflicting native resource records exist.");
            Resource record;
            if (overlap.Length == 1)
            {
                record = overlap[0];
                if (record.State != ResourceState.Live || record.Members.Contains(owner) ||
                    record.Members.Any(other => other.State is not (OwnerState.Open or OwnerState.Retired) ||
                        !ReferenceEquals(other.Group, owner.Group)))
                    throw new InvalidOperationException("The resource has an uncoordinated or retired owner.");
                if (checkFirstExisting)
                {
                    // A real active same-group holder, not a matching path or retired label,
                    // permits coownership without a share-none probe against its data handle.
                    var peer = record.Members.Where(member => member.State == OwnerState.Open)
                        .SelectMany(member => record.Observations.TryGetValue(member, out var held)
                            ? (IEnumerable<HostPhysicalResourceCustody>)held : Array.Empty<HostPhysicalResourceCustody>())
                        .FirstOrDefault(existing => existing.FileId == custody.FileId &&
                            existing.Slot == custody.Slot);
                    if (peer is null)
                        throw new IOException("The selected peer does not hold this physical file and slot.");
                    peer.RequireHeld();
                }
            }
            else
            {
                if (checkFirstExisting)
                    try { HostPhysicalResourceCustody.ProbeExclusiveExisting(custody); }
                    catch (IOException error) when (error.InnerException is System.ComponentModel.Win32Exception native &&
                        native.NativeErrorCode == 32)
                    { throw new ExistingFileUnavailableException(error); }
                record = new(custody);
            }
            custody.TransferToHost();
            if (overlap.Length == 0) resources.Add(record);
            else record.Custody.Add(custody);
            record.Members.Add(owner);
            record.Observations.Add(owner, [custody]);
            owner.Resources.Add(record);
        }
    }

    // The host manager creates with CREATE_NEW and supplies that SAME still-open
    // creator handle inside an admitted operation. Native identities, never its
    // path or a caller DTO, bind the newly opened observation to the reservation.
    internal HostPhysicalResourceCustody PromoteCreatedFile(Operation operation,
        HostPhysicalResourceCustody reservedSlot, Microsoft.Win32.SafeHandles.SafeFileHandle creator)
    {
        ArgumentNullException.ThrowIfNull(creator);
        lock (gate)
        {
            RequireActiveOperation(operation);
            var record = operation.Resource;
            if (record.State != ResourceState.Live || record.Custody.Count != 1 ||
                !ReferenceEquals(record.Custody[0], reservedSlot) || reservedSlot.FileId is not null ||
                record.Members.Count != 1 || !record.Members.Contains(operation.Owner))
                throw new InvalidOperationException("Only the admitted reservation can be promoted.");
            try
            {
                var creatorId = reservedSlot.RequireCreator(creator);
                var actual = HostPhysicalResourceCustody.OpenExistingFile(reservedSlot.ExactPath);
                try
                {
                    if (actual.FileId != creatorId || actual.Slot != reservedSlot.Slot ||
                        resources.Any(other => !ReferenceEquals(other, record) &&
                            other.State != ResourceState.Finalized &&
                            other.Custody.Any(existing => Overlaps(existing, actual))))
                        throw new IOException("The created file did not match its held creation identity.");
                    actual.TransferToHost();
                    record.Custody.Add(actual); // Keep the reserved parent custody through final proof.
                    record.Observations[operation.Owner].Add(actual);
                    return actual;
                }
                catch (Exception primary)
                {
                    try { actual.Dispose(); }
                    catch (Exception cleanup) { throw new AggregateException(primary, cleanup); }
                    throw;
                }
            }
            catch
            {
                Quarantine(record);
                throw;
            }
        }
    }

    internal Task RunAsync(Owner owner, HostPhysicalResourceCustody selected, string actualProfileId,
        string exactPoolKey, IReadOnlyList<string> declaredNestedPurposes, Func<Operation, Task> original)
    {
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(declaredNestedPurposes);
        if (string.IsNullOrWhiteSpace(actualProfileId) || actualProfileId.Length > 128 ||
            actualProfileId.Any(char.IsControl) || string.IsNullOrWhiteSpace(exactPoolKey) ||
            exactPoolKey.Length > 4096 || exactPoolKey.Any(char.IsControl))
            throw new ArgumentException("Bounded host dispatch and exact pool metadata are required.");
        var purposes = declaredNestedPurposes.Take(17).ToArray();
        if (purposes.Length > 16 || purposes.Any(purpose => string.IsNullOrWhiteSpace(purpose) ||
                purpose.Length > 64 || purpose.Any(char.IsControl)) ||
            purposes.Distinct(StringComparer.Ordinal).Count() != purposes.Length)
            throw new ArgumentException("The declared nested operation set is invalid.");
        Operation operation;
        lock (gate)
        {
            RequireRegistered(owner);
            var record = owner.Resources.SingleOrDefault(resource => resource.Custody.Contains(selected));
            if (owner.State != OwnerState.Open || record is null || record.State != ResourceState.Live)
                throw new InvalidOperationException("Fresh work requires a live bound resource.");
            foreach (var observation in record.Custody) observation.RequireHeld();
            record.PoolKeys.Add(exactPoolKey);
            operation = Admit(owner, record, 0, purposes.ToHashSet(StringComparer.Ordinal), original);
        }
        return Start(operation);
    }

    private Task StartNested(Operation parent, string purpose, Func<Operation, Task> original)
    {
        ArgumentNullException.ThrowIfNull(original);
        Operation child;
        lock (gate)
        {
            RequireActiveOperation(parent);
            if (currentOperation.Value != parent.Id || parent.Depth >= 8 ||
                !parent.Purposes.Contains(purpose) || parent.Resource.State != ResourceState.Live)
                throw new InvalidOperationException("A live declared parent and bounded depth are required.");
            child = Admit(parent.Owner, parent.Resource, parent.Depth + 1, parent.Purposes, original);
        }
        return Start(child);
    }

    private Operation Admit(Owner owner, Resource resource, int depth, HashSet<string> purposes,
        Func<Operation, Task> callback)
    {
        var id = checked(++nextOperation);
        var operation = new Operation(this, id, owner, resource, depth, purposes, callback);
        owner.Active++;
        operations.Add(id, operation); // Strong callback and return-task root before callback publication.
        return operation;
    }

    private Task Start(Operation operation)
    {
        Task original;
        var prior = currentOperation.Value;
        currentOperation.Value = operation.Id;
        try { original = (operation.Callback ?? throw new InvalidOperationException("The callback was lost."))(operation)
            ?? throw new InvalidOperationException("The original task was absent."); }
        catch (Exception error) { original = Task.FromException(error); }
        finally { currentOperation.Value = prior; }
        lock (gate) operation.Original = original;
        _ = ObserveOriginalAsync(operation, original);
        return operation.Completion.Task;
    }

    private async Task ObserveOriginalAsync(Operation operation, Task original)
    {
        Exception? error = null;
        try { await original.ConfigureAwait(false); }
        catch (Exception observed) { error = observed; }
        lock (gate)
        {
            // Completion is terminal before active-count/drain publication. The
            // callback and original Task are rooted until this exact point.
            if (error is null) operation.Completion.TrySetResult();
            else if (error is OperationCanceledException cancellation)
                operation.Completion.TrySetCanceled(cancellation.CancellationToken);
            else operation.Completion.TrySetException(error);
            operation.Completed = true;
            operation.Callback = null;
            operation.Original = null;
            operations.Remove(operation.Id);
            operation.Owner.Active--;
            if (operation.Owner.Active == 0 && operation.Owner.State != OwnerState.Open)
                operation.Owner.Drained.TrySetResult();
        }
    }

    internal CloseTicket BeginClose(Owner owner)
    {
        lock (gate)
        {
            RequireRegistered(owner);
            RefuseOwnActiveCallback(owner); // Before first state change or cached-ticket return.
            if (owner.Close is { } existing) return existing;
            if (owner.State != OwnerState.Open) throw new InvalidOperationException("Owner close is uncertain.");
            owner.State = OwnerState.Closing;
            owner.Close = new(this, owner);
            if (owner.Active == 0) owner.Drained.TrySetResult();
            return owner.Close;
        }
    }

    private IReadOnlyList<FinalizationTicket> Retire(Owner owner)
    {
        lock (gate)
        {
            RequireRegistered(owner);
            RefuseOwnActiveCallback(owner);
            if (owner.State != OwnerState.Closing || owner.Active != 0)
                throw new InvalidOperationException("An owner cannot retire before original tasks drain.");
            // Plan the complete retirement before releasing anything. Custody of
            // a genuinely live peer, never a retired member or a pool key, is
            // the proof that this is a non-last physical release.
            var nonLast = new List<(Resource Resource,
                HostPhysicalResourceCustody Custody,
                HostPhysicalResourceCustody.NonLastReleasePermit Permit)>();
            try
            {
                foreach (var resource in owner.Resources)
                {
                    if (resource.State != ResourceState.Live ||
                        !resource.Observations.TryGetValue(owner, out var attributed) ||
                        attributed.Count == 0)
                        throw new InvalidOperationException("The owner's physical observations are unavailable.");
                    var peer = resource.Members.FirstOrDefault(member =>
                        !ReferenceEquals(member, owner) &&
                        member.State is (OwnerState.Open or OwnerState.Closing) &&
                        ReferenceEquals(member.Group, owner.Group));
                    if (peer is null) continue;
                    if (!resource.Observations.TryGetValue(peer, out var peerObservations) ||
                        peerObservations.Count == 0)
                        throw new InvalidOperationException("The live peer has no physical custody.");
                    var peerFile = peerObservations.FirstOrDefault(item => item.FileId is not null);
                    if (peerFile is not null && attributed.Any(item => item.FileId is null) &&
                        !attributed.Any(item => item.FileId == peerFile.FileId))
                        throw new IOException("A reservation cannot adopt a peer's unproven file birth.");
                    foreach (var observation in attributed)
                    {
                        var matching = peerObservations.FirstOrDefault(item => item.Slot == observation.Slot &&
                            (observation.FileId is null || item.FileId == observation.FileId));
                        if (matching is null)
                            throw new IOException("The live peer does not hold the retiring physical identity.");
                        nonLast.Add((resource, observation,
                            HostPhysicalResourceCustody.NonLastReleasePermit.Issue(observation, matching)));
                    }
                }
                foreach (var step in nonLast)
                {
                    step.Permit.Release();
                    step.Resource.Custody.Remove(step.Custody);
                    step.Resource.Observations[owner].Remove(step.Custody);
                }
                foreach (var resource in owner.Resources.ToArray())
                    if (resource.Observations[owner].Count == 0)
                    {
                        resource.Observations.Remove(owner);
                        resource.Members.Remove(owner);
                        owner.Resources.Remove(resource);
                    }
            }
            catch
            {
                owner.State = OwnerState.CloseUncertain;
                foreach (var resource in owner.Resources) Quarantine(resource);
                throw;
            }
            owner.State = OwnerState.Retired;
            if (owner.Resources.Count == 0) owners.Remove(owner);
            var ready = new List<FinalizationTicket>();
            foreach (var resource in owner.Resources)
                if (resource.State == ResourceState.Live &&
                    resource.Members.All(member => member.State == OwnerState.Retired))
                {
                    resource.State = ResourceState.Ready;
                    resource.Ticket = new(this, resource);
                    ready.Add(resource.Ticket);
                }
            return ready;
        }
    }

    private void FinalizeNative(FinalizationTicket ticket, Resource resource)
    {
        lock (gate)
        {
            if (!ReferenceEquals(resource.Ticket, ticket) || resource.State != ResourceState.Ready ||
                resource.Members.Any(member => member.State != OwnerState.Retired || member.Active != 0))
                throw new InvalidOperationException("A live finalization reservation is required.");
            try
            {
                foreach (var observation in resource.Custody) observation.RequireHeld();
                var files = resource.Custody.Where(item => item.FileId is not null).ToArray();
                if (files.Length == 0) resource.Custody[0].RequireStillAbsent();
                else
                {
                    var id = files[0].FileId;
                    if (files.Any(file => file.FileId != id))
                        throw new IOException("Coowners disagree on the physical file.");
                    HostPhysicalResourceCustody.ProbeExclusiveExisting(files[0]);
                }
                foreach (var observation in resource.Custody.AsEnumerable().Reverse())
                    observation.ReleaseFromHost();
                resource.State = ResourceState.Finalized;
                resources.Remove(resource);
                foreach (var member in resource.Members)
                {
                    member.Resources.Remove(resource);
                    if (member.Resources.Count == 0) owners.Remove(member);
                }
                resource.Custody.Clear();
                resource.Members.Clear();
                resource.Observations.Clear();
            }
            catch
            {
                Quarantine(resource); // Retain every unresolved native observation and pool key.
                throw;
            }
        }
    }

    private void Fail(Owner owner)
    {
        lock (gate)
        {
            RequireRegistered(owner);
            if (owner.State == OwnerState.Retired)
                throw new InvalidOperationException("An already retired owner cannot be rewritten as a failed close.");
            owner.State = OwnerState.CloseUncertain;
            foreach (var resource in owner.Resources) Quarantine(resource);
        }
    }

    private void Quarantine(Resource resource)
    {
        lock (gate)
        {
            if (resource.State == ResourceState.Finalized) return;
            resource.State = ResourceState.Quarantined;
            foreach (var member in resource.Members)
                if (member.State != OwnerState.Retired) member.State = OwnerState.CloseUncertain;
        }
    }

    private void RequireActiveOperation(Operation operation)
    {
        if (operation is null || currentOperation.Value != operation.Id ||
            !operations.TryGetValue(operation.Id, out var live) || !ReferenceEquals(operation, live) ||
            operation.Completed)
            throw new InvalidOperationException("The host operation is not live in this callback.");
    }

    private void RefuseOwnActiveCallback(Owner owner)
    {
        if (operations.TryGetValue(currentOperation.Value, out var live) &&
            ReferenceEquals(live.Owner, owner) && !live.Completed)
            throw new InvalidOperationException("A live callback cannot close or await its own owner.");
    }

    private void RequireRegistered(Owner owner)
    {
        if (owner is null || !ReferenceEquals(owner.Issuer, this) || !owners.Contains(owner))
            throw new InvalidOperationException("The owner was not issued by this host registry.");
    }

    internal OwnerState StateOf(Owner owner)
    {
        lock (gate) { RequireIssued(owner); return owner.State; }
    }
    internal int ActiveCount(Owner owner)
    {
        lock (gate) { RequireIssued(owner); return owner.Active; }
    }

    private void RequireIssued(Owner owner)
    {
        if (owner is null || !ReferenceEquals(owner.Issuer, this))
            throw new InvalidOperationException("The owner was not issued by this host registry.");
    }

    private static bool Overlaps(HostPhysicalResourceCustody left, HostPhysicalResourceCustody right) =>
        left.Slot == right.Slot ||
        left.FileId is { } file && right.FileId is { } other && file == other;
}
