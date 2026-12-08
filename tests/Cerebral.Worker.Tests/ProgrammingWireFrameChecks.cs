using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Cerebral.Core;
using Cerebral.Programming;

namespace Cerebral.Worker.Tests;

// Diagnostic only: a valid observation may report unequal positive frames. No filesystem,
// endpoint, Worker, provider, DB, package or collectible lifetime is exercised here.
internal static class ProgrammingWireFrameChecks
{
    private sealed record Probe(string Quote, string UnicodeHtmlBackslash, decimal Amount, JsonElement RawNumber,
        DateTimeOffset Offset, DateTimeOffset Utc, string OffsetText, string UtcText, string? NullMember,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OmittedMember = null);

    private sealed class Frame
    {
        internal byte[]? Bytes;
        internal bool TaskAcquired, TaskTerminal, Written, HeaderValid;
        internal bool StreamDisposed, CancellationDisposed;
        internal bool CleanupSucceeded = true;
        internal bool Complete => TaskAcquired && TaskTerminal && Written && HeaderValid && StreamDisposed && CancellationDisposed && CleanupSucceeded;
    }

    internal static async Task<int> RunAsync()
    {
        var identityVerified = false;
        var noncollectibleVerified = false;
        var optionsVerified = false;
        var observationComplete = false;
        var cleanupSucceeded = true;
        var reorderStructuralEqual = false;
        var reorderNumericRawEqual = false;
        JsonElement oldData = default, detached = default, newData = default;
        JsonDocument? rawNumberDocument = null, reorderedDocument = null;
        Frame? oldFrame = null, newFrame = null, changedFrame = null, reorderedFrame = null;
        try
        {
            var module = typeof(ProgrammingServicePlugin).Assembly;
            var test = typeof(ProgrammingWireFrameChecks).Assembly;
            noncollectibleVerified = !module.IsCollectible && !test.IsCollectible &&
                !typeof(Probe).Assembly.IsCollectible && !typeof(CommandResult).Assembly.IsCollectible &&
                typeof(Probe).Assembly == test && !module.IsDynamic && !test.IsDynamic;
            if (!noncollectibleVerified) throw new InvalidOperationException();
            // The only reflection target/read: the actual stored outward options from the
            // referenced Programming module. No method invocation or selectable metadata API.
            var boundary = module.GetType("Cerebral.Programming.ProgrammingJson", throwOnError: true)!;
            var field = boundary.GetField("Outward", BindingFlags.Static | BindingFlags.Public |
                BindingFlags.NonPublic | BindingFlags.DeclaredOnly) ?? throw new InvalidOperationException();
            identityVerified = module.GetName().Name == "Cerebral.Programming" && boundary.Assembly == module &&
                boundary.Module == typeof(ProgrammingServicePlugin).Module && field.DeclaringType == boundary &&
                field.Module == boundary.Module && field.IsStatic && field.IsInitOnly &&
                field.FieldType == typeof(JsonSerializerOptions);
            if (!identityVerified) throw new InvalidOperationException();
            var actualOutward = field.GetValue(null) as JsonSerializerOptions ?? throw new InvalidOperationException();
            optionsVerified = actualOutward.IsReadOnly && actualOutward.WriteIndented &&
                ReferenceEquals(actualOutward.PropertyNamingPolicy, JsonNamingPolicy.CamelCase) &&
                !ReferenceEquals(actualOutward, CerebralJson.Options) &&
                actualOutward.TypeInfoResolver is DefaultJsonTypeInfoResolver;
            if (!optionsVerified) throw new InvalidOperationException();

            rawNumberDocument = JsonDocument.Parse("1e+02");
            var dto = new Probe("a\"b", "雪😀 <>& \\", 1.2300m, rawNumberDocument.RootElement.Clone(),
                new DateTimeOffset(2026, 12, 6, 1, 2, 3, TimeSpan.FromHours(2)),
                new DateTimeOffset(2026, 12, 6, 1, 2, 3, TimeSpan.Zero),
                "2026-12-06T01:02:03+02:00", "2026-12-06T01:02:03+00:00", null);
            object typedDto = dto;
            // Exact old path ONCE; the constructor must not serialize oldData again.
            oldData = CerebralJson.Element(typedDto);
            var oldResult = new CommandResult(true, oldData);
            // This is the actual one-line ProgrammingJson.Element body, using its stored
            // options. The static object type matches the production helper parameter.
            detached = JsonSerializer.SerializeToElement(typedDto, actualOutward).Clone();
            var newResult = CommandResult.Ok(detached);
            newData = newResult.Data;
            oldFrame = await CaptureFrameAsync(oldResult).ConfigureAwait(false);
            newFrame = await CaptureFrameAsync(newResult).ConfigureAwait(false);

            object changedDto = dto with { Amount = 1.2301m };
            var changed = JsonSerializer.SerializeToElement(changedDto, actualOutward).Clone();
            changedFrame = await CaptureFrameAsync(CommandResult.Ok(changed)).ConfigureAwait(false);

            // Reorder only. Original property value raw text preserves both decimal scale
            // and raw exponent input; no serializer rewrites the negative control values.
            var properties = detached.EnumerateObject().ToArray();
            if (properties.Length < 2) throw new InvalidOperationException();
            var reorderedJson = "{" + string.Join(",", properties.Reverse().Select(property =>
                JsonSerializer.Serialize(property.Name) + ":" + property.Value.GetRawText())) + "}";
            reorderedDocument = JsonDocument.Parse(reorderedJson);
            var reordered = reorderedDocument.RootElement;
            reorderStructuralEqual = JsonElement.DeepEquals(detached, reordered);
            reorderNumericRawEqual = detached.GetProperty("amount").GetRawText() == reordered.GetProperty("amount").GetRawText() &&
                detached.GetProperty("rawNumber").GetRawText() == reordered.GetProperty("rawNumber").GetRawText();
            reorderedFrame = await CaptureFrameAsync(CommandResult.Ok(reordered)).ConfigureAwait(false);
            observationComplete = oldFrame.Complete && newFrame.Complete && changedFrame.Complete && reorderedFrame.Complete;
        }
        catch { observationComplete = false; }
        finally
        {
            // Independently release both owned documents. Each frame helper independently
            // awaits its original task and releases its stream/CTS before returning.
            if (reorderedDocument is not null)
                try { reorderedDocument.Dispose(); } catch { cleanupSucceeded = false; }
            if (rawNumberDocument is not null)
                try { rawNumberDocument.Dispose(); } catch { cleanupSucceeded = false; }
        }
        cleanupSucceeded = cleanupSucceeded && new[] { oldFrame, newFrame, changedFrame, reorderedFrame }
            .All(frame => frame is null || frame.CleanupSucceeded);
        var positiveEqual = Equal(oldFrame?.Bytes, newFrame?.Bytes);
        var decimalDifferent = Equal(newFrame?.Bytes, changedFrame?.Bytes) is false;
        var reorderedDifferent = Equal(newFrame?.Bytes, reorderedFrame?.Bytes) is false;
        var negativeControlsVerified = observationComplete && decimalDifferent && reorderStructuralEqual &&
            reorderNumericRawEqual && reorderedDifferent;
        var validObservation = identityVerified && noncollectibleVerified && optionsVerified && observationComplete &&
            cleanupSucceeded && negativeControlsVerified;
        try
        {
            var report = new
            {
                schema = "cerebral.programming-wire-frame-observation/1", status = "observed",
                validObservation, identityVerified, noncollectibleVerified, optionsVerified, cleanupSucceeded,
                observationComplete, negativeControlsVerified, positiveFrameEqual = positiveEqual,
                intermediateDetachedEqualsOld = RawEqual(oldData, detached),
                intermediateHostDataEqualsOld = RawEqual(oldData, newData),
                intermediateSemanticEqual = ObjectSemanticEqual(oldData, newData),
                offsetRawEqual = FieldRawEqual(oldData, newData, "offset"), utcRawEqual = FieldRawEqual(oldData, newData, "utc"),
                offsetTextRawEqual = FieldRawEqual(oldData, newData, "offsetText"), utcTextRawEqual = FieldRawEqual(oldData, newData, "utcText"),
                quoteRawEqual = FieldRawEqual(oldData, newData, "quote"), unicodeRawEqual = FieldRawEqual(oldData, newData, "unicodeHtmlBackslash"),
                decimalRawEqual = FieldRawEqual(oldData, newData, "amount"), rawNumberRawEqual = FieldRawEqual(oldData, newData, "rawNumber"),
                oldOffsetRawMatchesString = PairRawEqual(oldData, "offset", "offsetText"),
                newOffsetRawMatchesString = PairRawEqual(newData, "offset", "offsetText"),
                oldUtcRawMatchesString = PairRawEqual(oldData, "utc", "utcText"),
                newUtcRawMatchesString = PairRawEqual(newData, "utc", "utcText"),
                offsetValueMatchesString = StringPairEqual(oldData, "offset", "offsetText"),
                utcValueMatchesString = StringPairEqual(oldData, "utc", "utcText"),
                nullMemberPresentBoth = NullMemberPresent(oldData) && NullMemberPresent(newData),
                omittedAbsentBoth = OmittedAbsent(oldData) && OmittedAbsent(newData),
                changedDecimalFrameDifferent = decimalDifferent, reorderedStructuralEqual = reorderStructuralEqual,
                reorderedNumericRawEqual = reorderNumericRawEqual, reorderedFrameDifferent = reorderedDifferent,
                oldFrame = Metadata(oldFrame), newFrame = Metadata(newFrame), changedDecimalFrame = Metadata(changedFrame),
                reorderedFrame = Metadata(reorderedFrame),
                positiveFirstDifferentOffset = FirstDifference(oldFrame?.Bytes, newFrame?.Bytes),
                changedDecimalFirstDifferentOffset = FirstDifference(newFrame?.Bytes, changedFrame?.Bytes),
                reorderedFirstDifferentOffset = FirstDifference(newFrame?.Bytes, reorderedFrame?.Bytes)
            };
            var output = JsonSerializer.SerializeToUtf8Bytes(report);
            if (output.Length + 1 > 8192) return 1;
            Console.Out.Write(System.Text.Encoding.UTF8.GetString(output) + "\n");
        }
        catch { return 1; }
        // Exit0 means a valid diagnostic observation, never positive wire compatibility.
        // In particular positiveFrameEqual=false is reported rather than forced to pass.
        return validObservation ? 0 : 1;
    }

