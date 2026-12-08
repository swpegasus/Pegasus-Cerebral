using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cerebral.Contracts;
using Cerebral.Contracts.Models;
using Cerebral.Core;
using Cerebral.Worker;

namespace Cerebral.Worker.Tests;

/// <summary>Two opt-in native CPU/text conformance requests. Never dispatches generated actions.</summary>
internal static class PreparedReasoningSchemaProbeChecks
{
    private const string Marker = "CPU_SCHEMA_CHECK=221";
    private const string SystemPrompt = "Return exactly one complete JSON object matching the supplied response schema. Use private reasoning only in the provider reasoning channel. Do not use Markdown, tools, or actions outside the response.";
    private const string UserPrompt = "Calculate 13 * 17. Return exactly one final JSON action whose text is CPU_SCHEMA_CHECK=221.";
    private const string TinySchema = """{"type":"object","properties":{"action":{"type":"string","const":"final"},"text":{"type":"string","const":"CPU_SCHEMA_CHECK=221"}},"required":["action","text"],"additionalProperties":false}""";
    private const string ErrorPrefix = "Reasoning did not return one structured JSON object; output was not adopted.";
    private const int ReserveMb = 4096;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions ReportJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    internal static async Task<int> RunAsync(string packetPath)
    {
        var report = new RunReport();
        var heldInputs = new List<FileStream>();
        FileStream? marker = null;
        ModelRuntime? runtime = null;
        Packet? packet = null;
        var rootOwned = false;
        var stage = "packet";
        using var overall = new CancellationTokenSource(TimeSpan.FromMinutes(13));
        try
        {
            packet = ReadPacket(packetPath, heldInputs, out var packetSha);
            report.ProbeId = packet.ProbeId;
            report.PacketSha256 = packetSha;
            report.SchemaSha256 = packet.SchemaSha256;
            report.TinySchemaSha256 = Hash(Utf8.GetBytes(TinySchema));
            report.PromptSha256 = Hash(Utf8.GetBytes(SystemPrompt + "\n" + UserPrompt));
            report.ModelSha256 = packet.ModelSha256;
            report.NativeSha256 = [packet.ServerSha256, packet.ImplementationSha256, packet.CommonSha256];
            stage = "root";
            marker = CreateOwnedRoot(packet, packetSha);
            rootOwned = true;
            stage = "input-pins";
            await HoldPinnedAsync(packet.ModelPath, packet.ModelLength, packet.ModelSha256, heldInputs, overall.Token);
            await HoldPinnedAsync(packet.ServerPath, null, packet.ServerSha256, heldInputs, overall.Token);
            var nativeDirectory = Path.GetDirectoryName(packet.ServerPath)!;
            await HoldPinnedAsync(Path.Combine(nativeDirectory, "llama-server-impl.dll"), null, packet.ImplementationSha256, heldInputs, overall.Token);
            await HoldPinnedAsync(Path.Combine(nativeDirectory, "llama-common.dll"), null, packet.CommonSha256, heldInputs, overall.Token);
            // Do not opt into a native mode which retains or exposes generated text.
            foreach (var variable in new[] { "LLAMA_SERVER_SLOTS_DEBUG", "LLAMA_TRACE" })
            {
                var value = Environment.GetEnvironmentVariable(variable);
                if (!string.IsNullOrEmpty(value) && value != "0") throw new Unavailable("native-debug-environment");
            }
            stage = "memory-preflight";
            var modelId = "schema-probe-" + packet.ProbeId;
            var model = ModelMetadataDefaults.Apply(new ModelRecord
            {
                Id = modelId, Name = "Task-owned CPU text schema probe", Path = packet.ModelPath,
                SizeBytes = packet.ModelLength, ChatTemplate = null, StopSequences = [],
                VisionProjectorPath = null, GpuLayers = 0, ParallelRequests = 1,
                AutomaticContextSizing = false, ContextTokens = 8192, MaximumContextTokens = 8192, IdleMinutes = 0
            }, GgufMetadataInspector.Inspect(packet.ModelPath, overall.Token), true, true);
            // This diagnostic requires the embedded template, rather than inferring a fallback.
            if (!model.HasEmbeddedChatTemplate || model.ChatTemplate is not null || model.StopSequences.Count != 0)
                throw new Unavailable("embedded-template-unavailable");
            var estimate = ModelCapacity.Estimate(model);
            var hardware = await HardwareProbe.ReadAsync(overall.Token);
            var plan = ModelCapacity.Plan(model, hardware, ReserveMb);
            var memoryBefore = new MemoryReport(estimate.WeightsMb, estimate.KvCacheMb, estimate.RuntimeReserveMb,
                estimate.FullPlacementMb, hardware.SystemAvailableMb, plan.EstimatedRemainingMb, null);
            report.Memory = memoryBefore;
            // Fixed normal loading reports headroom; this extra conservative test fence refuses
            // unknown/insufficient RAM rather than pretending the observation is a reservation.
            if (estimate.FullPlacementMb is null || hardware.SystemAvailableMb is null ||
                plan.MemoryPool != "System memory" || plan.ContextTokens != 8192 || plan.ParallelRequests != 1 ||
                plan.EstimatedRemainingMb is null or < 0)
                throw new Unavailable("ram-preflight-unavailable");
            var dataRoot = Path.Combine(packet.Root, "data");
            RequireAbsent(dataRoot);
            var store = new StateStore(dataRoot);
            if (!DatabaseLocations.SamePath(store.DirectoryPath, dataRoot) ||
                !ScopedFilePolicy.IsWithin(store.DatabasePath, dataRoot) ||
                !ScopedFilePolicy.IsWithin(store.EngineDatabasePath, dataRoot))
                throw new Unavailable("private-database-scope");
            store.Put("model", modelId, model);
            var settings = new HostSettings { InstallationId = packet.ProbeId, LlamaServerPath = packet.ServerPath, ReservedMemoryMb = ReserveMb };
            runtime = new ModelRuntime(store, () => settings, new EventHub());
            stage = "load";
            using (var loading = CancellationTokenSource.CreateLinkedTokenSource(overall.Token))
            {
                loading.CancelAfter(TimeSpan.FromMinutes(5));
                var loaded = await runtime.LoadAsync(modelId, loading.Token);
                if (loaded.ContextTokens != 8192 || loaded.GpuLayers != 0 || loaded.ParallelRequests != 1 ||
                    loaded.AutomaticContextSizing || loaded.VisionProjectorPath is not null)
                    throw new Unavailable("loaded-configuration-mismatch");
            }
            var context = runtime.Accounting.Snapshot().Entries
                .Where(entry => entry.ModelId == modelId && entry.Kind == ModelOwnershipKind.LocalContext).ToArray();
            if (context.Length != 1 || context[0].ProcessId is not { } pid || context[0].InstanceId is not { } instance)
                throw new Unavailable("owned-native-identity");
            using (var process = Process.GetProcessById(pid))
            {
                var image = process.MainModule?.FileName;
                if (image is null || !DatabaseLocations.SamePath(image, packet.ServerPath))
                    throw new Unavailable("owned-native-image");
                report.NativeProcess = new(pid, process.StartTime.ToUniversalTime().Ticks, image, instance);
            }
            var bindingMatches = await runtime.WithOwnerRuntimeSnapshotAsync(modelId, observed =>
                observed.InstanceState == "present" && observed.InstanceId == instance &&
                observed.LaunchBinding is { GpuLayers: 0, ParallelRequests: 1, MaximumContextTokens: 8192, VisionProjectorPath: null } &&
                observed.EffectiveContext is { MeasuredContextTokens: 8192 }, overall.Token);
            if (!bindingMatches) throw new Unavailable("loaded-binding-unavailable");
            stage = "post-load-memory";
            var afterLoad = await HardwareProbe.ReadAsync(overall.Token);
            report.Memory = memoryBefore with { SystemAvailableAfterLoadMb = afterLoad.SystemAvailableMb };
            if (afterLoad.SystemAvailableMb is null or < ReserveMb) throw new Unavailable("ram-postload-unavailable");
            RequireIdle(runtime, modelId, instance);
            using var tiny = JsonDocument.Parse(TinySchema);
            using var actual = JsonDocument.Parse(packet.SchemaJson, new JsonDocumentOptions { MaxDepth = 32 });
            var schemas = new[] { tiny.RootElement, actual.RootElement };
            for (var index = 0; index < 2; index++)
            {
                stage = "case-" + (index + 1);
                var memory = await HardwareProbe.ReadAsync(overall.Token);
                if (memory.SystemAvailableMb is null or < ReserveMb) throw new Unavailable("ram-before-case-unavailable");
                var result = await RunCaseAsync(runtime, modelId, instance, index + 1, schemas[index], overall.Token);
                report.Cases.Add(result);
                WriteReport(packet.Root, index == 0 ? "case-1.json" : "case-2.json", result);
                if (result.Unavailable is not null) throw new Unavailable("case-unavailable");
                RequireIdle(runtime, modelId, instance);
            }
        }
        catch (Exception error) when (Ordinary(error))
        {
            report.Primary = FailureFor(stage, error);
        }
        finally
        {
            // Await both original normal cleanup attempts independently, even if the first fails.
            // Never abandon an owned stop at a test deadline, kill by name, or start a replacement.
            if (runtime is not null)
            {
                try
                {
                    if (packet is null) throw new InvalidOperationException();
                    await runtime.UnloadAsync("schema-probe-" + packet.ProbeId, CancellationToken.None, force: false);
                    report.UnloadConfirmed = !runtime.IsLoaded("schema-probe-" + packet.ProbeId);
                }
                catch (Exception error) when (Ordinary(error)) { report.Cleanup.Add(FailureFor("unload", error)); }
                try { await runtime.DisposeAsync(); report.DisposeCompleted = true; }
                catch (Exception error) when (Ordinary(error)) { report.Cleanup.Add(FailureFor("dispose", error)); }
                var final = runtime.Accounting.Snapshot();
                report.FinalAccountingEntries = final.Entries.Length;
                report.FinalUnknownOwnership = final.UnknownOwnership;
                report.CleanupConfirmed = report.UnloadConfirmed && report.DisposeCompleted &&
                    final.Entries.Length == 0 && final.UnknownOwnership == 0 && report.Cleanup.Count == 0;
            }
            for (var index = heldInputs.Count - 1; index >= 0; index--)
                try { heldInputs[index].Dispose(); }
                catch (Exception error) when (Ordinary(error)) { report.Cleanup.Add(FailureFor("input-dispose", error)); }
            try { marker?.Dispose(); }
            catch (Exception error) when (Ordinary(error)) { report.Cleanup.Add(FailureFor("marker-dispose", error)); }
        }
        report.ExitCode = report.Primary is not null || report.Cleanup.Count != 0 ||
            !report.CleanupConfirmed || report.Cases.Count != 2 || report.Cases.Any(item => item.Unavailable is not null)
            ? 2 : report.Cases.All(item => item.ObservedConformance == true) ? 0 : 1;
        if (rootOwned && packet is not null)
        {
            try { WriteReport(packet.Root, "final.json", report); }
            catch (Exception error) when (Ordinary(error))
            {
                report.ExitCode = 2;
                SafeDiagnostic("report", error.GetType().Name);
            }
        }
        else if (report.Primary is { } primary) SafeDiagnostic(primary.Stage, primary.Type);
        Console.WriteLine("Native CPU text schema probe: exit=" + report.ExitCode +
            "; observedCases=" + report.Cases.Count + "; no agent action was executed.");
        return report.ExitCode;
    }

