using System.Globalization;
using System.Text;
using System.Text.Json;
using Cerebral.Contracts.Collaboration;

namespace Cerebral.Core;

public static partial class CortexOperationPolicy
{
    internal static void ValidateRetainedPurpose(string tool, JsonElement args, CortexTaskWorkflowPurpose purpose)
    {
        if (purpose == CortexTaskWorkflowPurpose.RetainedCopyRead)
        {
            if (tool != "cortex_read") throw new UnauthorizedAccessException("A retained-copy read cannot call another tool.");
            ProgressObject(args, ["namespace", "recordType", "recordId", "revision", "maxUtf8Bytes"]);
            var ns = Required(args, "namespace");
            if (Required(args, "recordType") != "knowledge" || !args.GetProperty("revision").TryGetInt64(out var revision) ||
                revision is not (1 or 2)) throw new ArgumentException("Retained-copy reads require exact capture1 or release2.");
            RetainedIdentifier(Required(args, "recordId"), 128);
            RetainedBudget(args);
            return;
        }
        if (purpose != CortexTaskWorkflowPurpose.RetainedCopyRelease || tool != "cortex_knowledge")
            throw new UnauthorizedAccessException("The retained-copy purpose does not admit this tool.");
        ProgressObject(args, ["namespace", "action", "recordId", "expectedRevision", "idempotencyKey", "provenance", "maxUtf8Bytes"]);
        Required(args, "namespace");
        if (Required(args, "action") != "releaseJobEvidence" ||
            args.GetProperty("expectedRevision").GetInt64() != 1)
            throw new ArgumentException("Only the one-way exact retained-copy release is admitted.");
        RetainedIdentifier(Required(args, "recordId"), 128);
        RetainedIdentifier(Required(args, "idempotencyKey"), 128);
        Provenance(args);
        RetainedBudget(args);
    }

    private static void ValidateRetainedCaptureArguments(JsonElement args)
    {
        ProgressObject(args, ["namespace", "action", "taskId", "expectedRevision", "participantTaskId",
            "attemptId", "idempotencyKey", "evidenceId", "jobEvidenceSelector", "reason", "maxUtf8Bytes"]);
        Required(args, "namespace");
        if (Required(args, "action") != "retainJobEvidence" || args.GetProperty("expectedRevision").GetInt64() < 1)
            throw new ArgumentException("Retaining evidence requires the exact current task.");
        foreach (var field in new[] { "taskId", "participantTaskId", "attemptId", "idempotencyKey", "evidenceId" })
            RetainedIdentifier(Required(args, field), 128);
        ReadRetainedSelector(args.GetProperty("jobEvidenceSelector"));
        if (args.TryGetProperty("reason", out var reason) && reason.ValueKind != JsonValueKind.Null &&
            (reason.ValueKind != JsonValueKind.String || reason.GetString()!.Length > 4096 || reason.GetString()!.Contains('\0')))
            throw new ArgumentException("The retained evidence reason is invalid.");
        RetainedBudget(args);
    }

    private static void RetainedBudget(JsonElement args)
    {
        if (!args.GetProperty("maxUtf8Bytes").TryGetInt32(out var bytes) || bytes is < 512 or > 32768)
            throw new ArgumentException("Retained evidence uses an explicit bounded response budget.");
    }

    private static void ValidateRetainedEnvelope(JsonElement envelope, JsonElement args, string originalContent)
    {
        ProgressObject(envelope, ["isError", "content", "structuredContent"]);
        if (envelope.GetProperty("isError").ValueKind != JsonValueKind.False ||
            envelope.GetProperty("content").ValueKind != JsonValueKind.Array ||
            Encoding.UTF8.GetByteCount(originalContent) > args.GetProperty("maxUtf8Bytes").GetInt32())
            throw new InvalidDataException("The retained evidence envelope is failed, ambiguous or over budget.");
    }

