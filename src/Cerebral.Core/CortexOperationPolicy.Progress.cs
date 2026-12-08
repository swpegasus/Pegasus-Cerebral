using System.Globalization;
using System.Text.Json;

namespace Cerebral.Core;

public static partial class CortexOperationPolicy
{
    /// <summary>Progress stays on the exact host-issued task scope; no knowledge scope is added.</summary>
    public static void ValidateWorkflowProgress(string tool, JsonElement arguments, ToolExecutionContext context)
    {
        if (tool.Split('.').Last() != "cortex_task")
            throw new UnauthorizedAccessException("Progress uses only the owned task operation.");
        (context.TaskWorkflowAuthority ?? throw new UnauthorizedAccessException("A host workflow scope is required."))
            .Require("cortex_task", arguments, context);
        var action = Choice(arguments, "action", "captureCheckpoint", "progressSince");
        ValidateProgressArguments(arguments, capture: action == "captureCheckpoint");
    }

    private static void ValidateProgressArguments(JsonElement arguments, bool capture)
    {
        ProgressObject(arguments, capture
            ? ["namespace", "action", "selection", "participantTaskId", "checkpoint", "idempotencyKey", "maxUtf8Bytes"]
            : ["namespace", "action", "selection", "baseline", "limit", "maxUtf8Bytes", "afterTaskId", "snapshotCursor"]);
        var ns = ProgressText(arguments, "namespace", 256);
        var selection = arguments.GetProperty("selection");
        ProgressObject(selection, ["projectId", "plan"]);
        ProgressText(selection, "projectId", 128);
        ProgressCoordinate(selection.GetProperty("plan"), ns, "task", exactOne: false);
        if (!arguments.TryGetProperty("maxUtf8Bytes", out var budget) || !budget.TryGetInt32(out var maximum) ||
            maximum is < 512 or > 64 * 1024)
            throw new ArgumentException("Progress requires an explicit bounded response budget.");
        if (capture)
        {
            ProgressText(arguments, "participantTaskId", 128);
            ProgressText(arguments, "idempotencyKey", 256);
            var checkpoint = arguments.GetProperty("checkpoint");
            ProgressObject(checkpoint, ["kind", "label", "note"]);
            Choice(checkpoint, "kind", "checkpoint", "publication");
            ProgressText(checkpoint, "label", 256);
            if (checkpoint.TryGetProperty("note", out var note) && note.ValueKind != JsonValueKind.Null &&
                (note.ValueKind != JsonValueKind.String || note.GetString()!.Length > 2048 || note.GetString()!.Contains('\0')))
                throw new ArgumentException("Checkpoint note exceeds its metadata bound.");
        }
        else
        {
            ProgressCoordinate(arguments.GetProperty("baseline"), ns, "knowledge", exactOne: true);
            if (!arguments.TryGetProperty("limit", out var limit) || !limit.TryGetInt32(out var count) || count is < 1 or > 32)
                throw new ArgumentException("Progress requires an explicit page limit from one to 32.");
            var hasAfter = arguments.TryGetProperty("afterTaskId", out var after) && after.ValueKind != JsonValueKind.Null;
            var hasSnapshot = arguments.TryGetProperty("snapshotCursor", out var snapshot) && snapshot.ValueKind != JsonValueKind.Null;
            if (hasAfter != hasSnapshot)
                throw new ArgumentException("Progress continuation requires both the exact snapshot cursor and last task ID.");
            if (hasAfter) { ProgressText(arguments, "afterTaskId", 128); ProgressText(arguments, "snapshotCursor", 256); }
        }
    }

    private static void VerifyProgressCapture(JsonElement receipt, JsonElement arguments, string ns)
    {
        ValidateProgressArguments(arguments, capture: true);
        ProgressObject(receipt, ["effectiveNamespaces", "disposition", "task", "items", "history",
            "nextCursor", "progressBaseline", "progress", "rejection"]);
        if (receipt.GetProperty("items") is not { ValueKind: JsonValueKind.Array } items || items.GetArrayLength() != 0 ||
            new[] { "task", "history", "nextCursor", "progress", "rejection" }
                .Any(name => receipt.TryGetProperty(name, out var value) && value.ValueKind != JsonValueKind.Null))
            throw new InvalidDataException("Capture cannot return task, page, review, progress or rejection payloads.");
        ValidateProgressBaseline(receipt.GetProperty("progressBaseline"), arguments.GetProperty("selection"), ns,
            exactAnchor: true, Required(arguments, "participantTaskId"), arguments.GetProperty("checkpoint"));
    }