    private static async Task<CaseReport> RunCaseAsync(ModelRuntime runtime, string modelId, string instance,
        int number, JsonElement schema, CancellationToken overall)
    {
        var report = new CaseReport { Number = number, SchemaSha256 = Hash(Utf8.GetBytes(schema.GetRawText())), ExpectedFinalSchemaProof = true };
        IPreparedModelGeneration? prepared = null;
        using var timer = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        using var requestToken = CancellationTokenSource.CreateLinkedTokenSource(overall, timer.Token);
        var elapsed = Stopwatch.StartNew();
        var stage = "preparation";
        try
        {
            RequireIdle(runtime, modelId, instance);
            var request = new ModelGenerationRequest(modelId,
                [new("system", [new TextContentPart(SystemPrompt)]), new("user", [new TextContentPart(UserPrompt)])],
                8192, 512, Temperature: 0.2, ResponseSchema: schema) { ReasoningTokens = 1024 };
            prepared = await runtime.PrepareAsync(request, requestToken.Token);
            report.Prepared = prepared.Metadata;
            if (prepared.Metadata.InstanceId != instance || prepared.Metadata.AdapterId != "llama.cpp.prepared.reasoning.text" ||
                prepared.Metadata.AdapterVersion != "1.0.0" || prepared.Metadata.EffectiveContext != 8192 ||
                prepared.Metadata.ResponseBudget != 512 || prepared.Metadata.ReasoningReserveTokens != 1024 ||
                prepared.Metadata.CombinedGenerationBudget != 1536 || prepared.Metadata.IsBudgetClamped)
                throw new Unavailable("prepared-metadata-mismatch");
            var preparations = runtime.Accounting.Snapshot().Entries.Where(entry =>
                entry.Kind == ModelOwnershipKind.LocalPreparation && entry.ModelId == modelId).ToArray();
            if (preparations.Length != 1 || preparations[0].InstanceId != instance || preparations[0].LeaseId is null)
                throw new Unavailable("preparation-identity-unavailable");
            report.PreparationOwnershipId = preparations[0].Id;
            report.LeaseId = preparations[0].LeaseId;
            stage = "generation";
            report.GenerationAttempted = true;
            var result = await prepared.GenerateAsync(null, requestToken.Token);
            report.Finish = result.Finish.ToString().ToLowerInvariant();
            report.GeneratedTokens = result.GeneratedTokens;
            report.EvaluatedTokens = result.EvaluatedTokens;
            report.SafeError = Classify(result.Error);
            if (result.Finish == ModelGenerationFinish.Stop && result.Error is null)
            {
                using var document = JsonDocument.Parse(result.Text);
                report.RootKind = Kind(document.RootElement.ValueKind);
                report.MatchesExpectedFinal = MatchesExpected(document.RootElement);
                // This proves the one fixed expected result against the prechecked unique final
                // branch. An unexpected action is not declared invalid against all nine branches.
                report.ObservedConformance = report.MatchesExpectedFinal ? true : null;
                report.AdoptedOutputSha256 = Hash(Utf8.GetBytes(result.Text));
            }
            else
            {
                report.RootKind = report.SafeError.Root;
                if (result.Finish is not (ModelGenerationFinish.Length or ModelGenerationFinish.Unknown) ||
                    result.Finish == ModelGenerationFinish.Unknown && report.SafeError.Code is not ("json-parse" or "json-non-object" or "visible-empty" or "visible-tags" or "structured-tags"))
                    report.Unavailable = new("generation", "provider-unavailable", "ModelGenerationResult");
            }
        }
        catch (Exception error) when (Ordinary(error))
        {
            if (error is ModelContextLimitException limited) report.Prepared = limited.Metadata;
            report.Unavailable = FailureFor(stage, error);
        }
        finally
        {
            if (prepared is not null)
                try { await prepared.DisposeAsync(); }
                catch (Exception error) when (Ordinary(error)) { report.Unavailable ??= FailureFor("preparation-dispose", error); }
            try { report.ReturnedOwnership = RequireIdle(runtime, modelId, instance); }
            catch (Exception error) when (Ordinary(error)) { report.Unavailable ??= FailureFor("case-release", error); }
            report.ElapsedMilliseconds = elapsed.ElapsedMilliseconds;
        }
        return report;
    }

