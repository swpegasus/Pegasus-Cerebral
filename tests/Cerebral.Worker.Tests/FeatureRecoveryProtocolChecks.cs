using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Cerebral.Contracts.Plugins;
using Cerebral.Core;

namespace Cerebral.Worker.Tests;

/// <summary>Actual public native codec and frame checks; no Worker process or provider is started.</summary>
internal static class FeatureRecoveryProtocolChecks
{
    internal static async Task<int> RunAsync(string scratchParent)
    {
        if (!Path.IsPathFullyQualified(scratchParent) || !Directory.Exists(scratchParent))
            throw new ArgumentException("Use an existing absolute task-owned scratch parent.", nameof(scratchParent));
        var checks = 0;
        void Check(bool condition, string reason)
        {
            if (!condition) throw new InvalidOperationException(reason);
            checks++;
        }
        static bool Invalid(Action action)
        {
            try { action(); return false; }
            catch (InvalidDataException) { return true; }
        }
        static async Task<bool> InvalidAsync(Func<Task> action)
        {
            try { await action(); return false; }
            catch (InvalidDataException) { return true; }
        }
        static MemoryStream Frame(byte[] payload)
        {
            var frame = new byte[payload.Length + sizeof(int)];
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, sizeof(int)), payload.Length);
            payload.CopyTo(frame.AsSpan(sizeof(int)));
            return new MemoryStream(frame, writable: false);
        }

        var digest = new string('a', 64);
        var operation = new PluginFeatureOperationV1("operation", "contract", 1, digest, digest);
        var requirement = new PluginFeatureRequirementV1("requirement", "service", "test.provider",
            null, "1.0.0", null, false, operation);
        var arguments = CerebralJson.Element(new { payload = new string('x', 32740) });
        var proposal = PluginFeatureContractV1.CreateProposal("intent-1", new("generation", "chat"),
            requirement, arguments);
        var canonical = PluginFeatureContractV1.CanonicalBytes(PluginFeatureContractV1.Serialize(proposal));
        var encoded = LocalWorkerFeatureRecoveryProtocol.EncodeCanonicalBase64Url(canonical);
        var declaration = new LocalWorkerFeatureDeclarationV1("snapshot", "composer.actions", "action",
            long.MaxValue, "Action", "Saved input", 1, digest);
        var capture = new LocalWorkerFeatureCaptureRequestV1(1, proposal.IntentKey, proposal.ProposalSha256,
            null, encoded, declaration);
        var origin = new LocalWorkerNativeFeatureOriginV1("test.consumer", "1.0.0", new string('1', 32),
            digest, new string('2', 32), "chat", "generation")
        { CommitmentIntentKey = proposal.IntentKey, CommitmentProposalSha256 = proposal.ProposalSha256 };
        var request = new LocalWorkerRequest("feature")
        { Feature = new("capture", 0, origin, LocalWorkerFeatureRecoveryProtocol.WriteCapture(capture)) };
        using (var stream = new MemoryStream())
        {
            await LocalWorkerProtocol.WriteAsync(stream, request);
            stream.Position = 0;
            var restored = await LocalWorkerProtocol.ReadAsync<LocalWorkerRequest>(stream);
            var retained = LocalWorkerFeatureRecoveryProtocol.ReadCapture(restored.Feature!.Payload);
            Check(canonical.Length > 32000 && canonical.Length <= PluginFeatureContractV1.MaximumWireBytes &&
                retained.CanonicalBase64Url == encoded, "A near-limit valid SDK original must round-trip through the private frame.");
            Check(retained.Declaration.InputRevision == long.MaxValue,
                "The final valid positive input revision must survive capture without narrowing.");
        }

        Check(Invalid(() => LocalWorkerFeatureRecoveryProtocol.WriteCapture(capture with
            { CanonicalBase64Url = encoded + "=" })), "Padded or noncanonical base64url must be refused.");
        var captureWire = JsonSerializer.Serialize(capture, new JsonSerializerOptions(CerebralJson.Options) { WriteIndented = false });
        using (var extra = JsonDocument.Parse(captureWire[..^1] + ",\"unexpected\":true}"))
            Check(Invalid(() => LocalWorkerFeatureRecoveryProtocol.ReadCapture(extra.RootElement)),
                "A private capture must reject an unknown field.");

        var savedFuture = new LocalWorkerFeatureCapturedEntryV1("test.consumer", "chat", proposal.IntentKey,
            proposal.ProposalSha256, digest, declaration with { SemanticDeclarationVersion = 2 },
            new("test.consumer", "1.0.0+" + new string('b', 60), new string('1', 32), digest, "generation", 0));
        LocalWorkerFeatureRecoveryProtocol.Validate(savedFuture);
        Check(Invalid(() => LocalWorkerFeatureRecoveryProtocol.WriteCapture(capture with
            { Declaration = savedFuture.Declaration })),
            "A future saved semantic version is inspectable DATA but cannot authorize new capture.");

        var row = new LocalWorkerFeatureRowV1(1, digest, "captured-only", 0, null, null, null);
        var entry = savedFuture with { Declaration = declaration };
        var receipt = new PluginFeatureReceiptV1(1, proposal.IntentKey, proposal.ProposalSha256,
            "unadmitted", "unavailable", new string('<', 512));
        var result = new LocalWorkerFeatureReplyV1("capture-read")
        { CaptureRead = new(1, "original", "retained", row, entry, null, receipt) };
        var compact = JsonSerializer.Serialize(result, new JsonSerializerOptions(CerebralJson.Options) { WriteIndented = false });
        var literal = compact.Replace("\\u003C", "<", StringComparison.OrdinalIgnoreCase);
        Check(literal.Length < compact.Length, "The receipt fixture must exercise actual escaped-versus-literal wire bytes.");
        var literalBytes = Encoding.UTF8.GetBytes(literal);
        using var document = JsonDocument.Parse(literalBytes);
        var rawReceiptBytes = Encoding.UTF8.GetByteCount(document.RootElement.GetProperty("captureRead")
            .GetProperty("originalReceipt").GetRawText());
        var metadataBytes = literalBytes.Length - rawReceiptBytes;
        var padding = LocalWorkerFeatureRecoveryProtocol.MaximumNonbodyBytes - metadataBytes;
        Check(padding > 0 && literalBytes.Length + padding + 1 < LocalWorkerFeatureRecoveryProtocol.MaximumPrivateFrameBytes,
            "The raw-receipt boundary fixture must fit the separate whole-frame ceiling.");
        static byte[] Padded(string compactJson, int spaces) =>
            Encoding.UTF8.GetBytes("{" + new string(' ', spaces) + compactJson[1..]);
        using (var atLimit = Frame(Padded(literal, padding)))
        {
            var restored = await LocalWorkerProtocol.ReadAsync<LocalWorkerFeatureReplyV1>(atLimit);
            Check(restored.CaptureRead?.OriginalReceipt?.Summary == receipt.Summary,
                "The exact 32 KiB nonbody boundary must retain its actual original receipt.");
        }
        Check(await InvalidAsync(async () =>
        {
            using var beyond = Frame(Padded(literal, padding + 1));
            _ = await LocalWorkerProtocol.ReadAsync<LocalWorkerFeatureReplyV1>(beyond);
        }), "One extra raw metadata byte must be refused even when receipt reserialization is larger.");
        // Valid body and metadata ceilings cannot independently fill a 128 KiB frame.
        Check(await InvalidAsync(async () =>
        {
            using var oversized = Frame(Padded(literal,
                LocalWorkerFeatureRecoveryProtocol.MaximumPrivateFrameBytes - literalBytes.Length + 1));
            _ = await LocalWorkerProtocol.ReadAsync<LocalWorkerFeatureReplyV1>(oversized);
        }), "An overlong malformed private frame must be refused under the combined size ceilings.");
        return checks;
    }
}
