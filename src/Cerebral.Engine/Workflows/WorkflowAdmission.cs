using System.Security.Cryptography;
using System.Text.Json;

namespace Cerebral.Engine.Workflows;

public sealed record WorkflowAdmissionBinding(string DataIdentitySha256, long Epoch, string RequiredHeadSha256);
public sealed record WorkflowRunAdmissionAnchor(string RunId, string ConversationId, string AcceptedSubmissionSha256);
public enum WorkflowRetainedResourceKind { ConversationTitle, ConversationCheckpoint, CompactionRequest }
public sealed record WorkflowRetainedResourceAnchor(string ConversationId, WorkflowRetainedResourceKind Kind, string ResourceId, string Sha256);
public sealed record WorkflowRunAdmissionStamp(string RunId, string ConversationId, WorkflowAdmissionBinding Binding, string AcceptedSubmissionSha256);
public enum WorkflowAdmissionDenialCode { Excluded, Closed, AnchorMismatch, BindingInvalid, ProvenanceMissing, EpochMismatch }
public sealed record WorkflowAdmissionDenial(WorkflowAdmissionDenialCode Code, long Epoch);
public enum WorkflowAdmissionOperation { Mutation, Run, Provider, Maintenance }


public enum WorkflowResourceRepresentation { Legacy = 0, EpochSlotV1 = 1 }
public sealed record WorkflowResourceAddress(WorkflowResourceRepresentation Representation,
    WorkflowAdmissionBinding? Binding, string ConversationId, WorkflowRetainedResourceKind Kind, string ResourceId);
public sealed record WorkflowAddressedResourceAnchor(WorkflowResourceAddress Address, string BodySha256, string AddressSha256);
public sealed record WorkflowResourceBaseline(WorkflowAddressedResourceAnchor Anchor);
public enum WorkflowResourceOrigin { None, Current, ReadOnlyBaseline }
/// <summary>Captured evidence, never authority: commit must revalidate this exact value under its transaction.</summary>
public sealed record WorkflowResourceSelection(WorkflowAdmissionBinding Binding, WorkflowResourceAddress Current,
    bool Present, string? BodySha256, long EffectiveRevision, WorkflowAddressedResourceAnchor? Baseline);
public sealed record WorkflowSlotRead<T>(T? Value, WorkflowResourceOrigin Origin, WorkflowResourceSelection Selection);

