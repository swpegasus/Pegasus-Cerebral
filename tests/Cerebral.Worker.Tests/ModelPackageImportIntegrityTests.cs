using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cerebral.Core;
using Cerebral.Tools;
using Cerebral.Worker;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cerebral.Worker.Tests;

public static class ModelPackageImportIntegrityTests
{
    public static async Task<int> RunAsync(string privateParent)
    {
        if (!Path.IsPathFullyQualified(privateParent)) throw new ArgumentException("Use an absolute private fixture parent.");
        var parent = Path.GetFullPath(privateParent);
        var root = Path.Combine(parent, "model-package-integrity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var checks = 0;
        void Check(bool value, string label) { if (!value) throw new Exception(label); checks++; }
        try
        {
            var bytesA = Package("original");
            var bytesB = Package("replacement");
            var shaA = Convert.ToHexStringLower(SHA256.HashData(bytesA));
            var shaB = Convert.ToHexStringLower(SHA256.HashData(bytesB));
            var source = Path.Combine(root, "input.CerebralLLM");
            await File.WriteAllBytesAsync(source, bytesA);

            // Exercise the real shared command without starting its scheduler, Worker,
            // model process or provider. All inputs are tiny synthetic ZIP/GGUF fixtures.
            var store = new StateStore(Path.Combine(root, "state"));
            var configuration = new Configuration(store);
            var settings = configuration.Get(); settings.ModelDirectory = Path.Combine(root, "repository");
            Directory.CreateDirectory(settings.ModelDirectory); configuration.Save(settings);
            var events = new EventHub();
            await using var runtime = new ModelRuntime(store, configuration.Get, events);
            await using var tools = new ToolDispatcher(configuration.Get);
            using var scheduler = new JobScheduler(store, configuration, new NoExecutor(), runtime, events,
                NullLogger<JobScheduler>.Instance);
            var commands = new CommandDispatcher(store, configuration, runtime, scheduler, tools, events);
            async Task<CommandResult> Call(object request) =>
                await commands.ExecuteAsync(new("models.package.import", CerebralJson.Element(request)));
            int Registered() => store.List<ModelRecord>("model").Count;
            int DestinationFiles() => Directory.EnumerateFiles(settings.ModelDirectory, "*", SearchOption.AllDirectories).Count();
            var beforeRows = Registered(); var beforeFiles = DestinationFiles();
            var mismatch = await Call(new { path = source, expectedSha256 = shaB });
            Check(!mismatch.Success && mismatch.Error?.Contains("SHA-256", StringComparison.Ordinal) == true,
                "A mismatched reviewed archive is refused by the actual Worker command.");
            Check(Registered() == beforeRows && DestinationFiles() == beforeFiles,
                "Hash mismatch creates no model registration, partial weight or destination file.");

            foreach (object malformed in new object[]
            {
                new { path = source, expectedSha256 = "" },
                new { path = source, expectedSha256 = new string('A', 64) },
                new { path = source, expectedSha256 = " " + shaA },
                new { path = source, expectedSha256 = (string?)null },
                new { path = source, expectedSha256 = 42 },
                new { path = source, expectedsha256 = shaA }
            })
            {
                var refused = await Call(malformed);
                Check(!refused.Success && refused.Error?.Contains("expectedSha256", StringComparison.Ordinal) == true,
                    "Malformed digest presence is refused rather than downgraded to legacy import.");
            }
            using (var duplicated = JsonDocument.Parse("{\"path\":" + JsonSerializer.Serialize(source) +
                ",\"expectedSha256\":\"" + shaA + "\",\"expectedSha256\":\"" + shaA + "\"}"))
            {
                var duplicate = await commands.ExecuteAsync(new("models.package.import", duplicated.RootElement));
                Check(!duplicate.Success, "Duplicate digest fields are refused.");
            }
            Check(Registered() == beforeRows && DestinationFiles() == beforeFiles, "Malformed digests have no import side effects.");

            // The production opener transfers its ONE verified stream to ZipArchive.
            var heldPath = Path.Combine(root, "held.CerebralLLM");
            await File.WriteAllBytesAsync(heldPath, bytesA);
            using (var held = await ModelPackageImportIntegrity.OpenAsync(heldPath, shaA, default))
            {
                var replaced = false;
                try
                {
                    File.Move(heldPath, heldPath + ".original");
                    await File.WriteAllBytesAsync(heldPath, bytesB);
                    replaced = true;
                }
                catch (IOException) when (OperatingSystem.IsWindows())
                {
                    // FileShare.Read denies replacement of the held source on Windows.
                }
                using var input = held.GetEntry("model.gguf")!.Open();
                using var content = new MemoryStream(); await input.CopyToAsync(content);
                Check(content.ToArray().SequenceEqual(Gguf("original")),
                    "Verified ZIP parsing reads original bytes from the held stream, never reopens a replacement path.");
                Check(replaced ? File.ReadAllBytes(heldPath).SequenceEqual(bytesB) : File.ReadAllBytes(heldPath).SequenceEqual(bytesA),
                    "Source replacement is either denied while held or cannot redirect the admitted archive.");
            }
            using (var canceled = new CancellationTokenSource())
            {
                canceled.Cancel();
                try { using var unused = await ModelPackageImportIntegrity.OpenAsync(source, shaA, canceled.Token); throw new Exception("Canceled hashing opened an archive."); }
                catch (OperationCanceledException) { checks++; }
            }

            // Compatibility qualification uses synthetic data only, never real model weights.
            var pinned = await Call(new { path = source, expectedSha256 = shaA });
            Check(pinned.Success, "Matching canonical reviewed digest admits the synthetic package.");
            var pinnedModel = CerebralJson.Read<ModelRecord>(pinned.Data);
            Check(pinnedModel.State == "unloaded" && !runtime.IsLoaded(pinnedModel.Id) &&
                File.ReadAllBytes(pinnedModel.Path).SequenceEqual(Gguf("original")),
                "Pinned import retains existing layout/GGUF admission and leaves synthetic weights unloaded.");
            var legacy = await Call(new { path = source });
            Check(legacy.Success && CerebralJson.Read<ModelRecord>(legacy.Data).State == "unloaded",
                "Explicit legacy path-only callers still work and do not acquire a hash-pinned claim.");

            var reviewed = configuration.Get();
            foreach (object malformed in new object[]
            {
                new { path = source, expectedSettingsRevision = reviewed.Revision },
                new { path = source, expectedModelDirectory = reviewed.ModelDirectory },
                new { path = source, expectedSettingsRevision = -1, expectedModelDirectory = reviewed.ModelDirectory },
                new { path = source, expectedSettingsRevision = "0", expectedModelDirectory = reviewed.ModelDirectory },
                new { path = source, expectedSettingsRevision = (int?)null, expectedModelDirectory = reviewed.ModelDirectory },
                new { path = source, expectedSettingsRevision = reviewed.Revision, expectedModelDirectory = "relative" },
                new { path = source, expectedsettingsrevision = reviewed.Revision, expectedModelDirectory = reviewed.ModelDirectory },
                new { path = source, expectedSettingsRevision = (long)int.MaxValue + 1, expectedModelDirectory = reviewed.ModelDirectory }
            })
            {
                var refused = await Call(malformed);
                Check(!refused.Success && refused.Error?.Contains("expected", StringComparison.Ordinal) == true,
                    "Malformed or partial repository pins cannot fall back to legacy import.");
            }
            using (var duplicatePin = JsonDocument.Parse("{\"path\":" + JsonSerializer.Serialize(source) +
                ",\"expectedSettingsRevision\":" + reviewed.Revision + ",\"expectedSettingsRevision\":" + reviewed.Revision +
                ",\"expectedModelDirectory\":" + JsonSerializer.Serialize(reviewed.ModelDirectory) + "}"))
            {
                var duplicate = await commands.ExecuteAsync(new("models.package.import", duplicatePin.RootElement));
                Check(!duplicate.Success, "Duplicate repository pins are refused.");
            }
            var registeredBeforeWait = Registered();
            var filesBeforeWait = DestinationFiles();
            Check(registeredBeforeWait == beforeRows + 2 && filesBeforeWait == beforeFiles + 2,
                "Malformed repository pins created no additional registrations or destination files.");

            // Hold the existing real import gate, start the actual command, then change
            // settings through the normal command before releasing the queued import.
            var gate = (SemaphoreSlim)(typeof(CommandDispatcher).GetField("modelFiles", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(commands) ?? throw new Exception("Model import gate missing."));
            await gate.WaitAsync();
            Task<CommandResult> delayed;
            try
            {
                delayed = Call(new { path = source, expectedSha256 = shaA,
                    expectedSettingsRevision = reviewed.Revision, expectedModelDirectory = reviewed.ModelDirectory });
                Check(!delayed.IsCompleted, "Reviewed import is delayed before destination mutation by the real modelFiles gate.");
                var changed = configuration.Get();
                changed.ModelDirectory = Path.Combine(root, "repository-next");
                var saved = await commands.ExecuteAsync(new("settings.save", CerebralJson.Element(changed)));
                Check(saved.Success, "Concurrent repository change uses the normal validated settings command.");
            }
            finally { gate.Release(); }
            var stale = await delayed.WaitAsync(TimeSpan.FromSeconds(10));
            Check(!stale.Success && stale.Error?.Contains("Reviewed model repository", StringComparison.Ordinal) == true,
                "Queued reviewed import revalidates settings and repository after its wait.");
            var current = configuration.Get();
            Check(Registered() == registeredBeforeWait && DestinationFiles() == filesBeforeWait &&
                !Directory.EnumerateFiles(current.ModelDirectory, "*", SearchOption.AllDirectories).Any(),
                "Refused delayed import creates no registration or file in either repository.");
            var staleRevision = await Call(new { path = source, expectedSettingsRevision = reviewed.Revision,
                expectedModelDirectory = current.ModelDirectory });
            Check(!staleRevision.Success, "Settings revision is required even when the repository string matches.");
            var staleDirectory = await Call(new { path = source, expectedSettingsRevision = current.Revision,
                expectedModelDirectory = reviewed.ModelDirectory });
            Check(!staleDirectory.Success, "Reviewed repository is required even when the settings revision matches.");

            var visionSource = Path.Combine(root, "vision.CerebralLLM");
            var visionBytes = Package("vision", projector: true);
            await File.WriteAllBytesAsync(visionSource, visionBytes);
            var vision = await Call(new { path = visionSource,
                expectedSha256 = Convert.ToHexStringLower(SHA256.HashData(visionBytes)),
                expectedSettingsRevision = current.Revision, expectedModelDirectory = current.ModelDirectory });
            Check(vision.Success, "Current complete repository pins admit a tiny two-component package.");
            var visionModel = CerebralJson.Read<ModelRecord>(vision.Data);
            Check(Path.GetDirectoryName(visionModel.Path) == current.ModelDirectory &&
                Path.GetDirectoryName(visionModel.VisionProjectorPath) == current.ModelDirectory &&
                File.ReadAllBytes(visionModel.Path).SequenceEqual(Gguf("vision")) &&
                File.ReadAllBytes(visionModel.VisionProjectorPath!).SequenceEqual(Gguf("projector")) &&
                visionModel.State == "unloaded" && !runtime.IsLoaded(visionModel.Id),
                "Both exact synthetic outputs use the same captured repository and remain unloaded.");

            var field = typeof(CommandDispatcher).GetField("ModelPackageImportOperation", BindingFlags.NonPublic | BindingFlags.Static)
                ?? throw new Exception("Model package import descriptor is missing.");
            var descriptor = (WorkerWorkflows.OperationDescriptor)field.GetValue(null)!;
            var schema = descriptor.InputSchema;
            Check(schema.GetProperty("required").EnumerateArray().Select(x => x.GetString()).SequenceEqual(new[] { "path" }) &&
                schema.GetProperty("properties").GetProperty("expectedSha256").GetProperty("pattern").GetString() == "^[0-9a-f]{64}$",
                "Discovery advertises exact optional digest while requiring only the legacy path.");
            Check(schema.GetProperty("dependentRequired").GetProperty("expectedSettingsRevision")[0].GetString() == "expectedModelDirectory" &&
                schema.GetProperty("dependentRequired").GetProperty("expectedModelDirectory")[0].GetString() == "expectedSettingsRevision",
                "Discovery advertises repository pins as an optional complete pair.");
            Check(descriptor.RequiredCapabilities.SequenceEqual(new[] { "administration" }),
                "Import discovery preserves ordinary administration permission requirements.");
            return checks;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            var resolved = Path.GetFullPath(root);
            if (!resolved.StartsWith(parent.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Fixture cleanup escaped its private parent.");
            if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
        }
    }

    private static byte[] Package(string marker, bool projector = false)
    {
        using var bytes = new MemoryStream();
        using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            var package = new ModelPackage
            {
                Version = projector ? 2 : 1,
                Package = new() { Id = "synthetic-integrity", Version = "1.0", SettingsMode = "defaults" },
                Model = new() { Name = "Synthetic integrity fixture", ContextTokens = 4096, ParallelRequests = 1,
                    VisionProjectorPath = projector ? ModelPackageContract.ProjectorName : null }
            };
            using (var manifest = archive.CreateEntry("manifest.json", CompressionLevel.NoCompression).Open())
                JsonSerializer.Serialize(manifest, package, CerebralJson.Options);
            using (var weights = archive.CreateEntry("model.gguf", CompressionLevel.NoCompression).Open())
                weights.Write(Gguf(marker));
            if (projector)
            {
                using var component = archive.CreateEntry(ModelPackageContract.ProjectorName, CompressionLevel.NoCompression).Open();
                component.Write(Gguf("projector"));
            }
        }
        return bytes.ToArray();
    }

    private static byte[] Gguf(string marker)
    {
        using var data = new MemoryStream(); using var writer = new BinaryWriter(data, Encoding.UTF8, leaveOpen: true);
        writer.Write("GGUF"u8.ToArray()); writer.Write((uint)3); writer.Write((ulong)0); writer.Write((ulong)0);
        writer.Write(Encoding.UTF8.GetBytes(marker)); writer.Flush(); return data.ToArray();
    }

    private sealed class NoExecutor : IAgentExecutor
    {
        public Func<SubmitJobRequest, AgentJob>? SubmitHelper { get; set; }
        public Func<bool>? ForegroundPending { get; set; }
        public Task RunAsync(AgentJob job, CancellationToken token) => throw new Exception("No model execution permitted in integrity fixtures.");
    }
}
