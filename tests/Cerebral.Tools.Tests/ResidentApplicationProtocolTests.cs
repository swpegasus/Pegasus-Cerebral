using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Cerebral.Tools;
using Protocol = Cerebral.Tools.CortexResidentApplicationProtocol;

internal static class ResidentApplicationProtocolTests
{
    private const string Binding = "11111111111111111111111111111111";
    private const string Scope = "22222222222222222222222222222222";
    // A deliberately synthetic vector: exactly 32 zero bytes, not an issued credential.
    private static readonly string Credential = new('A', 43);
    private const string Digest = "66687aadf862bd776c8fc18b8e9f8e20089714856ee233b3902a591d0d5f2925";
    private const string Sentinel = "synthetic-resident-secret-never-log";

    public static async Task RunAsync(Action<bool, string> check)
    {
        void Reject(Action action, string label, string expected = Protocol.Invalid)
        {
            try { action(); }
            catch (InvalidDataException error)
            {
                check(error.Message == expected && error.InnerException is null &&
                    !error.ToString().Contains(Sentinel, StringComparison.Ordinal),
                    label + " (fixed diagnostic, no input excerpt or inner exception)");
                return;
            }
            throw new InvalidOperationException(label);
        }
        async Task RejectAsync(Func<Task> action, string label)
        {
            try { await action(); }
            catch (InvalidDataException error)
            {
                check(error.Message == Protocol.InvalidFrame && error.InnerException is null &&
                    !error.ToString().Contains(Sentinel, StringComparison.Ordinal), label);
                return;
            }
            throw new InvalidOperationException(label);
        }

        var status = new Protocol.Request(2, "pegasus-cerebral", "resident-user", "status", Binding);
        var statusJson = "{\"version\":2,\"applicationId\":\"pegasus-cerebral\",\"mode\":\"resident-user\",\"action\":\"status\",\"bindingId\":\"" + Binding + "\"}";
        var scopeJson = "\"scopeId\":\"" + Scope + "\"";
        check(Encoding.UTF8.GetString(Protocol.SerializeRequest(status)) == statusJson,
            "resident status matches the frozen Web-field vector and omits null optionals");
        check(Protocol.ParseRequest(Utf8(statusJson)) == status &&
            Protocol.ParseRequest(Protocol.SerializeRequest(status with { ScopeId = Scope })).ScopeId == Scope,
            "status accepts only its optional exact scope without inventing a grant");

        var enroll = status with { Action = "enroll", ScopeId = Scope, CredentialSha256 = Digest };
        var enrollJson = statusJson.Replace("\"status\"", "\"enroll\"", StringComparison.Ordinal)[..^1] +
            "," + scopeJson + ",\"credentialSha256\":\"" + Digest + "\"}";
        check(Encoding.UTF8.GetString(Protocol.SerializeRequest(enroll)) == enrollJson &&
            Protocol.ParseRequest(Utf8(enrollJson)) == enroll,
            "enroll carries only scope and decoded-credential digest in the exact frozen order");

        var connect = status with { Action = "connect", ScopeId = Scope, Credential = Credential };
        var connectJson = statusJson.Replace("\"status\"", "\"connect\"", StringComparison.Ordinal)[..^1] +
            "," + scopeJson + ",\"credential\":\"" + Credential + "\"}";
        var connectBytes = Protocol.SerializeRequest(connect);
        try
        {
            check(Encoding.UTF8.GetString(connectBytes) == connectJson &&
                Protocol.ParseRequest(connectBytes) == connect,
                "connect is the only request carrying the canonical secret");
        }
        finally { CryptographicOperations.ZeroMemory(connectBytes); }
        check(connect.ToString() == "ResidentApplicationRequest { redacted }" &&
            !connect.ToString().Contains(Credential, StringComparison.Ordinal),
            "request record printing does not expose its credential");
        check(Protocol.TryDecodeCredential(Credential, out var decoded) && decoded.Length == 32 &&
            decoded.All(value => value == 0), "canonical base64url decodes the fixed 32-byte vector");
        check(Protocol.EncodeCredential(decoded) == Credential && Protocol.CredentialSha256(decoded) == Digest,
            "credential store byte helpers use the same canonical encoding and decoded digest");
        CryptographicOperations.ZeroMemory(decoded);
        Reject(() => Protocol.EncodeCredential(new byte[31]), "credential encoder refuses the wrong byte length");
        Reject(() => Protocol.CredentialSha256(new byte[33]), "credential byte digest refuses the wrong byte length");
        check(Protocol.CredentialSha256(Credential) == Digest &&
            Protocol.CredentialSha256(Credential) != Convert.ToHexStringLower(SHA256.HashData(Utf8(Credential))),
            "credential digest hashes decoded bytes rather than the encoded text");

        foreach (var invalid in new[]
        {
            "", new string('A', 42), Credential + "=", Credential[..42] + "B",
            Credential[..42] + "+", Credential[..42] + "/", Credential[..42] + " ",
            Convert.ToBase64String(new byte[31]).TrimEnd('=')
        })
        {
            check(!Protocol.TryDecodeCredential(invalid, out var refused) && refused.Length == 0,
                "noncanonical credential spelling or decoded size is refused without returning bytes");
        }
        Reject(() => Protocol.CredentialSha256(Sentinel), "invalid credential digest input is not printed");
        check(Protocol.IsId(Binding) && !Protocol.IsId(new string('0', 32)) &&
            !Protocol.IsId("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA") && !Protocol.IsId(Guid.ParseExact(Binding, "N").ToString("D")),
            "binding and scope IDs require nonzero lowercase Guid-N spelling");

        var malformedRequests = new[]
        {
            statusJson.Replace("\"version\":2", "\"version\":1", StringComparison.Ordinal),
            statusJson.Replace("\"version\":2", "\"version\":\"2\"", StringComparison.Ordinal),
            statusJson.Replace("resident-user", "service", StringComparison.Ordinal),
            statusJson.Replace("pegasus-cerebral", "another-application", StringComparison.Ordinal),
            statusJson.Replace(Binding, new string('0', 32), StringComparison.Ordinal),
            statusJson.Replace("\"status\"", "\"issue\"", StringComparison.Ordinal),
            statusJson[..^1] + ",\"version\":2}",
            statusJson[..^1] + ",\"Version\":2}",
            statusJson[..^1] + ",\"unknown\":\"" + Sentinel + "\"}",
            statusJson[..^1] + ",\"scopeId\":null}",
            statusJson[..^1] + ",\"credential\":\"" + Sentinel + "\"}",
            statusJson[..^1] + ",\"credentialSha256\":\"" + Digest + "\"}",
            statusJson.Replace("\"status\"", "\"enroll\"", StringComparison.Ordinal),
            enrollJson.Replace("," + scopeJson, "", StringComparison.Ordinal),
            enrollJson.Replace(Digest, Digest.ToUpperInvariant(), StringComparison.Ordinal),
            enrollJson[..^1] + ",\"credential\":\"" + Sentinel + "\"}",
            connectJson.Replace("," + scopeJson, "", StringComparison.Ordinal),
            connectJson.Replace(Credential, Credential[..42] + "B", StringComparison.Ordinal),
            connectJson[..^1] + ",\"credentialSha256\":\"" + Digest + "\"}",
            "[]", "null", "{\"version\":2}", statusJson + "{}",
            statusJson[..^1] + ",}", "/*" + Sentinel + "*/" + statusJson
        };
        foreach (var malformed in malformedRequests)
            Reject(() => Protocol.ParseRequest(Utf8(malformed)), "closed request shape/action/identity is enforced");
        Reject(() => Protocol.SerializeRequest(connect with { CredentialSha256 = Digest }),
            "typed request construction cannot serialize a second action's fields");

        var statusScope = status with { ScopeId = Scope };
        var identity = "\"applicationId\":\"pegasus-cerebral\",\"mode\":\"resident-user\",\"bindingId\":\"" + Binding + "\"";
        var absentJson = "{\"version\":2,\"ok\":true,\"state\":\"absent\"," + identity + ",\"ordinaryAccess\":false,\"fullControl\":false}";
        var absent = Protocol.ParseResult(Utf8(absentJson), status);
        check(absent.Ok && absent.State == "absent" && absent.ScopeId is null &&
            absent.OrdinaryAccess == false && absent.FullControl == false &&
            Encoding.UTF8.GetString(Protocol.SerializeResult(absent, status)) == absentJson,
            "status without scope is exactly absent with explicit false flags, not active access");
        var unknownJson = absentJson.Replace(",\"ordinaryAccess\"", "," + scopeJson + ",\"ordinaryAccess\"", StringComparison.Ordinal);
        check(Protocol.ParseResult(Utf8(unknownJson), statusScope).ScopeId == Scope,
            "unknown scoped status retains only the exact requested scope without a grant tuple");

        var approvalJson = "{\"scopeId\":\"" + Scope + "\",\"requestSha256\":\"" + Digest + "\",\"expectedRevision\":0}";
        var pendingJson = "{\"version\":2,\"ok\":true,\"state\":\"pending\"," + identity + "," + scopeJson +
            ",\"ordinaryAccess\":false,\"fullControl\":false,\"approval\":" + approvalJson + "}";
        var pending = Protocol.ParseResult(Utf8(pendingJson), statusScope);
        check(pending.State == "pending" && pending.OrdinaryAccess == false && pending.FullControl == false &&
            pending.CredentialGeneration is null && pending.GrantRevision is null &&
            pending.Approval == new Protocol.ApprovalReference(Scope, Digest, 0) &&
            Encoding.UTF8.GetString(Protocol.SerializeResult(pending, statusScope)) == pendingJson &&
            Protocol.ParseResult(Utf8(pendingJson), enroll) == pending,
            "status/enroll pending carries exact approval metadata but no inferred generation/revision/access");

        const string generation = "abcdefabcdefabcdefabcdefabcdefab";
        var tupleJson = "," + scopeJson + ",\"credentialGeneration\":\"" + generation + "\",\"grantRevision\":1";
        var activeJson = "{\"version\":2,\"ok\":true,\"state\":\"active\"," + identity + tupleJson +
            ",\"ordinaryAccess\":true,\"fullControl\":true}";
        var active = Protocol.ParseResult(Utf8(activeJson), connect);
        check(active.Ok && active.OrdinaryAccess == true && active.FullControl == true &&
            Encoding.UTF8.GetString(Protocol.SerializeResult(active, connect)) == activeJson &&
            Protocol.ParseResult(Utf8(activeJson), statusScope) == active,
            "connect/status active requires the exact complete tuple and explicit positive flags; parsing is not peer proof");
        var ordinaryJson = activeJson.Replace("\"fullControl\":true", "\"fullControl\":false", StringComparison.Ordinal);
        check(Protocol.ParseResult(Utf8(ordinaryJson), connect).FullControl == false,
            "active ordinary-only access is not promoted to Full control");
        var enrolledActiveJson = activeJson[..^1] + ",\"approval\":" + approvalJson + "}";
        check(Protocol.ParseResult(Utf8(enrolledActiveJson), enroll).Approval is not null,
            "enrolling an exact active scope retains the explicit approval-change reference");
        var revokedJson = activeJson.Replace("\"active\"", "\"revoked\"", StringComparison.Ordinal)
            .Replace("\"ordinaryAccess\":true", "\"ordinaryAccess\":false", StringComparison.Ordinal)
            .Replace("\"fullControl\":true", "\"fullControl\":false", StringComparison.Ordinal);
        check(Protocol.ParseResult(Utf8(revokedJson), statusScope).GrantRevision == 1,
            "revoked status retains stored tuple metadata with both access flags false");

        var pendingErrorJson = pendingJson.Replace("\"ok\":true", "\"ok\":false", StringComparison.Ordinal)
            .Replace("\"state\":\"pending\",", "\"state\":\"pending\",\"err\":\"resident_application_approval_required\",", StringComparison.Ordinal);
        check(!Protocol.ParseResult(Utf8(pendingErrorJson), connect).Ok,
            "connect pending approval remains a negative reply, never a usable session");
        var revokedErrorJson = revokedJson.Replace("\"ok\":true", "\"ok\":false", StringComparison.Ordinal)
            .Replace("\"state\":\"revoked\",", "\"state\":\"revoked\",\"err\":\"resident_application_revoked\",", StringComparison.Ordinal);
        check(!Protocol.ParseResult(Utf8(revokedErrorJson), connect).Ok,
            "matching revoked credential can return its stored tuple without granting access");
        var authenticationJson = "{\"version\":2,\"ok\":false,\"state\":\"unavailable\",\"err\":\"resident_application_auth\"," +
            "\"applicationId\":\"pegasus-cerebral\",\"mode\":\"resident-user\",\"ordinaryAccess\":false,\"fullControl\":false}";
        check(Protocol.ParseResult(Utf8(authenticationJson), connect).BindingId is null,
            "an error may omit an unverified binding and never fills it from caller input");
        var absentErrorJson = authenticationJson.Replace("\"unavailable\"", "\"absent\"", StringComparison.Ordinal);
        check(Protocol.ParseResult(Utf8(absentErrorJson), connect).ScopeId is null &&
            Protocol.ParseResult(Utf8(absentErrorJson[..^1] + "," + scopeJson + "}"), connect).ScopeId == Scope,
            "connect absent/auth may omit scope or echo only the exact requested scope without a grant");
        check(Protocol.ParseResult(Utf8(authenticationJson[..^1] + "," + scopeJson + "}"), connect).ScopeId == Scope,
            "unavailable error may retain matching scope metadata but no generation/revision/approval");

        foreach (var malformed in new[]
        {
            absentJson.Replace("\"version\":2", "\"version\":3", StringComparison.Ordinal),
            absentJson.Replace("\"ok\":true", "\"ok\":\"true\"", StringComparison.Ordinal),
            absentJson.Replace("\"absent\"", "\"remembered\"", StringComparison.Ordinal),
            absentJson.Replace("\"absent\"", "\"unavailable\"", StringComparison.Ordinal),
            absentJson[..^1] + ",\"ok\":false}",
            absentJson[..^1] + ",\"credential\":\"" + Sentinel + "\"}",
            absentJson.Replace("\"fullControl\":false", "\"fullControl\":null", StringComparison.Ordinal),
            absentJson.Replace("\"fullControl\":false", "\"fullControl\":1", StringComparison.Ordinal),
            absentJson.Replace("\"ordinaryAccess\":false,", "", StringComparison.Ordinal),
            absentJson.Replace("\"pegasus-cerebral\"", "\"other\"", StringComparison.Ordinal),
            absentJson.Replace("\"resident-user\"", "\"other\"", StringComparison.Ordinal),
            absentJson.Replace(Binding, new string('0', 32), StringComparison.Ordinal),
            absentJson.Replace("\"applicationId\":\"pegasus-cerebral\",", "", StringComparison.Ordinal),
            absentJson.Replace("\"bindingId\":\"" + Binding + "\",", "", StringComparison.Ordinal),
            absentJson[..^1] + ",\"err\":\"" + Sentinel + "\"}",
            "{\"version\":2,\"ok\":true}", "[]", absentJson + Sentinel
        })
            Reject(() => Protocol.ParseResult(Utf8(malformed), status),
                "closed status reply, explicit flags and success identities are enforced");
        foreach (var malformed in new[]
        {
            pendingJson.Replace("\"expectedRevision\":0", "\"expectedRevision\":0,\"expectedRevision\":1", StringComparison.Ordinal),
            pendingJson.Replace("\"expectedRevision\":0", "\"expectedRevision\":0,\"credential\":\"" + Sentinel + "\"", StringComparison.Ordinal),
            pendingJson.Replace("\"expectedRevision\":0", "\"expectedRevision\":null", StringComparison.Ordinal),
            pendingJson.Replace("\"expectedRevision\":0", "\"expectedRevision\":-1", StringComparison.Ordinal),
            pendingJson.Replace("\"expectedRevision\":0", "\"expectedRevision\":9223372036854775807", StringComparison.Ordinal),
            pendingJson.Replace(Digest, new string('G', 64), StringComparison.Ordinal),
            pendingJson.Replace("\"approval\":" + approvalJson, "\"approval\":null", StringComparison.Ordinal),
            pendingJson.Replace(",\"approval\":" + approvalJson, "", StringComparison.Ordinal),
            pendingJson.Replace("\"ordinaryAccess\":false", "\"ordinaryAccess\":true", StringComparison.Ordinal),
            pendingJson.Replace("\"approval\":{\"scopeId\":\"" + Scope + "\"", "\"approval\":{\"scopeId\":\"" + Binding + "\"", StringComparison.Ordinal)
        })
            Reject(() => Protocol.ParseResult(Utf8(malformed), statusScope),
                "pending scope/approval and revision domains are strict without granting access");
        foreach (var malformed in new[]
        {
            activeJson.Replace("\"grantRevision\":1", "\"grantRevision\":0", StringComparison.Ordinal),
            activeJson.Replace("\"grantRevision\":1", "\"grantRevision\":-1", StringComparison.Ordinal),
            activeJson.Replace("\"grantRevision\":1", "\"grantRevision\":\"1\"", StringComparison.Ordinal),
            activeJson.Replace("\"grantRevision\":1", "\"grantRevision\":9223372036854775808", StringComparison.Ordinal),
            activeJson.Replace(",\"grantRevision\":1", "", StringComparison.Ordinal),
            activeJson.Replace(generation, generation.ToUpperInvariant(), StringComparison.Ordinal),
            activeJson.Replace(generation, new string('0', 32), StringComparison.Ordinal),
            activeJson.Replace(",\"credentialGeneration\":\"" + generation + "\"", "", StringComparison.Ordinal),
            activeJson.Replace("\"ordinaryAccess\":true", "\"ordinaryAccess\":false", StringComparison.Ordinal),
            activeJson.Replace("\"bindingId\":\"" + Binding + "\"", "\"bindingId\":\"" + Scope + "\"", StringComparison.Ordinal),
            activeJson.Replace("\"scopeId\":\"" + Scope + "\"", "\"scopeId\":\"" + Binding + "\"", StringComparison.Ordinal),
            enrolledActiveJson, pendingJson, revokedJson
        })
            Reject(() => Protocol.ParseResult(Utf8(malformed), connect),
                "connect cannot accept another action's shape, mismatched identity or incomplete/noncanonical active tuple");
        Reject(() => Protocol.ParseResult(Utf8(activeJson), enroll),
            "active enroll requires an explicit approval-change reference");
        Reject(() => Protocol.ParseResult(Utf8(activeJson), status),
            "status without a requested scope cannot acquire an active scope from the response");
        Reject(() => Protocol.ParseResult(Utf8(activeJson), connect with { BindingId = Scope }),
            "result identity is checked against the retained request rather than trusted from response");
        Reject(() => Protocol.ParseResult(Utf8(authenticationJson[..^1] + tupleJson + "}"), connect),
            "wrong-credential error cannot carry a positive stored tuple");
        Reject(() => Protocol.ParseResult(Utf8(authenticationJson.Replace("\"fullControl\":false", "\"fullControl\":true", StringComparison.Ordinal)), connect),
            "negative replies never carry Full control");
        check(Protocol.ParseResult(Utf8(activeJson.Replace("\"grantRevision\":1", "\"grantRevision\":9223372036854775807", StringComparison.Ordinal)), connect).GrantRevision == long.MaxValue &&
            Protocol.ParseResult(Utf8(pendingJson.Replace("\"expectedRevision\":0", "\"expectedRevision\":9223372036854775806", StringComparison.Ordinal)), statusScope).Approval?.ExpectedRevision == long.MaxValue - 1,
            "frozen Int64 maximum grant/next-approval revision bounds remain exact");
        Reject(() => Protocol.ParseResult(new byte[] { 0xff }, status), "invalid UTF-8 has a fixed diagnostic");
        Reject(() => Protocol.ParseResult(Array.Empty<byte>(), status), "empty handshake JSON is refused");
        Reject(() => Protocol.ParseResult(new byte[Protocol.MaximumHandshakeBytes + 1], status),
            "oversized handshake JSON is refused before JSON decoding");
        Reject(() => Protocol.ParseRequest(Utf8("{\"unknown\":" + new string('[', 12) + "0" + new string(']', 12) + "}")),
            "nested invalid input is bounded and never included in an exception");

        check(Protocol.CreateHandshakeHeader(0x1234).SequenceEqual(new byte[] { 1, 0, 0, 0, 0x34, 0x12, 0, 0 }) &&
            Protocol.ReadHandshakeLength(Protocol.CreateHandshakeHeader(Protocol.MaximumHandshakeBytes)) == 16384,
            "handshake uses the exact little-endian binary 1.0 eight-byte header");
        foreach (var length in new[] { 0, -1, 16385, 4 * 1024 * 1024 })
        {
            Reject(() => Protocol.CreateHandshakeHeader(length), "handshake writer rejects an invalid or operation-frame size", Protocol.InvalidFrame);
            var header = Protocol.CreateHandshakeHeader(1);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), length);
            Reject(() => Protocol.ReadHandshakeLength(header), "handshake reader rejects an invalid or operation-frame size", Protocol.InvalidFrame);
        }
        var wrongMajor = Protocol.CreateHandshakeHeader(1); wrongMajor[0] = 2;
        var wrongMinor = Protocol.CreateHandshakeHeader(1); wrongMinor[2] = 1;
        foreach (var header in new[] { wrongMajor, wrongMinor, new byte[7], new byte[9] })
            Reject(() => Protocol.ReadHandshakeLength(header), "wrong binary version or header extent is refused", Protocol.InvalidFrame);

        using (var written = new MemoryStream())
        {
            await Protocol.WriteHandshakeRequestAsync(written, connect, CancellationToken.None);
            var frame = written.ToArray();
            check(frame.AsSpan(0, 8).SequenceEqual(Protocol.CreateHandshakeHeader(Utf8(connectJson).Length)) &&
                Encoding.UTF8.GetString(frame.AsSpan(8)) == connectJson,
                "request writer emits one exact bounded handshake frame");
            CryptographicOperations.ZeroMemory(frame);
        }
        var responseFrame = Frame(Utf8(activeJson));
        using (var read = new FragmentedReadStream(responseFrame.Concat(new byte[] { 7, 8, 9 }).ToArray(), 3))
        {
            var parsed = await Protocol.ReadHandshakeResultAsync(read, connect, CancellationToken.None);
            check(parsed == active && read.BytesRead == responseFrame.Length,
                "fragmented handshake reads consume exactly one frame and leave operation bytes untouched");
        }
        foreach (var truncated in new[] { responseFrame[..7], responseFrame[..^1] })
        {
            using var read = new FragmentedReadStream(truncated, 3);
            await RejectAsync(async () => { _ = await Protocol.ReadHandshakeResultAsync(read, connect, CancellationToken.None); },
                "truncated header/payload refuses with no partial result or raw diagnostic");
        }
        using (var rejected = new FragmentedReadStream(Protocol.CreateHandshakeHeader(1), 8))
        {
            await RejectAsync(async () => { _ = await Protocol.ReadHandshakeResultAsync(rejected, connect, CancellationToken.None); },
                "declared handshake payload must be completely read");
        }

        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            using var read = new FragmentedReadStream(responseFrame, 8);
            try { _ = await Protocol.ReadHandshakeResultAsync(read, connect, canceled.Token); throw new InvalidOperationException("Expected cancellation."); }
            catch (OperationCanceledException error)
            { check(error.CancellationToken == canceled.Token && read.ReadCalls == 0, "pre-cancelled read touches no stream"); }
            using var write = new FailingWriteStream();
            try { await Protocol.WriteHandshakeRequestAsync(write, connect, canceled.Token); throw new InvalidOperationException("Expected cancellation."); }
            catch (OperationCanceledException error)
            { check(error.CancellationToken == canceled.Token && write.Writes == 0, "pre-cancelled request writes nothing"); }
        }
        using (var canceled = new CancellationTokenSource())
        using (var read = new FragmentedReadStream(responseFrame, 3, canceled))
        {
            try { _ = await Protocol.ReadHandshakeResultAsync(read, connect, canceled.Token); throw new InvalidOperationException("Expected cancellation."); }
            catch (OperationCanceledException error)
            {
                check(error.CancellationToken == canceled.Token && error.Message == Protocol.Cancelled &&
                    error.InnerException is null && read.BytesRead == 3,
                    "mid-header cancellation remains cancellation with bounded diagnostics and no replay");
            }
        }
        using (var write = new FailingWriteStream())
        {
            await RejectAsync(() => Protocol.WriteHandshakeRequestAsync(write, connect, CancellationToken.None),
                "stream failure is a fixed handshake error without the injected secret or inner exception");
            check(write.Writes == 1, "failed handshake write is never retried");
        }
    }

    private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);
    private static byte[] Frame(byte[] payload) => Protocol.CreateHandshakeHeader(payload.Length).Concat(payload).ToArray();

    private sealed class FragmentedReadStream(byte[] bytes, int chunk,
        CancellationTokenSource? cancelAfterFirstRead = null) : Stream
    {
        private int offset;
        public int ReadCalls { get; private set; }
        public int BytesRead => offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => bytes.Length;
        public override long Position { get => offset; set => throw new NotSupportedException(); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadCalls++;
            var count = Math.Min(Math.Min(chunk, buffer.Length), bytes.Length - offset);
            bytes.AsMemory(offset, count).CopyTo(buffer); offset += count;
            if (ReadCalls == 1) cancelAfterFirstRead?.Cancel();
            return ValueTask.FromResult(count);
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class FailingWriteStream : Stream
    {
        public int Writes { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        { Writes++; throw new IOException(Sentinel); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
