using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Cerebral.Core;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;
using Microsoft.Data.Sqlite;

namespace Cerebral.Worker;

/// <summary>Parsed supplied bytes, not proof of protected enrollment, a current head, or disk identity.</summary>
internal sealed record PassiveRetainedGenerationHead(long Revision, string? PredecessorHeadDocumentSha256,
    string RetainedGraphManifestSha256, WorkflowAdmissionSnapshot Snapshot);

internal static class RetainedGenerationHeadDecoder
{
    internal const int MaximumDocumentBytes = 16 * 1024 * 1024;
    private static readonly string[] HeaderFields =
    [
        "schemaVersion", "revision", "predecessorHeadDocumentSha256", "bindingId", "ownerSid",
        "workerExecutable", "dataDirectory", "transitionId", "headPath", "epoch",
        "dataIdentitySha256", "requiredHeadSha256", "databaseSelectionSha256", "markerFormat",
        "resourceFormat", "retainedGraphManifestSha256", "snapshotSha256", "runs", "resources", "baselines"
    ];

    internal static PassiveRetainedGenerationHead Decode(ReadOnlySpan<byte> completeRawHead,
        InstalledUserWorkerGenerationCarrier carrier, RetainedGenerationFenceLocator notice)
    {
        ArgumentNullException.ThrowIfNull(carrier);
        ArgumentNullException.ThrowIfNull(notice);
        // The caller supplies bytes and metadata; neither is an acquisition or protected-origin attestation.
        if (completeRawHead.Length is < 2 or > MaximumDocumentBytes) throw Refuse("document-size");
        var ownedHead = completeRawHead.ToArray();
        carrier.Validate(); notice.Validate();
        if (!carrier.Matches(notice)) throw Refuse("notice-carrier-mismatch");
        if (Convert.ToHexStringLower(SHA256.HashData(ownedHead)) != carrier.HeadDocumentSha256)
            throw Refuse("raw-document-digest");

        try
        {
            using var document = JsonDocument.Parse(ownedHead,
                new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            try { InstalledWorkerBinding.RejectDuplicateProperties(root); }
            catch (InvalidDataException) { throw Refuse("duplicate-field"); }
            RequireFields(root, HeaderFields);
            if (Integer(root.GetProperty("schemaVersion"), "schema-version") != 1 ||
                Integer(root.GetProperty("markerFormat"), "marker-format") != 1 ||
                Integer(root.GetProperty("resourceFormat"), "resource-format") != 1)
                throw Refuse("unsupported-format");
            var revision = PositiveInteger(root.GetProperty("revision"), "revision");
            var predecessor = root.GetProperty("predecessorHeadDocumentSha256");
            var predecessorHash = predecessor.ValueKind == JsonValueKind.Null ? null : Hash(predecessor, "predecessor");
            RequireEqual(root, "bindingId", carrier.BindingId);
            RequireEqual(root, "ownerSid", carrier.OwnerSid);
            RequireEqual(root, "workerExecutable", carrier.WorkerExecutable);
            RequireEqual(root, "dataDirectory", carrier.DataDirectory);
            RequireEqual(root, "transitionId", carrier.TransitionId);
            RequireEqual(root, "headPath", carrier.HeadPath);
            if (PositiveInteger(root.GetProperty("epoch"), "epoch") != carrier.Epoch)
                throw Refuse("carrier-epoch-mismatch");
            RequireEqual(root, "dataIdentitySha256", carrier.DataIdentitySha256);
            RequireEqual(root, "requiredHeadSha256", carrier.RequiredHeadSha256);
            RequireEqual(root, "databaseSelectionSha256", carrier.DatabaseSelectionSha256);
            RequireEqual(root, "snapshotSha256", carrier.SnapshotSha256);
            var graph = Hash(root.GetProperty("retainedGraphManifestSha256"), "graph-commitment");

            var binding = new WorkflowAdmissionBinding(carrier.DataIdentitySha256, carrier.Epoch,
                carrier.RequiredHeadSha256);
            var runs = ReadRuns(root.GetProperty("runs"));
            var resources = ReadResources(root.GetProperty("resources"));
            var baselines = ReadBaselines(root.GetProperty("baselines"), resources);
            WorkflowAdmissionSnapshot snapshot;
            try { snapshot = WorkflowAdmissionSnapshot.CreateWithSlots(binding, runs, resources, baselines); }
            catch (Exception error) when (error is ArgumentException or InvalidDataException)
            { throw Refuse("engine-selection"); }
            if (snapshot.MarkerFormat != carrier.MarkerFormat || snapshot.ResourceFormat != carrier.ResourceFormat ||
                snapshot.SnapshotSha256 != carrier.SnapshotSha256)
                throw Refuse("engine-snapshot-mismatch");
            return new(revision, predecessorHash, graph, snapshot);
        }
        catch (JsonException) { throw Refuse("json-shape"); }
    }

    /// <summary>One Engine validation on a caller-owned, already-open ordinary read-only/deferred pair.</summary>
    internal static WorkflowAdmissionSnapshot CompareBorrowedReadOnly(PassiveRetainedGenerationHead head,
        SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(head);
        try { return WorkflowStore.ValidateAdmissionSnapshotReadOnly(connection, transaction, head.Snapshot, cancellationToken); }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or KeyNotFoundException or
            WorkflowAdmissionDeniedException or SqliteException or IOException)
        { throw Refuse("engine-read-comparison"); }
    }

