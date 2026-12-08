using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Tools;

namespace Cerebral.Worker.Tests;

/// <summary>One fixed paired owned-host/private-owner flow. The source ls and safe export are
/// real private fixture operations; transport faults remain controlled, never installed proof.</summary>
public static class TaskRetainedEvidenceInterfaceChecks
{
    public const string Space = "project.cerebral-evidence-interface";
    internal const string Project = "cerebral-evidence-interface";
    public static Task<int> RunWithFixtureAsync(string absoluteScratchParent,
        string exactLocalFixtureAssembly, string expectedSha256) =>
        TaskWorkflowInterfaceChecks.RunRetainedWithFixtureAsync(absoluteScratchParent, exactLocalFixtureAssembly, expectedSha256);

    internal static string ReadTarget(JsonElement value, string parent)
    {
        Fields(value, ["fixtureOnly", "namespace", "semanticTool", "permission", "operation", "path"]);
        var path = value.GetProperty("path").GetString()!;
        if (!value.GetProperty("fixtureOnly").GetBoolean() || value.GetProperty("namespace").GetString() != Space ||
            value.GetProperty("semanticTool").GetString() != "file.list" ||
            value.GetProperty("permission").GetString() != "filesystem.read" || value.GetProperty("operation").GetString() != "ls" ||
            !Path.IsPathFullyQualified(path) || !ScopedFilePolicy.IsWithin(Path.GetFullPath(path), parent) || !Directory.Exists(path))
            throw new InvalidDataException("The fixed private owner target identity changed.");
        ScopedFilePolicy.RejectLinks(path);
        return Path.GetFullPath(path);
    }

