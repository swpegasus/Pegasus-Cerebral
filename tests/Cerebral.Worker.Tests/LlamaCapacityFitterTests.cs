using System.Collections.Concurrent;
using Cerebral.Core;

namespace Cerebral.Worker.Tests;

internal static class LlamaCapacityFitterTests
{
    public static void Run()
    {
        var assertions = 0;
        void Check(bool value, string name)
        {
            if (!value) throw new Exception("FAIL: " + name);
            assertions++;
            Console.WriteLine("PASS: " + name);
        }

        Check(LlamaCapacityFitter.ParseContext("diagnostic\n-c 248320 -ngl -1\n", 1, 262_144) == 248_320,
            "llama-fit-params short context argument becomes the effective per-slot context");
        Check(LlamaCapacityFitter.ParseContext("--ctx-size=131072 --parallel 2", 2, 262_144) == 65_536,
            "a fitted total context is divided across explicit parallel slots");
        Check(LlamaCapacityFitter.ParseContext("-c 248320", 1, 32_768) == 32_768,
            "the optional automatic context ceiling limits a larger runtime fit");
        Check(LlamaCapacityFitter.ParseContext("-ngl -1", 1, 262_144) is null &&
              LlamaCapacityFitter.ParseContext("-c nope", 1, 262_144) is null,
            "missing or malformed runtime context output fails closed to the conservative planner");
        Check(LlamaCapacityFitter.ParseLoadedContext(["initializing, n_slots = 1, n_ctx_slot = 248320, kv_unified = 'false'"]) == 248_320,
            "the server's reported per-slot context can correct the stored effective budget");
        Check(LlamaCapacityFitter.RuntimeCalibrationMb == 1_536,
            "automatic fitting retains a bounded runtime allowance beyond the user-configured reserve");
        Check(LlamaCapacityFitter.FitTargetMemoryMb(new() { ReservedMemoryMb = 1_024 }) == 2_560 &&
              LlamaCapacityFitter.FitTargetMemoryMb(new() { ReservedMemoryMb = 1_024 }, 700) == 3_260 &&
              LlamaCapacityFitter.FitTargetMemoryMb(new() { ReservedMemoryMb = 0 }) == 0,
            "retry calibration increases the runtime target without overriding an explicit zero reserve");
        var automatic = new ModelRecord
        {
            Path = "model.gguf", ContextTokens = 1_024, RecommendedContextTokens = 16_384,
            NativeContextTokens = 262_144, ParallelRequests = 2, GpuLayers = -1,
            AutomaticContextSizing = true, VisionProjectorPath = "projector.gguf"
        };
        var serverArguments = ModelRuntime.ServerArguments(automatic, 26_267, 2_560);
        var fitContextIndex = serverArguments.ToList().IndexOf("--fit-ctx");
        var requestedContextIndex = serverArguments.ToList().IndexOf("--ctx-size");
        Check(fitContextIndex >= 0 && serverArguments[fitContextIndex + 1] == "32768" &&
              requestedContextIndex >= 0 && serverArguments[requestedContextIndex + 1] == "32768" &&
              serverArguments.Contains("--fit-target") && serverArguments.Contains("--mmproj"),
            "the real server launch repairs a previously reduced automatic context and preserves that floor across every slot");
        Check(LlamaCapacityFitter.CompanionArguments(automatic, 2_560) is null,
            "a declared projector refuses a main-model-only companion fit instead of losing projector costs");
        var missingRuntime = new HostSettings { LlamaServerPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "llama-server.exe"), ReservedMemoryMb = 1_024 };
        var projectorFallback = LlamaCapacityFitter.FitAsync(automatic, missingRuntime, CancellationToken.None).GetAwaiter().GetResult();
        Check(projectorFallback.ContextTokens is null &&
              projectorFallback.Basis.Contains("cannot account", StringComparison.Ordinal) &&
              projectorFallback.Basis.Contains("does not include projector memory", StringComparison.Ordinal) &&
              projectorFallback.Basis.Contains("post-load reserve", StringComparison.Ordinal),
            "the real fitting entry point reports the projector limitation before touching an absent companion");
        automatic.VisionProjectorPath = "";
        Check(LlamaCapacityFitter.CompanionArguments(automatic, 2_560) is null,
            "an invalid but declared projector cannot silently become a text-only fit");
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            var refused = false;
            try { LlamaCapacityFitter.FitAsync(automatic, missingRuntime, cancelled.Token).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { refused = true; }
            Check(refused, "pre-cancelled fitting preserves cancellation instead of returning a fallback result");
        }
        automatic.VisionProjectorPath = null;
        automatic.Path = Path.Combine("fixture model", "model's.gguf");
        var companionArguments = LlamaCapacityFitter.CompanionArguments(automatic, 3_260)!;
        Check(companionArguments.SequenceEqual(new[] { "--model", automatic.Path, "--parallel", "2", "--n-gpu-layers", "auto", "--fit", "on", "--fit-target", "3260", "--fit-ctx", "32768" }),
            "text-only fitting sends a separately bounded model path, calibrated reserve and total two-slot context");
        foreach (var placement in new[] { (Layers: 0, Expected: "0"), (Layers: 17, Expected: "17"), (Layers: -1, Expected: "auto") })
        {
            automatic.GpuLayers = placement.Layers;
            companionArguments = LlamaCapacityFitter.CompanionArguments(automatic, 3_260)!;
            serverArguments = ModelRuntime.ServerArguments(automatic, 26_267, 3_260);
            var serverPlacementIndex = serverArguments.ToList().IndexOf("--n-gpu-layers");
            Check(companionArguments.SequenceEqual(new[]
                {
                    "--model", automatic.Path, "--parallel", "2", "--n-gpu-layers", placement.Expected,
                    "--fit", "on", "--fit-target", "3260", "--fit-ctx", "32768"
                }) && serverPlacementIndex >= 0 && serverPlacementIndex + 1 < serverArguments.Count &&
                serverArguments[serverPlacementIndex + 1] == placement.Expected &&
                serverArguments.Count(argument => argument == "--n-gpu-layers") == 1,
                $"companion placement {placement.Expected} matches the actual server while retaining reserve and total context arguments");
        }
        automatic.MaximumContextTokens = 8_192;
        companionArguments = LlamaCapacityFitter.CompanionArguments(automatic, 2_560)!;
        Check(companionArguments[companionArguments.ToList().IndexOf("--fit-ctx") + 1] == "16384",
            "a lower declared automatic ceiling caps each companion slot before total context is constructed");
        automatic.MaximumContextTokens = 0;
        var unavailable = LlamaCapacityFitter.FitAsync(automatic, missingRuntime, CancellationToken.None).GetAwaiter().GetResult();
        Check(unavailable.ContextTokens is null && unavailable.Basis.Contains("unavailable", StringComparison.Ordinal),
            "a missing text-only companion retains the explicit conservative fallback");
        automatic.VisionProjectorPath = "projector.gguf";
        automatic.AutomaticContextSizing = false;
        automatic.ContextTokens = 8_192;
        serverArguments = ModelRuntime.ServerArguments(automatic, 26_267, 2_560);
        fitContextIndex = serverArguments.ToList().IndexOf("--fit-ctx");
        Check(fitContextIndex >= 0 && serverArguments[fitContextIndex + 1] == "16384",
            "manual context sizing preserves the configured per-request context instead of substituting the recommendation");
        var runtimeDirectory = Path.GetFullPath(Path.Combine("fixture", "runtime"));
        Check(LlamaProcessEnvironment.ComposeLibraryPath(runtimeDirectory, null, '|') == runtimeDirectory,
            "a Linux native runtime directory becomes the complete library path when no inherited path exists");
        Check(LlamaProcessEnvironment.ComposeLibraryPath(runtimeDirectory, $"other|{runtimeDirectory}|more", '|') == $"{runtimeDirectory}|other|more",
            "the bundled native runtime directory is first and deduplicated ahead of inherited library paths");

