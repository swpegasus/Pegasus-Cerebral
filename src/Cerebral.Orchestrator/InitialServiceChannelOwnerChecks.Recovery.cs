using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cerebral.Client;
using Cerebral.Contracts.Plugins;
using Cerebral.Core;

namespace Cerebral.Orchestrator;

internal static partial class InitialServiceChannelOwnerChecks
{
    private const string RecoverySessionSchema = "cerebral.canonical-feature-recovery-channel-fixture/1";
    private const string RecoveryReportSchema = "cerebral.canonical-feature-recovery-channel-owner-report/1";
    private const string RecoveryPipePrefix = "cerebral-canonical-feature-recovery-";
    private const string RecoveryConsumer = "controlled.recovery-consumer";
    private enum RecoveryPhase { Capture, Recommit, Observe }
    private static string PhaseName(RecoveryPhase phase) => phase switch
    { RecoveryPhase.Capture => "capture", RecoveryPhase.Recommit => "recommit", RecoveryPhase.Observe => "observe", _ => throw new InvalidDataException("Phase.") };
    private static readonly JsonSerializerOptions RecoveryJson = new(CerebralJson.Options)
    {
        WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        NumberHandling = JsonNumberHandling.Strict,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true, MaxDepth = 16
    };
    private sealed record RecoveryReport(string Schema, string SessionId, string Phase, int Checks,
        string ConversationId, LocalWorkerFeatureCaptureEntryRefV1 UnavailableEntry,
        LocalWorkerFeatureCaptureEntryRefV1 SupportedEntry, LocalWorkerFeatureRowV1 Row,
        string? RootRunId, string? RootRequestId, string? RootEffectId,
        LocalWorkerFeatureDispatchAcknowledgment? RootAcknowledgment, string? OriginalOutcome,
        string? OriginalOutputSha256, bool Settled);

    private static Session ReadRecoverySession(string path, JsonElement value)
    {
        Fields(value, "schema", "sessionId", "sessionRoot", "phase", "server", "scenario", "reportPath");
        var phase = Text(value, "phase") switch
        { "capture" => RecoveryPhase.Capture, "recommit" => RecoveryPhase.Recommit, "observe" => RecoveryPhase.Observe, _ => throw new InvalidDataException("Recovery phase.") };
        var name = PhaseName(phase); var id = Text(value, "sessionId");
        if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException("Recovery session identity.");
        var root = Text(value, "sessionRoot"); ExactPath(root); Plain(root, true);
        var report = Text(value, "reportPath");
        if (path != Path.Combine(root, name + "-session.json") || report != Path.Combine(root, name + "-owner-report.json") ||
            File.Exists(report) || Directory.Exists(report)) throw new InvalidDataException("Recovery file custody.");
        var owner = ReadSessionOwner(value.GetProperty("server"), root, recovery: true);
        if (owner.Endpoint.InstanceId != id) throw new InvalidDataException("Recovery server identity.");
        var scenario = value.GetProperty("scenario");
        Fields(scenario, "conversationId", "profileId", "profileRevision", "projectId", "selectionVersion", "browseOperation");
        var conversation = Text(scenario, "conversationId");
        if (conversation != "canonical-recovery-" + id) throw new InvalidDataException("Recovery conversation.");
        var profileRevision = scenario.GetProperty("profileRevision").GetInt32();
        var selectionVersion = scenario.GetProperty("selectionVersion").GetInt32();
        var project = scenario.GetProperty("projectId");
        if (profileRevision < 1 || selectionVersion < 0 || project.ValueKind is not (JsonValueKind.Null or JsonValueKind.String))
            throw new InvalidDataException("Recovery owner selection.");
        var raw = scenario.GetProperty("browseOperation");
        Fields(raw, "id", "contractId", "version", "inputSchemaSha256", "outputSchemaSha256");
        var operation = raw.Deserialize<PluginFeatureOperationV1>(RecoveryJson) ?? throw new InvalidDataException("Recovery operation.");
        if (operation.Id != "browse-plans" || operation.ContractId != "pegasus.planning.browse-plans" || operation.Version != 1)
            throw new InvalidDataException("Fixed recovery operation.");
        PluginFeatureContractV1.Validate(new PluginFeatureRequirementV1("planning", "service", "pegasus.planning", "0.1.0", null, null, false, operation));
        return new(id, root, report, owner, conversation, Text(scenario, "profileId"), profileRevision,
            project.ValueKind == JsonValueKind.Null ? null : Text(scenario, "projectId"), selectionVersion, operation, operation, phase);
    }