    private static OwnershipReport RequireIdle(ModelRuntime runtime, string modelId, string instance)
    {
        var accounting = runtime.Accounting.Snapshot();
        var slots = runtime.ObserveManagedSlots();
        var row = slots.Models.SingleOrDefault(item => item.ModelId == modelId && item.InstanceId == instance);
        if (accounting.UnknownOwnership != 0 || accounting.LogicalPreparations != 0 ||
            accounting.Entries.Any(entry => entry.Kind != ModelOwnershipKind.LocalContext || entry.InstanceId != instance ||
                entry.Phase != ModelOwnershipPhase.Ready) ||
            accounting.LocalContexts != 1 || slots.State != "observed" || slots.Truncated ||
            row is not { InstanceState: "present", AllocatedSlots: 1, ManagedAvailableSlots: 1, ManagedQuarantinedSlots: 0 })
            throw new Unavailable("owned-runtime-not-idle");
        return new(accounting.ProcessGenerationId, accounting.Revision, accounting.LocalContexts,
            accounting.LogicalPreparations, accounting.UnknownOwnership, 1, 1, 0);
    }

    private static bool MatchesExpected(JsonElement value) => value.ValueKind == JsonValueKind.Object &&
        value.EnumerateObject().Count() == 2 &&
        value.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.String && action.GetString() == "final" &&
        value.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String && text.GetString() == Marker;