    private static async Task<Frame> CaptureFrameAsync(CommandResult result)
    {
        var observation = new Frame();
        MemoryStream? stream = null;
        CancellationTokenSource? cancellation = null;
        Task? originalWrite = null;
        try
        {
            stream = new MemoryStream();
            cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            originalWrite = LocalWorkerProtocol.WriteAsync(stream, result, cancellation.Token);
            observation.TaskAcquired = originalWrite is not null;
            if (originalWrite is null) return observation;
            await originalWrite.ConfigureAwait(false);
            observation.Written = true;
            observation.Bytes = stream.ToArray();
            observation.HeaderValid = observation.Bytes.Length > sizeof(int) &&
                BinaryPrimitives.ReadInt32LittleEndian(observation.Bytes.AsSpan(0, sizeof(int))) == observation.Bytes.Length - sizeof(int) &&
                observation.Bytes.Length - sizeof(int) <= LocalWorkerProtocol.MaximumFrameBytes;
        }
        catch { observation.Written = false; }
        finally
        {
            if (originalWrite is not null)
            {
                if (!originalWrite.IsCompleted)
                    try { await originalWrite.ConfigureAwait(false); } catch { observation.Written = false; }
                observation.TaskTerminal = originalWrite.IsCompleted;
            }
            if (stream is not null)
                try { stream.Dispose(); observation.StreamDisposed = true; } catch { observation.CleanupSucceeded = false; }
            if (cancellation is not null)
                try { cancellation.Dispose(); observation.CancellationDisposed = true; } catch { observation.CleanupSucceeded = false; }
        }
        return observation;
    }