    private static void VerifyRetainedCapture(JsonElement envelope, JsonElement body, JsonElement args, string originalContent)
    {
        ValidateRetainedEnvelope(envelope, args, originalContent);
        ProgressObject(body, ["effectiveNamespaces", "disposition", "task", "items", "history", "nextCursor",
            "progress", "progressBaseline", "rejection", "retainedEvidence"]);
        if (body.GetProperty("items").ValueKind != JsonValueKind.Array || body.GetProperty("items").GetArrayLength() != 0 ||
            new[] { "task", "history", "nextCursor", "progress", "progressBaseline", "rejection" }
                .Any(field => RetainedPresent(body, field)))
            throw new InvalidDataException("A retained evidence receipt cannot carry a task mutation.");
        var disposition = Required(body, "disposition");
        if (disposition is "stale-revision" or "conflict")
        {
            if (RetainedPresent(body, "retainedEvidence")) throw new InvalidDataException("A refused capture cannot carry proof.");
            return;
        }
        if (disposition is not ("appended" or "idempotent" or "evidence-unavailable"))
            throw new InvalidDataException("The retained evidence disposition is unsupported.");
        var ack = ValidateRetainedEvidenceAck(body.GetProperty("retainedEvidence"), Required(args, "namespace"));
        var selector = ReadRetainedSelector(args.GetProperty("jobEvidenceSelector"));
        if (ack.EvidenceId != Required(args, "evidenceId") || ack.Selector != selector ||
            ack.Link.Task.RecordId != Required(args, "taskId") ||
            ack.Link.Task.Revision != args.GetProperty("expectedRevision").GetInt64() ||
            ack.Link.AttemptId != Required(args, "attemptId") ||
            (Required(args, "participantTaskId") != ack.Link.ParticipantTaskId &&
             Required(args, "participantTaskId") != ack.Link.CoordinatorTaskId) ||
            (disposition == "evidence-unavailable" ? ack.Record is not null || ack.Verification != "copy_unverified" || ack.Relevant : ack.Record is null))
            throw new InvalidDataException("The retained evidence receipt escaped its exact requested task, source or attempt.");
    }

    internal static CerebralJobEvidenceSelector ReadRetainedSelector(JsonElement raw)
    {
        ProgressObject(raw, ["jid", "expectedRid", "expectedSequence", "expectedSourceIncarnation"]);
        var selector = CerebralJson.Read<CerebralJobEvidenceSelector>(raw);
        RetainedIdentifier(selector.Jid, 256);
        if (selector.ExpectedRid is { } rid) RetainedIdentifier(rid, 256);
        if (selector.ExpectedSequence is { } sequence && !RetainedSequence(sequence) ||
            selector.ExpectedSourceIncarnation is { } incarnation && !RetainedIncarnation(incarnation))
            throw new InvalidDataException("The safe evidence selector is invalid.");
        return selector;
    }

    internal static CerebralRetainedEvidenceAck ValidateRetainedEvidenceAck(JsonElement raw, string ns)
    {
        ProgressObject(raw, ["verification", "record", "evidenceId", "link", "selector", "sourceStatus",
            "projectionSha256", "facts", "relevant", "readBackAtUtc", "issueCode", "relevanceScope"]);
        var linkRaw = raw.GetProperty("link");
        ProgressObject(linkRaw, ["projectId", "task", "attemptId", "participantTaskId", "coordinatorTaskId"]);
        ProgressCoordinate(linkRaw.GetProperty("task"), ns, "task", exactOne: false);
        foreach (var field in new[] { "projectId", "attemptId", "participantTaskId", "coordinatorTaskId" })
            RetainedIdentifier(Required(linkRaw, field), 128);
        ReadRetainedSelector(raw.GetProperty("selector"));
        if (RetainedPresent(raw, "record"))
        {
            var record = raw.GetProperty("record");
            ProgressCoordinate(record, ns, "knowledge", exactOne: false);
            if (record.GetProperty("revision").GetInt64() is not (1 or 2))
                throw new InvalidDataException("Safe-copy proof names only its immutable capture or one-way release revision.");
        }
        if (RetainedPresent(raw, "facts")) ValidateRetainedFacts(raw.GetProperty("facts"));
        if (RetainedPresent(raw, "readBackAtUtc")) RetainedUtc(raw.GetProperty("readBackAtUtc"));
        var ack = CerebralJson.Read<CerebralRetainedEvidenceAck>(raw);
        RetainedIdentifier(ack.EvidenceId, 128);
        if (ack.RelevanceScope is not (null or "exactRevision") ||
            ack.SourceStatus is not ("available" or "missing" or "source_unavailable" or "identity_mismatch" or
                "source_invalid" or "too_large" or "invalid_request" or "auth" or "host_stopping") ||
            ack.Record is { } coordinate && (coordinate.RecordId != ack.EvidenceId || ack.Relevant != (coordinate.Revision == 1)))
            throw new InvalidDataException("The retained copy scope or revision relevance is invalid.");
        if (ack.Verification == "copy_verified")
        {
            if (ack.Record is null || !RetainedHash(ack.ProjectionSha256) || ack.Facts is null ||
                ack.ReadBackAtUtc is null || ack.IssueCode is not null || ack.SourceStatus is not ("available" or "missing"))
                throw new InvalidDataException("Copy fidelity requires complete exact readback proof.");
            var facts = ack.Facts;
            if (facts.RequestedJid != ack.Selector.Jid ||
                ack.Selector.ExpectedSourceIncarnation is { } incarnation && incarnation != facts.SourceIncarnation ||
                (ack.SourceStatus == "missing") != (facts.SourceState == "missing") ||
                facts.SourceState != "missing" && (ack.Selector.ExpectedRid is { } rid && rid != facts.Rid ||
                    ack.Selector.ExpectedSequence is { } sequence && sequence != facts.Sequence))
                throw new InvalidDataException("The actual safe facts disagree with the requested selector.");
        }
        else if (ack.Verification != "copy_unverified" || ack.ProjectionSha256 is not null || ack.Facts is not null ||
            ack.ReadBackAtUtc is not null || string.IsNullOrWhiteSpace(ack.IssueCode) || ack.Record is null && ack.Relevant)
            throw new InvalidDataException("An unverified copy cannot manufacture fidelity proof.");
        if (ack.IssueCode is { } issue) RetainedIdentifier(issue, 128);
        return ack;
    }