    private static SafeError Classify(string? error)
    {
        if (error is null) return new("none", null, "unknown");
        if (error.Length > ErrorPrefix.Length && error.Length <= ErrorPrefix.Length + 256 &&
            error.StartsWith(ErrorPrefix, StringComparison.Ordinal))
        {
            var suffix = error[ErrorPrefix.Length..];
            var match = Regex.Match(suffix,
                @"^ \[json-rejection/1 reason=(parse|non-object) root=(unknown|array|string|number|true|false|null) nativeFinish=stop utf16Length=([0-9]+) line=([0-9]+|na) byte=([0-9]+|na)\]$",
                RegexOptions.CultureInvariant);
            if (match.Success && int.TryParse(match.Groups[3].Value, out var length) && length is >= 0 and <= 2_000_000 &&
                Position(match.Groups[4].Value) && Position(match.Groups[5].Value) &&
                (match.Groups[1].Value == "parse" ? match.Groups[2].Value == "unknown" :
                    match.Groups[2].Value != "unknown" && match.Groups[4].Value == "na" && match.Groups[5].Value == "na"))
                return new(match.Groups[1].Value == "parse" ? "json-parse" : "json-non-object",
                    ErrorPrefix + suffix, match.Groups[2].Value);
        }
        // Other exact output-adoption refusals are classified only for this diagnostic.
        // This is not an execution/retry proof or a change to the adapter's Unknown outcome.
        return error switch
        {
            "Reasoning completed without visible content; verify template separation." => new("visible-empty", null, "unknown"),
            "Reasoning returned unseparated tagged content; output was not adopted." => new("visible-tags", null, "unknown"),
            "Reasoning returned tagged content inside its structured action; output was not adopted." => new("structured-tags", null, "object"),
            _ => new("other-provider-error", null, "unknown")
        };

        static bool Position(string value) => value == "na" ||
            long.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed >= 0;
    }

