using System.Text.Json;
using System.Text.Json.Nodes;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Planning;
using Cerebral.PlanningPlugin;

// Pure/domain unit tier: actual adapter methods, synthetic host contexts/receipts.
// No Worker, pipe, provider, model, physical action, grants or installed package proof.
var checks = 0;
void Check(bool condition, string message) { if (!condition) throw new Exception(message); checks++; }
void SchemaSubset(JsonElement schema)
{
    var vocabulary = new HashSet<string>(["type", "properties", "required", "additionalProperties", "enum", "minimum", "maximum",
        "minLength", "maxLength", "items", "minItems", "maxItems", "title", "description", "default", "oneOf"], StringComparer.Ordinal);
    foreach (var field in schema.EnumerateObject())
    {
        if (!vocabulary.Contains(field.Name)) throw new Exception("Schema exceeds the actual host keyword vocabulary.");
        if (field.Name == "properties") foreach (var property in field.Value.EnumerateObject()) SchemaSubset(property.Value);
        if (field.Name == "items") SchemaSubset(field.Value);
        if (field.Name == "oneOf") foreach (var branch in field.Value.EnumerateArray()) SchemaSubset(branch);
    }
}
async Task Reject(Func<Task> action, string message)
{
    try { await action(); } catch (Exception error) when (error is ArgumentException or InvalidOperationException or JsonException or System.IO.InvalidDataException)
    { checks++; return; }
    throw new Exception(message);
}
JsonElement Wire(string json) { using var document = JsonDocument.Parse(json); return document.RootElement.Clone(); }
using var plugin = new PlanningServicePlugin();
IPluginFeatureResumableCommandV1 Handler(string op) => (IPluginFeatureResumableCommandV1)plugin.Commands.Single(c => c.Descriptor.Id == PlanningServicePlugin.CommandId(op));
PluginFeatureCommandContextV1 Context(string op, JsonElement args, int turn = 1) => new(
    new WorkflowCommandContext("effect-original", new("request", "worker-chat", "profile", "definition", "1", "", null,
        Wire("{}"), Wire("{}")), args) { RunId = "worker-run" }, new("worker-run", "main-chat"), turn);
async Task<PluginFeatureYieldV1> Start(string op, string args) =>
    (PluginFeatureYieldV1)await Handler(op).StartFeatureAsync(Context(op, Wire(args)), default);
async Task RefuseStart(string op, string args, string message)
{
    var step = await Handler(op).StartFeatureAsync(Context(op, Wire(args)), default);
    Check(step is PluginFeatureCompletedV1 { Result: { State: WorkflowEffectState.Failed, Data: null,
        ProviderReceiptId: null, Error: "The Planning input is invalid for the selected Main conversation." } }, message);
}
PluginFeatureReceiptV1 Receipt(PluginFeatureYieldV1 yield, string status, object? output = null)
{
    var admission = status == "unadmitted" ? null : new PluginFeatureAdmissionV1("original-host-rid", "original-host-run", "original-host-effect",
        new string('a', 64), "host", "cerebral.host", "1.4.0", "original-generation", PlanningFeatureContractV1.TaskRequirement.Operation);
    return new(1, yield.Proposal.IntentKey, yield.Proposal.ProposalSha256, status, "fixture", "Synthetic original child.", admission,
        status == "succeeded" ? new(PluginFeatureContractV1.Serialize(output!), admission!.Operation.OutputSchemaSha256, true, true, false) : null)
    { OriginalOutcome = status switch { "succeeded" or "result-unusable" => "succeeded", "failed" => "failed", "unknown" => "unknown", _ => null } };
}
async Task<WorkflowCommandResult> Resume(string op, JsonElement args, PluginFeatureYieldV1 yield, PluginFeatureReceiptV1 child) =>
    ((PluginFeatureCompletedV1)await Handler(op).ResumeFeatureAsync(new(Context(op, args, 2), yield.State, child), default)).Result;
CerebralTaskView View(string id, string kind, bool full = false, long revision = 1) => new(
    new("tasks", "task", id, revision), "Actual title", full ? "Actual content" : null, "project", "plan", "coordinator-chat", null,
    kind, 0, "pending", null, null, null, full ? "Explicit criteria" : null, [], full);

