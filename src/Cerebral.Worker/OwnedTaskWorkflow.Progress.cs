using System.Text.Json;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;

namespace Cerebral.Worker;

internal sealed partial class OwnedTaskWorkflow
{
    private static readonly string[] ProgressKinds = ["plan", "section", "task"];
    private static readonly string[] ProgressStates = ["pending", "active", "pendingReview", "changesRequested", "recovery", "accepted"];

    private async Task<CerebralTaskView> ReadProgressPlanAsync(WorkflowRun source,
        CerebralTaskCoordinate plan, CancellationToken token)
    {
        if (Coordinator(source.Id).Id != source.Id) throw new UnauthorizedAccessException("Progress belongs to the actual owned Coordinator.");
        ValidateCoordinate(plan);
        var view = await FullAsync(source, plan, token, requireManaged: true).ConfigureAwait(false);
        RequireProject(source, view);
        if (view.Kind != "plan" || view.PlanTaskId != plan.RecordId)
            throw new ArgumentException("Select the exact managed plan, not a task preview, subtree or legacy record.");
        return view;
    }

    private static object ProgressSelection(WorkflowRun source, CerebralTaskCoordinate plan) =>
        new { projectId = source.Submission.ProjectId, plan };

    internal async Task<CerebralTaskProgressResult> ReadProgressAsync(CerebralTaskProgressReadRequest request,
        CancellationToken token)
    {
        var source = Coordinator(request.CoordinatorRunId);
        if (source.Id != request.CoordinatorRunId) throw new UnauthorizedAccessException("Worker progress reads cannot borrow a Coordinator.");
        if (request.Limit is < 1 or > 32 || (request.AfterTaskId is null) != (request.SnapshotCursor is null) ||
            request.AfterTaskId is { Length: > 128 } || request.SnapshotCursor is { Length: > 256 })
            throw new ArgumentException("Use one bounded page and preserve the exact continuation pair.");
        await RequireProgressProviderAsync(source, token).ConfigureAwait(false);
        await ReadProgressPlanAsync(source, request.Plan, token).ConfigureAwait(false);
        var actualLimit = AcceptedTaskPageLimit(source, request.Limit);
        CortexOperationPolicy.ProgressCoordinate(CerebralJson.Element(request.Baseline), request.Plan.Namespace, "knowledge", exactOne: true);
        var saved = request.CheckpointRequestId is null ? null :
            RequireCaptureReference(source, request.Plan, request.CheckpointRequestId, request.Baseline);
        var arguments = new Dictionary<string, object?>
        {
            ["namespace"] = request.Plan.Namespace, ["action"] = "progressSince",
            ["selection"] = ProgressSelection(source, request.Plan), ["baseline"] = request.Baseline,
            ["limit"] = actualLimit, ["maxUtf8Bytes"] = 64 * 1024
        };
        if (request.AfterTaskId is not null)
        { arguments["afterTaskId"] = request.AfterTaskId; arguments["snapshotCursor"] = request.SnapshotCursor; }
        var body = await CallAsync(source, "cortex_task", arguments, token).ConfigureAwait(false);
        ValidateProgressResultRoot(body, request.Plan.Namespace);
        var disposition = body.GetProperty("disposition").GetString()!;
        if (disposition is "stale-revision" or "conflict")
        {
            if (Present(body, "progress") || Present(body, "progressBaseline") || Present(body, "nextCursor"))
                throw new InvalidDataException("A stale comparison cannot carry counts, progress or a cursor.");
            return new(source.Id, request.Plan, disposition, null, false, null, null, null, false, false, null, [], [], null, actualLimit);
        }
        if (disposition is not ("progress" or "progress-unavailable") || Present(body, "progressBaseline"))
            throw new InvalidDataException("The task provider returned no valid progress comparison.");
        var report = body.GetProperty("progress");
        CortexOperationPolicy.ProgressObject(report, ["baseline", "currentSnapshotRevisionCount", "snapshotCursor", "complete", "missing", "summary", "items"]);
        var rawBaseline = report.GetProperty("baseline");
        CortexOperationPolicy.ValidateProgressBaseline(rawBaseline, CerebralJson.Element(ProgressSelection(source, request.Plan)),
            request.Plan.Namespace, exactAnchor: false, source.Submission.ConversationId);
        var baseline = CerebralJson.Read<CerebralTaskProgressBaseline>(rawBaseline);
        if (baseline.Record != request.Baseline || saved is not null &&
            !JsonElement.DeepEquals(CerebralJson.Element(saved), CerebralJson.Element(baseline)))
            throw new InvalidDataException("The comparison did not preserve the exact requested and selected saved checkpoint.");
        if (!report.GetProperty("currentSnapshotRevisionCount").TryGetInt64(out var current) || current < baseline.SnapshotRevisionCount)
            throw new InvalidDataException("The comparison snapshot counter is invalid.");
        var cursor = report.GetProperty("snapshotCursor").GetString();
        if (string.IsNullOrWhiteSpace(cursor) || cursor.Length > 256 ||
            request.SnapshotCursor is not null && cursor != request.SnapshotCursor)
            throw new InvalidDataException("The comparison page lost its exact snapshot cursor.");
        var rawMissing = report.GetProperty("missing");
        if (rawMissing.ValueKind != JsonValueKind.Array || rawMissing.GetArrayLength() > 512)
            throw new InvalidDataException("Missing-reference diagnostics exceed their bound.");
        var missing = rawMissing.EnumerateArray().Select(value =>
        {
            var type = value.GetProperty("recordType").GetString();
            if (type is not ("task" or "knowledge"))
                throw new InvalidDataException("Progress missing diagnostics name only exact task or retained capture metadata.");
            CortexOperationPolicy.ProgressCoordinate(value, request.Plan.Namespace, type, exactOne: type == "knowledge");
            return CerebralJson.Read<CerebralTaskCoordinate>(value);
        }).ToArray();
        if (missing.Distinct().Count() != missing.Length) throw new InvalidDataException("Missing references are duplicated.");
        var rawItems = report.GetProperty("items");
        if (rawItems.ValueKind != JsonValueKind.Array || rawItems.GetArrayLength() > actualLimit)
            throw new InvalidDataException("The progress page exceeds its admitted bound.");
        var complete = report.GetProperty("complete").GetBoolean();
        var next = Optional(body, "nextCursor");
        if (disposition == "progress-unavailable")
        {
            if (complete || missing.Length == 0 || Present(report, "summary") || rawItems.GetArrayLength() != 0 || next is not null)
                throw new InvalidDataException("Unavailable historical progress cannot carry counts or a page.");
            return new(source.Id, request.Plan, disposition, baseline, true, current, cursor, false, false, false, null, [], missing, null, actualLimit);
        }
        if (!complete || missing.Length != 0 || !Present(report, "summary"))
            throw new InvalidDataException("Successful comparison requires complete reconstructed snapshots.");
        var summary = ReadProgressSummary(report.GetProperty("summary"));
        var items = new List<CerebralTaskProgressItem>(actualLimit);
        var previous = request.AfterTaskId;
        foreach (var value in rawItems.EnumerateArray())
        {
            var item = ReadProgressItem(value, request.Plan.Namespace);
            if (previous is not null && string.CompareOrdinal(previous, item.TaskId) >= 0)
                throw new InvalidDataException("Progress rows are duplicated, out of order or behind the page cursor.");
            previous = item.TaskId; items.Add(item);
        }
        if (next is not null && (items.Count == 0 || next != items[^1].TaskId))
            throw new InvalidDataException("The next cursor must be the returned last task ID.");
        return new(source.Id, request.Plan, disposition, baseline, true, current, cursor, true, true,
            next is null, summary, items, [], next, actualLimit);
    }