    private static RecoveryReport ReadRecoveryReport(Session session, RecoveryPhase phase)
    {
        var path = Path.Combine(session.Root, PhaseName(phase) + "-owner-report.json"); Plain(path, false);
        if (new FileInfo(path).Length is < 2 or > 65536) throw new InvalidDataException("Recovery report size.");
        using var json = JsonDocument.Parse(File.ReadAllBytes(path), new JsonDocumentOptions { MaxDepth = 16 });
        _ = PluginFeatureContractV1.CanonicalBytes(json.RootElement);
        Fields(json.RootElement, "schema", "sessionId", "phase", "checks", "conversationId", "unavailableEntry", "supportedEntry", "row",
            "rootRunId", "rootRequestId", "rootEffectId", "rootAcknowledgment", "originalOutcome", "originalOutputSha256", "settled");
        var report = json.RootElement.Deserialize<RecoveryReport>(RecoveryJson) ?? throw new InvalidDataException("Recovery report.");
        LocalWorkerFeatureRecoveryProtocol.Validate(report.UnavailableEntry);
        LocalWorkerFeatureRecoveryProtocol.Validate(report.SupportedEntry); LocalWorkerFeatureRecoveryProtocol.Validate(report.Row);
        if (report.Schema != RecoveryReportSchema || report.SessionId != session.Id || report.Phase != PhaseName(phase) ||
            report.ConversationId != session.Conversation || !report.Settled || report.Checks is < 1 or > 30 ||
            report.UnavailableEntry.ConsumerId != RecoveryConsumer || report.SupportedEntry.ConsumerId != RecoveryConsumer ||
            report.UnavailableEntry.IntentKey != "recovery-unavailable-" + session.Id || report.SupportedEntry.IntentKey != "recovery-browse-" + session.Id)
            throw new InvalidDataException("Recovery report identity.");
        if (phase == RecoveryPhase.Capture)
        {
            if (report.RootRunId is not null || report.RootRequestId is not null || report.RootEffectId is not null ||
                report.RootAcknowledgment is not null || report.OriginalOutcome is not null || report.OriginalOutputSha256 is not null)
                throw new InvalidDataException("Capture is DATA only.");
        }
        else if (report.RootRunId is null || report.RootRequestId is null || report.RootEffectId is null ||
            report.OriginalOutcome != "succeeded" || report.OriginalOutputSha256 is not { Length: 64 } ||
            report.OriginalOutputSha256.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
            phase == RecoveryPhase.Recommit && (report.RootAcknowledgment is not { } ack ||
                ack.RunId != report.RootRunId || ack.RequestId != report.RootRequestId || ack.EffectId != report.RootEffectId))
            throw new InvalidDataException("Recovery report outcome.");
        return report;
    }

    private static string RecoveryOutputDigest(PluginFeatureOutputV1 output) => Convert.ToHexStringLower(
        SHA256.HashData(PluginFeatureContractV1.CanonicalBytes(PluginFeatureContractV1.Serialize(output))));