    private static object Metadata(Frame? frame) => new
    {
        taskAcquired = frame?.TaskAcquired ?? false, taskTerminal = frame?.TaskTerminal ?? false,
        written = frame?.Written ?? false, headerValid = frame?.HeaderValid ?? false,
        streamDisposed = frame?.StreamDisposed ?? false, cancellationDisposed = frame?.CancellationDisposed ?? false,
        cleanupSucceeded = frame?.CleanupSucceeded ?? false,
        length = frame?.Bytes?.Length,
        sha256 = frame?.Bytes is { } bytes ? Convert.ToHexStringLower(SHA256.HashData(bytes)) : null
    };
    private static bool? Equal(byte[]? left, byte[]? right) => left is null || right is null ? null : left.AsSpan().SequenceEqual(right);
    private static int? FirstDifference(byte[]? left, byte[]? right)
    {
        if (left is null || right is null) return null;
        for (var index = 0; index < Math.Min(left.Length, right.Length); index++) if (left[index] != right[index]) return index;
        return left.Length == right.Length ? -1 : Math.Min(left.Length, right.Length);
    }
    private static bool? RawEqual(JsonElement left, JsonElement right) =>
        left.ValueKind == JsonValueKind.Undefined || right.ValueKind == JsonValueKind.Undefined ? null : left.GetRawText() == right.GetRawText();
    private static bool? ObjectSemanticEqual(JsonElement left, JsonElement right) =>
        left.ValueKind != JsonValueKind.Object || right.ValueKind != JsonValueKind.Object ? null : JsonElement.DeepEquals(left, right);
    private static bool? FieldRawEqual(JsonElement left, JsonElement right, string name) =>
        left.ValueKind != JsonValueKind.Object || right.ValueKind != JsonValueKind.Object ||
        !left.TryGetProperty(name, out var a) || !right.TryGetProperty(name, out var b) ? null : a.GetRawText() == b.GetRawText();
    private static bool? PairRawEqual(JsonElement value, string first, string second) =>
        value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(first, out var a) || !value.TryGetProperty(second, out var b)
            ? null : a.GetRawText() == b.GetRawText();
    private static bool? StringPairEqual(JsonElement value, string first, string second) =>
        value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(first, out var a) || !value.TryGetProperty(second, out var b) ||
        a.ValueKind != JsonValueKind.String || b.ValueKind != JsonValueKind.String ? null : a.GetString() == b.GetString();
    private static bool NullMemberPresent(JsonElement value) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty("nullMember", out var member) && member.ValueKind == JsonValueKind.Null;
    private static bool OmittedAbsent(JsonElement value) => value.ValueKind == JsonValueKind.Object && !value.TryGetProperty("omittedMember", out _);
}