    private static void ValidateRetainedFacts(JsonElement raw)
    {
        ProgressObject(raw, ["sourceKind", "sourceIncarnation", "sourceIdentityEstablishedAtUtc", "sourceProvenance",
            "sourceState", "requestedJid", "observedAtUtc", "pruned", "discarded", "detailAvailability", "rid", "sequence",
            "updatedAtUtc", "ok", "state", "partial", "outcomeUncertainty", "execution", "retry", "currentReceiptSha256",
            "originalReceiptSha256", "originalDigestProvenance", "retention", "operation", "errorCode"]);
        RetainedUtc(raw.GetProperty("sourceIdentityEstablishedAtUtc")); RetainedUtc(raw.GetProperty("observedAtUtc"));
        if (RetainedPresent(raw, "updatedAtUtc")) RetainedUtc(raw.GetProperty("updatedAtUtc"));
        var facts = CerebralJson.Read<CerebralJobEvidenceFacts>(raw);
        RetainedIdentifier(facts.RequestedJid, 256);
        if (facts.SourceKind != "ordinary_engine" || !RetainedIncarnation(facts.SourceIncarnation) ||
            facts.SourceProvenance is not ("owner_initialized" or "owner_adopted") ||
            facts.SourceState is not ("available" or "pruned" or "missing") || facts.Retention != "none")
            throw new InvalidDataException("The owner source identity or retention observation is invalid.");
        if (facts.SourceState == "missing")
        {
            if (facts.Pruned || facts.Discarded || facts.DetailAvailability != "missing" || facts.Rid is not null ||
                facts.Sequence is not null || facts.UpdatedAtUtc is not null || facts.Ok is not null || facts.State is not null ||
                facts.Partial is not null || facts.OutcomeUncertainty is not null || facts.Execution is not null ||
                facts.Retry is not null || facts.Operation is not null || facts.ErrorCode is not null ||
                facts.CurrentReceiptSha256 is not null || facts.OriginalReceiptSha256 is not null ||
                facts.OriginalDigestProvenance != "not_available")
                throw new InvalidDataException("A negative observation cannot carry an actual operation receipt.");
            return;
        }
        RetainedIdentifier(facts.Rid!, 256);
        if (!RetainedSequence(facts.Sequence) || facts.UpdatedAtUtc is null || facts.Ok is null || facts.Partial is null ||
            facts.State is not ("queued" or "running" or "done" or "failed" or "canceled" or "attention" or "recovery_required") ||
            facts.OutcomeUncertainty is not ("pending" or "declared_unknown" or "not_declared" or "unavailable_after_prune") ||
            facts.Execution is not (null or "not_dispatched" or "started" or "partial" or "unknown") ||
            facts.Retry is not (null or "safe" or "after_correction" or "reconcile_first" or "not_supported") ||
            !RetainedHash(facts.CurrentReceiptSha256) || facts.Pruned != (facts.SourceState == "pruned") ||
            facts.Discarded && !facts.Pruned || facts.DetailAvailability != (facts.Pruned ? "not_retained" : "not_exported") ||
            (facts.OriginalReceiptSha256 is null ? facts.OriginalDigestProvenance != "not_available" :
                !facts.Pruned || !RetainedHash(facts.OriginalReceiptSha256) || facts.OriginalDigestProvenance != "stored_preprune_marker"))
            throw new InvalidDataException("Safe receipt facts contain invalid or contradictory observations.");
        foreach (var label in new[] { facts.Operation, facts.ErrorCode })
            if (label is not null && (label.Length is < 1 or > 128 || label.Any(c => !(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_'))))
                throw new InvalidDataException("The safe operation/error label is invalid.");
    }

    internal static CerebralRetainedEvidenceRelease ValidateRetainedRelease(JsonElement raw, string ns)
    {
        ProgressObject(raw, ["capture", "released", "relevant", "release"]);
        ProgressCoordinate(raw.GetProperty("capture"), ns, "knowledge", exactOne: true);
        ProgressCoordinate(raw.GetProperty("released"), ns, "knowledge", exactOne: false);
        var value = CerebralJson.Read<CerebralRetainedEvidenceRelease>(raw);
        if (value.Relevant || value.Released.Revision != 2 || value.Capture.RecordId != value.Released.RecordId)
            throw new InvalidDataException("The relevance release is not the exact one-way transition.");
        ProgressObject(value.Release, ["source", "actor", "sourceId", "evidence", "capturedAtUtc", "verifiedSource"]);
        if (Required(value.Release, "source") is not ("user" or "agent" or "imported" or "system"))
            throw new InvalidDataException("The release provenance category is invalid.");
        RetainedIdentifier(Required(value.Release, "actor"), 256);
        RetainedUtc(value.Release.GetProperty("capturedAtUtc"));
        if (Encoding.UTF8.GetByteCount(value.Release.GetRawText()) > 16384)
            throw new InvalidDataException("The release provenance exceeds its bound.");
        return value;
    }

    private static void VerifyRetainedRelease(JsonElement body, JsonElement args)
    {
        ProgressObject(body, ["effectiveNamespaces", "disposition", "record", "analysis", "retainedEvidenceRelease"]);
        if (RetainedPresent(body, "analysis")) throw new InvalidDataException("A release cannot return knowledge analysis.");
        var record = body.GetProperty("record");
        if (record.ValueKind != JsonValueKind.Object ||
            record.EnumerateObject().Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() != record.EnumerateObject().Count())
            throw new InvalidDataException("The exact release record projection has ambiguous fields.");
        var value = ValidateRetainedRelease(body.GetProperty("retainedEvidenceRelease"), Required(args, "namespace"));
        if (value.Capture.RecordId != Required(args, "recordId") || args.GetProperty("expectedRevision").GetInt64() != 1 ||
            body.GetProperty("record").GetProperty("revision").GetInt64() != value.Released.Revision)
            throw new InvalidDataException("The release receipt did not match its exact requested capture.");
    }


    internal static CerebralRetainedEvidenceAck ValidateRetainedRead(JsonElement body, JsonElement args)
    {
        ProgressObject(body, ["effectiveNamespaces", "recordType", "recordId", "revision", "record", "retainedEvidence"]);
        var ns = Required(args, "namespace");
        if (body.GetProperty("effectiveNamespaces").ValueKind != JsonValueKind.Array ||
            body.GetProperty("effectiveNamespaces").GetArrayLength() != 1 ||
            body.GetProperty("effectiveNamespaces")[0].GetString() != ns ||
            Required(body, "recordType") != "knowledge" || Required(body, "recordId") != Required(args, "recordId") ||
            body.GetProperty("revision").GetInt64() != args.GetProperty("revision").GetInt64())
            throw new InvalidDataException("The retained-copy exact-read envelope changed.");
        var record = body.GetProperty("record");
        if (record.ValueKind != JsonValueKind.Object ||
            record.EnumerateObject().Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() != record.EnumerateObject().Count() ||
            Required(record, "namespace") != ns || Required(record, "recordId") != Required(args, "recordId") ||
            record.GetProperty("revision").GetInt64() != args.GetProperty("revision").GetInt64())
            throw new InvalidDataException("The retained copy did not return the exact immutable record.");
        var ack = ValidateRetainedEvidenceAck(body.GetProperty("retainedEvidence"), ns);
        if (ack.Record is not { } coordinate || coordinate.RecordId != Required(args, "recordId") ||
            coordinate.Revision != args.GetProperty("revision").GetInt64() || ack.RelevanceScope != "exactRevision")
            throw new InvalidDataException("The pure copy acknowledgment differs from its exact revision.");
        return ack;
    }

    private static bool RetainedPresent(JsonElement value, string name) =>
        value.TryGetProperty(name, out var field) && field.ValueKind != JsonValueKind.Null;
    private static void RetainedIdentifier(string? value, int maximum)
    {
        if (value is null || value.Length < 1 || value.Length > maximum ||
            value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-' or ':')))
            throw new InvalidDataException("The retained evidence identifier is invalid.");
    }
    private static bool RetainedHash(string? value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool RetainedIncarnation(string? value) => value is { Length: 32 } &&
        value.Any(c => c != '0') && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool RetainedSequence(string? value) => value is { Length: > 0 and <= 19 } &&
        value[0] != '0' && value.All(char.IsAsciiDigit) &&
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0;
    private static void RetainedUtc(JsonElement value)
    {
        var text = value.GetString();
        if (!value.TryGetDateTimeOffset(out var at) || at == default || at.Offset != TimeSpan.Zero ||
            text is null || !(text.EndsWith('Z') || text.EndsWith("+00:00", StringComparison.Ordinal)))
            throw new InvalidDataException("Retained evidence timestamps must name normalized UTC.");
    }
}