    private static WorkflowRunAdmissionAnchor[] ReadRuns(JsonElement value)
    {
        RequireArray(value, "runs");
        var result = new WorkflowRunAdmissionAnchor[value.GetArrayLength()];
        var index = 0;
        foreach (var item in value.EnumerateArray())
        {
            RequireFields(item, ["runId", "conversationId", "acceptedSubmissionSha256"]);
            result[index++] = new(Identifier(item.GetProperty("runId"), "run-id"),
                Identifier(item.GetProperty("conversationId"), "conversation-id"),
                Hash(item.GetProperty("acceptedSubmissionSha256"), "submission-digest"));
        }
        return result;
    }

    private static WorkflowAddressedResourceAnchor[] ReadResources(JsonElement value)
    {
        RequireArray(value, "resources");
        var result = new WorkflowAddressedResourceAnchor[value.GetArrayLength()];
        var index = 0;
        foreach (var item in value.EnumerateArray())
        {
            RequireFields(item, ["address", "bodySha256", "addressSha256"]);
            var address = item.GetProperty("address");
            RequireFields(address, ["representation", "binding", "conversationId", "kind", "resourceId"]);
            var representation = Integer(address.GetProperty("representation"), "resource-representation");
            var kind = Integer(address.GetProperty("kind"), "resource-kind");
            if (representation > int.MaxValue || kind > int.MaxValue) throw Refuse("resource-enum-range");
            var nested = address.GetProperty("binding");
            WorkflowAdmissionBinding? resourceBinding = null;
            if (nested.ValueKind != JsonValueKind.Null)
            {
                RequireFields(nested, ["dataIdentitySha256", "epoch", "requiredHeadSha256"]);
                resourceBinding = new(Hash(nested.GetProperty("dataIdentitySha256"), "resource-data-digest"),
                    PositiveInteger(nested.GetProperty("epoch"), "resource-epoch"),
                    Hash(nested.GetProperty("requiredHeadSha256"), "resource-head-digest"));
            }
            result[index++] = new(new((WorkflowResourceRepresentation)representation, resourceBinding,
                    Identifier(address.GetProperty("conversationId"), "resource-conversation"),
                    (WorkflowRetainedResourceKind)kind,
                    Identifier(address.GetProperty("resourceId"), "resource-id")),
                Hash(item.GetProperty("bodySha256"), "resource-body-digest"),
                Hash(item.GetProperty("addressSha256"), "resource-address-digest"));
        }
        return result;
    }

    private static WorkflowResourceBaseline[] ReadBaselines(JsonElement value,
        WorkflowAddressedResourceAnchor[] resources)
    {
        RequireArray(value, "baselines");
        var byDigest = new Dictionary<string, WorkflowAddressedResourceAnchor>(StringComparer.Ordinal);
        foreach (var resource in resources)
            if (!byDigest.TryAdd(resource.AddressSha256, resource)) throw Refuse("ambiguous-resource-digest");
        var used = new HashSet<string>(StringComparer.Ordinal);
        var result = new WorkflowResourceBaseline[value.GetArrayLength()];
        var index = 0;
        foreach (var item in value.EnumerateArray())
        {
            var digest = Hash(item, "baseline-address-digest");
            if (!used.Add(digest) || !byDigest.TryGetValue(digest, out var resource))
                throw Refuse("baseline-address-mismatch");
            result[index++] = new(resource);
        }
        return result;
    }

    private static void RequireFields(JsonElement value, string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Refuse("object-shape");
        var count = 0;
        foreach (var property in value.EnumerateObject())
        {
            count++;
            if (!names.Contains(property.Name, StringComparer.Ordinal)) throw Refuse("field-set");
        }
        if (count != names.Length) throw Refuse("field-set");
    }

    private static void RequireArray(JsonElement value, string label)
    {
        if (value.ValueKind != JsonValueKind.Array) throw Refuse(label + "-shape");
        if (value.GetArrayLength() > WorkflowAdmissionSnapshot.MaximumAnchors) throw Refuse(label + "-bound");
    }

    private static void RequireEqual(JsonElement value, string field, string expected)
    {
        if (Text(value.GetProperty(field), field) != expected) throw Refuse(field + "-mismatch");
    }

    private static string Text(JsonElement value, string label) => value.ValueKind == JsonValueKind.String ?
        value.GetString() ?? throw Refuse(label + "-null") : throw Refuse(label + "-type");

    private static string Identifier(JsonElement value, string label)
    {
        var text = Text(value, label);
        if (string.IsNullOrWhiteSpace(text) || text.Length > 256 || text.Any(char.IsControl)) throw Refuse(label + "-shape");
        return text;
    }

    private static string Hash(JsonElement value, string label)
    {
        var text = Text(value, label);
        if (text.Length != 64 || text.Any(c => !char.IsAsciiDigit(c) && c is < 'a' or > 'f'))
            throw Refuse(label + "-shape");
        return text;
    }

    private static long PositiveInteger(JsonElement value, string label)
    {
        var number = Integer(value, label);
        if (number < 1) throw Refuse(label + "-positive");
        return number;
    }

    private static long Integer(JsonElement value, string label)
    {
        if (value.ValueKind != JsonValueKind.Number) throw Refuse(label + "-type");
        var raw = value.GetRawText();
        if (raw.Length == 0 || raw.Any(c => !char.IsAsciiDigit(c)) ||
            !long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            throw Refuse(label + "-integer");
        return number;
    }

    private static InvalidDataException Refuse(string code) => new("Passive retained head refused: " + code + ".");
}