/// <summary>Host-validated identity, not an attestation of disk, enrollment or historical package bytes.</summary>
public sealed class WorkflowAdmissionSnapshot
{
    public const int MaximumAnchors = 4096;
    public WorkflowAdmissionBinding Binding { get; }
    public IReadOnlyList<WorkflowRunAdmissionAnchor> ExcludedRuns { get; }
    public IReadOnlyList<WorkflowRetainedResourceAnchor> RetainedResources { get; }
    public int ResourceFormat { get; }
    public int MarkerFormat => 1; // Both required snapshot formats require the independently versioned epoch feature.
    public IReadOnlyList<WorkflowAddressedResourceAnchor> AddressedResources { get; } = Array.Empty<WorkflowAddressedResourceAnchor>();
    public IReadOnlyList<WorkflowResourceBaseline> Baselines { get; } = Array.Empty<WorkflowResourceBaseline>();
    public string SnapshotSha256 { get; }
    private WorkflowAdmissionSnapshot(WorkflowAdmissionBinding binding, WorkflowRunAdmissionAnchor[] runs,
        WorkflowRetainedResourceAnchor[] resources)
    {
        Binding = binding;
        ExcludedRuns = Array.AsReadOnly(runs);
        RetainedResources = Array.AsReadOnly(resources);
        using var bytes = new MemoryStream();
        using (var json = new Utf8JsonWriter(bytes))
        {
            json.WriteStartObject(); json.WriteNumber("schemaVersion", 1);
            json.WriteString("dataIdentitySha256", binding.DataIdentitySha256); json.WriteNumber("epoch", binding.Epoch);
            json.WriteString("requiredHeadSha256", binding.RequiredHeadSha256);
            json.WriteStartArray("runs");
            foreach (var run in runs) { json.WriteStartArray(); json.WriteStringValue(run.RunId);
                json.WriteStringValue(run.ConversationId); json.WriteStringValue(run.AcceptedSubmissionSha256); json.WriteEndArray(); }
            json.WriteEndArray(); json.WriteStartArray("resources");
            foreach (var resource in resources) { json.WriteStartArray(); json.WriteStringValue(resource.ConversationId);
                json.WriteStringValue(resource.Kind.ToString()); json.WriteStringValue(resource.ResourceId);
                json.WriteStringValue(resource.Sha256); json.WriteEndArray(); }
            json.WriteEndArray(); json.WriteEndObject();
        }
        SnapshotSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes.ToArray()));
    }
    public static WorkflowAdmissionSnapshot Create(WorkflowAdmissionBinding binding,
        IEnumerable<WorkflowRunAdmissionAnchor> excludedRuns, IEnumerable<WorkflowRetainedResourceAnchor>? retainedResources = null)
    {
        ArgumentNullException.ThrowIfNull(binding); ArgumentNullException.ThrowIfNull(excludedRuns);
        Hash(binding.DataIdentitySha256); Hash(binding.RequiredHeadSha256);
        if (binding.Epoch < 1) throw new ArgumentOutOfRangeException(nameof(binding));
        var runs = excludedRuns.Take(MaximumAnchors + 1).ToArray();
        var resources = (retainedResources ?? []).Take(MaximumAnchors + 1).ToArray();
        if (runs.Length > MaximumAnchors || resources.Length > MaximumAnchors)
            throw new ArgumentException("Admission snapshot exceeds its version-one bound.");
        foreach (var run in runs) { ArgumentNullException.ThrowIfNull(run); Id(run.RunId); Id(run.ConversationId); Hash(run.AcceptedSubmissionSha256); }
        foreach (var resource in resources) { ArgumentNullException.ThrowIfNull(resource); Id(resource.ConversationId); Id(resource.ResourceId);
            Hash(resource.Sha256); if (!Enum.IsDefined(resource.Kind)) throw new ArgumentException("Unknown retained resource kind."); }
        if (runs.Select(x => x.RunId).Distinct(StringComparer.Ordinal).Count() != runs.Length ||
            resources.Select(x => (x.ConversationId, x.Kind, x.ResourceId)).Distinct().Count() != resources.Length)
            throw new ArgumentException("Duplicate admission anchor.");
        return new(binding, runs.OrderBy(x => x.RunId, StringComparer.Ordinal).ToArray(),
            resources.OrderBy(x => x.ConversationId, StringComparer.Ordinal).ThenBy(x => x.Kind)
                .ThenBy(x => x.ResourceId, StringComparer.Ordinal).ToArray());
    }
    private WorkflowAdmissionSnapshot(WorkflowAdmissionSnapshot legacy, WorkflowAddressedResourceAnchor[] resources,
        WorkflowResourceBaseline[] baselines)
    {
        Binding = legacy.Binding; ExcludedRuns = legacy.ExcludedRuns; RetainedResources = legacy.RetainedResources;
        ResourceFormat = 1; AddressedResources = Array.AsReadOnly(resources); Baselines = Array.AsReadOnly(baselines);
        using var bytes = new MemoryStream();
        using (var json = new Utf8JsonWriter(bytes))
        {
            json.WriteStartArray(); json.WriteStringValue("cerebral.workflow-admission-snapshot/2");
            json.WriteStringValue(legacy.SnapshotSha256); json.WriteNumberValue(MarkerFormat); json.WriteNumberValue(ResourceFormat);
            json.WriteStartArray();
            foreach (var anchor in resources) { json.WriteStartArray(); json.WriteStringValue(anchor.AddressSha256);
                json.WriteStringValue(anchor.BodySha256); json.WriteEndArray(); }
            json.WriteEndArray(); json.WriteStartArray();
            foreach (var baseline in baselines) json.WriteStringValue(baseline.Anchor.AddressSha256);
            json.WriteEndArray(); json.WriteEndArray();
        }
        SnapshotSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes.ToArray()));
    }
    public static WorkflowAdmissionSnapshot CreateWithSlots(WorkflowAdmissionBinding binding,
        IEnumerable<WorkflowRunAdmissionAnchor> excludedRuns, IEnumerable<WorkflowAddressedResourceAnchor> retainedResources,
        IEnumerable<WorkflowResourceBaseline>? baselines = null)
    {
        ArgumentNullException.ThrowIfNull(retainedResources);
        var legacy = Create(binding, excludedRuns);
        var resources = retainedResources.Take(MaximumAnchors + 1).ToArray();
        var edges = (baselines ?? []).Take(MaximumAnchors + 1).ToArray();
        if (resources.Length > MaximumAnchors || edges.Length > MaximumAnchors)
            throw new ArgumentException("Combined resource selection exceeds its bound.");
        foreach (var anchor in resources)
        {
            ArgumentNullException.ThrowIfNull(anchor); ValidateAddress(anchor.Address); Hash(anchor.BodySha256); Hash(anchor.AddressSha256);
            if (anchor.Address.Binding is { } addressBinding && addressBinding.DataIdentitySha256 != binding.DataIdentitySha256)
                throw new ArgumentException("A retained address belongs to another data identity.");
            if (ResourceAddressSha(anchor.Address, anchor.BodySha256) != anchor.AddressSha256)
                throw new ArgumentException("Addressed resource hash mismatches.");
        }
        if (resources.Select(x => x.Address).Distinct().Count() != resources.Length)
            throw new ArgumentException("Duplicate addressed resource.");
        foreach (var edge in edges)
        {
            ArgumentNullException.ThrowIfNull(edge);
            if (!resources.Contains(edge.Anchor) || edge.Anchor.Address.Kind == WorkflowRetainedResourceKind.CompactionRequest ||
                edge.Anchor.Address.Binding is { } priorBinding && priorBinding.Epoch >= binding.Epoch)
                throw new ArgumentException("A baseline must be an explicitly retained historical title/checkpoint.");
        }
        if (edges.Select(x => (x.Anchor.Address.ConversationId, x.Anchor.Address.Kind)).Distinct().Count() != edges.Length)
            throw new ArgumentException("Duplicate baseline edge.");
        return new(legacy, resources.OrderBy(x => x.AddressSha256, StringComparer.Ordinal).ToArray(),
            edges.OrderBy(x => x.Anchor.Address.ConversationId, StringComparer.Ordinal).ThenBy(x => x.Anchor.Address.Kind).ToArray());
    }
    internal static void ValidateAddress(WorkflowResourceAddress address)
    {
        ArgumentNullException.ThrowIfNull(address); Id(address.ConversationId); Id(address.ResourceId);
        if (!Enum.IsDefined(address.Kind) || !Enum.IsDefined(address.Representation) ||
            address.Kind != WorkflowRetainedResourceKind.CompactionRequest && address.ResourceId != address.ConversationId)
            throw new ArgumentException("Unsupported resource address.");
        if (address.Representation == WorkflowResourceRepresentation.Legacy)
        { if (address.Binding is not null) throw new ArgumentException("Legacy resources have no namespace."); }
        else
        {
            ArgumentNullException.ThrowIfNull(address.Binding); Hash(address.Binding.DataIdentitySha256);
            Hash(address.Binding.RequiredHeadSha256); if (address.Binding.Epoch < 1) throw new ArgumentException("Invalid slot namespace.");
        }
    }
    public static string ResourceAddressSha(WorkflowResourceAddress address, string bodySha256)
    {
        ValidateAddress(address); Hash(bodySha256);
        using var bytes = new MemoryStream();
        using (var json = new Utf8JsonWriter(bytes))
        {
            json.WriteStartArray(); json.WriteStringValue("cerebral.workflow-resource-slot/1");
            json.WriteNumberValue((int)address.Representation);
            if (address.Binding is { } binding) { json.WriteStringValue(binding.DataIdentitySha256);
                json.WriteNumberValue(binding.Epoch); json.WriteStringValue(binding.RequiredHeadSha256); }
            else json.WriteNullValue();
            json.WriteStringValue(address.ConversationId); json.WriteNumberValue((int)address.Kind);
            json.WriteStringValue(address.ResourceId); json.WriteStringValue(bodySha256); json.WriteEndArray();
        }
        return Convert.ToHexStringLower(SHA256.HashData(bytes.ToArray()));
    }
    internal static void Id(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 256 || value.Any(char.IsControl))
            throw new ArgumentException("An exact bounded identity is required.");
    }
    internal static void Hash(string value)
    {
        if (value is null || value.Length != 64 || value.Any(c => !char.IsAsciiDigit(c) && c is < 'a' or > 'f'))
            throw new ArgumentException("An exact lowercase SHA-256 is required.");
    }
}