    // Shared passive receipt validation, used by the host before mapping a comparison.
    // A successful comparison validates the marker inside Cortex; it does not load its manifest here.
    internal static void ValidateProgressBaseline(JsonElement receipt, JsonElement selection, string ns,
        bool exactAnchor, string coordinator, JsonElement? checkpoint = null)
    {
        ProgressObject(receipt, ["record", "schema", "projectId", "anchorPlan", "coordinatorTaskId", "kind",
            "label", "capturedAtUtc", "snapshotRevisionCount", "taskCount", "manifestSha256"]);
        ProgressCoordinate(receipt.GetProperty("record"), ns, "knowledge", exactOne: true);
        ProgressCoordinate(receipt.GetProperty("anchorPlan"), ns, "task", exactOne: false);
        var expectedPlan = selection.GetProperty("plan");
        var anchor = receipt.GetProperty("anchorPlan");
        if (Required(receipt, "schema") != "cortex.progress-baseline/1" ||
            Required(receipt, "projectId") != Required(selection, "projectId") ||
            Required(anchor, "recordId") != Required(expectedPlan, "recordId") ||
            exactAnchor && !JsonElement.DeepEquals(anchor, expectedPlan) ||
            Required(receipt, "coordinatorTaskId") != coordinator)
            throw new InvalidDataException("The progress baseline escaped its exact marker, plan, project or Coordinator.");
        Choice(receipt, "kind", "checkpoint", "publication");
        ProgressText(receipt, "label", 256);
        if (checkpoint is { } expected &&
            (Required(receipt, "kind") != Required(expected, "kind") || Required(receipt, "label") != Required(expected, "label")))
            throw new InvalidDataException("The captured baseline did not preserve its requested kind and label.");
        var captured = Required(receipt, "capturedAtUtc");
        if (!(captured.EndsWith("Z", StringComparison.Ordinal) || captured.EndsWith("+00:00", StringComparison.Ordinal)) ||
            !DateTimeOffset.TryParse(captured, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time) || time == default || time.Offset != TimeSpan.Zero ||
            !receipt.GetProperty("snapshotRevisionCount").TryGetInt64(out var revisionCount) || revisionCount < 1 ||
            !receipt.GetProperty("taskCount").TryGetInt32(out var taskCount) || taskCount is < 1 or > 512)
            throw new InvalidDataException("The progress baseline time, snapshot or count is invalid.");
        var digest = Required(receipt, "manifestSha256");
        if (digest.Length != 64 || digest.Any(character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw new InvalidDataException("The progress manifest digest is invalid.");
    }

    internal static void ProgressCoordinate(JsonElement value, string ns, string kind, bool exactOne)
    {
        ProgressObject(value, ["namespace", "recordType", "recordId", "revision"]);
        if (ProgressText(value, "namespace", 256) != ns || Required(value, "recordType") != kind ||
            !value.GetProperty("revision").TryGetInt64(out var revision) || revision < 1 || exactOne && revision != 1)
            throw new ArgumentException("Progress requires an exact positive coordinate in its owned namespace.");
        var id = ProgressText(value, "recordId", 128);
        if (id != id.Trim() || id.Any(char.IsControl)) throw new ArgumentException("Progress record identity is invalid.");
    }

    internal static void ProgressObject(JsonElement value, IReadOnlyList<string> allowed)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new ArgumentException("Progress requires one bounded object.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
                throw new ArgumentException("Unknown or duplicate progress fields are refused.");
    }

    private static string ProgressText(JsonElement value, string name, int maximum)
    {
        var text = Required(value, name);
        if (text.Length > maximum || text.Contains('\0')) throw new ArgumentException("Progress text exceeds its bound.");
        return text;
    }
}