        CheckNativeLayerObservations(Check);

        Console.WriteLine($"Llama capacity fitter: {assertions} deterministic checks passed (argument, fitting-entry-point, captured-text and numeric telemetry retention fixtures; no companion process, model, GPU or inference)." );
    }

    private static void CheckNativeLayerObservations(Action<bool, string> check)
    {
        var log = new ConcurrentQueue<string>();
        var layers = new ModelRuntime.NativeLayerObservation();
        check(layers.Snapshot is null, "numeric layer telemetry starts unobserved");
        ModelRuntime.AppendNativeLog(log, layers, null);
        ModelRuntime.AppendNativeLog(log, layers, "--n-gpu-layers 0");
        check(layers.Snapshot is null && log.Count == 1,
            "null output and requested CPU placement never fabricate an observed zero");
        ModelRuntime.AppendNativeLog(log, layers, "load_tensors: offloaded 0/41 layers to GPU");
        check(layers.Snapshot is { Resolved: 0, Total: 41 },
            "captured native-format zero is retained as an observed numeric pair");
        ModelRuntime.AppendNativeLog(log, layers, "LOAD_TENSORS: OFFLOADED\t17 / 41\tLAYERS to GPU");
        check(layers.Snapshot is { Resolved: 17, Total: 41 },
            "numeric telemetry preserves the existing case and whitespace parser behavior");

        var retained = layers.Snapshot;
        ModelRuntime.AppendNativeLog(log, layers, null);
        check(ReferenceEquals(layers.Snapshot, retained),
            "a null stream terminator cannot clear an already observed numeric pair");
        foreach (var line in new[]
        {
            "unrelated diagnostic", "offloaded nope/41 layers", "offloaded -1/41 layers",
            "offloaded 1/-41 layers", "offloaded 2147483648/2147483648 layers",
            "offloaded 1/2147483648 layers", "offloaded 42/41 layers", "offloaded 0/0 layers"
        })
        {
            ModelRuntime.AppendNativeLog(log, layers, line);
            check(ReferenceEquals(layers.Snapshot, retained),
                $"invalid captured layer text cannot overwrite a valid observation: {line}");
        }

        for (var index = 0; index < 96; index++)
            ModelRuntime.AppendNativeLog(log, layers, $"later unrelated diagnostic {index}");
        check(log.Count == 60 && log.All(line => !line.Contains("offloaded", StringComparison.OrdinalIgnoreCase)) &&
            ReferenceEquals(layers.Snapshot, retained),
            "numeric telemetry survives actual shared-ingress eviction from the unchanged sixty-line ring");
        ModelRuntime.AppendNativeLog(log, layers, "offloaded 31/73 layers to GPU");
        check(layers.Snapshot is { Resolved: 31, Total: 73 } && !ReferenceEquals(layers.Snapshot, retained),
            "a later actual-format observation replaces the complete numeric pair");

        var otherLog = new ConcurrentQueue<string>();
        var other = new ModelRuntime.NativeLayerObservation();
        check(other.Snapshot is null, "a separate instance holder starts unobserved after another holder has data");
        ModelRuntime.AppendNativeLog(otherLog, other, "offloaded 0/41 layers to GPU");
        check(other.Snapshot is { Resolved: 0, Total: 41 } && layers.Snapshot is { Resolved: 31, Total: 73 },
            "two instance holders cannot reuse or overwrite one another's layer observation");
        var replacement = new ModelRuntime.NativeLayerObservation();
        check(replacement.Snapshot is null, "replacement-instance telemetry never inherits the previous numeric pair");

        var boundedLog = new ConcurrentQueue<string>();
        var bounded = new ModelRuntime.NativeLayerObservation();
        ModelRuntime.AppendNativeLog(boundedLog, bounded, new string('x', 1000) + " offloaded 0/41 layers");
        check(bounded.Snapshot is null && boundedLog.Single().Length == 1000,
            "text beyond the unchanged thousand-character ingress bound cannot manufacture telemetry");
        ModelRuntime.AppendNativeLog(boundedLog, bounded, new string('x', 970) + " offloaded 0/41 layers");
        check(bounded.Snapshot is { Resolved: 0, Total: 41 } && boundedLog.All(line => line.Length <= 1000),
            "a complete native-format observation within the existing line bound remains readable");

        var concurrentLog = new ConcurrentQueue<string>();
        var concurrent = new ModelRuntime.NativeLayerObservation();
        ModelRuntime.AppendNativeLog(concurrentLog, concurrent, "offloaded 0/41 layers");
        var coherent = 1;
        Parallel.For(0, 2048, index =>
        {
            ModelRuntime.AppendNativeLog(concurrentLog, concurrent,
                index % 2 == 0 ? "offloaded 17/43 layers" : "offloaded 31/73 layers");
            var snapshot = concurrent.Snapshot;
            if (snapshot is not ({ Resolved: 0, Total: 41 } or { Resolved: 17, Total: 43 } or { Resolved: 31, Total: 73 }))
                Interlocked.Exchange(ref coherent, 0);
        });
        check(coherent == 1 && concurrentLog.Count <= 60,
            "concurrent captured-text append/read operations expose only complete observed pairs and bounded raw history");
    }
}
