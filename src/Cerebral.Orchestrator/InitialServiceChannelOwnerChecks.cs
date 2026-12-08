using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Cerebral.Client;
using Cerebral.Contracts.Plugins;
using Cerebral.Core;

namespace Cerebral.Orchestrator;

// A fixed, scripted owner in the actual Main image. No WPF/plugin input or installed route
// is exercised. The private session is expectation data; the client authenticates the peer.
internal static partial class InitialServiceChannelOwnerChecks
{
    private enum Stage
    {
        Bootstrap, ProposalCreation, Classification, ClassificationValidation, PathsGet, PathsGetValidation,
        PathsSave, PathsSaveValidation, Propose, ProposeValidation, Inspect, InspectValidation,
        ResultValidation, RootRead, RootValidation, PreviewValidation, IdleClassification, IdleClassificationValidation,
        ExactReadValidation, StoredRepeat, StoredRepeatValidation, CapturedScope, RetiredScope,
        RetiredScopeValidation, CurrentScopeInspect, CurrentScopeValidation, ReportWrite,
        RecoveryCapture, RecoveryList, RecoveryRead, RecoveryPreflight, RecoveryPrepare, RecoveryCommit, RecoveryObserve, RecoveryReport
    }

    internal static int Run(string[] args)
    {
        if (args.Length != 2 || args[0] != "--check-initial-service-channel-owner") return 2;
        Session session;
        try { session = ReadSession(args[1]); }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or IOException or JsonException or UnauthorizedAccessException or
            InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        { Console.Error.WriteLine("The private application-channel session is invalid."); return 2; }
        var stage = Stage.Bootstrap;
        try { RunAsync(session, next => stage = next).GetAwaiter().GetResult(); return 0; }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException or InvalidDataException or IOException or
            JsonException or UnauthorizedAccessException or OperationCanceledException or TimeoutException)
        {
            // Do not turn uncertain transport/Engine work into no-effect or retry it. The
            // owning server retains its process/state and observes settlement independently.
            var transportType = error is LocalWorkerFeatureUncertainException { InnerException: { } transport } ? transport.GetType().Name : "none";
            if (transportType.Length > 96) transportType = "other";
            try { Console.Error.WriteLine("The scripted application-channel scenario did not confirm settlement. Stage=" + stage + "; Type=" + error.GetType().Name + "; TransportType=" + transportType + "."); }
            catch (Exception diagnosticError) when (diagnosticError is not (OutOfMemoryException or StackOverflowException or AccessViolationException))
            { /* Failure remains a nonzero exit even when its bounded diagnostic cannot be written. */ }
            return 1;
        }
    }

    private sealed record Session(string Id, string Root, string Report, LocalWorkerExpectedOwner Owner,
        string Conversation, string Profile, int ProfileRevision, string? Project, int SelectionVersion,
        PluginFeatureOperationV1 Browse, PluginFeatureOperationV1 Read, RecoveryPhase? Recovery = null);

    private static Session ReadSession(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new ArgumentException("Windows is required.");
        ExactPath(path); Plain(path, false);
        if (new FileInfo(path).Length is < 2 or > 32768) throw new InvalidDataException("Session size.");
        using var json = JsonDocument.Parse(File.ReadAllBytes(path), new JsonDocumentOptions { MaxDepth = 12 });
        var v = json.RootElement;
        _ = PluginFeatureContractV1.CanonicalBytes(v); // Strict Unicode/canonical JSON before retaining any values.
        if (Text(v, "schema") == RecoverySessionSchema) return ReadRecoverySession(path, v);
        Fields(v, "schema", "sessionId", "sessionRoot", "server", "scenario", "reportPath");
        if (Text(v, "schema") != "cerebral.initial-service-channel-fixture/1") throw new InvalidDataException("Session schema.");
        var id = Text(v, "sessionId");
        if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException("Session identity.");
        var root = Text(v, "sessionRoot"); ExactPath(root); Plain(root, true);
        if (path != Path.Combine(root, "owner-session.json")) throw new InvalidDataException("Session location.");
        var report = Text(v, "reportPath");
        if (report != Path.Combine(root, "owner-report.json") || File.Exists(report) || Directory.Exists(report))
            throw new InvalidDataException("Report custody.");
        var owner = ReadSessionOwner(v.GetProperty("server"), root, recovery: false);
        var scenario = v.GetProperty("scenario");
        Fields(scenario, "conversationId", "profileId", "profileRevision", "projectId", "selectionVersion", "browseOperation", "readOperation");
        var project = scenario.GetProperty("projectId");
        if (project.ValueKind is not (JsonValueKind.Null or JsonValueKind.String)) throw new InvalidDataException("Project selection.");
        var profileRevision = scenario.GetProperty("profileRevision").GetInt32(); var selectionVersion = scenario.GetProperty("selectionVersion").GetInt32();
        if (profileRevision < 1 || selectionVersion < 0) throw new InvalidDataException("Selection revision.");
        PluginFeatureOperationV1 Operation(string name)
        {
            var value = scenario.GetProperty(name == "browse-plans" ? "browseOperation" : "readOperation");
            Fields(value, "id", "contractId", "version", "inputSchemaSha256", "outputSchemaSha256");
            var op = value.Deserialize<PluginFeatureOperationV1>(CerebralJson.Options) ?? throw new InvalidDataException("Operation.");
            if (op.Id != name || op.ContractId != "pegasus.planning." + name || op.Version != 1) throw new InvalidDataException("Fixed scenario operation.");
            PluginFeatureContractV1.Validate(new PluginFeatureRequirementV1("planning", "service", "pegasus.planning", "0.1.0", null, null, false, op));
            return op;
        }
        return new(id, root, report, owner, Text(scenario, "conversationId"), Text(scenario, "profileId"), profileRevision,
            project.ValueKind == JsonValueKind.Null ? null : Text(scenario, "projectId"), selectionVersion, Operation("browse-plans"), Operation("read-plan"));
    }

    private static LocalWorkerExpectedOwner ReadSessionOwner(JsonElement s, string root, bool recovery)
    {
        Fields(s, "pipeName", "instanceId", "processId", "processStartUtcTicks", "executable", "accountSid", "sessionId", "dataDirectory", "nativeArgv");
        var image = Path.Combine(AppContext.BaseDirectory, "Cerebral.Worker.Tests.exe");
        var self = InstalledWorkerWindows.ReadCurrentProcessIdentity();
        if (!string.Equals(self.Executable, Path.Combine(AppContext.BaseDirectory, "Cerebral.Orchestrator.exe"), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Text(s, "executable"), image, StringComparison.OrdinalIgnoreCase) || self.AccountSid != Text(s, "accountSid") ||
            self.SessionId != s.GetProperty("sessionId").GetInt32()) throw new UnauthorizedAccessException("Image/session mismatch.");
        Plain(image, false);
        var data = Path.Combine(root, "data"); Plain(data, true);
        if (Text(s, "dataDirectory") != data) throw new InvalidDataException("Data root.");
        var endpoint = new LocalWorkerEndpoint(Text(s, "pipeName"), Text(s, "instanceId")); endpoint.Validate();
        if (recovery
            ? endpoint.PipeName != RecoveryPipePrefix + endpoint.InstanceId || !Guid.TryParseExact(endpoint.InstanceId, "N", out _)
            : !endpoint.PipeName.StartsWith("cerebral-initial-service-channel-", StringComparison.Ordinal))
            throw new InvalidDataException("Fixture endpoint.");
        var argvValue = s.GetProperty("nativeArgv");
        if (argvValue.ValueKind != JsonValueKind.Array || argvValue.GetArrayLength() != 13) throw new InvalidDataException("Native arguments.");
        var argv = argvValue.EnumerateArray().Select(x => x.GetString() ?? throw new InvalidDataException("Null argument.")).ToArray();
        var expected = new[] { image, "--local-run", "--data", data, "--pipe-name", endpoint.PipeName, "--pipe-instance", endpoint.InstanceId,
            "--engines", Path.Combine(root, "Engines"), "--service-plugins", Path.Combine(root, "packages"), "--model-admission-closed" };
        if (!argv.SequenceEqual(expected, StringComparer.Ordinal)) throw new InvalidDataException("Launch shape.");
        return new LocalWorkerExpectedOwner(endpoint, s.GetProperty("processId").GetInt32(), s.GetProperty("processStartUtcTicks").GetInt64(),
            image, Text(s, "accountSid"), s.GetProperty("sessionId").GetInt32(), data, argv);
    }

    private static async Task RunAsync(Session s, Action<Stage> setStage)
    {
        if (s.Recovery is { } phase) { await RunRecoveryAsync(s, phase, setStage); return; }
        using var client = new LocalWorkerClient(s.Owner);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var token = deadline.Token; var checks = 0; var acknowledgments = 0; long epoch = 1;
        var rootFrames = new List<LocalWorkerFeatureDispatchAcknowledgment>(2);
        var generation = "channel-" + s.Id;
        // Ephemeral host load attribution is never written into the session/report.
        var load = Guid.NewGuid().ToString("N");
        void Check(bool condition, string name) { if (!condition) throw new InvalidDataException(name); checks++; }
        PluginFeatureProposalV1 Proposal(string key, PluginFeatureOperationV1 operation, JsonElement arguments) =>
            PluginFeatureContractV1.CreateProposal(key, new(generation, s.Conversation),
                new("planning", "service", "pegasus.planning", "0.1.0", null, null, false, operation), arguments);
        LocalWorkerNativeFeatureOriginV1 Origin(PluginFeatureProposalV1 p, bool selected) =>
            new("controlled.initial-consumer", "1.0.0", load, new string('c', 64), load, s.Conversation, generation)
            {
                CommitmentIntentKey = p.IntentKey, CommitmentProposalSha256 = p.ProposalSha256,
                OwnerChatSelection = selected ? new(s.Profile, s.ProfileRevision, s.Project, s.SelectionVersion) : null
            };
        async Task<JsonElement> Command(string operation, object args)
        {
            setStage(operation == "conversations.paths.save" ? Stage.PathsSave : operation == "conversations.paths.get" ? Stage.PathsGet : Stage.RootRead);
            var reply = await client.CommandAsync(new(operation, CerebralJson.Element(args)), token);
            setStage(operation == "conversations.paths.save" ? Stage.PathsSaveValidation : operation == "conversations.paths.get" ? Stage.PathsGetValidation : Stage.RootValidation);
            if (!reply.Success) throw new InvalidDataException("Fixed scenario command refused: " + operation);
            return reply.Data;
        }
        async Task<PluginFeatureReceiptV1> Inspect(PluginFeatureProposalV1 p)
        {
            setStage(Stage.Inspect);
            var lookup = new PluginFeatureIntentLookupV1(1, p.IntentKey, p.ProposalSha256, new(generation, s.Conversation));
            var reply = await client.FeatureAsync(new("inspect", epoch, Origin(p, false), PluginFeatureContractV1.Serialize(lookup)), null, token);
            setStage(Stage.InspectValidation);
            var receipt = reply.Receipt ?? throw new InvalidDataException("Original receipt unavailable.");
            PluginFeatureContractV1.Validate(receipt); return receipt;
        }
        async Task<PluginFeatureReceiptV1> Propose(PluginFeatureProposalV1 p)
        {
            setStage(Stage.Propose);
            var before = acknowledgments; LocalWorkerFeatureDispatchAcknowledgment? dispatch = null;
            var reply = await client.FeatureAsync(new("propose", epoch, Origin(p, true), PluginFeatureContractV1.Serialize(p)),
                observed => { if (dispatch is not null) throw new InvalidDataException("Repeated root boundary."); dispatch = observed; acknowledgments++; rootFrames.Add(observed); }, token);
            setStage(Stage.ProposeValidation);
            var receipt = reply.Receipt ?? throw new InvalidDataException("No original admission."); PluginFeatureContractV1.Validate(receipt);
            Check(dispatch is not null && receipt.Admission is { } admission && admission.RunId == PluginFeatureInitialOperationIdentity.MainRunId(p) &&
                dispatch.RequestId == admission.RequestId &&
                dispatch.RunId == admission.RunId && dispatch.EffectId == admission.EffectId && acknowledgments == before + 1,
                "Actual application-channel boundary joins the external Root.");
            return receipt;
        }
        async Task<PluginFeatureReceiptV1> Finish(PluginFeatureProposalV1 p, PluginFeatureReceiptV1 accepted)
        {
            var receipt = accepted;
            while (receipt.OriginalOutcome is null)
            {
                token.ThrowIfCancellationRequested(); await Task.Delay(80, token); receipt = await Inspect(p);
            }
            setStage(Stage.ResultValidation);
            Check(receipt.Status == "succeeded" && receipt.OriginalOutcome == "succeeded" && receipt.Output is not null &&
                receipt.Admission == accepted.Admission && receipt.Output.Complete && receipt.Output.Validated && !receipt.Output.Truncated &&
                receipt.Output.SchemaSha256 == p.Requirement.Operation.OutputSchemaSha256, "Original provider result is succeeded and retains its Root identity.");
            while (true)
            {
                var run = await Command("jobs.workflow.get", new { id = receipt.Admission!.RunId });
                var status = run.GetProperty("status").GetString();
                if (status == "completed") break;
                if (status is "failed" or "cancelled" or "rejected" or "unknown") throw new InvalidDataException("Main did not complete.");
                await Task.Delay(80, token);
            }
            return receipt;
        }

        setStage(Stage.ProposalCreation);
        var browse = Proposal("channel-browse-" + s.Id, s.Browse, CerebralJson.Element(new { limit = 8 }));
        setStage(Stage.Classification);
        var classified = await client.FeatureAsync(new("propose", epoch, Origin(browse, false), PluginFeatureContractV1.Serialize(browse)),
            _ => throw new InvalidDataException("Preclassification cannot acknowledge a provider."), token);
        setStage(Stage.ClassificationValidation);
        var pre = classified.Receipt ?? throw new InvalidDataException("No classification."); PluginFeatureContractV1.Validate(pre);
        Check(pre.Status == "unadmitted" && pre.Code == "initial-owner-preparation-required" && pre.Admission is null && pre.Output is null &&
            pre.OriginalOutcome is null && pre.IntentKey == browse.IntentKey && pre.ProposalSha256 == browse.ProposalSha256, "Exact positive classification precedes owner preparation.");
        var firstId = PluginFeatureInitialOperationIdentity.MainRunId(browse);
        setStage(Stage.PathsGet);
        var missing = await client.CommandAsync(new("conversations.paths.get", CerebralJson.Element(new { id = s.Conversation })), token);
        setStage(Stage.PathsGetValidation);
        Check(!missing.Success, "The first controlled conversation has no owner preparation before save.");
        var prepared = await Command("conversations.paths.save", new { id = s.Conversation, expectedRevision = 0,
            grants = new[] { new { path = s.Root, access = "read" } }, initial = new { firstRequestId = firstId, profileId = s.Profile,
                expectedProfileRevision = s.ProfileRevision, projectId = s.Project, workingDirectory = (string?)null } });
        Check(prepared.GetProperty("revision").GetInt64() == 1 && prepared.GetProperty("initial").GetProperty("firstRequestId").GetString() == firstId,
            "The original canonical proposal identity is saved without a human text submission.");
        var browsed = await Finish(browse, await Propose(browse));
        setStage(Stage.PreviewValidation);
        var page = browsed.Output!.Data.GetProperty("result"); var items = page.GetProperty("items");
        Check(items.GetArrayLength() == 1 && items[0].GetProperty("kind").GetString() == "plan" && !items[0].GetProperty("fullRecordLoaded").GetBoolean(),
            "Actual Planning returns a plan preview, not a fabricated full record.");
        var coordinate = items[0].GetProperty("task").Clone();
        setStage(Stage.ProposalCreation);
        var read = Proposal("channel-read-" + s.Id, s.Read, CerebralJson.Element(new { task = coordinate }));
        setStage(Stage.IdleClassification);
        var idleClassification = await client.FeatureAsync(new("propose", epoch, Origin(read, false), PluginFeatureContractV1.Serialize(read)),
            _ => throw new InvalidDataException("Idle classification cannot acknowledge a provider."), token);
        setStage(Stage.IdleClassificationValidation);
        var idlePre = idleClassification.Receipt ?? throw new InvalidDataException("No idle classification.");
        PluginFeatureContractV1.Validate(idlePre);
        Check(idlePre.Status == "unadmitted" && idlePre.Code == "initial-owner-preparation-required" && idlePre.Admission is null &&
            idlePre.Output is null && idlePre.OriginalOutcome is null && idlePre.IntentKey == read.IntentKey && idlePre.ProposalSha256 == read.ProposalSha256,
            "The same-chat new action independently classifies its original proposal without another path save.");
        var readBack = await Finish(read, await Propose(read));
        setStage(Stage.ExactReadValidation);
        var exact = readBack.Output!.Data.GetProperty("result");
        Check(exact.GetProperty("exactRevisionLoaded").GetBoolean() && JsonElement.DeepEquals(exact.GetProperty("item").GetProperty("task"), coordinate) &&
            exact.GetProperty("item").GetProperty("content").GetString() == "Exact plan body", "Same-chat exact read uses the actual selected preview coordinate.");
        Check(readBack.Admission!.RunId != browsed.Admission!.RunId, "Accepted-idle intent creates its own Main Root.");
        var saved = await Command("conversations.paths.get", new { id = s.Conversation });
        Check(saved.GetProperty("initial").GetProperty("firstRequestId").GetString() == firstId, "Accepted-idle read preserves historical FirstRID.");
        foreach (var original in new[] { browse, read })
        {
            setStage(Stage.StoredRepeat);
            var count = acknowledgments;
            var repeat = await client.FeatureAsync(new("propose", epoch, Origin(original, false), PluginFeatureContractV1.Serialize(original)),
                _ => throw new InvalidDataException("A stored original cannot acquire another boundary."), token);
            setStage(Stage.StoredRepeatValidation);
            Check(repeat.Kind == "stored" && repeat.Receipt?.Status == "succeeded" && acknowledgments == count &&
                repeat.Receipt.ProposalSha256 == original.ProposalSha256, "Stored repeat preserves original hash without dispatch or retagging.");
        }
        setStage(Stage.CapturedScope);
        using var applicationClient = new CerebralClient(s.Owner);
        var ownerState = new OrchestratorPluginOwnerState(applicationClient, s.Owner.Endpoint.InstanceId, epoch, true);
        var capturedScope = new OrchestratorPluginOwnerScope(ownerState, () => ownerState, token);
        Check(capturedScope.ObserveMatchesOwner(), "The real application scope starts on the verified captured owner.");
        epoch = 2; ownerState = ownerState with { Epoch = epoch };
        setStage(Stage.RetiredScope);
        var stale = await capturedScope.DispatchFeature(Origin(browse, false), "propose", PluginFeatureContractV1.Serialize(browse),
            _ => throw new InvalidDataException("A retired application scope cannot acknowledge a provider."), capturedScope.ObserveMatchesOwner, token);
        setStage(Stage.RetiredScopeValidation);
        Check(stale.Status == "unadmitted" && stale.Code == "owner-changed" && stale.Admission is null &&
            stale.IntentKey == browse.IntentKey && stale.ProposalSha256 == browse.ProposalSha256 && !capturedScope.ObserveMatchesOwner(),
            "The existing application owner guard retires the captured scope before sending; no receiver-negative claim.");
        var currentScope = new OrchestratorPluginOwnerScope(ownerState, () => ownerState, token);
        var currentLookup = new PluginFeatureIntentLookupV1(1, browse.IntentKey, browse.ProposalSha256, new(generation, s.Conversation));
        setStage(Stage.CurrentScopeInspect);
        var same = await currentScope.DispatchFeature(Origin(browse, false), "inspect", PluginFeatureContractV1.Serialize(currentLookup),
            _ => throw new InvalidDataException("Current original inspection cannot acknowledge a provider."), currentScope.ObserveMatchesOwner, token);
        setStage(Stage.CurrentScopeValidation);
        Check(same.Admission == browsed.Admission && same.ProposalSha256 == browse.ProposalSha256 && same.Status == "succeeded" && acknowledgments == 2,
            "Current original inspection retains known results after local retirement without another proposal.");
        setStage(Stage.ReportWrite);
        var report = CerebralJson.Element(new { schema = "cerebral.initial-service-channel-owner-report/1", sessionId = s.Id, checks,
            conversationId = s.Conversation, firstRootRunId = browsed.Admission!.RunId, secondRootRunId = readBack.Admission!.RunId,
            firstRequestId = firstId, browseIntentKey = browse.IntentKey, browseProposalSha256 = browse.ProposalSha256,
            readIntentKey = read.IntentKey, readProposalSha256 = read.ProposalSha256, rootAcknowledgments = rootFrames.ToArray(),
            currentnessNegative = "local-refusal", settled = true });
        using (var stream = new FileStream(s.Report, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            await JsonSerializer.SerializeAsync(stream, report, cancellationToken: token);
        Console.WriteLine($"Initial SERVICE application channel: {checks} scripted-owner checks passed; no physical UI, installed route or live provider proof.");
    }

    private static void Fields(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Object required.");
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in value.EnumerateObject()) if (!found.Add(p.Name) || !names.Contains(p.Name, StringComparer.Ordinal)) throw new InvalidDataException("Unexpected or duplicate field.");
        if (found.Count != names.Length) throw new InvalidDataException("Missing field.");
    }
    private static string Text(JsonElement value, string name)
    {
        var text = value.GetProperty(name).GetString();
        if (string.IsNullOrWhiteSpace(text) || text.Length > 2048 || text.Any(char.IsControl)) throw new InvalidDataException("Invalid text.");
        return text;
    }
    private static void ExactPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != path || path.StartsWith("\\\\", StringComparison.Ordinal)) throw new InvalidDataException("Exact local path required.");
    }
    private static void Plain(string path, bool directory)
    {
        ExactPath(path);
        if (directory ? !Directory.Exists(path) : !File.Exists(path)) throw new InvalidDataException("Owned path missing.");
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
            if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Reparse path refused.");
    }
}