public sealed class WorkflowAdmissionScope
{
    public WorkflowAdmissionOperation Operation { get; }
    public IReadOnlyList<WorkflowRunAdmissionAnchor> Runs { get; }
    public WorkflowAdmissionScope(WorkflowAdmissionOperation operation, params WorkflowRunAdmissionAnchor[] runs)
    {
        if (!Enum.IsDefined(operation)) throw new ArgumentException("Unknown admission operation.");
        ArgumentNullException.ThrowIfNull(runs);
        if (runs.Length > WorkflowAdmissionSnapshot.MaximumAnchors) throw new ArgumentException("Too many admission targets.");
        Operation = operation; Runs = Array.AsReadOnly(runs.ToArray());
        foreach (var run in Runs) { ArgumentNullException.ThrowIfNull(run); WorkflowAdmissionSnapshot.Id(run.RunId);
            WorkflowAdmissionSnapshot.Id(run.ConversationId); WorkflowAdmissionSnapshot.Hash(run.AcceptedSubmissionSha256); }
    }
}

public sealed class WorkflowAdmissionDeniedException : Exception
{
    public WorkflowAdmissionDenial Denial { get; }
    internal WorkflowAdmissionDeniedException(WorkflowAdmissionDenial denial) : base("Workflow admission denied: " + denial.Code) => Denial = denial;
}
public sealed class WorkflowAdmissionResult<T>
{
    public bool Admitted => Denial is null;
    public WorkflowAdmissionDenial? Denial { get; }
    private readonly T? value;
    private WorkflowAdmissionResult(T? value, WorkflowAdmissionDenial? denial) { this.value = value; Denial = denial; }
    public T RequireValue() => Denial is { } denied ? throw new WorkflowAdmissionDeniedException(denied) : value!;
    internal static WorkflowAdmissionResult<T> Allow(T value) => new(value, null);
    internal static WorkflowAdmissionResult<T> Deny(WorkflowAdmissionDenial denial) => new(default, denial);
}