    private static bool Present(JsonElement value, string name) =>
        value.TryGetProperty(name, out var field) && field.ValueKind != JsonValueKind.Null;

    private static void ValidateProgressResultRoot(JsonElement body, string ns)
    {
        CortexOperationPolicy.ProgressObject(body, ["effectiveNamespaces", "disposition", "task", "items", "history",
            "nextCursor", "progressBaseline", "progress", "rejection"]);
        var spaces = body.GetProperty("effectiveNamespaces");
        if (spaces.ValueKind != JsonValueKind.Array || spaces.GetArrayLength() != 1 || spaces[0].GetString() != ns ||
            body.GetProperty("items") is not { ValueKind: JsonValueKind.Array } items || items.GetArrayLength() != 0 ||
            new[] { "task", "history", "rejection" }.Any(name => Present(body, name)))
            throw new InvalidDataException("The progress reply escaped its namespace or carried another task payload.");
    }

    private static CerebralTaskProgressSummary ReadProgressSummary(JsonElement value)
    {
        CortexOperationPolicy.ProgressObject(value, ["before", "current", "added", "revisionChanged", "newlyAccepted",
            "beforeRequired", "currentRequired"]);
        CerebralTaskProgressGroup[] Groups(string name)
        {
            var array = value.GetProperty(name);
            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 18)
                throw new InvalidDataException("Recorded groups exceed their bounded kind/state set.");
            var groups = array.EnumerateArray().Select(group =>
            {
                CortexOperationPolicy.ProgressObject(group, ["kind", "state", "count", "effectiveAccepted"]);
                var parsed = CerebralJson.Read<CerebralTaskProgressGroup>(group);
                if (!ProgressKinds.Contains(parsed.Kind, StringComparer.Ordinal) || !ProgressStates.Contains(parsed.State, StringComparer.Ordinal) ||
                    parsed.Count is < 1 or > 512 || parsed.EffectiveAccepted < 0 || parsed.EffectiveAccepted > parsed.Count ||
                    parsed.State != "accepted" && parsed.EffectiveAccepted != 0)
                    throw new InvalidDataException("Recorded progress group is invalid.");
                return parsed;
            }).ToArray();
            if (groups.Select(group => (group.Kind, group.State)).Distinct().Count() != groups.Length || groups.Sum(group => group.Count) is < 1 or > 512)
                throw new InvalidDataException("Recorded progress groups are duplicated or unbounded.");
            return groups;
        }
        var before = Groups("before"); var current = Groups("current");
        CerebralTaskProgressRequiredCounts? RequiredCounts(string name, IReadOnlyList<CerebralTaskProgressGroup> groups)
        {
            if (!Present(value, name)) return null;
            var raw = value.GetProperty(name);
            CortexOperationPolicy.ProgressObject(raw, ["workTasks", "acceptedWorkTasks", "sections", "acceptedSections", "planAccepted"]);
            var counts = CerebralJson.Read<CerebralTaskProgressRequiredCounts>(raw);
            if (counts.WorkTasks < 0 || counts.AcceptedWorkTasks < 0 || counts.AcceptedWorkTasks > counts.WorkTasks ||
                counts.Sections < 0 || counts.AcceptedSections < 0 || counts.AcceptedSections > counts.Sections ||
                counts.WorkTasks > groups.Where(group => group.Kind == "task").Sum(group => group.Count) ||
                counts.AcceptedWorkTasks > groups.Where(group => group.Kind == "task").Sum(group => group.EffectiveAccepted) ||
                counts.Sections > groups.Where(group => group.Kind == "section").Sum(group => group.Count) ||
                counts.AcceptedSections > groups.Where(group => group.Kind == "section").Sum(group => group.EffectiveAccepted) ||
                counts.PlanAccepted && !groups.Any(group => group.Kind == "plan" && group.State == "accepted" && group.EffectiveAccepted > 0))
                throw new InvalidDataException("Required progress counts are inconsistent with the authoritative recorded groups.");
            return counts;
        }
        var beforeRequired = RequiredCounts("beforeRequired", before);
        var currentRequired = RequiredCounts("currentRequired", current);
        if ((beforeRequired is null) != (currentRequired is null)) throw new InvalidDataException("Required progress support is partial.");
        var added = value.GetProperty("added").GetInt32();
        var changed = value.GetProperty("revisionChanged").GetInt32();
        var accepted = value.GetProperty("newlyAccepted").GetInt32();
        if (added < 0 || added > current.Sum(group => group.Count) || changed < 0 ||
            changed > Math.Min(before.Sum(group => group.Count), current.Sum(group => group.Count)) ||
            accepted < 0 || accepted > current.Sum(group => group.EffectiveAccepted))
            throw new InvalidDataException("Progress delta counts exceed their bounded snapshots.");
        return new(before, current, added, changed, accepted, beforeRequired, currentRequired);
    }

    private static CerebralTaskProgressItem ReadProgressItem(JsonElement value, string ns)
    {
        CortexOperationPolicy.ProgressObject(value, ["taskId", "baseline", "current", "baselineState", "currentState",
            "baselineEffectiveAccepted", "currentEffectiveAccepted", "changed", "newlyAccepted"]);
        foreach (var name in new[] { "baseline", "current" })
            if (Present(value, name)) CortexOperationPolicy.ProgressCoordinate(value.GetProperty(name), ns, "task", exactOne: false);
        var item = CerebralJson.Read<CerebralTaskProgressItem>(value);
        if (string.IsNullOrWhiteSpace(item.TaskId) || item.TaskId.Length > 128 || item.TaskId.Any(char.IsControl) ||
            item.Baseline is null && item.Current is null)
            throw new InvalidDataException("A progress item lacks its exact task identity.");
        void Side(CerebralTaskCoordinate? coordinate, string? recorded, bool effective)
        {
            if (coordinate is null)
            { if (recorded is not null || effective) throw new InvalidDataException("An absent side cannot claim state or acceptance."); return; }
            CortexOperationPolicy.ProgressCoordinate(CerebralJson.Element(coordinate), ns, "task", exactOne: false);
            if (coordinate.RecordId != item.TaskId || recorded is null || !ProgressStates.Contains(recorded, StringComparer.Ordinal) ||
                effective && recorded != "accepted")
                throw new InvalidDataException("A progress side escaped its exact task or recorded state.");
        }
        Side(item.Baseline, item.BaselineState, item.BaselineEffectiveAccepted);
        Side(item.Current, item.CurrentState, item.CurrentEffectiveAccepted);
        if (item.Baseline is not null && item.Current is not null &&
            (item.Current.Revision < item.Baseline.Revision ||
                item.Current == item.Baseline && item.CurrentState != item.BaselineState))
            throw new InvalidDataException("One immutable task revision cannot move backwards or carry different recorded states.");
        if (item.Changed != (item.Baseline != item.Current || item.BaselineEffectiveAccepted != item.CurrentEffectiveAccepted) ||
            item.NewlyAccepted && (!item.Changed || !item.CurrentEffectiveAccepted))
            throw new InvalidDataException("Progress item change flags are inconsistent.");
        return item;
    }
}