    private static async Task RunRecoveryAsync(Session s, RecoveryPhase phase, Action<Stage> setStage)
    {
        using var client = new LocalWorkerClient(s.Owner);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var token = deadline.Token; var checks = 0; var acknowledgments = 0;
        var name = PhaseName(phase); var generation = "recovery-" + name + "-" + s.Id;
        var observationGeneration = Guid.NewGuid().ToString("N");
        var loadToken = Guid.NewGuid().ToString("N"); // Memory-only, distinct from durable generation provenance.
        var consumerVersion = phase switch { RecoveryPhase.Capture => "1.0.0", RecoveryPhase.Recommit => "1.1.0", _ => "1.2.0" };
        const long epoch = 1;
        void Check(bool value, string code) { if (!value) throw new InvalidDataException(code); checks++; }
        LocalWorkerNativeFeatureOriginV1 Origin(PluginFeatureProposalV1 proposal, bool selected = false) =>
            new(RecoveryConsumer, consumerVersion, observationGeneration, new string(phase == RecoveryPhase.Observe ? 'f' : 'c', 64), loadToken, s.Conversation, generation)
            {
                CommitmentIntentKey = proposal.IntentKey, CommitmentProposalSha256 = proposal.ProposalSha256,
                OwnerChatSelection = selected ? new(s.Profile, s.ProfileRevision, s.Project, s.SelectionVersion) : null
            };
        LocalWorkerFeatureDeclarationV1 Declaration(bool unavailable = false, bool changed = false) =>
            new("static", "workspace.actions", unavailable ? "unavailable" : "browse", null,
                unavailable ? "Unavailable fixture" : "Planning browse fixture", "Explicit scripted recovery fixture data.",
                1, new string(changed ? '9' : unavailable ? '8' : '7', 64));
        // Declaration/version/selection are SCRIPTED trusted-Main metadata. No desktop
        // consumer is loaded here; the separate Runtime14 fixture is not combined proof.
        LocalWorkerFeatureCaptureEntryRefV1 Reference(LocalWorkerFeatureCapturedEntryV1 entry) =>
            new(1, entry.ConsumerId, entry.IntentKey, entry.ProposalSha256, entry.EntrySha256);
        async Task<LocalWorkerFeatureCaptureListResultV1> List()
        {
            setStage(Stage.RecoveryList);
            var reply = await client.ListCapturedFeaturesAsync(new("capture-list", epoch, null,
                LocalWorkerFeatureRecoveryProtocol.WriteList(new(1, s.Conversation, generation, null, null, 16))), token);
            var page = reply.CaptureList ?? throw new InvalidDataException("Recovery list unavailable.");
            LocalWorkerFeatureRecoveryProtocol.Validate(page);
            return page;
        }
        async Task<LocalWorkerFeatureCaptureReadResultV1> Read(LocalWorkerFeatureCaptureEntryRefV1 entry, LocalWorkerFeatureRowV1 row, string view)
        {
            setStage(Stage.RecoveryRead);
            var reply = await client.ReadCapturedFeatureAsync(new("capture-read", epoch, null,
                LocalWorkerFeatureRecoveryProtocol.WriteRead(new(1, view, s.Conversation, generation, entry.ConsumerId,
                    entry.IntentKey, entry.ProposalSha256, entry.EntrySha256, row.RowRevision))), token);
            var read = reply.CaptureRead ?? throw new InvalidDataException("Exact recovery read unavailable.");
            LocalWorkerFeatureRecoveryProtocol.Validate(read); return read;
        }
        async Task WriteReport(LocalWorkerFeatureCaptureEntryRefV1 unavailable, LocalWorkerFeatureCaptureEntryRefV1 supported,
            LocalWorkerFeatureRowV1 row, PluginFeatureReceiptV1? receipt = null, LocalWorkerFeatureDispatchAcknowledgment? ack = null)
        {
            setStage(Stage.RecoveryReport);
            var report = new RecoveryReport(RecoveryReportSchema, s.Id, name, checks, s.Conversation, unavailable, supported, row,
                receipt?.Admission?.RunId, receipt?.Admission?.RequestId, receipt?.Admission?.EffectId, ack,
                receipt?.OriginalOutcome, receipt?.Output is { } output ? RecoveryOutputDigest(output) : null, true);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(report, RecoveryJson);
            if (bytes.Length > 65536) throw new InvalidDataException("Recovery report bound.");
            using var stream = new FileStream(s.Report, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await stream.WriteAsync(bytes, token); await stream.FlushAsync(token);
            Console.WriteLine($"Canonical recovery channel: {name} {checks} scripted-Main assertions passed; no loaded desktop consumer or physical UI proof.");
        }
        if (phase == RecoveryPhase.Capture)
        {
            PluginFeatureProposalV1 Proposal(bool unavailable) => PluginFeatureContractV1.CreateProposal(
                (unavailable ? "recovery-unavailable-" : "recovery-browse-") + s.Id, new(generation, s.Conversation),
                new("planning", "service", unavailable ? "fixture.unregistered" : "pegasus.planning", "0.1.0", null, null, false, s.Browse),
                CerebralJson.Element(new { limit = 8 }));
            async Task<LocalWorkerFeatureCaptureResultV1> Capture(PluginFeatureProposalV1 proposal, bool unavailable)
            {
                setStage(Stage.RecoveryCapture);
                var bytes = PluginFeatureContractV1.CanonicalBytes(PluginFeatureContractV1.Serialize(proposal));
                var reply = await client.CaptureFeatureAsync(new("capture", epoch, Origin(proposal),
                    LocalWorkerFeatureRecoveryProtocol.WriteCapture(new(1, proposal.IntentKey, proposal.ProposalSha256, null,
                        LocalWorkerFeatureRecoveryProtocol.EncodeCanonicalBase64Url(bytes), Declaration(unavailable)))), token);
                if (reply.Receipt is not null) throw new InvalidDataException("Fresh capture cannot fabricate an execution receipt.");
                var captured = reply.Capture ?? throw new InvalidDataException("Capture data unavailable.");
                LocalWorkerFeatureRecoveryProtocol.Validate(captured); return captured;
            }
            var unavailableProposal = Proposal(true); var negative = await Capture(unavailableProposal, true);
            Check(!negative.Eligible && negative.Code == "unavailable" && negative.Entry is not null &&
                negative.Row.AuthorityState == "captured-only", "Negative eligibility retains its durable original without path authority.");
            var proposal = Proposal(false); var positive = await Capture(proposal, false);
            Check(positive.Eligible && positive.Entry is not null && positive.Row.AuthorityState == "captured-only" &&
                positive.Row.PathAuthorityRevision == 0 && positive.Row.PreparationRevision is null, "Supported capture is DATA, not preparation.");
            var page = await List();
            Check(page.Entries.Count == 2 && page.Next is null && page.Row.RowRevision == positive.Row.RowRevision,
                "Both exact originals are retained in the same bounded row.");
            var badRef = Reference(negative.Entry!); var goodRef = Reference(positive.Entry!);
            var bad = await Read(badRef, page.Row, "intent"); var good = await Read(goodRef, page.Row, "intent");
            Check(LocalWorkerFeatureRecoveryProtocol.DecodeCanonicalBase64Url(bad.CanonicalBase64Url!).AsSpan().SequenceEqual(
                    PluginFeatureContractV1.CanonicalBytes(PluginFeatureContractV1.Serialize(unavailableProposal))) &&
                LocalWorkerFeatureRecoveryProtocol.DecodeCanonicalBase64Url(good.CanonicalBase64Url!).AsSpan().SequenceEqual(
                    PluginFeatureContractV1.CanonicalBytes(PluginFeatureContractV1.Serialize(proposal))), "Worker retains both complete canonical bodies exactly.");
            setStage(Stage.PathsGet);
            var paths = await client.CommandAsync(new("conversations.paths.get", CerebralJson.Element(new { id = s.Conversation })), token);
            Check(!paths.Success, "Capture-only DATA is not ordinary path authority.");
            await WriteReport(badRef, goodRef, page.Row); return;
        }

        var capturedReport = ReadRecoveryReport(s, RecoveryPhase.Capture);
        var list = await List();
        Check(list.Entries.Count == 2 && list.Next is null && list.Entries.Any(x => Reference(x) == capturedReport.UnavailableEntry) &&
            list.Entries.Any(x => Reference(x) == capturedReport.SupportedEntry), "Fresh Main locates the same retained originals without a consumer Origin.");
        var saved = await Read(capturedReport.SupportedEntry, list.Row, "intent");
        var original = LocalWorkerFeatureRecoveryProtocol.ReadCanonicalProposal(saved.CanonicalBase64Url!);
        Check(original.ExpectedChat.Generation == "recovery-capture-" + s.Id && original.ExpectedChat.Generation != generation &&
            saved.Entry.OriginalProvenance.Generation != observationGeneration &&
            original.ExpectedChat.ConversationId == s.Conversation && original.IntentKey == capturedReport.SupportedEntry.IntentKey &&
            original.ProposalSha256 == capturedReport.SupportedEntry.ProposalSha256, "Saved body/key/SHA retain old ExpectedChat across fresh Main generation.");
        PluginFeatureReceiptV1 RequireReceipt(LocalWorkerFeatureReplyV1 reply)
        {
            var receipt = reply.Receipt ?? throw new InvalidDataException("Actual original receipt unavailable.");
            PluginFeatureContractV1.Validate(receipt);
            if (receipt.IntentKey != original.IntentKey || receipt.ProposalSha256 != original.ProposalSha256)
                throw new InvalidDataException("Original receipt identity changed.");
            return receipt;
        }
        if (phase == RecoveryPhase.Observe)
        {
            var accepted = ReadRecoveryReport(s, RecoveryPhase.Recommit);
            Check(capturedReport.Row.RowRevision < list.Row.RowRevision && list.Row.PathAuthorityRevision == accepted.Row.PathAuthorityRevision &&
                list.Row.PathAuthorityFingerprint == accepted.Row.PathAuthorityFingerprint && list.Row.PreparationRevision == accepted.Row.PreparationRevision &&
                list.Row.PreparationCaptureEntry == capturedReport.SupportedEntry, "Stale locator is distinct from unchanged path/preparation authority.");
            setStage(Stage.RecoveryObserve);
            var reply = await client.RecommitFeatureAsync(new("recommit", epoch, Origin(original), LocalWorkerFeatureRecoveryProtocol.WriteRecommit(
                new(1, RecoveryConsumer, s.Conversation, original.IntentKey, original.ProposalSha256, capturedReport.SupportedEntry.EntrySha256,
                    capturedReport.Row.RowRevision, Declaration(changed: true)))), _ => acknowledgments++, token);
            var receipt = RequireReceipt(reply);
            Check(reply.Kind == "stored" && acknowledgments == 0 && receipt.Admission is { } admission && admission.RunId == accepted.RootRunId &&
                admission.RequestId == accepted.RootRequestId && admission.EffectId == accepted.RootEffectId && receipt.OriginalOutcome == accepted.OriginalOutcome &&
                receipt.Output is { } output && RecoveryOutputDigest(output) == accepted.OriginalOutputSha256,
                "Accepted index returns the actual stored result before changed semantic/provider/stale-row execution checks.");
            var outcome = await Read(capturedReport.SupportedEntry, list.Row, "original");
            Check(outcome.CanonicalBase64Url is null && outcome.OriginalReceipt is { } observed && observed.Admission == receipt.Admission &&
                observed.Output is { } observedOutput && RecoveryOutputDigest(observedOutput) == accepted.OriginalOutputSha256,
                "Origin-null original DATA read returns the same result separately from the retained body.");
            await WriteReport(capturedReport.UnavailableEntry, capturedReport.SupportedEntry, list.Row, receipt); return;
        }

        setStage(Stage.RecoveryPreflight);
        var preflight = await client.RecommitFeatureAsync(new("recommit", epoch, Origin(original), LocalWorkerFeatureRecoveryProtocol.WriteRecommit(
            new(1, RecoveryConsumer, s.Conversation, original.IntentKey, original.ProposalSha256, capturedReport.SupportedEntry.EntrySha256,
                list.Row.RowRevision, Declaration()))), _ => acknowledgments++, token);
        var eligibility = preflight.Capture ?? throw new InvalidDataException("Unselected recommit did not return DATA.");
        LocalWorkerFeatureRecoveryProtocol.Validate(eligibility);
        Check(eligibility.Eligible && preflight.Receipt is null && acknowledgments == 0 && eligibility.Row.AuthorityState == "captured-only" &&
            eligibility.Entry is not null && Reference(eligibility.Entry) == capturedReport.SupportedEntry,
            "Explicit unselected recommit performs data-only eligibility before preparation.");
        setStage(Stage.RecoveryPrepare);
        var firstId = PluginFeatureInitialOperationIdentity.MainRunId(original);
        var prepared = await client.CommandAsync(new("conversations.paths.save", CerebralJson.Element(new
        {
            id = s.Conversation, expectedRevision = eligibility.Row.RowRevision,
            grants = new[] { new { path = s.Root, access = "read" } },
            initial = new { firstRequestId = firstId, profileId = s.Profile, expectedProfileRevision = s.ProfileRevision,
                projectId = s.Project, workingDirectory = (string?)null }, captureEntry = capturedReport.SupportedEntry
        })), token);
        if (!prepared.Success) throw new InvalidDataException("Exact captured preparation refused.");
        Fields(prepared.Data, "paths", "row");
        var preparedRow = prepared.Data.GetProperty("row").Deserialize<LocalWorkerFeatureRowV1>(RecoveryJson) ?? throw new InvalidDataException("Preparation row.");
        LocalWorkerFeatureRecoveryProtocol.Validate(preparedRow);
        Check(preparedRow.AuthorityState == "initial" && preparedRow.RowRevision > eligibility.Row.RowRevision &&
            preparedRow.PreparationCaptureEntry == capturedReport.SupportedEntry && preparedRow.PreparationRevision is > 0 &&
            prepared.Data.GetProperty("paths").GetProperty("initial").GetProperty("firstRequestId").GetString() == firstId &&
            prepared.Data.GetProperty("paths").GetProperty("revision").GetInt64() == preparedRow.PathAuthorityRevision,
            "Preparation binds exact original entry and returns distinct current row/path/immutable preparation metadata.");
        LocalWorkerFeatureDispatchAcknowledgment? rootAck = null;
        setStage(Stage.RecoveryCommit);
        var result = await client.RecommitFeatureAsync(new("recommit", epoch, Origin(original, true), LocalWorkerFeatureRecoveryProtocol.WriteRecommit(
            new(1, RecoveryConsumer, s.Conversation, original.IntentKey, original.ProposalSha256, capturedReport.SupportedEntry.EntrySha256,
                preparedRow.RowRevision, Declaration()))), ack =>
            { if (rootAck is not null) throw new InvalidDataException("Duplicate Root acknowledgment."); rootAck = ack; acknowledgments++; }, token);
        var actual = RequireReceipt(result);
        Check(acknowledgments == 1 && rootAck is not null && actual.Admission is { } admitted && admitted.RunId == firstId &&
            rootAck.RunId == admitted.RunId && rootAck.RequestId == admitted.RequestId && rootAck.EffectId == admitted.EffectId,
            "ONE actual application acknowledgment matches external Root admission; C is joined separately by server.");
        var admittedIdentity = actual.Admission;
        while (actual.OriginalOutcome is null)
        {
            await Task.Delay(80, token); setStage(Stage.Inspect);
            actual = RequireReceipt(await client.FeatureAsync(new("inspect", epoch, Origin(original), PluginFeatureContractV1.Serialize(
                new PluginFeatureIntentLookupV1(1, original.IntentKey, original.ProposalSha256, new(generation, s.Conversation)))), null, token));
        }
        Check(actual.Status == "succeeded" && actual.OriginalOutcome == "succeeded" && actual.Admission == admittedIdentity &&
            actual.Output is { Complete: true, Validated: true, Truncated: false } outputResult &&
            outputResult.Data.GetProperty("result").GetProperty("items").GetArrayLength() == 1 &&
            outputResult.Data.GetProperty("result").GetProperty("items")[0].GetProperty("kind").GetString() == "plan",
            "Actual Planning original completes with one plan preview and unchanged Root identity.");
        while (true)
        {
            setStage(Stage.RootRead);
            var run = await client.CommandAsync(new("jobs.workflow.get", CerebralJson.Element(new { id = actual.Admission!.RunId })), token);
            if (!run.Success) throw new InvalidDataException("Actual Root read unavailable.");
            var status = run.Data.GetProperty("status").GetString();
            if (status == "completed") break;
            if (status is "failed" or "cancelled" or "rejected" or "unknown") throw new InvalidDataException("Actual Root did not complete.");
            await Task.Delay(80, token);
        }
        var finalList = await List(); var finalBody = await Read(capturedReport.SupportedEntry, finalList.Row, "intent");
        Check(finalList.Entries.Count == 2 && finalBody.CanonicalBase64Url == saved.CanonicalBase64Url &&
            finalList.Row.PreparationCaptureEntry == capturedReport.SupportedEntry,
            "Execution preserves exact old canonical body, both history entries and original preparation reference.");
        await WriteReport(capturedReport.UnavailableEntry, capturedReport.SupportedEntry, finalList.Row, actual, rootAck);
    }
}