Check(plugin.Features.Count == 3 && plugin.Commands.Count == 3 && plugin.Workflows.Count == 0, "Exactly three registered domain commands.");
foreach (var op in PlanningFeatureContractV1.Operations)
{
    var feature = plugin.Features.Single(f => f.Operation.Id == op);
    Check(feature.TargetKind == "workflow-command" && feature.TargetId == Handler(op).Descriptor.Id && feature.TargetVersion == 1,
        "Declared feature maps to its real command.");
    Check(feature.Operation == PlanningFeatureContractV1.Operation(op), "Exact domain schema identities.");
    Check(PluginFeatureContractV1.CanonicalBytes(PlanningFeatureContractV1.OutputSchema(op)).Length <= PluginFeatureContractV1.MaximumSchemaBytes,
        "Domain schema fits SDK bound.");
    SchemaSubset(PlanningFeatureContractV1.InputSchema(op)); SchemaSubset(PlanningFeatureContractV1.OutputSchema(op));
    Check(true, "Both schemas use actual supported keyword vocabulary (not a runtime registration test).");
}
using (var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "planning-service-plugin.json"))))
{
    var root = manifest.RootElement;
    Check(root.GetProperty("id").GetString() == plugin.Id && root.GetProperty("version").GetString() == "0.1.0", "Actual package identity and version.");
    Check(PluginFeatureRequirementsPolicy.Read(root.GetProperty("featureRequirements")).Single() == PlanningFeatureContractV1.TaskRequirement,
        "Manifest host dependency exactly matches live shared schema factory and required range.");
    var facets = root.GetProperty("requiredHostFacets").EnumerateArray().Select(x => x.GetString()).ToArray();
    Check(facets.SequenceEqual(new[] { PluginFeatureContractV1.RequiredHostFacet, PluginFeatureContinuationV1.RequiredHostFacet }),
        "Manifest requires both actual SDK facets.");
}

foreach (var (op, bad) in new[] {
    (PlanningFeatureContractV1.Browse, "{\"limit\":33}"), (PlanningFeatureContractV1.Browse, "{\"limit\":\"8\"}"),
    (PlanningFeatureContractV1.Browse, "{\"profileId\":\"borrowed\"}"),
    (PlanningFeatureContractV1.Read, "{\"task\":{\"namespace\":\"tasks\",\"recordType\":\"task\",\"recordId\":\"plan\",\"revision\":0}}"),
    (PlanningFeatureContractV1.Create, "{\"title\":\"Plan\",\"content\":\"\",\"acceptanceCriteria\":\" \"}"),
    (PlanningFeatureContractV1.Create, "{\"title\":\"Plan\",\"content\":\"\"}") })
    await RefuseStart(op, bad, "Invalid input returns confirmed Failed with no child yield or receipt.");
try
{
    _ = await Handler(PlanningFeatureContractV1.Browse).StartFeatureAsync(
        Context(PlanningFeatureContractV1.Browse, Wire("{\"limit\":8,\"limit\":8}")), default);
    throw new Exception("Duplicate properties must throw from the unchanged canonical prefix before yield.");
}
catch (System.IO.InvalidDataException) { checks++; }
await RefuseStart(PlanningFeatureContractV1.Browse, "{\"afterTaskId\":\"" + new string('x', 129) + "\"}", "Cursor bound.");
using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    try
    {
        _ = await Handler(PlanningFeatureContractV1.Browse).StartFeatureAsync(
            Context(PlanningFeatureContractV1.Browse, Wire("{\"limit\":33}")), cancelled.Token);
        throw new Exception("Pre-cancellation must throw before pure input refusal.");
    }
    catch (OperationCanceledException error) when (error.CancellationToken == cancelled.Token) { checks++; }
}
try
{
    _ = await Handler(PlanningFeatureContractV1.Browse).StartFeatureAsync(
        Context(PlanningFeatureContractV1.Browse, Wire("{\"limit\":33}"), 2), default);
    throw new Exception("A repeated Start must throw before pure input refusal.");
}
catch (InvalidOperationException error) when (error.Message == "Planning cannot restart a continuation.") { checks++; }
var browse = await Start(PlanningFeatureContractV1.Browse, "{}");
Check(browse.Proposal.Requirement == PlanningFeatureContractV1.TaskRequirement && !browse.Proposal.Requirement.Optional &&
    browse.Proposal.Arguments.GetProperty("action").GetString() == "list" && browse.Proposal.Arguments.GetProperty("limit").GetInt32() == 8,
    "Browse yields exactly the required host list with default8.");
