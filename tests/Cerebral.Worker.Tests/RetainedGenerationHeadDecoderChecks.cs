using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Engine.Persistence;
using Cerebral.Engine.Workflows;
using Cerebral.Worker;
using Microsoft.Data.Sqlite;

namespace Cerebral.Worker.Tests;

/// <summary>Supplied synthetic head bytes and owned SQLite only; never an installed head or database.</summary>
internal static class RetainedGenerationHeadDecoderChecks
{
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });
    private static readonly WorkflowAdmissionBinding Binding = new(new string('a', 64), 2, new string('b', 64));

    internal static int Run(string parent)
    {
        var checks = 0;
        void Check(bool condition, string label)
        { if (!condition) throw new InvalidDataException("Passive head fixture: " + label); checks++; }
        static void Refuse(byte[] bytes, InstalledUserWorkerGenerationCarrier carrier,
            RetainedGenerationFenceLocator notice, string code)
        {
            try { _ = RetainedGenerationHeadDecoder.Decode(bytes, carrier, notice); }
            catch (InvalidDataException error) when (error.Message == "Passive retained head refused: " + code + ".")
            { return; }
            throw new InvalidDataException("Passive head fixture expected exact refusal: " + code);
        }
        var carrier = new InstalledUserWorkerGenerationCarrier(2, "123456781234123412341234567890ab",
            "S-1-5-21-100-200-300-1001",
            @"C:\Program Files\Pegasus\Cerebral\Applications\Worker\Cerebral.Worker.exe",
            @"C:\ProgramData\Pegasus\Cerebral", "223456781234123412341234567890ab", Binding.Epoch,
            Binding.DataIdentitySha256, Binding.RequiredHeadSha256, new string('c', 64), new string('d', 64),
            @"C:\Users\Owner\AppData\Local\Pegasus\Cerebral\RetainedGeneration\head.v1.json",
            DatabaseLocations.MissingSelection, 1, 1);
        carrier.Validate();
        var notice = new RetainedGenerationFenceLocator(1, carrier.BindingId, carrier.OwnerSid,
            carrier.WorkerExecutable, carrier.DataDirectory, RetainedGenerationFenceLocator.Pending);
        notice.Validate();
        var empty = WorkflowAdmissionSnapshot.CreateWithSlots(Binding, [], []);
        (byte[] Bytes, InstalledUserWorkerGenerationCarrier Carrier) Pair(WorkflowAdmissionSnapshot snapshot)
        {
            var selected = carrier with { SnapshotSha256 = snapshot.SnapshotSha256 };
            var bytes = Wire(selected, snapshot);
            return (bytes, selected with { HeadDocumentSha256 = Sha(bytes) });
        }
        (byte[] Bytes, InstalledUserWorkerGenerationCarrier Carrier) Changed(byte[] original, string oldText, string newText,
            InstalledUserWorkerGenerationCarrier selected)
        {
            var text = Encoding.UTF8.GetString(original);
            if (!text.Contains(oldText, StringComparison.Ordinal)) throw new InvalidOperationException("Fixture replacement target is absent.");
            var bytes = Encoding.UTF8.GetBytes(text.Replace(oldText, newText, StringComparison.Ordinal));
            return (bytes, selected with { HeadDocumentSha256 = Sha(bytes) });
        }
        var valid = Pair(empty);
        var decoded = RetainedGenerationHeadDecoder.Decode(valid.Bytes, valid.Carrier, notice);
        Check(decoded.Revision == 1 && decoded.PredecessorHeadDocumentSha256 is null &&
            decoded.Snapshot.SnapshotSha256 == empty.SnapshotSha256 &&
            decoded.RetainedGraphManifestSha256 == new string('e', 64),
            "exact empty slot snapshot parses as passive evidence");
        var predecessor = Changed(valid.Bytes, "\"predecessorHeadDocumentSha256\":null",
            "\"predecessorHeadDocumentSha256\":\"" + new string('f', 64) + "\"", valid.Carrier);
        var revised = Changed(predecessor.Bytes, "\"revision\":1", "\"revision\":2", predecessor.Carrier);
        var revisedHead = RetainedGenerationHeadDecoder.Decode(revised.Bytes, revised.Carrier, notice);
        Check(revisedHead.Revision == 2 && revisedHead.PredecessorHeadDocumentSha256 == new string('f', 64),
            "positive revision and predecessor digest remain opaque shape metadata");
        Refuse(valid.Bytes, valid.Carrier with { HeadDocumentSha256 = new string('f', 64) }, notice,
            "raw-document-digest"); checks++;
        Refuse(valid.Bytes, valid.Carrier, notice with { BindingId = "323456781234123412341234567890ab" },
            "notice-carrier-mismatch"); checks++;
        Refuse(new byte[RetainedGenerationHeadDecoder.MaximumDocumentBytes + 1], valid.Carrier, notice,
            "document-size"); checks++;

        void ChangedRefusal(string oldText, string newText, string code)
        {
            var altered = Changed(valid.Bytes, oldText, newText, valid.Carrier);
            Refuse(altered.Bytes, altered.Carrier, notice, code); checks++;
        }
        ChangedRefusal("\"schemaVersion\":1", "\"SchemaVersion\":1", "field-set");
        ChangedRefusal("\"schemaVersion\":1", "\"schemaVersion\":1,\"schemaVersion\":1", "duplicate-field");
        ChangedRefusal("\"schemaVersion\":1", "\"schemaVersion\":1,\"futureGrant\":true", "field-set");
        ChangedRefusal("\"revision\":1", "\"revision\":1.0", "revision-integer");
        ChangedRefusal("\"revision\":1", "\"revision\":null", "revision-type");
        ChangedRefusal("\"runs\":[]", "\"runs\":null", "runs-shape");
        ChangedRefusal("\"requiredHeadSha256\":\"" + Binding.RequiredHeadSha256 + "\"",
            "\"requiredHeadSha256\":\"" + new string('f', 64) + "\"", "requiredHeadSha256-mismatch");
        ChangedRefusal("\"snapshotSha256\":\"" + empty.SnapshotSha256 + "\"",
            "\"snapshotSha256\":\"" + new string('f', 64) + "\"", "snapshotSha256-mismatch");
        var repeatedRun = JsonSerializer.Serialize(new { runId = "bounded-run", conversationId = "bounded-chat",
            acceptedSubmissionSha256 = new string('a', 64) });
        ChangedRefusal("\"runs\":[]", "\"runs\":[" + string.Join(",", Enumerable.Repeat(repeatedRun, 4097)) + "]",
            "runs-bound");
        ChangedRefusal("\"baselines\":[]", "\"baselines\":[" +
            string.Join(",", Enumerable.Repeat("\"" + new string('a', 64) + "\"", 4097)) + "]", "baselines-bound");

        var address = new WorkflowResourceAddress(WorkflowResourceRepresentation.Legacy, null, "retained-chat",
            WorkflowRetainedResourceKind.ConversationTitle, "retained-chat");
        var anchor = new WorkflowAddressedResourceAnchor(address, new string('4', 64),
            WorkflowAdmissionSnapshot.ResourceAddressSha(address, new string('4', 64)));
        var selectedResource = WorkflowAdmissionSnapshot.CreateWithSlots(Binding, [], [anchor], [new(anchor)]);
        var withResource = Pair(selectedResource);
        Check(RetainedGenerationHeadDecoder.Decode(withResource.Bytes, withResource.Carrier, notice).Snapshot.Baselines.Count == 1,
            "Engine factory validates a selected legacy resource and exact baseline");
        var slotAddress = new WorkflowResourceAddress(WorkflowResourceRepresentation.EpochSlotV1, Binding,
            "current-chat", WorkflowRetainedResourceKind.ConversationTitle, "current-chat");
        var slotAnchor = new WorkflowAddressedResourceAnchor(slotAddress, new string('5', 64),
            WorkflowAdmissionSnapshot.ResourceAddressSha(slotAddress, new string('5', 64)));
        var mixed = WorkflowAdmissionSnapshot.CreateWithSlots(Binding, [], [anchor, slotAnchor], [new(anchor)]);
        var mixedPair = Pair(mixed);
        Check(RetainedGenerationHeadDecoder.Decode(mixedPair.Bytes, mixedPair.Carrier, notice).Snapshot.AddressedResources.Count == 2,
            "one combined selection carries legacy and epoch-slot addresses");
        var resourceJson = JsonSerializer.Serialize(ResourceWire(anchor));
        ChangedRefusal("\"resources\":[]", "\"resources\":[" +
            string.Join(",", Enumerable.Repeat(resourceJson, 4097)) + "]", "resources-bound");
        var falseAddressSha = (anchor.AddressSha256[0] == 'f' ? "e" : "f") + anchor.AddressSha256[1..];
        var wrongAddress = Changed(withResource.Bytes, "\"addressSha256\":\"" + anchor.AddressSha256 + "\"",
            "\"addressSha256\":\"" + falseAddressSha + "\"", withResource.Carrier);
        var malformedAddress = Changed(wrongAddress.Bytes, "\"baselines\":[\"" + anchor.AddressSha256 + "\"]",
            "\"baselines\":[\"" + falseAddressSha + "\"]", wrongAddress.Carrier);
        Refuse(malformedAddress.Bytes, malformedAddress.Carrier, notice, "engine-selection"); checks++;
        var wrappedRepresentation = Changed(withResource.Bytes, "\"representation\":0",
            "\"representation\":4294967296", withResource.Carrier);
        Refuse(wrappedRepresentation.Bytes, wrappedRepresentation.Carrier, notice, "resource-enum-range"); checks++;
        var wrappedKind = Changed(withResource.Bytes, "\"kind\":0",
            "\"kind\":4294967296", withResource.Carrier);
        Refuse(wrappedKind.Bytes, wrappedKind.Carrier, notice, "resource-enum-range"); checks++;
        var wrongBaseline = Changed(withResource.Bytes, "\"baselines\":[\"" + anchor.AddressSha256 + "\"]",
            "\"baselines\":[\"" + falseAddressSha + "\"]", withResource.Carrier);
        Refuse(wrongBaseline.Bytes, wrongBaseline.Carrier, notice, "baseline-address-mismatch"); checks++;
        var nestedDuplicate = Changed(withResource.Bytes, "\"bodySha256\":\"" + anchor.BodySha256 + "\"",
            "\"bodySha256\":\"" + anchor.BodySha256 + "\",\"bodySha256\":\"" + anchor.BodySha256 + "\"",
            withResource.Carrier);
        Refuse(nestedDuplicate.Bytes, nestedDuplicate.Carrier, notice, "duplicate-field"); checks++;

        // All effects here are owned fixture setup. The production decoder never initializes a store.
        var database = Path.Combine(parent, "passive-head-" + Guid.NewGuid().ToString("N") + ".db");
        var journal = new EventJournal(database);
        var producer = new WorkflowStore(journal);
        var run = producer.Submit(new WorkflowSubmission("passive-head-run", "passive-head-chat", "fixture-owner",
            "fixture.head:flow", "1.0.0", "Fixed owned input", null, Empty, Empty));
        var initializer = new WorkflowStore(journal)
        {
            Admission = WorkflowAdmissionController.RequiredWithSlots(Binding, empty, 1, 1)
        };
        initializer.InitializeAdmissionEpoch(); initializer.InitializeAdmissionSlots();
        static SqliteConnection Open(string path, SqliteOpenMode mode)
        {
            var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = path, Mode = mode, Pooling = false }.ToString());
            try { connection.Open(); return connection; }
            catch { connection.Dispose(); throw; }
        }
        PassiveRetainedGenerationHead captured;
        using (var reader = Open(database, SqliteOpenMode.ReadOnly))
        using (var transaction = reader.BeginTransaction(deferred: true))
        {
            var actual = WorkflowStore.ReadAdmissionSnapshotWithSlotsReadOnly(reader, transaction, Binding,
                [run.Id], [], []);
            var pair = Pair(actual);
            captured = RetainedGenerationHeadDecoder.Decode(pair.Bytes, pair.Carrier, notice);
            Check(RetainedGenerationHeadDecoder.CompareBorrowedReadOnly(captured, reader, transaction)
                .SnapshotSha256 == actual.SnapshotSha256, "one Engine comparison validates the owned saved column");
            using var command = reader.CreateCommand(); command.Transaction = transaction; command.CommandText = "SELECT 1;";
            Check(Convert.ToInt64(command.ExecuteScalar()) == 1 && reader.State == System.Data.ConnectionState.Open,
                "successful comparison leaves the borrowed transaction and connection usable");
        }
        using (var writer = Open(database, SqliteOpenMode.ReadWrite))
        using (var command = writer.CreateCommand())
        {
            command.CommandText = "UPDATE workflow_runs SET submission=submission || ' ' WHERE id=$id;";
            command.Parameters.AddWithValue("$id", run.Id);
            Check(command.ExecuteNonQuery() == 1, "owned saved submission changes after the first read transaction");
        }
        using (var reader = Open(database, SqliteOpenMode.ReadOnly))
        using (var transaction = reader.BeginTransaction(deferred: true))
        {
            var refused = false;
            try { _ = RetainedGenerationHeadDecoder.CompareBorrowedReadOnly(captured, reader, transaction); }
            catch (InvalidDataException error) when (error.Message ==
                "Passive retained head refused: engine-read-comparison.") { refused = true; }
            Check(refused, "new borrowed snapshot detects committed saved-column drift");
            using var command = reader.CreateCommand(); command.Transaction = transaction; command.CommandText = "SELECT 1;";
            Check(Convert.ToInt64(command.ExecuteScalar()) == 1 && reader.State == System.Data.ConnectionState.Open,
                "failed comparison leaves the borrowed transaction and connection usable");
        }
        return checks;
    }

    private static string Sha(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static object ResourceWire(WorkflowAddressedResourceAnchor anchor) => new
    {
        address = new
        {
            representation = (int)anchor.Address.Representation,
            binding = anchor.Address.Binding is { } binding ? new
            {
                dataIdentitySha256 = binding.DataIdentitySha256, epoch = binding.Epoch,
                requiredHeadSha256 = binding.RequiredHeadSha256
            } : null,
            conversationId = anchor.Address.ConversationId, kind = (int)anchor.Address.Kind,
            resourceId = anchor.Address.ResourceId
        },
        bodySha256 = anchor.BodySha256, addressSha256 = anchor.AddressSha256
    };

    private static byte[] Wire(InstalledUserWorkerGenerationCarrier carrier, WorkflowAdmissionSnapshot snapshot) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1, revision = 1L, predecessorHeadDocumentSha256 = (string?)null,
            bindingId = carrier.BindingId, ownerSid = carrier.OwnerSid,
            workerExecutable = carrier.WorkerExecutable, dataDirectory = carrier.DataDirectory,
            transitionId = carrier.TransitionId, headPath = carrier.HeadPath, epoch = carrier.Epoch,
            dataIdentitySha256 = carrier.DataIdentitySha256, requiredHeadSha256 = carrier.RequiredHeadSha256,
            databaseSelectionSha256 = carrier.DatabaseSelectionSha256,
            markerFormat = carrier.MarkerFormat, resourceFormat = carrier.ResourceFormat,
            retainedGraphManifestSha256 = new string('e', 64), snapshotSha256 = snapshot.SnapshotSha256,
            runs = snapshot.ExcludedRuns.Select(run => new
            {
                runId = run.RunId, conversationId = run.ConversationId,
                acceptedSubmissionSha256 = run.AcceptedSubmissionSha256
            }).ToArray(),
            resources = snapshot.AddressedResources.Select(ResourceWire).ToArray(),
            baselines = snapshot.Baselines.Select(edge => edge.Anchor.AddressSha256).ToArray()
        });
}
