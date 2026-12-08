using System.Data.Common;
using System.Text;
using System.Text.Json;
using Cerebral.Core;

namespace Cerebral.Programming;

// Private domain framing only. The producer never assigns the consumer's DTOs.
// Each original reader stays live across backpressure; no total graph/TEXT quota
// is added ahead of the established command-frame and tool-content policies.
internal static class ProgrammingDatabaseJsonStream
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    // Bounded parameter inputs, without a total TEXT limit. The caller keeps all
    // pieces in its original transaction and reuses the same parameter object.
    internal static IEnumerable<string> InputPieces(string value)
    {
        for (var index = 0; index < value.Length; index++)
            if (char.IsSurrogate(value[index]) && (!char.IsHighSurrogate(value[index]) || ++index >= value.Length || !char.IsLowSurrogate(value[index])))
                throw new InvalidDataException("Programming input contains invalid Unicode.");
        for (var offset = 0; offset < value.Length;)
        {
            var count = Math.Min(4096, value.Length - offset);
            if (char.IsHighSurrogate(value[offset + count - 1]) && offset + count < value.Length) count--;
            yield return value.Substring(offset, count); offset += count;
        }
    }
    internal static string Layout(string part) => part switch
    {
        "insert" => "l", "project" => "ssssssii", "items" => "llsssssss", "milestones" => "liss",
        "decisions" => "lssss", "checks" => "lsssss",
        _ => throw new InvalidDataException("Unknown Programming stream component.")
    };
    private static JsonElement Frame(Action<Utf8JsonWriter> write)
    {
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes)) { writer.WriteStartObject(); write(writer); writer.WriteEndObject(); writer.Flush(); }
        using var document = JsonDocument.Parse(bytes.ToArray()); return document.RootElement.Clone();
    }
    internal static Task FinishAsync(IServiceOwnedDatabaseJsonEmitterV1 emitter, CancellationToken token) =>
        emitter.EmitAsync(Frame(w => w.WriteString("part", "done")), token);
    internal static Task RefuseAsync(IServiceOwnedDatabaseJsonEmitterV1 emitter, Exception error, CancellationToken token) =>
        emitter.EmitAsync(Frame(w => { w.WriteString("part", "refusal"); w.WriteString("kind", error is ArgumentException ? "argument" : error is InvalidDataException ? "data" : "state"); w.WriteString("message", error.Message); }), token);
    internal static async Task NumberAsync(string part, long value, IServiceOwnedDatabaseJsonEmitterV1 emitter, CancellationToken token)
    {
        await emitter.EmitAsync(Frame(w => { w.WriteString("part", part); w.WriteNumber("row", 0); w.WriteNumber("column", 0); w.WriteNumber("number", value); }), token).ConfigureAwait(false);
        await emitter.EmitAsync(Frame(w => { w.WriteString("part", part); w.WriteNumber("row", 0); w.WriteBoolean("end", true); }), token).ConfigureAwait(false);
        await emitter.EmitAsync(Frame(w => { w.WriteString("part", part); w.WriteNumber("row", 1); w.WriteBoolean("complete", true); }), token).ConfigureAwait(false);
    }
    internal static async Task RowsAsync(DbDataReader reader, string part, IServiceOwnedDatabaseJsonEmitterV1 emitter, CancellationToken token)
    {
        var layout = Layout(part); long row = 0;
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            for (var column = 0; column < layout.Length; column++)
            {
                var ordinal = column;
                if (layout[column] != 's')
                {
                    long value = layout[column] == 'i' ? reader.GetInt32(column) : reader.GetInt64(column);
                    await emitter.EmitAsync(Frame(w => { w.WriteString("part", part); w.WriteNumber("row", row); w.WriteNumber("column", ordinal); w.WriteNumber("number", value); }), token).ConfigureAwait(false);
                    continue;
                }
                // A null-buffer length probe would itself trip the facade value guard.
                // GetChars copies only a bounded nonnull buffer. Hold a split high
                // surrogate until its low half arrives, never replace or split it.
                var buffer = new char[4096]; long offset = 0; char? high = null;
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var count = checked((int)reader.GetChars(column, offset, buffer, 0, buffer.Length));
                    if (count == 0)
                    {
                        if (high is not null) throw new InvalidDataException("Programming storage contains invalid Unicode.");
                        await emitter.EmitAsync(Frame(w => { w.WriteString("part", part); w.WriteNumber("row", row); w.WriteNumber("column", ordinal); w.WriteString("text", ""); w.WriteBoolean("last", true); }), token).ConfigureAwait(false);
                        break;
                    }
                    offset = checked(offset + count);
                    var text = (high is char held ? held.ToString() : "") + new string(buffer, 0, count); high = null;
                    if (char.IsHighSurrogate(text[^1])) { high = text[^1]; text = text[..^1]; }
                    for (var index = 0; index < text.Length; index++)
                        if (char.IsSurrogate(text[index]) && (!char.IsHighSurrogate(text[index]) || ++index >= text.Length || !char.IsLowSurrogate(text[index])))
                            throw new InvalidDataException("Programming storage contains invalid Unicode.");
                    if (text.Length != 0)
                        await emitter.EmitAsync(Frame(w => { w.WriteString("part", part); w.WriteNumber("row", row); w.WriteNumber("column", ordinal); w.WriteString("text", text); w.WriteBoolean("last", false); }), token).ConfigureAwait(false);
                }
            }
            await emitter.EmitAsync(Frame(w => { w.WriteString("part", part); w.WriteNumber("row", row); w.WriteBoolean("end", true); }), token).ConfigureAwait(false);
            row = checked(row + 1);
        }
        await emitter.EmitAsync(Frame(w => { w.WriteString("part", part); w.WriteNumber("row", row); w.WriteBoolean("complete", true); }), token).ConfigureAwait(false);
    }

    internal sealed class Consumer(params string[] parts)
    {
        private readonly Dictionary<string, List<object[]>> records = parts.ToDictionary(p => p, _ => new List<object[]>());
        private int component, column;
        private long row, chunks, bytes;
        private readonly List<object> cells = [];
        private StringBuilder? text;
        private bool done;
        private string? refusalKind, refusal;
        internal Task AcceptAsync(JsonElement chunk, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (done || chunk.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid Programming stream state.");
            chunks = checked(chunks + 1); bytes = checked(bytes + Utf8.GetByteCount(chunk.GetRawText()));
            var part = chunk.GetProperty("part").GetString();
            void Members(params string[] names)
            {
                var actual = chunk.EnumerateObject().Select(p => p.Name).ToArray();
                if (actual.Length != names.Length || actual.Distinct(StringComparer.Ordinal).Count() != actual.Length || actual.Any(p => !names.Contains(p, StringComparer.Ordinal)))
                    throw new InvalidDataException("Invalid Programming stream members.");
            }
            if (part == "refusal")
            {
                Members("part", "kind", "message"); refusalKind = chunk.GetProperty("kind").GetString(); refusal = chunk.GetProperty("message").GetString();
                if (refusalKind is not ("argument" or "state" or "data") || refusal is null) throw new InvalidDataException("Invalid Programming refusal.");
                records.Clear(); cells.Clear(); text = null; done = true; return Task.CompletedTask;
            }
            if (part == "done")
            {
                Members("part"); if (component != parts.Length || column != 0 || cells.Count != 0 || text is not null) throw new InvalidDataException("Incomplete Programming stream.");
                done = true; return Task.CompletedTask;
            }
            if (component >= parts.Length || part != parts[component] || chunk.GetProperty("row").GetInt64() != row)
                throw new InvalidDataException("Programming stream ordering changed.");
            var layout = Layout(part!);
            if (chunk.TryGetProperty("complete", out var complete))
            {
                Members("part", "row", "complete"); if (!complete.GetBoolean() || column != 0 || cells.Count != 0 || text is not null) throw new InvalidDataException("Incomplete Programming rows.");
                component++; row = 0; return Task.CompletedTask;
            }
            if (chunk.TryGetProperty("end", out var end))
            {
                Members("part", "row", "end"); if (!end.GetBoolean() || column != layout.Length || text is not null) throw new InvalidDataException("Incomplete Programming row.");
                records[part!].Add(cells.ToArray()); cells.Clear(); column = 0; row = checked(row + 1); return Task.CompletedTask;
            }
            if (column >= layout.Length || chunk.GetProperty("column").GetInt32() != column) throw new InvalidDataException("Programming stream column changed.");
            if (layout[column] == 's')
            {
                Members("part", "row", "column", "text", "last"); text ??= new(); text.Append(chunk.GetProperty("text").GetString() ?? throw new InvalidDataException("Null Programming text."));
                if (chunk.GetProperty("last").GetBoolean()) { cells.Add(text.ToString()); text = null; column++; }
            }
            else
            {
                Members("part", "row", "column", "number"); cells.Add(chunk.GetProperty("number").GetInt64()); column++;
            }
            return Task.CompletedTask;
        }
        internal void Complete(OwnedDatabaseJsonStreamReceiptV1 receipt)
        {
            if (!done || receipt.ChunksAccepted != chunks || receipt.ChunksDelivered != chunks || receipt.Utf8BytesDelivered != bytes)
                throw new InvalidDataException("Programming stream completion was not verified.");
            if (refusal is not null)
                throw refusalKind switch { "argument" => new ArgumentException(refusal), "data" => new InvalidDataException(refusal), _ => new InvalidOperationException(refusal) };
        }
        private static string S(object[] r, int i) => (string)r[i];
        private static long L(object[] r, int i) => (long)r[i];
        private static DateTimeOffset D(object[] r, int i) => DateTimeOffset.Parse(S(r, i));
        internal long Number(string part) => L(records[part].Single(), 0);
        internal ProgrammingProjectSummary Summary()
        {
            var rows = records["project"]; if (rows.Count != 1) throw new InvalidDataException("Programming project metadata is missing."); var r = rows[0];
            return new(S(r, 0), S(r, 1), S(r, 2), S(r, 3), D(r, 4), D(r, 5), checked((int)L(r, 6)), checked((int)L(r, 7)));
        }
        internal ProgrammingProjectDetails Details()
        {
            var groups = records["items"].Select(r => new ProgrammingWorkItem(L(r, 0), L(r, 1), S(r, 2), S(r, 3), S(r, 4), S(r, 5), S(r, 6), JsonSerializer.Deserialize<string[]>(S(r, 7)) ?? [], D(r, 8)))
                .GroupBy(i => i.MilestoneId).ToDictionary(g => g.Key, g => (IReadOnlyList<ProgrammingWorkItem>)g.ToArray());
            var milestones = records["milestones"].Select(r => { var items = groups.GetValueOrDefault(L(r, 0), []); return new ProgrammingMilestone(L(r, 0), checked((int)L(r, 1)), S(r, 2), S(r, 3), ProgrammingLibrary.MilestoneStatus(items), items); }).ToArray();
            var decisions = records["decisions"].Select(r => new ProgrammingDecision(L(r, 0), S(r, 1), S(r, 2), S(r, 3), D(r, 4))).ToArray();
            var checks = records["checks"].Select(r => new ProgrammingCheck(L(r, 0), S(r, 1), S(r, 2), S(r, 3), S(r, 4), D(r, 5))).ToArray();
            return new(Summary(), milestones, decisions, checks);
        }
    }
}
