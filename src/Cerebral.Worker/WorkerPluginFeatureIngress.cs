using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Cerebral.Client;
using Cerebral.Contracts.Plugins;
using Cerebral.Core;

namespace Cerebral.Worker;

/// <summary>One typed, bounded Main-host ingress. It attributes a full-trust native host;
/// it is not a sandbox against arbitrary code inside that same Main process. No generic
/// command/profile route is used, and no wire value alone can construct the private caller.</summary>
internal static class WorkerPluginFeatureIngress
{
    private sealed class Session { internal long Epoch; internal int Active; }
    private static readonly object Gate = new();
    private static readonly Dictionary<string, Session> Sessions = new(StringComparer.Ordinal);

    private static InstalledWorkerProcessObservation ObserveMain(NamedPipeServerStream pipe)
    {
        if (!OperatingSystem.IsWindows()) throw new NotSupportedException("Native feature ingress requires Windows.");
        var peer = InstalledWorkerWindows.ObserveClientProcess(pipe);
        var caller = InstalledWorkerWindows.ReadAuthenticatedCaller(pipe);
        using var current = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        if (current.IsSystem || !caller.Authenticated || caller.Anonymous || caller.NetworkLogon ||
            caller.UserSid != peer.AccountSid || current.User?.Value != peer.AccountSid ||
            caller.SessionId != peer.SessionId || peer.SessionId != process.SessionId)
            throw new UnauthorizedAccessException("Native feature ingress requires the actual signed-in owner session.");
        // Derived from the running payload, never a caller-provided executable or registry override.
        // Other layouts are unsupported until their owner/image admission is explicitly qualified.
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Cerebral.Orchestrator.exe"),
            Path.Combine(InstallationPaths.InstallDirectory, "Applications", "Desktop", "Cerebral.Orchestrator.exe"),
            Path.Combine(InstallationPaths.InstallDirectory, "Orchestrator", "Cerebral.Orchestrator.exe")
        };
        if (!candidates.Any(path => Path.GetFullPath(path).Equals(peer.Executable, StringComparison.OrdinalIgnoreCase)))
            throw new UnauthorizedAccessException("The observed caller is not this payload's Main host.");
        if (InstalledWorkerWindows.ObserveClientProcess(pipe) != peer)
            throw new UnauthorizedAccessException("The observed Main process changed during admission.");
        return peer;
    }

    internal static async Task ServeAsync(NamedPipeServerStream pipe, LocalWorkerFeatureRequestV1 request,
        string workerInstance, IWorkerPluginFeatureIngressDispatcher dispatcher, CancellationToken token)
    {
        LocalWorkerProtocol.ValidateFeatureRequest(request);
        var peer = ObserveMain(pipe);
        if (dispatcher.PluginFeatureInstallationId is not { Length: > 0 and <= 160 } installation)
        {
            await LocalWorkerProtocol.WriteAsync(pipe, new LocalWorkerFeatureReplyV1("unavailable", "owner-unavailable"), token);
            return;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        if (request.Action == "requirements")
        {
            try
            {
                var requirements = PluginFeatureRequirementsPolicy.Read(request.Payload);
                var values = await dispatcher.InspectPluginFeatureRequirementsAsync(requirements, deadline.Token);
                if (ObserveMain(pipe) != peer) throw new UnauthorizedAccessException("The feature observation host changed.");
                await LocalWorkerProtocol.WriteAsync(pipe, new LocalWorkerFeatureReplyV1("requirements", Requirements: values), deadline.Token);
            }
            catch (NotSupportedException)
            { await LocalWorkerProtocol.WriteAsync(pipe, new LocalWorkerFeatureReplyV1("unavailable", "unsupported"), deadline.Token); }
            return;
        }
        if (request.Action is "capture-list" or "capture-read")
        {
            var data = request.Action == "capture-list"
                ? (ConversationId: LocalWorkerFeatureRecoveryProtocol.ReadList(request.Payload).ConversationId,
                    ChatGeneration: LocalWorkerFeatureRecoveryProtocol.ReadList(request.Payload).ChatGeneration)
                : (ConversationId: LocalWorkerFeatureRecoveryProtocol.ReadRead(request.Payload).ConversationId,
                    ChatGeneration: LocalWorkerFeatureRecoveryProtocol.ReadRead(request.Payload).ChatGeneration);
            using var read = NativeDataCaller.Create(pipe, peer, workerInstance, installation,
                request.OwnerEpoch, data.ConversationId, data.ChatGeneration, deadline.Token);
            var recovery = dispatcher as IWorkerFeatureRecoveryDispatcher ??
                throw new NotSupportedException("Native recovery is not composed.");
            var reply = await recovery.ReadRecoveryAsync(read, request.Action, request.Payload, deadline.Token);
            read.RequireCurrent();
            await LocalWorkerProtocol.WriteAsync(pipe, reply, deadline.Token);
            return;
        }
        using var caller = NativeCaller.Create(pipe, peer, workerInstance, installation, request, deadline.Token);
        if (request.Action == "capture")
        {
            var recovery = dispatcher as IWorkerFeatureRecoveryDispatcher ??
                throw new NotSupportedException("Native capture is not composed.");
            var reply = await recovery.CaptureAsync(caller,
                LocalWorkerFeatureRecoveryProtocol.ReadCapture(request.Payload), deadline.Token);
            caller.RequireCurrent();
            await LocalWorkerProtocol.WriteAsync(pipe, reply, deadline.Token);
            return;
        }
        Cerebral.Contracts.Plugins.PluginFeatureReceiptV1 receipt;
        if (request.Action == "recommit")
        {
            var recovery = dispatcher as IWorkerFeatureRecoveryDispatcher ??
                throw new NotSupportedException("Native recommit is not composed.");
            var reply = await recovery.RecommitAsync(caller,
                LocalWorkerFeatureRecoveryProtocol.ReadRecommit(request.Payload), deadline.Token);
            if (reply.Capture is not null)
            {
                // No selection is an observation-only phase, irrespective of saved path rules.
                if (request.Origin!.OwnerChatSelection is not null && reply.Capture.Eligible)
                    throw new InvalidDataException("A selected recommit did not complete its actual admission.");
                await LocalWorkerProtocol.WriteAsync(pipe, reply, deadline.Token);
                return;
            }
            receipt = reply.Receipt ?? throw new InvalidDataException("The actual recommit receipt is unavailable.");
        }
        else receipt = await dispatcher.ExecutePluginFeatureAsync(caller, request.Action, request.Payload.Clone(), deadline.Token);
        if (request.Action is "propose" or "recommit" && !caller.Decision.Task.IsCompleted &&
            receipt.Status is "queued-for-dispatch" or "prepared" or "dispatched")
        {
            // A prepared receipt is not the actual provider boundary. Keep this same observed
            // connection alive until the bound command reaches it or the bounded wait expires.
            await caller.Decision.Task.WaitAsync(deadline.Token);
        }
        if (caller.StoredIntent)
        {
            // Settlement may have become a known refusal/result after the initially queued
            // projection. Read the same original entry; this is data-only, never a new call.
            var storedLookup = new PluginFeatureIntentLookupV1(1, receipt.IntentKey, receipt.ProposalSha256,
                new(request.Origin!.ChatGeneration, request.Origin.ConversationId));
            receipt = await dispatcher.ExecutePluginFeatureAsync(caller, "inspect", PluginFeatureContractV1.Serialize(storedLookup), deadline.Token);
            await LocalWorkerProtocol.WriteAsync(pipe, new LocalWorkerFeatureReplyV1("stored", Receipt: receipt), deadline.Token);
            return;
        }
        if (caller.Dispatch is { } dispatch)
        {
            await LocalWorkerProtocol.WriteAsync(pipe, new LocalWorkerFeatureReplyV1("dispatch", Dispatch: dispatch), deadline.Token);
            // Read the original durable receipt only. This never advances or replays the operation.
            var lookup = new PluginFeatureIntentLookupV1(1, receipt.IntentKey, receipt.ProposalSha256,
                new(request.Origin!.ChatGeneration, request.Origin.ConversationId), dispatch.RequestId, dispatch.EffectId);
            receipt = await dispatcher.ExecutePluginFeatureAsync(caller, "inspect", PluginFeatureContractV1.Serialize(lookup), deadline.Token);
        }
        await LocalWorkerProtocol.WriteAsync(pipe, new LocalWorkerFeatureReplyV1("result", Receipt: receipt), deadline.Token);
    }

    private sealed class NativeCaller : IWorkerNativeFeatureCaptureCaller, IDisposable
    {
        private readonly NamedPipeServerStream pipe;
        private readonly InstalledWorkerProcessObservation peer;
        private readonly LocalWorkerNativeFeatureOriginV1 origin;
        private readonly Session session;
        private readonly long epoch;
        private int disposed;
        private int stored;
        private readonly object decisionGate = new();
        public WorkerPluginFeatureCallerIdentity Identity { get; }
        public CancellationToken Lifetime { get; }
        public string RecoveryOwnerScope { get; }
        public ConversationPathGrants.CaptureConsumer CaptureConsumer => new(origin.PluginId,
            origin.Version, origin.Generation, origin.Fingerprint, origin.ChatGeneration, epoch);
        internal TaskCompletionSource<bool> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal LocalWorkerFeatureDispatchAcknowledgment? Dispatch { get; private set; }
        internal bool StoredIntent => Volatile.Read(ref stored) != 0;
        public bool IsCurrent => Volatile.Read(ref disposed) == 0 && !Lifetime.IsCancellationRequested &&
            Volatile.Read(ref session.Epoch) == epoch;
        // This is receiver-observed invalidation of this retained native channel, not a wire
        // "current" flag or instantaneous remote UI proof. General data scope stays unchanged.
        public bool IsOwnerChatSelectionCurrent => origin.OwnerChatSelection is not null && IsCurrent;
        public WorkerPluginFeatureOwnerChatSelection RequireOwnerChatSelection(string intentKey, string proposalSha256)
        {
            RequireProposal(intentKey, proposalSha256);
            if (!IsOwnerChatSelectionCurrent || origin.OwnerChatSelection is not { } selection)
                throw new NotSupportedException("This feature requires its original Main owner selection.");
            return new(selection.ProfileId, selection.ProfileRevision, selection.ProjectId, selection.SelectionVersion);
        }

        private NativeCaller(NamedPipeServerStream pipe, InstalledWorkerProcessObservation peer,
            LocalWorkerNativeFeatureOriginV1 origin, Session session, long epoch, string originScope, string recoveryOwnerScope, CancellationToken token)
        {
            this.pipe = pipe; this.peer = peer; this.origin = origin; this.session = session; this.epoch = epoch;
            Lifetime = token; RecoveryOwnerScope = recoveryOwnerScope;
            Identity = new("desktop", origin.PluginId, origin.Version, origin.Generation, originScope,
                origin.ConversationId, origin.ChatGeneration, epoch.ToString(CultureInfo.InvariantCulture));
        }
        internal static NativeCaller Create(NamedPipeServerStream pipe, InstalledWorkerProcessObservation peer,
            string workerInstance, string installation, LocalWorkerFeatureRequestV1 request, CancellationToken token)
        {
            var origin = request.Origin ?? throw new InvalidDataException("Missing captured native origin.");
            var key = workerInstance + ":" + peer.AccountSid + ":" + peer.ProcessId + ":" + peer.CreationTimeFileTime;
            Session session;
            lock (Gate)
            {
                if (!Sessions.TryGetValue(key, out var existing))
                {
                    if (Sessions.Count >= 64)
                        foreach (var idle in Sessions.Where(x => x.Value.Active == 0).Select(x => x.Key).ToArray()) Sessions.Remove(idle);
                    if (Sessions.Count >= 64) throw new InvalidOperationException("Native feature session capacity is full.");
                    session = new Session { Epoch = request.OwnerEpoch }; Sessions.Add(key, session);
                }
                else session = existing;
                if (request.OwnerEpoch < session.Epoch) throw new UnauthorizedAccessException("The native owner epoch retired.");
                if (request.OwnerEpoch > session.Epoch) Volatile.Write(ref session.Epoch, request.OwnerEpoch);
                session.Active++;
            }
            // This identity is stable across process/load generations ONLY for data/intent lookup;
            // new execution still needs the current private caller and exact action commitment.
            var scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                "cerebral.native-feature-origin/1\n" + installation + "\n" + peer.AccountSid + "\n" + origin.PluginId + "\n" + origin.ConversationId))).ToLowerInvariant();
            return new(pipe, peer, origin, session, request.OwnerEpoch, scope,
                RecoveryOwnerScopeFor(installation, peer.AccountSid, origin.ConversationId), token);
        }
        public void RequireCurrent()
        {
            if (!IsCurrent || ObserveMain(pipe) != peer)
                throw new UnauthorizedAccessException("The captured native feature caller retired.");
            // Fingerprint/load token were minted by the actual Main runtime under its retained
            // independent reader, not supplied by the consumer SDK proposal or a generic route.
            if (origin.Fingerprint.Length != 64 || origin.LoadToken.Length != 32)
                throw new UnauthorizedAccessException("The captured native generation is invalid.");
        }
        public void RequireProposal(string intentKey, string proposalSha256)
        {
            RequireCurrent();
            if (origin.CommitmentIntentKey != intentKey || origin.CommitmentProposalSha256 != proposalSha256)
                throw new UnauthorizedAccessException("No matching host-recorded immutable action commitment exists.");
        }
        public void AcknowledgeStoredIntent()
        {
            lock (decisionGate)
            {
                if (Dispatch is not null) throw new InvalidOperationException("A dispatched intent cannot become a stored-only lookup.");
                Volatile.Write(ref stored, 1); Decision.TrySetResult(false);
            }
        }
        public void AcknowledgeProviderDispatch(string requestId, string runId, string effectId)
        {
            RequireCurrent();
            lock (decisionGate)
            {
                if (StoredIntent) throw new InvalidOperationException("A stored-only lookup cannot acquire dispatch authority.");
                var next = new LocalWorkerFeatureDispatchAcknowledgment(requestId, runId, effectId);
                if (Dispatch is not null && Dispatch != next) throw new InvalidOperationException("The original effect identity changed.");
                Dispatch = next; Decision.TrySetResult(true);
            }
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            lock (Gate) session.Active--;
        }
    }
    private static string RecoveryOwnerScopeFor(string installation, string sid, string conversationId) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            "cerebral.native-feature-recovery-owner/1\n" + installation + "\n" + sid + "\n" + conversationId)));

    // Main-only DATA lifetime. It never manufactures an executing plugin caller/load token.
    private sealed class NativeDataCaller : IWorkerFeatureRecoveryDataCaller, IDisposable
    {
        private readonly NamedPipeServerStream pipe;
        private readonly InstalledWorkerProcessObservation peer;
        private readonly Session session;
        private readonly long epoch;
        private readonly CancellationToken token;
        private int disposed;
        public string OwnerScope { get; }
        public string ConversationId { get; }
        public string ChatGeneration { get; }
        private NativeDataCaller(NamedPipeServerStream pipe, InstalledWorkerProcessObservation peer,
            Session session, long epoch, string ownerScope, string conversationId,
            string generation, CancellationToken token)
        {
            this.pipe = pipe; this.peer = peer; this.session = session; this.epoch = epoch;
            this.token = token; OwnerScope = ownerScope; ConversationId = conversationId; ChatGeneration = generation;
        }
        internal static NativeDataCaller Create(NamedPipeServerStream pipe, InstalledWorkerProcessObservation peer,
            string instance, string installation, long epoch, string id, string generation, CancellationToken token)
        {
            var key = instance + ":" + peer.AccountSid + ":" + peer.ProcessId + ":" + peer.CreationTimeFileTime;
            Session session;
            lock (Gate)
            {
                if (!Sessions.TryGetValue(key, out var prior))
                {
                    if (Sessions.Count >= 64)
                        foreach (var idle in Sessions.Where(value => value.Value.Active == 0).Select(value => value.Key).ToArray())
                            Sessions.Remove(idle);
                    if (Sessions.Count >= 64) throw new InvalidOperationException("Native feature session capacity is full.");
                    session = new Session { Epoch = epoch }; Sessions.Add(key, session);
                }
                else session = prior;
                if (epoch < session.Epoch) throw new UnauthorizedAccessException("The native DATA owner retired.");
                if (epoch > session.Epoch) Volatile.Write(ref session.Epoch, epoch);
                session.Active++;
            }
            return new(pipe, peer, session, epoch, RecoveryOwnerScopeFor(installation, peer.AccountSid, id),
                id, generation, token);
        }
        public void RequireCurrent()
        {
            if (Volatile.Read(ref disposed) != 0 || token.IsCancellationRequested ||
                Volatile.Read(ref session.Epoch) != epoch || ObserveMain(pipe) != peer)
                throw new UnauthorizedAccessException("The native DATA owner changed.");
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) lock (Gate) session.Active--;
        }
    }

}