    internal static async Task<int> RunSessionAsync(WorkerWorkflows host, WorkerWorkflowEffects effects,
        CommandDispatcher dispatcher, ToolDispatcher argumentDispatcher, TaskWorkflowInterfaceChecks.ControlledMcp transport,
        WorkflowRun coordinator, OwnedConversationContext owner,
        Func<string, JsonElement, CancellationToken, Task<JsonElement>> backend, StateStore state,
        Configuration config, string sourceTarget,
        Func<CerebralTaskCoordinate, bool, Task<WorkflowCommandResult>> delegateWorker, Func<string, WorkflowRun> completeWorker)
    {
        var checks = 0;
        void Check(bool value, string message)
        { if (!value) throw new InvalidDataException("Retained evidence interface: " + message); checks++; }
        Task<CommandResult> Call(string operation, object args) => dispatcher.ExecuteAsync(new(operation, CerebralJson.Element(args)));
        Task<CommandResult> Execute(CerebralTaskWorkflowRequest request) =>
            Call("collaboration.workflow.execute", new { sourceRunId = coordinator.Id, request });
        async Task<T> Action<T>(CerebralTaskWorkflowRequest request)
        {
            var result = await Execute(request);
            if (!result.Success) throw new InvalidDataException(request.Action + ": " + result.Error);
            return CerebralJson.Read<T>(result.Data);
        }
        Task<CerebralTaskWorkflowReceipt> Act(CerebralTaskWorkflowRequest request) => Action<CerebralTaskWorkflowReceipt>(request);
        async Task<JsonElement> Metrics()
        {
            var value = await backend("fixture.metrics", CerebralJson.Element(new { @namespace = Space }), default);
            Fields(value, ["fixtureOnly", "namespace", "lsSubmissions", "ownerExports"]);
            if (!value.GetProperty("fixtureOnly").GetBoolean() || value.GetProperty("namespace").GetString() != Space ||
                value.GetProperty("lsSubmissions").GetInt32() < 0 || value.GetProperty("ownerExports").GetInt32() < 0)
                throw new InvalidDataException("The actual owner metric projection is invalid.");
            return value;
        }
        // Exact existing production argument and outcome helpers only; no scope factory,
        // resolver, provider process or duplicated PAO parser.
        var cortexArguments = Method(typeof(ToolDispatcher), "CortexArguments", false,
            typeof(JsonElement), typeof(JsonElement), typeof(string), typeof(ToolExecutionContext));
        var paoResult = Method(typeof(ToolDispatcher), "PaoResult", true, typeof(JsonElement), typeof(string));
        var confirm = Method(typeof(ToolDispatcher), "ConfirmEffectReceipt", true, typeof(ToolResult), typeof(string));
        var argumentChecks = 0; var exactCopyReadSeen = false; var ordinaryConsentGuardSeen = false;
        transport.RetainedArgumentsPreflight = captured =>
        {
            var descriptor = transport.Descriptors.Single(item => item.Name == "mcp.cortex." + captured.Tool);
            var normalized = (JsonElement)Invoke(cortexArguments, argumentDispatcher,
                [captured.Args, descriptor.InputSchema, captured.Tool, captured.Context])!;
            if (!JsonElement.DeepEquals(normalized, captured.Args))
                throw new InvalidDataException("The actual opaque Cortex argument path rewrote the original payload.");
            if (captured.Context.TaskWorkflowAuthority!.PreservesExactReadArguments &&
                normalized.TryGetProperty("taskId", out _))
                throw new InvalidDataException("The exact copy read acquired an injected session taskId.");
            if (captured.Context.TaskWorkflowAuthority.PreservesExactReadArguments)
            {
                exactCopyReadSeen = true;
                var changed = JsonNode.Parse(captured.Args.GetRawText())!;
                changed["recordId"] = "foreign-copy";
                try
                {
                    captured.Context.TaskWorkflowAuthority.Require(captured.Tool, CerebralJson.Element(changed), captured.Context);
                    throw new InvalidDataException("A changed copy reference passed the opaque purpose.");
                }
                catch (UnauthorizedAccessException) { }
            }
            if (captured.Tool == "cortex_knowledge")
            {
                try
                {
                    Invoke(cortexArguments, argumentDispatcher, [captured.Args, descriptor.InputSchema, captured.Tool,
                        captured.Context with { Cortex = captured.Context.Cortex! with { RequireKnowledgeApproval = true, KnowledgeWriteApproved = false } }]);
                    throw new InvalidDataException("The ordinary exact knowledge consent guard was bypassed.");
                }
                catch (UnauthorizedAccessException) { ordinaryConsentGuardSeen = true; }
            }
            argumentChecks++;
        };
        (TaskWorkflowInterfaceChecks.ControlledMcp.Captured Call, ToolResult Reply)? actualCapture = null, actualRelease = null;
        transport.ObserveRetainedReply = (captured, reply) =>
        {
            if (captured.Tool == "cortex_task") actualCapture = (captured, reply);
            else actualRelease = (captured, reply);
        };
        void RejectMalformedEnvelopes((TaskWorkflowInterfaceChecks.ControlledMcp.Captured Call, ToolResult Reply) actual)
        {
            ToolResult Changed(Action<JsonNode> change)
            {
                var json = JsonNode.Parse(actual.Reply.Content)!; change(json);
                return actual.Reply with { Content = json.ToJsonString() };
            }
            var bad = new[]
            {
                Changed(json => json["isError"] = true),
                Changed(json => json["content"] = new JsonObject()),
                actual.Reply with { Content = actual.Reply.Content[..actual.Reply.Content.LastIndexOf('}')] + ",\"isError\":false}" },
                actual.Reply with { Content = new string(' ', actual.Call.Args.GetProperty("maxUtf8Bytes").GetInt32()) + actual.Reply.Content }
            };
            Check(actual.Reply.Success && bad.All(reply => !CortexOperationPolicy.ConfirmMutation(actual.Call.Tool, actual.Call.Args, reply).Success),
                "actual " + actual.Call.Tool + " proof rejects failed/content/duplicate/whole-envelope overbudget forms");
        }

        string? sourceEffectId = null;
        JsonElement? originalJob = null;
        transport.SourceCall = async (call, context, token) =>
        {
            if (call.Name != "file.list" || sourceEffectId is not null || context.EffectId is not { } rid ||
                !context.EnforceProfileScope || context.FullAccess ||
                !context.Profile.Capabilities.Contains("filesystem.read", StringComparer.Ordinal) ||
                context.Profile.Capabilities.Contains("cortex.write", StringComparer.Ordinal) ||
                context.Profile.Capabilities.Any(value => value.StartsWith("mcp.", StringComparison.Ordinal)) ||
                !WorkerExecutionSnapshot.AllowsTool(context.Profile, call.Name))
                throw new UnauthorizedAccessException("Only one actual bounded worker file.list source is admitted.");
            Fields(call.Arguments, ["path", "limit", "recursive"]);
            var path = ScopedFilePolicy.PathInScope(call.Arguments.GetProperty("path").GetString()!, context, ScopedPathAccess.Read, true);
            if (!Path.GetFullPath(path).Equals(sourceTarget, StringComparison.OrdinalIgnoreCase) ||
                call.Arguments.GetProperty("limit").GetInt32() != 8 || call.Arguments.GetProperty("recursive").GetBoolean())
                throw new UnauthorizedAccessException("The source effect differs from the fixed private owner's ls.");
            var actual = await backend("fixture.job", CerebralJson.Element(new { @namespace = Space, requestId = rid }), token);
            Fields(actual, ["fixtureOnly", "namespace", "requestId", "semanticTool", "permission", "operation", "ok", "state", "selector", "receipt"]);
            if (Encoding.UTF8.GetByteCount(actual.GetRawText()) > 16 * 1024 ||
                !actual.GetProperty("fixtureOnly").GetBoolean() || actual.GetProperty("namespace").GetString() != Space ||
                actual.GetProperty("requestId").GetString() != rid || actual.GetProperty("semanticTool").GetString() != "file.list" ||
                actual.GetProperty("permission").GetString() != "filesystem.read" || actual.GetProperty("operation").GetString() != "ls" ||
                !actual.GetProperty("ok").GetBoolean() || actual.GetProperty("state").GetString() != "done")
                throw new InvalidDataException("The original fixed ls reply is invalid or over bound.");
            var selector = actual.GetProperty("selector");
            Fields(selector, ["jid", "expectedRid", "expectedSequence", "expectedSourceIncarnation"]);
            var envelope = actual.GetProperty("receipt");
            var receipt = envelope.GetProperty("structuredContent");
            if (envelope.GetProperty("isError").GetBoolean() || receipt.GetProperty("op").GetString() != "ls" ||
                receipt.GetProperty("rid").GetString() != rid || receipt.GetProperty("jid").GetString() != selector.GetProperty("jid").GetString() ||
                selector.GetProperty("expectedRid").GetString() != rid || !receipt.GetProperty("ok").GetBoolean() ||
                receipt.GetProperty("state").GetString() != "done" ||
                receipt.GetProperty("data").GetProperty("seq").GetInt64().ToString(CultureInfo.InvariantCulture) != selector.GetProperty("expectedSequence").GetString())
                throw new InvalidDataException("The real original ls receipt/selector join changed.");
            var parsed = (ToolResult)Invoke(paoResult, null, [envelope, "mcp.cortex"])!;
            parsed = (ToolResult)Invoke(confirm, null, [parsed, rid])!;
            if (!parsed.Success || parsed.Truncated || parsed.Evidence is not
                { Outcome: ToolExecutionOutcome.Succeeded, ProviderId: "mcp.cortex", State: "done" } observed ||
                observed.RequestId != rid || observed.JobId != selector.GetProperty("jid").GetString())
                throw new InvalidDataException("The existing production parser did not establish the real original ls outcome.");
            sourceEffectId = rid; originalJob = actual.Clone();
            return parsed;
        };

        Check(!CerebralJson.Element(new WorkerWorkflowEffects.AgentAssignment("helper", 1, "Bounded"))
            .TryGetProperty("selectJobEvidenceBeforeSubmit", out _),
            "default false is omitted from old serialized assignment payloads");
        Check(await host.TaskWorkflow!.SupportsRetainedEvidenceAsync(coordinator.Submission, default),
            "actual admitted/current descriptors and owner grants expose safe copy independently of worker grants");
        var planId = "evidence-plan";
        CerebralTaskCoordinate New(string id) => new(Space, "task", id, 0);
        CerebralTaskDefinition Definition(string kind, long order) => new(Project, planId, owner.ConversationId,
            kind, "Exact local runtime and retained-copy observations, with separate Coordinator review.",
            kind == "plan" ? null : planId, order);
        var plan = (await Act(new("evidence-plan-create", "create", New(planId), Definition("plan", 0),
            Title: "Retained evidence interface plan", Content: "Private controlled paired owner fixture."))).Task;
        var legacy = (await Act(new("evidence-legacy-create", "create", New("legacy-work"), Definition("task", 0),
            Title: "Default worker", Content: "Preserve normal automatic terminal submission."))).Task;
        var legacyDispatch = await delegateWorker(legacy, false);
        Check(legacyDispatch.State == WorkflowEffectState.Succeeded, "default delegation uses its actual catalog pair");
        var legacyRun = completeWorker(legacyDispatch.Data!.Value.GetProperty("runIds")[0].GetString()!);
        var legacyResult = await Execute(new("evidence-legacy-join", "submitChildren", TargetRunIds: [legacyRun.Id]));
        Check(legacyResult.Success && !legacyResult.Data.GetRawText().Contains("copySelectionRequired", StringComparison.Ordinal) &&
            host.Store.Get(legacyRun.Id).Submission.AgentTaskBinding!.SelectJobEvidenceBeforeSubmit == false,
            "default false preserves normal automatic terminal submission without a copy-selection pause");

        var noSource = (await Act(new("evidence-no-source-create", "create", New("no-source-work"), Definition("task", 5),
            Title: "Opted-in without PAO candidates", Content: "No optional copy dependency without an actual source."))).Task;
        var noSourceDispatch = await delegateWorker(noSource, true);
        Check(noSourceDispatch.State == WorkflowEffectState.Succeeded, "no-source opt-in assignment is admitted through the same native path");
        var noSourceRun = completeWorker(noSourceDispatch.Data!.Value.GetProperty("runIds")[0].GetString()!);
        var noSourceJoin = await Execute(new("evidence-no-source-join", "submitChildren", TargetRunIds: [noSourceRun.Id]));
        Check(noSourceJoin.Success && !noSourceJoin.Data.GetRawText().Contains("copySelectionRequired", StringComparison.Ordinal),
            "opted-in work without actual source candidates preserves automatic submission");

        var work = (await Act(new("evidence-work-create", "create", New("source-work"), Definition("task", 10),
            Title: "Actual private list", Content: "One bounded file.list through the admitted private owner."))).Task;
        var dispatch = await delegateWorker(work, true);
        Check(dispatch.State == WorkflowEffectState.Succeeded, "opted-in assignment claims and admits its actual child");
        var run = host.Store.Get(dispatch.Data!.Value.GetProperty("runIds")[0].GetString()!);
        Check(run.Submission.AgentTaskBinding!.SelectJobEvidenceBeforeSubmit &&
            !WorkerExecutionSnapshot.Read(run.Submission.SettingsSnapshot).Profile.Capabilities.Contains("cortex.write", StringComparer.Ordinal),
            "opt-in is frozen in actual accepted child identity without a Cortex/PAO grant");

        var tool = effects.Commands.Single(item => item.Descriptor.Id == WorkerWorkflowEffects.ToolCommand && item.Descriptor.Version == 1);
        run = host.Store.TryClaim(run.Id)!;
        var toolArgs = CerebralJson.Element(new WorkerWorkflowEffects.ToolArguments("file.list",
            CerebralJson.Element(new { path = sourceTarget, limit = 8, recursive = false })));
        run = host.Store.ApplyStep(run.Id, run.Revision,
            new(WorkflowContract.EmptyObject, new InvokeWorkflowCommand(tool.Descriptor.Id, 1, toolArgs)), tool.Descriptor);
        run = host.Store.DispatchEffect(run.Id, run.Revision);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var sourceResult = await tool.ExecuteAsync(new(run.Effect!.Id, run.Submission, toolArgs) { RunId = run.Id }, default);
        clock.Stop();
        run = host.Store.CompleteEffect(run.Id, run.Effect.Id, sourceResult, clock.ElapsedMilliseconds);
        var sourceDiagnostic = "";
        if (sourceResult.State != WorkflowEffectState.Succeeded || sourceEffectId != run.Effect!.Id || originalJob is null)
        {
            // Failure facts only: never print the original receipt, result body or target path.
            var error = sourceResult.Error ?? "(none)";
            if (error.IndexOfAny(['\\', '/', '{', '}']) >= 0)
                error = "[redacted diagnostic containing path or structured text]";
            error = error[..Math.Min(512, error.Length)];
            var journal = host.Journal.ReadPreviousPage(run.Submission.ConversationId, null, 100, null);
            var journalMatch = journal.Events.Any(item => item.Type == Cerebral.Contracts.CerebralEventTypes.ToolCall &&
                item.TurnId == run.Id && item.CorrelationId == run.Effect!.Id);
            var evidenceRidMatches = sourceResult.Data is { ValueKind: JsonValueKind.Object } data &&
                data.TryGetProperty("evidence", out var evidence) && evidence.ValueKind == JsonValueKind.Object &&
                evidence.TryGetProperty("requestId", out var rid) && rid.GetString() == run.Effect!.Id;
            var actualLists = (await Metrics()).GetProperty("lsSubmissions").GetInt32();
            sourceDiagnostic = "; state=" + sourceResult.State + "; error=" + error +
                "; sourceIdPresent=" + (sourceEffectId is not null) + "; sourceIdMatches=" + (sourceEffectId == run.Effect!.Id) +
                "; originalReplyPresent=" + (originalJob is not null) + "; journalMatches=" + journalMatch +
                "; evidenceRidMatches=" + evidenceRidMatches + "; actualLsSubmissions=" + actualLists;
        }
        Check(sourceResult.State == WorkflowEffectState.Succeeded && sourceEffectId == run.Effect!.Id && originalJob is not null,
            "actual Worker ToolHandler and original journal retain genuine fixed ls receipt evidence" + sourceDiagnostic);
        run = completeWorker(run.Id);
        var binding = run.Submission.AgentTaskBinding!;
        var beforeCopy = await Metrics();
        var paused = await Execute(new("evidence-opted-join", "submitChildren", TargetRunIds: [run.Id]));
        Check(paused.Success && paused.Data.GetRawText().Contains("copySelectionRequired", StringComparison.Ordinal) &&
            (await Metrics()).GetProperty("ownerExports").GetInt32() == beforeCopy.GetProperty("ownerExports").GetInt32(),
            "only opted-in actual candidates pause before submission without an automatic export");
        Check(!(await Execute(new("evidence-null-choice", "submit", binding.FullTask, TargetRunId: run.Id,
            ExpectedTargetRunRevision: run.Revision))).Success, "null selection is not an implicit deliberate empty selection");

        CerebralTaskWorkflowRequest Capture(string id, CerebralTaskCoordinate task) => new(id, "retainJobEvidence", task,
            TargetRunId: run.Id, ExpectedTargetRunRevision: run.Revision, Note: "Retain the exact original private ls safe observation.",
            RetainedEvidence: new(EffectId: sourceEffectId));
        var captureRequest = Capture("evidence-copy-confirmed", binding.FullTask);
        var copied = await Action<CerebralRetainedEvidenceReceipt>(captureRequest);
        var ack = copied.RetainedEvidence!;
        Check(copied.State == "copyVerified" && copied.OriginalAcknowledgmentEstablished && !copied.RuntimeEffectResolved &&
            ack.Verification == "copy_verified" && ack.Record is { RecordType: "knowledge", Revision: 1 } &&
            ack.Link.Task == binding.FullTask && ack.Link.AttemptId == binding.AttemptId &&
            ack.Selector.ExpectedSequence is null && ack.Selector.ExpectedSourceIncarnation is null &&
            ack.Facts!.Rid == sourceEffectId && ack.Facts.Sequence == originalJob!.Value.GetProperty("selector").GetProperty("expectedSequence").GetString(),
            "actual safe export/readback binds original task/attempt and newly observed sequence without rewriting source selector");
        RejectMalformedEnvelopes(actualCapture ?? throw new InvalidDataException("The real capture envelope was not observed."));
        var metrics = await Metrics();
        var calls = transport.Calls;
        transport.BeforeListAsync = _ => throw new IOException("Confirmed cache replay must not discover the provider.");
        var replay = await Action<CerebralRetainedEvidenceReceipt>(captureRequest);
        Check(JsonElement.DeepEquals(CerebralJson.Element(replay), CerebralJson.Element(copied)) &&
            transport.Calls == calls && transport.BeforeListAsync is not null,
            "confirmed operation replay is reference-only and occurs before provider discovery or source-effect journal reads");
        transport.BeforeListAsync = null;
        Check((await Metrics()).GetProperty("ownerExports").GetInt32() == metrics.GetProperty("ownerExports").GetInt32(),
            "confirmed replay did not export again");

        var savedOperation = state.Get<JsonElement>("owned-task-operation", captureRequest.RequestId);
        try
        {
            var altered = JsonNode.Parse(savedOperation.GetRawText())!;
            altered["evidenceReceipt"]!["retainedEvidence"]!["projectionSha256"] = new string('0', 64);
            state.Put("owned-task-operation", captureRequest.RequestId, CerebralJson.Element(altered));
            Check(!(await Execute(new("evidence-wrong-copy-digest", "submit", binding.FullTask, TargetRunId: run.Id,
                ExpectedTargetRunRevision: run.Revision, RetainedEvidence: new(CopyRequestIds: [captureRequest.RequestId])))).Success,
                "saved wrong projection digest cannot substitute for actual exact copy readback");
        }
        finally { state.Put("owned-task-operation", captureRequest.RequestId, savedOperation); }

        var submitted = await Act(new("evidence-submit", "submit", binding.FullTask, TargetRunId: run.Id,
            ExpectedTargetRunRevision: run.Revision, RetainedEvidence: new(CopyRequestIds: [captureRequest.RequestId])));
        var read = await dispatcher.ExecuteAsync(new("collaboration.workflow.read", CerebralJson.Element(new { coordinatorRunId = coordinator.Id, task = submitted.Task })));
        if (!read.Success) throw new InvalidDataException(read.Error);
        var full = CerebralJson.Read<CerebralTaskRead>(read.Data).Item;
        Check(full.Evidence.Count == 2 && full.Evidence.Count(item => item.Source == "cerebral.workflow.run" && item.RetainedCopy is null) == 1 &&
            full.Evidence.Single(item => item.Source == "cortex.retained-job-evidence") is { RetainedCopy: { Revision: 1 } copy } copyEvidence &&
            copy == ack.Record && copyEvidence.Sha256 == ack.ProjectionSha256 &&
            full.Evidence.Single(item => item.Source == "cerebral.workflow.run").Sha256 != copyEvidence.Sha256,
            "actual submission carries separate exact runtime and safe-copy hash domains, never overloaded Location");

        var readEvidence = Method(typeof(OwnedTaskWorkflow), "ReadEvidence", true, typeof(JsonElement), typeof(string));
        foreach (var alias in new[] { "Source", "RetainedCopy" })
        {
            var malformed = JsonNode.Parse(JsonSerializer.Serialize(full.Evidence, CerebralJson.Options),
                new JsonNodeOptions { PropertyNameCaseInsensitive = false })!;
            var item = malformed[1]!;
            item[alias] = alias == "Source" ? JsonValue.Create("cortex.retained-job-evidence") : JsonSerializer.SerializeToNode(ack.Record, CerebralJson.Options);
            var rawMalformed = CerebralJson.Element(malformed);
            var rawNames = rawMalformed[1].EnumerateObject().Select(field => field.Name).ToArray();
            Check(rawNames.Contains(alias, StringComparer.Ordinal) &&
                rawNames.Contains(alias == "Source" ? "source" : "retainedCopy", StringComparer.Ordinal),
                "malformed raw fixture retains distinct lower/upper " + alias + " properties");
            var refused = false;
            try { Invoke(readEvidence, null, [rawMalformed, Space]); }
            catch (Exception error) when (error is JsonException or InvalidDataException) { refused = true; }
            Check(refused, "case-aliased " + alias + " cannot change evidence binding after raw checks");
        }

        Check(!(await Execute(new("evidence-review-missing-runtime", "reviewAccept", submitted.Task, TargetRunId: run.Id,
            ExpectedTargetRunRevision: run.Revision, Note: "Copy fidelity alone is insufficient.",
            VerifiedEvidenceIds: [captureRequest.RequestId]))).Success,
            "copy fidelity alone cannot accept without mandatory local runtime evidence");
        var accepted = await Act(new("evidence-review", "reviewAccept", submitted.Task, TargetRunId: run.Id,
            ExpectedTargetRunRevision: run.Revision, Note: "Verified exact runtime and separate immutable copy with original successful source effect.",
            VerifiedEvidenceIds: full.Evidence.Select(item => item.EvidenceId).ToArray()));
        Check(accepted.Accepted, "exact local runtime plus separately verified actual copy accepts only the exact submitted attempt");

        var knowledge = new ProjectKnowledge(state, config, new EventHub());
        var project = knowledge.Get(Project);
        project.RequireKnowledgeApproval = true; project = knowledge.Save(project);
        var releaseRequest = new CerebralTaskWorkflowRequest("evidence-release-denied", "releaseJobEvidence", binding.FullTask,
            TargetRunId: run.Id, ExpectedTargetRunRevision: run.Revision, Note: "Explicit one-way relevance release.",
            RetainedEvidence: new(OperationRequestId: captureRequest.RequestId));
        var mutations = transport.MutationDispatchCalls;
        Check(!await host.TaskWorkflow.SupportsRetainedEvidenceAsync(coordinator.Submission, default, release: true) &&
            !(await Execute(releaseRequest)).Success && transport.MutationDispatchCalls == mutations,
            "ordinary knowledge consent blocks optional release without blocking copy submission or borrowing approval");
        project.RequireKnowledgeApproval = false; knowledge.Save(project);
        var released = await Action<CerebralRetainedEvidenceReceipt>(releaseRequest with { RequestId = "evidence-release-allowed" });
        Check(released.Release is { Relevant: false, Released: { Revision: 2 } } &&
            released.Release.Capture == ack.Record && ack.Relevant && ack.RelevanceScope == "exactRevision" &&
            (await Metrics()).GetProperty("ownerExports").GetInt32() == metrics.GetProperty("ownerExports").GetInt32(),
            "allowed explicit release stamps exact2 relevance without altering capture1 fidelity or calling PAO");



        var actualReleaseProof = actualRelease ?? throw new InvalidDataException("The real release envelope was not observed.");
        RejectMalformedEnvelopes(actualReleaseProof);
        using (var releaseDocument = JsonDocument.Parse(actualReleaseProof.Reply.Content))
        {
            var rawRecord = releaseDocument.RootElement.GetProperty("structuredContent").GetProperty("record").GetRawText();
            if (actualReleaseProof.Reply.Content.IndexOf(rawRecord, StringComparison.Ordinal) !=
                actualReleaseProof.Reply.Content.LastIndexOf(rawRecord, StringComparison.Ordinal))
                throw new InvalidDataException("The exact release record substring is ambiguous.");
            var duplicateRecord = rawRecord[..^1] + ",\"revision\":2,\"namespace\":\"project.foreign\"}";
            var wrong = actualReleaseProof.Reply with
            { Content = actualReleaseProof.Reply.Content.Replace(rawRecord, duplicateRecord, StringComparison.Ordinal) };
            Check(!CortexOperationPolicy.ConfirmMutation(actualReleaseProof.Call.Tool, actualReleaseProof.Call.Args, wrong).Success,
                "raw release namespace/revision duplicates cannot be hidden by record projection");
        }

        // Controlled NEGATIVE provider reports only: the backend's real comparison is
        // obtained first; no successful snapshot or missing-metadata proof is fabricated.
        var marker = await Action<CerebralTaskCheckpointCapture>(new("evidence-progress-capture", "captureCheckpoint", plan,
            Progress: new(Checkpoint: new("checkpoint", "Copy reference diagnostic boundary"))));
        JsonElement MissingReport(JsonElement envelope, long revision)
        {
            var altered = JsonNode.Parse(envelope.GetRawText())!;
            var body = altered["structuredContent"]!;
            var report = body["progress"]!;
            body["disposition"] = "progress-unavailable"; body["nextCursor"] = null;
            report["complete"] = false; report["summary"] = null; report["items"] = new JsonArray();
            report["missing"] = JsonSerializer.SerializeToNode(new[] { ack.Record! with { Revision = revision } }, CerebralJson.Options);
            return CerebralJson.Element(altered);
        }
        var comparison = new CerebralTaskProgressReadRequest(coordinator.Id, plan, marker.Receipt!.Record,
            CheckpointRequestId: marker.RequestId);
        transport.ChangeNextProgressReply = envelope => MissingReport(envelope, 1);
        var diagnostic = await Call("collaboration.workflow.progress", comparison);
        Check(diagnostic.Success && CerebralJson.Read<CerebralTaskProgressResult>(diagnostic.Data) is
            { SnapshotComplete: false, Summary: null } unavailable && unavailable.Missing.Single() == ack.Record,
            "controlled unavailable diagnosis preserves exact Knowledge1 without fetching or inferring counts");
        transport.ChangeNextProgressReply = envelope => MissingReport(envelope, 2);
        Check(!(await Call("collaboration.workflow.progress", comparison)).Success,
            "a release2 cannot masquerade as a historical capture1 missing diagnostic");

        // Controlled local negative only: a different saved submission must not let an
        // old terminal source be relabelled as a current audit. Restore this exact row.
        var auditAssignment = state.Get<OwnedTaskWorkflow.Assignment>("owned-task-assignment", run.Id)!;
        var auditMutations = transport.MutationDispatchCalls;
        var auditExports = (await Metrics()).GetProperty("ownerExports").GetInt32();
        try
        {
            state.Put("owned-task-assignment", run.Id, auditAssignment with
            { SubmittedTask = auditAssignment.SubmittedTask! with { Revision = auditAssignment.SubmittedTask!.Revision + 1 } });
            Check(!(await Execute(Capture("evidence-wrong-audit-submission", accepted.Task))).Success &&
                transport.MutationDispatchCalls == auditMutations &&
                (await Metrics()).GetProperty("ownerExports").GetInt32() == auditExports,
                "late audit refuses a mismatched original submission before any mutation or export");
        }
        finally { state.Put("owned-task-assignment", run.Id, auditAssignment); }

        // LAST mutating native operation: its Unknown remains Unknown throughout pure reconciliation.
        var nativeRequest = Capture("evidence-copy-lost", accepted.Task);
        var handler = effects.Commands.Single(item => item.Descriptor.Id == CerebralTaskWorkflowSchema.CommandId && item.Descriptor.Version == 1);
        var current = host.Store.TryClaim(coordinator.Id)!;
        var args = CerebralJson.Element(nativeRequest);
        current = host.Store.ApplyStep(current.Id, current.Revision,
            new(WorkflowContract.EmptyObject, new InvokeWorkflowCommand(handler.Descriptor.Id, 1, args)), handler.Descriptor);
        current = host.Store.DispatchEffect(current.Id, current.Revision);
        transport.DropNextCommittedRetain = true;
        var lost = await handler.ExecuteAsync(new(current.Effect!.Id, current.Submission, args) { RunId = current.Id }, default);
        current = host.Store.CompleteEffect(current.Id, current.Effect.Id, lost, 0);
        Check(lost.State == WorkflowEffectState.Unknown && current.Effect!.State == WorkflowEffectState.Unknown,
            "actual native copy command with a lost committed reply remains Unknown");
        metrics = await Metrics(); calls = transport.Calls;
        Check(!(await Execute(nativeRequest)).Success && transport.Calls == calls,
            "original uncertain copy RID cannot export or mutate on replay");
        var reconciliation = await Action<CerebralRetainedEvidenceReceipt>(new("evidence-copy-observe", "reconcileRetainedEvidence", accepted.Task,
            TargetRunId: run.Id, ExpectedTargetRunRevision: run.Revision, Note: "Pure exact read of the known prospective copy; do not restore native acknowledgment.",
            RetainedEvidence: new(OperationRequestId: nativeRequest.RequestId)));
        Check(reconciliation.State == "copyVerified" && !reconciliation.OriginalAcknowledgmentEstablished && !reconciliation.RuntimeEffectResolved &&
            host.Store.Get(coordinator.Id).Effect!.State == WorkflowEffectState.Unknown &&
            (await Metrics()).GetProperty("ownerExports").GetInt32() == metrics.GetProperty("ownerExports").GetInt32(),
            "pure exact-copy read makes zero exports and preserves original native Unknown and lost acknowledgment");
        var original = await Call("collaboration.workflow.retainedEvidence",
            new CerebralRetainedEvidenceReadRequest(coordinator.Id, nativeRequest.RequestId));
        Check(original.Success && CerebralJson.Read<CerebralRetainedEvidenceReceipt>(original.Data) is
            { State: "recovery", OriginalAcknowledgmentEstablished: false, RuntimeEffectResolved: false } &&
            argumentChecks > 0 && exactCopyReadSeen && ordinaryConsentGuardSeen && transport.Calls > calls,
            "same typed local inspection preserves uncertain history and actual opaque pure read argument path ran");
        var final = await Metrics();
        Check(final.GetProperty("lsSubmissions").GetInt32() == 1 &&
            final.GetProperty("ownerExports").GetInt32() == beforeCopy.GetProperty("ownerExports").GetInt32() + 2,
            "one real ls and exactly two deliberate captures; replay/reconcile/release never export");
        return checks;
    }

    private static MethodInfo Method(Type type, string name, bool isStatic, params Type[] types) =>
        type.GetMethod(name, BindingFlags.NonPublic | (isStatic ? BindingFlags.Static : BindingFlags.Instance),
            binder: null, types: types, modifiers: null) ?? throw new MissingMethodException("The exact production helper changed: " + name);
    private static object? Invoke(MethodInfo method, object? owner, object?[] args)
    {
        try { return method.Invoke(owner, args); }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        { ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
    }
    private static void Fields(JsonElement value, IReadOnlyList<string> allowed)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new InvalidDataException("The fixed reply must be an object.");
        var names = value.EnumerateObject().Select(field => field.Name).ToArray();
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length || names.Except(allowed, StringComparer.Ordinal).Any())
            throw new InvalidDataException("The fixed reply contains duplicate or unexpected fields.");
    }
}