var max = await Start(PlanningFeatureContractV1.Browse, "{\"limit\":32}");
Check(max.Proposal.Arguments.GetProperty("limit").GetInt32() == 32, "Actual host max32 stays available.");
var page = new CerebralTaskPage("coordinator-run", "tasks", [View("section", "section"), View("plan", "plan")], "next-cursor", true, false, 8);
var browsed = await Resume(PlanningFeatureContractV1.Browse, Wire("{}"), browse, Receipt(browse, "succeeded", page));
var projected = browsed.Data!.Value.GetProperty("result");
Check(browsed.State == WorkflowEffectState.Succeeded && projected.GetProperty("items").GetArrayLength() == 1 &&
    projected.GetProperty("items")[0].GetProperty("kind").GetString() == "plan", "Browse filters plan kinds.");
Check(projected.GetProperty("nextAfterTaskId").GetString() == "next-cursor" && projected.GetProperty("pageComplete").GetBoolean() &&
    !projected.GetProperty("projectComplete").GetBoolean(), "Filtering preserves original cursor and independent partial flags.");
var empty = await Resume(PlanningFeatureContractV1.Browse, Wire("{}"), browse,
    Receipt(browse, "succeeded", page with { Items = [View("section", "section")] }));
Check(empty.Data!.Value.GetProperty("result").GetProperty("items").GetArrayLength() == 0 &&
    empty.Data.Value.GetProperty("result").GetProperty("nextAfterTaskId").GetString() == "next-cursor", "Empty filtered page keeps continuation, not absence proof.");

const string readArgs = "{\"task\":{\"namespace\":\"tasks\",\"recordType\":\"task\",\"recordId\":\"plan\",\"revision\":7}}";
var readYield = await Start(PlanningFeatureContractV1.Read, readArgs);
var exact = new CerebralTaskRead("coordinator-run", View("plan", "plan", true, 7), true);
var read = await Resume(PlanningFeatureContractV1.Read, Wire(readArgs), readYield, Receipt(readYield, "succeeded", exact));
Check(read.State == WorkflowEffectState.Succeeded, "Exact full plan read succeeds.");
foreach (var wrong in new[] { exact with { Item = View("plan", "plan", true, 8) }, exact with { Item = View("plan", "task", true, 7) }, exact with { ExactRevisionLoaded = false } })
{
    var refused = await Resume(PlanningFeatureContractV1.Read, Wire(readArgs), readYield, Receipt(readYield, "succeeded", wrong));
    Check(refused.State == WorkflowEffectState.Failed && refused.Data!.Value.GetProperty("result").ValueKind == JsonValueKind.Null &&
        refused.Data.Value.GetProperty("childObservation").GetProperty("status").GetString() == "succeeded", "Domain refusal preserves original child success, no latest replacement/retry.");
}

const string createArgs = "{\"title\":\"Explicit plan\",\"content\":\"Reviewed content\",\"acceptanceCriteria\":\"Explicit criteria\"}";
var createYield = await Start(PlanningFeatureContractV1.Create, createArgs);
Check(createYield.Proposal.Arguments.GetProperty("definition").GetProperty("kind").GetString() == "plan" &&
    !createYield.Proposal.Arguments.TryGetProperty("task", out _) && !createYield.Proposal.Arguments.TryGetProperty("requestId", out _), "Create leaves reserved identities to host.");
var created = await Resume(PlanningFeatureContractV1.Create, Wire(createArgs), createYield,
    Receipt(createYield, "succeeded", new CerebralTaskWorkflowReceipt(new("tasks", "task", "new-plan", 1), "pending", null, null, false)));
Check(created.State == WorkflowEffectState.Succeeded && !created.Data!.Value.GetProperty("result").GetProperty("accepted").GetBoolean(),
    "Confirmed create pending/Accepted=false is task-review state.");
