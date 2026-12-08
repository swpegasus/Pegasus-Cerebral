using System.Text;
using System.Text.Json;
using Cerebral.Client;
using Cerebral.Contracts.Collaboration;
using Cerebral.Core;
using Cerebral.Worker;

namespace Cerebral.Worker.Tests;

/// <summary>Unit-only parser/schema/presentation checks using deterministic registry callbacks.
/// No installed owner is captured; no Worker/store/pipe/model/provider is created or invoked.</summary>
internal static class OwnerTaskCommandLineChecks
{
    internal static async Task<int> RunAsync(string absoluteScratchParent)
    {
        if (!Path.IsPathFullyQualified(absoluteScratchParent)) throw new ArgumentException("Use an absolute scratch parent.");
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(absoluteScratchParent));
        ScopedFilePolicy.RejectLinks(parent);
        if (!Directory.Exists(parent)) throw new DirectoryNotFoundException("Use an existing scratch parent.");
        var leaf = "owner-task-cli-unit-" + Guid.NewGuid().ToString("N");
        var root = Path.Combine(parent, leaf);
        if (Directory.Exists(root) || File.Exists(root)) throw new IOException("The owned unit root already exists.");
        Directory.CreateDirectory(root);
        var checks = 0;
        void Check(bool value, string name)
        { if (!value) throw new InvalidDataException("Owner-task CLI unit: " + name); checks++; }
        async Task Reject(Func<Task> action, string name)
        {
            try { await action(); }
            catch (Exception error) when (error is ArgumentException or JsonException or IOException or UnauthorizedAccessException)
            { Check(true, name); return; }
            throw new InvalidDataException("Owner-task CLI unit: accepted invalid " + name);
        }
        var captures = 0;
        OperatorMcpRegistry NeverCapture()
        {
            captures++;
            throw new InvalidOperationException("Unit-only capture sentinel; no installed state was inspected.");
        }
        async Task RejectBeforeCapture(IReadOnlyList<string> input, CancellationToken token, string name)
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var exit = await OwnerTaskCommandLine.RunWithCaptureAsync(input, NeverCapture, stdout, stderr, token);
            Check(exit == 2 && captures == 0 && stdout.ToString().Length == 0 && stderr.ToString().Length > 0, name);
        }
        Exception? primary = null;
        try
        {
            var path = Path.Combine(root, "arguments.json");
            var args = new[] { "owner-task", "collaboration.workflow.read", "--json-file", path };
            var task = new CerebralTaskCoordinate("project.unit-cli", "task", "unit-task", 7);
            var request = CerebralJson.Element(new { coordinatorRunId = "unit-coordinator", task });
            await File.WriteAllTextAsync(path, request.GetRawText(), new UTF8Encoding(false));
            var prepared = await OwnerTaskCommandLine.ReadRequestAsync(args, default);
            Check(prepared.Operation == args[1] && JsonElement.DeepEquals(prepared.Arguments, request),
                "strict file admission retains original JSON values without owner capture");
            var gateCalls = 0;
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var gatedExit = await OwnerTaskCommandLine.RunWithCaptureAsync(args, NeverCapture, stdout, stderr,
                    default, () => { gateCalls++; throw new RetainedGenerationEntryDeniedException(); });
                Check(gatedExit == 2 && gateCalls == 1 && captures == 0 && stdout.ToString().Length == 0,
                    "valid owner task checks the installed-data gate once before capture");
            }
            gateCalls = 0;
            using (var stdout = new StringWriter())
            using (var stderr = new StringWriter())
            {
                var malformedExit = await OwnerTaskCommandLine.RunWithCaptureAsync(
                    ["owner-task", "collaboration.workflow.read", "--json-file"], NeverCapture,
                    stdout, stderr, default, () => gateCalls++);
                Check(malformedExit == 2 && gateCalls == 0 && captures == 0,
                    "invalid owner task never observes protected enrollment");
            }

            var descriptors = CommandDispatcher.OwnerTaskDescriptors;
            var contributed = OwnerTaskCommandLine.OperatorOperations;
            Check(descriptors.Count > 0 && descriptors.Count == contributed.Count &&
                descriptors.Select(item => item.Id).Order(StringComparer.Ordinal)
                    .SequenceEqual(contributed.Select(item => item.Id).Order(StringComparer.Ordinal)),
                "closed contribution is exactly the existing owning operation set");
            foreach (var descriptor in descriptors)
            {
                var operation = contributed.Single(item => item.Id == descriptor.Id);
                Check(descriptor.OwnerOnly && descriptor.Version == 1 && operation.Target == "worker" &&
                    operation.InputSchema is { } schema && JsonElement.DeepEquals(schema, descriptor.InputSchema) &&
                    operation.Arguments.SequenceEqual(descriptor.InputSchema.GetProperty("properties").EnumerateObject().Select(item => item.Name)) &&
                    operation.RequiredArguments.SequenceEqual(descriptor.InputSchema.GetProperty("required").EnumerateArray().Select(item => item.GetString()!)) &&
                    operation.Description.Contains("Sanitized presentation", StringComparison.Ordinal),
                    "actual schema/fields/version and presentation boundary " + descriptor.Id);
            }
            Check(contributed.Single(item => item.Id == "collaboration.workflow.execute").Mutating &&
                contributed.Single(item => item.Id == "collaboration.workflow.selection").Mutating &&
                contributed.Single(item => item.Id == "collaboration.workflow.lifecycle").Mutating &&
                !contributed.Single(item => item.Id == "collaboration.workflow.read").Mutating,
                "mutation uncertainty is retained and reads keep bounded control admission");

            foreach (var invalid in new[]
            {
                Array.Empty<string>(),
                new[] { "command", args[1], "--json-file", path },
                new[] { "owner-task", "settings.get", "--json-file", path },
                new[] { "owner-task", args[1], "--json", "{}" },
                new[] { "owner-task", args[1], "--json-file", "relative.json" },
                new[] { "owner-task", args[1], "--json-file", path, "--profile", "unit-profile" },
                new[] { "owner-task", args[1], "--json-file", path, "--key-file", "never-read" },
                new[] { "owner-task", args[1], "--json-file", path, "--url", "http://never-contacted.invalid" },
                new[] { "owner-task", args[1], "--json-file", path, "--pipe-name", "never-contacted" },
                new[] { "owner-task", args[1], "--json-file", path, "--source-recovery-manifest", "never-read" },
                new[] { "--local-run", "owner-task", args[1], "--json-file", path },
                new[] { "owner-task", args[1], "--json-file", path, "--operator" },
                new[] { "owner-task", args[1], "--json-file", path, "--development-mode" }
            })
            {
                await Reject(() => { OwnerTaskCommandLine.ParseArguments(invalid); return Task.CompletedTask; },
                    "mixed/unknown argv is rejected by the pure parser before file or owner access");
                await RejectBeforeCapture(invalid, default,
                    "mixed/unknown argv never invokes the installed capture factory or any fallback");
            }

            foreach (var bad in new[]
            {
                "[]",
                "{\"coordinatorRunId\":\"a\",\"coordinatorRunId\":\"b\",\"task\":{}}",
                "{\"coordinatorRunId\":\"a\",\"CoordinatorRunId\":\"b\",\"task\":{}}",
                "{\"coordinatorRunId\":\"a\",\"task\":{},\"owner\":true}",
                "{\"coordinatorRunId\":\"a\",\"task\":{},\"profileId\":\"owner\"}"
            })
            {
                await File.WriteAllTextAsync(path, bad, new UTF8Encoding(false));
                await Reject(async () => { await OwnerTaskCommandLine.ReadRequestAsync(args, default); },
                    "invalid object/duplicate/authority body refuses before owner capture");
                await RejectBeforeCapture(args, default,
                    "invalid JSON/schema never invokes the installed capture factory or any fallback");
            }
            await File.WriteAllBytesAsync(path, [0xc3, 0x28]);
            await Reject(async () => { await OwnerTaskCommandLine.ReadRequestAsync(args, default); }, "invalid UTF8");
            await RejectBeforeCapture(args, default, "invalid UTF8 does not capture an owner");
            await File.WriteAllBytesAsync(path, new byte[OperatorMcpRegistry.MaximumArgumentBytes + 1]);
            await Reject(async () => { await OwnerTaskCommandLine.ReadRequestAsync(args, default); }, "file byte bound");
            await RejectBeforeCapture(args, default, "oversized input does not capture an owner");
            await File.WriteAllTextAsync(path, request.GetRawText(), new UTF8Encoding(true));
            var bom = await OwnerTaskCommandLine.ReadRequestAsync(args, default);
            Check(JsonElement.DeepEquals(bom.Arguments, request), "UTF8 BOM is an encoding marker, not input authority");
            var failedCaptures = 0;
            using var captureOutput = new StringWriter();
            using var captureDiagnostic = new StringWriter();
            var unavailableExit = await OwnerTaskCommandLine.RunWithCaptureAsync(args, () =>
            {
                failedCaptures++;
                throw new IOException("Unit-only unavailable capture; no installed binding was accessed.");
            }, captureOutput, captureDiagnostic, default);
            Check(unavailableExit == 2 && failedCaptures == 1 && captureOutput.ToString().Length == 0 &&
                captureDiagnostic.ToString().Length > 0,
                "unavailable unit capture fails once with no alternate capture/host/fallback");
            var executeArgs = new[] { "owner-task", "collaboration.workflow.execute", "--json-file", path };
            await File.WriteAllTextAsync(path,
                "{\"sourceRunId\":\"unit-coordinator\",\"request\":{\"requestId\":\"original-rid\",\"action\":\"read\",\"caller\":\"owner\"}}");
            await Reject(async () => { await OwnerTaskCommandLine.ReadRequestAsync(executeArgs, default); },
                "actual owning nested request schema rejects caller override");
            await RejectBeforeCapture(executeArgs, default,
                "nested authority override cannot invoke the installed capture factory");

            var calls = 0;
            var proofTask = task with { RecordId = "hf_unitIdentifier0123456789" };
            var digest = new string('a', 64);
            var full = new CerebralTaskRead("unit-coordinator", new(proofTask, "Unit title", "password=unit-canary",
                "unit-project", "unit-plan", "unit-coordinator", null, "task", 0, "pendingReview", "unit-attempt",
                "unit-worker", proofTask, "Bearer unit-canary",
                [new("unit-evidence", proofTask, "unit-attempt", "cerebral.workflow.run", "apiKey=unit-canary",
                    "available", Sha256: digest, Pinned: true)], true), true);
            using var registry = new OperatorMcpRegistry((operation, arguments, token) =>
            {
                calls++;
                Check(operation == prepared.Operation && JsonElement.DeepEquals(arguments, prepared.Arguments),
                    "one captured unit callback receives unchanged operation/arguments, no profile or fallback");
                return Task.FromResult(CommandResult.Ok(new { unitFixtureOnly = true, taskRead = full,
                    credentials = new { password = "unit-canary" }, assignmentText = "unit-private-assignment",
                    instructions = "unit-private-instructions", headers = new { authorization = "unit-canary" } }));
            }, additionalOperations: contributed);
            using var output = new StringWriter();
            var exit = await OwnerTaskCommandLine.RunPreparedAsync(prepared, registry, output, default);
            using var result = JsonDocument.Parse(output.ToString());
            var envelope = result.RootElement;
            var data = envelope.GetProperty("data");
            var shown = data.GetProperty("taskRead");
            Check(exit == 0 && calls == 1 && data.GetProperty("unitFixtureOnly").GetBoolean() &&
                envelope.GetProperty("representation").GetString() == "sanitized-presentation" &&
                envelope.GetProperty("exactBodyProof").ValueKind == JsonValueKind.False,
                "fixed presentation markers serialize even false; this unit response is not installed/body proof");
            using var strictMarkers = JsonDocument.Parse(JsonSerializer.Serialize(
                new OperatorMcpCallResult("unit-only", "completed", CerebralJson.Element(new { })),
                new JsonSerializerOptions(CerebralJson.Options)
                {
                    DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault,
                    IgnoreReadOnlyProperties = true
                }));
            Check(strictMarkers.RootElement.GetProperty("representation").GetString() == "sanitized-presentation" &&
                strictMarkers.RootElement.GetProperty("exactBodyProof").ValueKind == JsonValueKind.False,
                "fixed presentation markers survive default/read-only property omission settings");
            Check(!data.TryGetProperty("credentials", out _) && !data.TryGetProperty("assignmentText", out _) &&
                !data.TryGetProperty("instructions", out _) && !data.TryGetProperty("headers", out _),
                "existing recursive hidden-field sanitizer stays intact");
            Check(shown.GetProperty("exactRevisionLoaded").GetBoolean() && shown.GetProperty("item").GetProperty("fullRecordLoaded").GetBoolean() &&
                shown.GetProperty("item").GetProperty("task").GetProperty("revision").GetInt64() == 7 &&
                shown.GetProperty("item").GetProperty("evidence")[0].GetProperty("sha256").GetString() == digest &&
                shown.GetProperty("item").GetProperty("task").GetProperty("recordId").GetString() == "[redacted]" &&
                !output.ToString().Contains("unit-canary", StringComparison.Ordinal),
                "host observation flags/numeric/digest survive, while free text and even token-like IDs are presentation-redacted");

            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            var before = calls;
            var cancelledBeforeDispatch = false;
            try { await OwnerTaskCommandLine.RunPreparedAsync(prepared, registry, new StringWriter(), cancelled.Token); }
            catch (OperationCanceledException) { cancelledBeforeDispatch = true; }
            Check(cancelledBeforeDispatch && calls == before, "pre-dispatch cancellation never reaches the captured callback");
            var cancelledBeforeFile = false;
            try { await OwnerTaskCommandLine.ReadRequestAsync(args, cancelled.Token); }
            catch (OperationCanceledException) { cancelledBeforeFile = true; }
            Check(cancelledBeforeFile, "cancelled ingress does not read the file or capture an owner");
            await RejectBeforeCapture(args, cancelled.Token,
                "cancelled ingress leaves the installed capture factory uncalled");

            using var outputCancellation = new CancellationTokenSource();
            using var blockedOutput = new CancellationBarrierWriter();
            var outputCalls = 0;
            using var outputRegistry = new OperatorMcpRegistry((_, _, _) =>
            {
                outputCalls++;
                return Task.FromResult(CommandResult.Ok(new { unitFixtureOnly = true }));
            }, additionalOperations: contributed);
            var pendingOutput = OwnerTaskCommandLine.RunPreparedAsync(prepared, outputRegistry,
                blockedOutput, outputCancellation.Token);
            try
            {
                await blockedOutput.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                outputCancellation.Cancel();
                var outputCancelled = false;
                try { await pendingOutput.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (OperationCanceledException) when (outputCancellation.IsCancellationRequested) { outputCancelled = true; }
                Check(outputCancelled && blockedOutput.CancellationObserved &&
                    blockedOutput.ReceivedToken == outputCancellation.Token && outputCalls == 1,
                    "cancellation after one result reaches the blocked output writer without retrying the command");
            }
            finally
            {
                // A failed assertion/timeout must also release and drain the one owned writer task.
                blockedOutput.Release();
                try { await pendingOutput.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (OperationCanceledException) when (outputCancellation.IsCancellationRequested) { }
            }

            var original = new CerebralTaskWorkflowRequest("unit-original-rid", "recover", task, Note: "Unit-only uncertainty control.");
            var mutation = new OwnerTaskCommandLine.Request("collaboration.workflow.execute",
                CerebralJson.Element(new { sourceRunId = "unit-coordinator", request = original }));
            var attempted = 0;
            using var uncertain = new OperatorMcpRegistry((_, arguments, _) =>
            {
                attempted++;
                Check(arguments.GetProperty("request").GetProperty("requestId").GetString() == original.RequestId,
                    "original mutation identity is preserved");
                throw new IOException("Unit-only lost response; no installed transport was contacted.");
            }, additionalOperations: contributed);
            using var unknownOutput = new StringWriter();
            var unknownExit = await OwnerTaskCommandLine.RunPreparedAsync(mutation, uncertain, unknownOutput, default);
            using var unknown = JsonDocument.Parse(unknownOutput.ToString());
            Check(unknownExit == 3 && attempted == 1 && unknown.RootElement.GetProperty("state").GetString() == "uncertain" &&
                unknown.RootElement.GetProperty("reconciliationRequired").GetBoolean() &&
                !unknown.RootElement.GetProperty("exactBodyProof").GetBoolean(),
                "uncertain mutation is not retried, rerouted or represented as completion");

            using var oversized = new OperatorMcpRegistry((_, _, _) => Task.FromResult(CommandResult.Ok(
                new { content = new string('x', OperatorMcpRegistry.MaximumResultBytes + 1) })), additionalOperations: contributed);
            using var largeOutput = new StringWriter();
            var largeExit = await OwnerTaskCommandLine.RunPreparedAsync(prepared, oversized, largeOutput, default);
            using var large = JsonDocument.Parse(largeOutput.ToString());
            Check(largeExit == 1 && large.RootElement.GetProperty("state").GetString() == "failed" &&
                large.RootElement.GetProperty("data").EnumerateObject().Count() == 0 &&
                large.RootElement.GetProperty("error").GetString()!.Contains("exceeded", StringComparison.Ordinal),
                "existing result bound refuses oversized success instead of clipping a body");
            return checks;
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            try
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                if (!Path.IsPathFullyQualified(full) || !ScopedFilePolicy.IsWithin(full, parent) ||
                    Path.GetFileName(full) != leaf || !leaf.StartsWith("owner-task-cli-unit-", StringComparison.Ordinal))
                    throw new IOException("The owned unit cleanup identity changed.");
                ScopedFilePolicy.RejectLinks(full);
                foreach (var entry in Directory.EnumerateFileSystemEntries(full))
                {
                    if ((File.GetAttributes(entry) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                        throw new IOException("Unexpected linked/nested entry in the owned unit root.");
                }
                Directory.Delete(full, recursive: true);
            }
            catch (Exception error)
            {
                if (primary is null) throw;
                Console.Error.WriteLine("Secondary owner-task unit cleanup failure: " + error.GetType().Name);
            }
        }
    }

    private sealed class CancellationBarrierWriter : TextWriter
    {
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal CancellationToken ReceivedToken { get; private set; }
        internal bool CancellationObserved { get; private set; }
        public override Encoding Encoding => Encoding.UTF8;
        internal void Release() => released.TrySetResult();

        // Route the tokenless overload through the same barrier so a regression cannot
        // bypass this control by selecting a different TextWriter overload.
        public override Task WriteLineAsync(string? value) => WriteLineAsync(value.AsMemory(), default);
        public override async Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
        {
            ReceivedToken = cancellationToken;
            Entered.TrySetResult();
            try { await released.Task.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                CancellationObserved = true;
                throw;
            }
        }
    }
}