/// <summary>One process-local owner. A required snapshot is supplied only after host head/data validation.
/// No persistence, callbacks under its gate, cancellation of owned work, reset or reopen.</summary>
public sealed class WorkflowAdmissionController
{
    private readonly object gate = new();
    private readonly HashSet<WorkflowAdmissionContext> active = [];
    private readonly TaskCompletionSource drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly bool invalid;
    private readonly long epoch;
    private bool closed;
    public WorkflowAdmissionSnapshot? Snapshot { get; }
    public bool IsLegacy => Snapshot is null && !invalid;
    public WorkflowAdmissionController() { }
    private WorkflowAdmissionController(WorkflowAdmissionSnapshot? snapshot, bool invalid, long epoch) { Snapshot = snapshot; this.invalid = invalid; this.epoch = epoch; }
    public static WorkflowAdmissionController Required(WorkflowAdmissionBinding expected, WorkflowAdmissionSnapshot? snapshot)
    {
        ArgumentNullException.ThrowIfNull(expected);
        WorkflowAdmissionSnapshot.Hash(expected.DataIdentitySha256); WorkflowAdmissionSnapshot.Hash(expected.RequiredHeadSha256);
        if (expected.Epoch < 1) throw new ArgumentOutOfRangeException(nameof(expected));
        return new(snapshot, snapshot is null || snapshot.Binding != expected || snapshot.ResourceFormat != 0, expected.Epoch);
    }
    /// <summary>The trusted external head must require this exact format, never infer it from DB presence.</summary>
    public static WorkflowAdmissionController RequiredWithSlots(WorkflowAdmissionBinding expected, WorkflowAdmissionSnapshot? snapshot,
        int requiredResourceFormat, int requiredMarkerFormat)
    {
        _ = Required(expected, null); // Validate the external binding; v1 never enables slot format.
        return new(snapshot, snapshot is null || snapshot.Binding != expected || requiredMarkerFormat != 1 || requiredResourceFormat != 1 || snapshot.MarkerFormat != requiredMarkerFormat || snapshot.ResourceFormat != requiredResourceFormat, expected.Epoch);
    }
    private WorkflowAdmissionDenial Denial(WorkflowAdmissionDenialCode code) => new(code, epoch);
    internal void Check(WorkflowAdmissionContext? context, WorkflowRunAdmissionAnchor anchor)
    {
        lock (gate)
        {
            RequirePolicy(context);
            var retained = Snapshot?.ExcludedRuns.FirstOrDefault(x => x.RunId == anchor.RunId);
            if (retained is not null)
                throw new WorkflowAdmissionDeniedException(Denial(retained == anchor ? WorkflowAdmissionDenialCode.Excluded : WorkflowAdmissionDenialCode.AnchorMismatch));
        }
    }
    internal void RequirePolicy(WorkflowAdmissionContext? context)
    {
        lock (gate)
        {
            if (invalid) throw new WorkflowAdmissionDeniedException(Denial(WorkflowAdmissionDenialCode.BindingInvalid));
            if (context is not null && (!ReferenceEquals(context.Owner, this) || !active.Contains(context)))
                throw new WorkflowAdmissionDeniedException(Denial(WorkflowAdmissionDenialCode.Closed));
            if (context is null && closed) throw new WorkflowAdmissionDeniedException(Denial(WorkflowAdmissionDenialCode.Closed));
        }
    }
    // Passive selection remains readable after admission closes. Invalid required metadata
    // still refuses; closing an execution owner is not authority to rewrite/read another head.
    internal void RequireResourceReadPolicy()
    {
        lock (gate)
            if (invalid || Snapshot?.ResourceFormat != 1)
                throw new WorkflowAdmissionDeniedException(Denial(WorkflowAdmissionDenialCode.BindingInvalid));
    }
    internal void RequireContext(WorkflowAdmissionContext context)
    {
        lock (gate)
            if (invalid || !ReferenceEquals(context.Owner, this) || !active.Contains(context))
                throw new WorkflowAdmissionDeniedException(Denial(invalid ? WorkflowAdmissionDenialCode.BindingInvalid : WorkflowAdmissionDenialCode.Closed));
    }
    internal void CheckAbsent(WorkflowAdmissionContext context, string id)
    {
        RequireContext(context);
        if (Excluded(id)) throw new WorkflowAdmissionDeniedException(Denial(WorkflowAdmissionDenialCode.AnchorMismatch));
    }
    internal bool Excluded(string runId) => Snapshot?.ExcludedRuns.Any(x => x.RunId == runId) == true;
    internal void CheckResource(WorkflowAdmissionContext context, string conversationId, WorkflowRetainedResourceKind kind, string resourceId)
    {
        lock (gate)
        {
            if (invalid || !ReferenceEquals(context.Owner, this) || !active.Contains(context))
                throw new WorkflowAdmissionDeniedException(Denial(WorkflowAdmissionDenialCode.BindingInvalid));
            if (Snapshot?.ResourceFormat == 1
                ? Snapshot.AddressedResources.Any(x => x.Address == new WorkflowResourceAddress(
                    WorkflowResourceRepresentation.EpochSlotV1, Snapshot.Binding, conversationId, kind, resourceId))
                : Snapshot?.RetainedResources.Any(x => x.ConversationId == conversationId && x.Kind == kind && x.ResourceId == resourceId) == true)
                throw new WorkflowAdmissionDeniedException(Denial(WorkflowAdmissionDenialCode.Excluded));
        }
    }
    private WorkflowAdmissionContext Reserve(WorkflowAdmissionScope scope)
    {
        lock (gate)
        {
            if (closed) throw new WorkflowAdmissionDeniedException(Denial(WorkflowAdmissionDenialCode.Closed));
            foreach (var run in scope.Runs) Check(null, run);
            if (invalid) throw new WorkflowAdmissionDeniedException(Denial(WorkflowAdmissionDenialCode.BindingInvalid));
            var context = new WorkflowAdmissionContext(this, scope.Operation); active.Add(context); return context;
        }
    }
    private void Complete(WorkflowAdmissionContext context)
    {
        lock (gate) { active.Remove(context); if (closed && active.Count == 0) drained.TrySetResult(); }
    }
    internal void RequireNewTurn(WorkflowAdmissionContext context)
    {
        lock (gate)
        {
            if (closed || !active.Contains(context) || !ReferenceEquals(context.Owner, this))
                throw new WorkflowAdmissionDeniedException(Denial(WorkflowAdmissionDenialCode.Closed));
            context.ProviderPhase = null;
        }
    }
    internal void BeginProvider(WorkflowAdmissionContext context, string phase)
    {
        lock (gate)
        {
            if (!active.Contains(context) || !ReferenceEquals(context.Owner, this))
                throw new WorkflowAdmissionDeniedException(Denial(WorkflowAdmissionDenialCode.Closed));
            if (context.ProviderPhase == phase) return;
            if (closed && !(context.Operation == WorkflowAdmissionOperation.Provider && context.ProviderPhase is null))
                throw new WorkflowAdmissionDeniedException(Denial(WorkflowAdmissionDenialCode.Closed));
            context.ProviderPhase = phase;
        }
    }
    public WorkflowAdmissionResult<T> Execute<T>(WorkflowAdmissionScope scope, Func<WorkflowAdmissionContext, T> operation)
    {
        ArgumentNullException.ThrowIfNull(scope); ArgumentNullException.ThrowIfNull(operation);
        if (typeof(T) == typeof(ValueTask) || typeof(T).IsGenericType && typeof(T).GetGenericTypeDefinition() == typeof(ValueTask<>))
            throw new ArgumentException("Use asynchronous admission for a ValueTask operation.");
        WorkflowAdmissionContext context;
        try { context = Reserve(scope); } catch (WorkflowAdmissionDeniedException denied) { return WorkflowAdmissionResult<T>.Deny(denied.Denial); }
        var terminal = true;
        try
        {
            var value = operation(context);
            var actualType = value?.GetType();
            var genericValueTask = actualType?.IsGenericType == true &&
                actualType.GetGenericTypeDefinition() == typeof(ValueTask<>);
            if (value is Task || value is ValueTask || genericValueTask)
            {
                // The declared T can be object/interface: inspect the actual returned BCL
                // family before retiring custody. Never reflect a plugin/custom awaiter.
                terminal = false;
                context.RetainedAwaitable = value;
                Task? original = null;
                try
                {
                    if (value is Task task) original = task;
                    else if (value is ValueTask untyped) original = untyped.AsTask();
                    else
                    {
                        var asTask = actualType!.GetMethod(nameof(ValueTask<int>.AsTask), Type.EmptyTypes);
                        if (asTask is null || asTask.IsStatic || asTask.DeclaringType != actualType ||
                            !typeof(Task).IsAssignableFrom(asTask.ReturnType))
                            throw new InvalidOperationException("The BCL ValueTask conversion is unavailable.");
                        original = asTask.Invoke(value, null) as Task ??
                            throw new InvalidOperationException("The BCL ValueTask conversion returned no Task.");
                    }
                    context.RetainedAwaitable = original;
                    // This synchronous API is misrouted; observe that SAME task outside the
                    // gate. Do not cancel it or report a completed drain while it still runs.
                    original.GetAwaiter().GetResult();
                }
                catch (Exception failure)
                {
                    throw new InvalidOperationException("Synchronous admission returned an awaitable; use ExecuteAsync.", failure);
                }
                finally
                {
                    if (original?.IsCompleted == true)
                    {
                        terminal = true;
                        context.RetainedAwaitable = null;
                    }
                    // Conversion/wait without terminal evidence is uncertain custody. Keep
                    // the actual boxed source/Task strongly retained and drain pending.
                }
                throw new InvalidOperationException("Use asynchronous admission for an awaitable operation.");
            }
            return WorkflowAdmissionResult<T>.Allow(value);
        }
        catch (WorkflowAdmissionDeniedException denied) { return WorkflowAdmissionResult<T>.Deny(denied.Denial); }
        finally { if (terminal) Complete(context); }
    }
    public async Task<WorkflowAdmissionResult<T>> ExecuteAsync<T>(WorkflowAdmissionScope scope,
        Func<WorkflowAdmissionContext, CancellationToken, Task<T>> operation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope); ArgumentNullException.ThrowIfNull(operation);
        WorkflowAdmissionContext context;
        try { context = Reserve(scope); } catch (WorkflowAdmissionDeniedException denied) { return WorkflowAdmissionResult<T>.Deny(denied.Denial); }
        try
        {
            // Registration precedes factory invocation, including synchronous blocking/throw and
            // the interval before the original Task can be published. Never use WaitAsync here.
            var original = operation(context, cancellationToken) ?? throw new InvalidOperationException("Operation returned no Task.");
            return WorkflowAdmissionResult<T>.Allow(await original.ConfigureAwait(false));
        }
        catch (WorkflowAdmissionDeniedException denied) { return WorkflowAdmissionResult<T>.Deny(denied.Denial); }
        finally { Complete(context); }
    }
    public Task CloseAndDrainAsync()
    {
        lock (gate) { closed = true; if (active.Count == 0) drained.TrySetResult(); return drained.Task; }
    }
}

/// <summary>Explicit operation context; only the controller retires it after the actual operation settles.</summary>
public sealed class WorkflowAdmissionContext
{
    internal WorkflowAdmissionController Owner { get; }
    internal WorkflowAdmissionOperation Operation { get; }
    internal string? ProviderPhase { get; set; }
    internal object? RetainedAwaitable { get; set; }
    internal WorkflowAdmissionContext(WorkflowAdmissionController owner, WorkflowAdmissionOperation operation) { Owner = owner; Operation = operation; }
    internal void BeginProvider(string phase) => Owner.BeginProvider(this, phase);
}