foreach (var (status, state) in new[] { ("failed", WorkflowEffectState.Failed), ("result-unusable", WorkflowEffectState.Failed),
    ("unknown", WorkflowEffectState.Unknown), ("unadmitted", WorkflowEffectState.Failed) })
{
    var original = Receipt(createYield, status);
    var completed = await Resume(PlanningFeatureContractV1.Create, Wire(createArgs), createYield, original);
    var observation = completed.Data!.Value.GetProperty("childObservation");
    Check(completed.State == state && completed.Data.Value.GetProperty("result").ValueKind == JsonValueKind.Null &&
        observation.GetProperty("status").GetString() == status && observation.GetProperty("intentKey").GetString() == original.IntentKey,
        "Non-success child never becomes typed domain success or another yield.");
    Check(status == "unadmitted" ? !observation.TryGetProperty("admission", out _) :
        observation.GetProperty("admission").GetProperty("requestId").GetString() == "original-host-rid", "Original admission identity, including honest absence, is preserved.");
}
var selected = JsonNode.Parse(createArgs)!.AsObject();
selected["goalSelection"] = JsonNode.Parse("{\"schemaVersion\":1,\"conversationId\":\"main-chat\",\"eventId\":\"event\",\"runId\":\"run\",\"sequence\":4,\"journalRevision\":9,\"visibleText\":\"Selected correction excerpt\",\"truncated\":true}");
var selectedArgs = Wire(selected.ToJsonString());
var selectedYield = await Start(PlanningFeatureContractV1.Create, selectedArgs.GetRawText());
Check(!selectedYield.Proposal.Arguments.TryGetProperty("goalSelection", out _) &&
    selectedYield.Proposal.Arguments.GetProperty("content").GetString() == "Reviewed content", "Journal selection is data only and never auto-copied into native create.");
var selectedResult = await Resume(PlanningFeatureContractV1.Create, selectedArgs, selectedYield,
    Receipt(selectedYield, "succeeded", new CerebralTaskWorkflowReceipt(new("tasks", "task", "new-plan", 1), "pending", null, null, false)));
Check(selectedResult.Data!.Value.GetProperty("goalSelection").GetProperty("truncated").GetBoolean() &&
    selectedResult.Data.Value.GetProperty("goalSelection").GetProperty("eventId").GetString() == "event", "Explicit selected-entry provenance remains bounded data in result.");
selected["goalSelection"]!["conversationId"] = "another-chat";
await RefuseStart(PlanningFeatureContractV1.Create, selected.ToJsonString(), "Selection must match trusted Main, not worker chat.");
selected["goalSelection"]!["conversationId"] = "main-chat"; selected["goalSelection"]!["journalRevision"] = 3;
await RefuseStart(PlanningFeatureContractV1.Create, selected.ToJsonString(), "Journal revision cannot precede sequence.");
selected["goalSelection"]!["journalRevision"] = 9; selected["goalSelection"]!["visibleText"] = new string('x', 4097);
await RefuseStart(PlanningFeatureContractV1.Create, selected.ToJsonString(), "Selected excerpt bound.");
try
{
    _ = await Handler(PlanningFeatureContractV1.Create).StartFeatureAsync(
        Context(PlanningFeatureContractV1.Create, Wire(createArgs.Replace("Reviewed content", "\\uD800", StringComparison.Ordinal))), default);
    throw new Exception("Invalid Unicode must throw from the unchanged canonical string decoder before yield.");
}
catch (InvalidOperationException) { checks++; }
await Reject(async () => { _ = await Resume(PlanningFeatureContractV1.Create, Wire(createArgs), createYield,
    Receipt(createYield, "failed") with { ProposalSha256 = new string('b', 64) }); }, "Divergent child identity refuses, never adopts another receipt.");
await Reject(async () => { _ = await Handler(PlanningFeatureContractV1.Create).ExecuteAsync(Context(PlanningFeatureContractV1.Create, Wire(createArgs)).Command, default); }, "No alternate direct Execute path.");
Console.WriteLine($"PASS {checks} Planning domain unit checks (synthetic host evidence; no Worker/provider/native execution).");