    private static Packet ReadPacket(string input, List<FileStream> held, out string packetSha)
    {
        var path = FullPath(input);
        if (Path.GetFileName(path) != "reasoning-schema-probe.packet.json") throw new InvalidDataException();
        var parent = Path.GetDirectoryName(path)!;
        var workspace = Path.GetFullPath(Environment.CurrentDirectory);
        var allowed = Path.Combine(workspace, "build", "PluginFeatureBridge-20261201");
        if (!File.Exists(Path.Combine(workspace, "Pegasus.Cerebral.slnx")) ||
            !ScopedFilePolicy.IsWithin(parent, allowed) || DatabaseLocations.SamePath(parent, allowed))
            throw new InvalidDataException();
        var stream = OpenRead(path); held.Add(stream);
        if (stream.Length is < 1 or > 384 * 1024) throw new InvalidDataException();
        var bytes = new byte[(int)stream.Length]; stream.ReadExactly(bytes);
        var text = Utf8.GetString(bytes);
        if (text.Length != 0 && text[0] == '\uFEFF') throw new InvalidDataException();
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 32 });
        Unique(document.RootElement);
        var value = document.RootElement;
        Fields(value, "schemaVersion", "probeId", "scratchRoot", "model", "native", "workflowSchema");
        if (!value.GetProperty("schemaVersion").TryGetInt32(out var version) || version != 1) throw new InvalidDataException();
        var probeId = Text(value, "probeId");
        if (!Guid.TryParseExact(probeId, "N", out _) || probeId != probeId.ToLowerInvariant()) throw new InvalidDataException();
        var root = FullPath(Text(value, "scratchRoot"));
        if (!DatabaseLocations.SamePath(root, Path.Combine(parent, "runtime-" + probeId))) throw new InvalidDataException();
        RequireAbsent(root);
        var model = value.GetProperty("model"); Fields(model, "path", "expectedLength", "sha256");
        if (!model.GetProperty("expectedLength").TryGetInt64(out var length) || length <= 0) throw new InvalidDataException();
        var native = value.GetProperty("native"); Fields(native, "serverPath", "serverSha256", "implementationSha256", "commonSha256");
        var server = FullPath(Text(native, "serverPath"));
        if (Path.GetFileName(server) != "llama-server.exe") throw new InvalidDataException();
        var schema = value.GetProperty("workflowSchema"); Fields(schema, "json", "sha256");
        var schemaJson = Text(schema, "json");
        var schemaBytes = Utf8.GetBytes(schemaJson);
        if (schemaBytes.Length is < 1 or > 64 * 1024 || Hash(schemaBytes) != Digest(schema, "sha256")) throw new InvalidDataException();
        using var schemaDocument = JsonDocument.Parse(schemaJson, new JsonDocumentOptions { MaxDepth = 32 });
        Unique(schemaDocument.RootElement);
        ProveExpectedFinal(schemaDocument.RootElement);
        packetSha = Hash(bytes);
        return new(probeId, root, FullPath(Text(model, "path")), length, Digest(model, "sha256"), server,
            Digest(native, "serverSha256"), Digest(native, "implementationSha256"), Digest(native, "commonSha256"),
            schemaJson, Digest(schema, "sha256"));
    }

    private static void ProveExpectedFinal(JsonElement schema)
    {
        if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("oneOf", out var alternatives) ||
            alternatives.ValueKind != JsonValueKind.Array || alternatives.GetArrayLength() != 9) throw new InvalidDataException();
        Fields(schema, "oneOf");
        var finalBranches = 0;
        foreach (var branch in alternatives.EnumerateArray())
        {
            if (branch.ValueKind != JsonValueKind.Object || Text(branch, "type") != "object") throw new InvalidDataException();
            var properties = branch.GetProperty("properties");
            var name = Text(properties.GetProperty("action"), "const");
            // Existing non-final actions may have multiple variants (for example history).
            // Only final must be unique for the one fixed expected-output proof.
            if (name != "final") continue;
            finalBranches++;
            Fields(branch, "type", "properties", "required", "additionalProperties");
            Fields(properties, "action", "text");
            var action = properties.GetProperty("action"); Fields(action, "const");
            var text = properties.GetProperty("text"); Fields(text, "type", "minLength", "maxLength");
            if (Text(text, "type") != "string" || !text.GetProperty("minLength").TryGetInt32(out var minimum) ||
                !text.GetProperty("maxLength").TryGetInt32(out var maximum) || minimum != 1 || maximum != 32768 ||
                Marker.EnumerateRunes().Count() < minimum || Marker.EnumerateRunes().Count() > maximum ||
                branch.GetProperty("additionalProperties").ValueKind != JsonValueKind.False)
                throw new InvalidDataException();
            var required = branch.GetProperty("required");
            if (required.ValueKind != JsonValueKind.Array || required.GetArrayLength() != 2 ||
                required.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String) ||
                !required.EnumerateArray().Select(item => item.GetString()).ToHashSet(StringComparer.Ordinal).SetEquals(["action", "text"]))
                throw new InvalidDataException();
        }
        if (finalBranches != 1) throw new InvalidDataException();
    }

    private static FileStream CreateOwnedRoot(Packet packet, string packetSha)
    {
        RequireAbsent(packet.Root);
        Directory.CreateDirectory(packet.Root);
        ScopedFilePolicy.RejectLinks(packet.Root);
        if (Directory.EnumerateFileSystemEntries(packet.Root).Any()) throw new InvalidDataException();
        var stream = new FileStream(Path.Combine(packet.Root, "owner.json"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, packet.ProbeId, packetSha256 = packetSha }, ReportJson);
            stream.Write(bytes); stream.Flush(true);
            if (Directory.EnumerateFileSystemEntries(packet.Root).Any(path => Path.GetFileName(path) != "owner.json")) throw new InvalidDataException();
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private static async Task HoldPinnedAsync(string path, long? length, string expectedHash,
        List<FileStream> held, CancellationToken token)
    {
        var stream = OpenRead(path); held.Add(stream);
        if (length is { } expected && stream.Length != expected) throw new InvalidDataException();
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token));
        if (hash != expectedHash) throw new InvalidDataException();
        stream.Position = 0;
    }

    private static FileStream OpenRead(string path)
    {
        ScopedFilePolicy.RejectLinks(path);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        try { ScopedFilePolicy.RejectLinks(path); return stream; }
        catch { stream.Dispose(); throw; }
    }

    private static string FullPath(string value)
    {
        if (value.Length is < 1 or > 4096 || value.Any(char.IsControl) || !Path.IsPathFullyQualified(value) ||
            value.StartsWith("\\\\", StringComparison.Ordinal) || value.IndexOf(':', 2) >= 0) throw new InvalidDataException();
        var full = Path.GetFullPath(value);
        if (!value.Equals(full, ScopedFilePolicy.PathComparison)) throw new InvalidDataException();
        ScopedFilePolicy.RejectLinks(full);
        return full;
    }

    private static void RequireAbsent(string path)
    {
        ScopedFilePolicy.RejectLinks(path);
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        throw new InvalidDataException();
    }

    private static void Fields(JsonElement value, params string[] expected)
    {
        if (value.ValueKind != JsonValueKind.Object || value.EnumerateObject().Count() != expected.Length ||
            value.EnumerateObject().Any(field => !expected.Contains(field.Name, StringComparer.Ordinal))) throw new InvalidDataException();
    }

    private static void Unique(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException();
                Unique(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) Unique(item);
    }

    private static string Text(JsonElement value, string name) => value.GetProperty(name).ValueKind == JsonValueKind.String
        ? value.GetProperty(name).GetString()! : throw new InvalidDataException();
    private static string Digest(JsonElement value, string name)
    {
        var text = Text(value, name);
        if (text.Length != 64 || text.Any(character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw new InvalidDataException();
        return text;
    }
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string Kind(JsonValueKind kind) => kind switch
    {
        JsonValueKind.Object => "object", JsonValueKind.Array => "array", JsonValueKind.String => "string",
        JsonValueKind.Number => "number", JsonValueKind.True => "true", JsonValueKind.False => "false",
        JsonValueKind.Null => "null", _ => "unknown"
    };
    private static bool Ordinary(Exception error) => error is not (OutOfMemoryException or StackOverflowException or AccessViolationException);
    private static Failure FailureFor(string stage, Exception error) => new(stage, error is Unavailable unavailable ? unavailable.Code : "unavailable", error.GetType().Name);
    private static void SafeDiagnostic(string stage, string type)
    {
        try { Console.Error.WriteLine("Native schema probe unavailable: stage=" + stage + "; type=" + type + "."); }
        catch (Exception error) when (Ordinary(error)) { }
    }
    private static void WriteReport(string root, string name, object value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, ReportJson);
        if (bytes.Length > 32 * 1024) throw new InvalidDataException();
        var path = Path.Combine(root, name);
        ScopedFilePolicy.RejectLinks(path);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        file.Write(bytes); file.Flush(true);
    }

    private sealed class Unavailable(string code) : Exception { internal string Code { get; } = code; }
    private sealed record Packet(string ProbeId, string Root, string ModelPath, long ModelLength, string ModelSha256,
        string ServerPath, string ServerSha256, string ImplementationSha256, string CommonSha256, string SchemaJson, string SchemaSha256);
    private sealed record Failure(string Stage, string Code, string Type);
    private sealed record SafeError(string Code, string? Diagnostic, string Root);
    private sealed record ProcessIdentity(int ProcessId, long StartUtcTicks, string Image, string InstanceId);
    private sealed record MemoryReport(long WeightsMb, long? KvCacheMb, long RuntimeReserveMb, long? FullPlacementMb,
        long? SystemAvailableBeforeLoadMb, long? EstimatedRemainingMb, long? SystemAvailableAfterLoadMb);
    private sealed record OwnershipReport(string ProcessGenerationId, long Revision, int LocalContexts,
        int LogicalPreparations, int UnknownOwnership, int AllocatedSlots, int AvailableSlots, int QuarantinedSlots);
    private sealed class CaseReport
    {
        public int Number { get; init; }
        public string SchemaSha256 { get; init; } = "";
        public PreparedModelMetadata? Prepared { get; set; }
        public string? PreparationOwnershipId { get; set; }
        public string? LeaseId { get; set; }
        public bool GenerationAttempted { get; set; }
        public string Finish { get; set; } = "unavailable";
        public int? GeneratedTokens { get; set; }
        public int? EvaluatedTokens { get; set; }
        public SafeError SafeError { get; set; } = new("not-observed", null, "unknown");
        public string RootKind { get; set; } = "unknown";
        public bool MatchesExpectedFinal { get; set; }
        public bool ExpectedFinalSchemaProof { get; init; }
        public bool? ObservedConformance { get; set; }
        public string? AdoptedOutputSha256 { get; set; }
        public long ElapsedMilliseconds { get; set; }
        public OwnershipReport? ReturnedOwnership { get; set; }
        public Failure? Unavailable { get; set; }
    }
    private sealed class RunReport
    {
        public string Schema { get; } = "cerebral.prepared-reasoning-schema-probe-report/1";
        public string EvidenceTier { get; } = "Private normal ModelRuntime / native CPU text-only conformance; not installed GPU concurrency, multimodal configuration or business-workflow recovery.";
        public string ProbeId { get; set; } = "";
        public string PacketSha256 { get; set; } = "";
        public string SchemaSha256 { get; set; } = "";
        public string TinySchemaSha256 { get; set; } = "";
        public string PromptSha256 { get; set; } = "";
        public string ModelSha256 { get; set; } = "";
        public string[] NativeSha256 { get; set; } = [];
        public int GpuLayers { get; } = 0;
        public int ParallelRequests { get; } = 1;
        public int ContextTokens { get; } = 8192;
        public int ReservedMemoryMb { get; } = ReserveMb;
        public double Temperature { get; } = 0.2;
        public int ReasoningReserveTokens { get; } = 1024;
        public int VisibleResponseTokens { get; } = 512;
        public string MemoryScope { get; } = "Point-in-time conservative estimate and RAM observations; not a reservation or proof of zero GPU memory use.";
        public bool ProjectorIncluded { get; } = false;
        public bool AutomaticContextSizing { get; } = false;
        public MemoryReport? Memory { get; set; }
        public ProcessIdentity? NativeProcess { get; set; }
        public List<CaseReport> Cases { get; } = [];
        public Failure? Primary { get; set; }
        public List<Failure> Cleanup { get; } = [];
        public bool UnloadConfirmed { get; set; }
        public bool DisposeCompleted { get; set; }
        public bool CleanupConfirmed { get; set; }
        public int? FinalAccountingEntries { get; set; }
        public int? FinalUnknownOwnership { get; set; }
        public int ExitCode { get; set; } = 2;
    }
}
