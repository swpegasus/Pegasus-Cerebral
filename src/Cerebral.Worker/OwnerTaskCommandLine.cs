using System.Text;
using System.Text.Json;
using Cerebral.Client;
using Cerebral.Contracts.Collaboration;
using Cerebral.Core;
using Cerebral.Engine.Workflows;

namespace Cerebral.Worker;

/// <summary>Closed user-side task presentation. It connects to the existing enrolled owner,
/// never composes a Worker/store, selects caller authority from JSON, or retries an operation.</summary>
public static class OwnerTaskCommandLine
{
    internal sealed record Launch(string Operation, string JsonFile);
    internal sealed record Request(string Operation, JsonElement Arguments);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    // Only trusted compiled owning descriptors contribute operations. New unfamiliar
    // operations are conservatively mutation-classed; metadata is never a grant.
    internal static IReadOnlyList<OperatorMcpOperation> OperatorOperations =>
        Array.AsReadOnly(CommandDispatcher.OwnerTaskDescriptors.Select(descriptor =>
        {
            if (!descriptor.OwnerOnly || descriptor.Version != 1 ||
                !descriptor.Id.StartsWith("collaboration.workflow.", StringComparison.Ordinal))
                throw new InvalidOperationException("The owner task presentation requires the exact owning v1 contract.");
            var schema = descriptor.InputSchema;
            var fields = schema.GetProperty("properties").EnumerateObject().Select(schemaProperty => schemaProperty.Name).ToArray();
            var required = schema.TryGetProperty("required", out var names)
                ? names.EnumerateArray().Select(name => name.GetString()!).ToArray() : [];
            var readOnly = descriptor.Id is "collaboration.workflow.instances" or "collaboration.workflow.history" or
                "collaboration.workflow.tasks" or "collaboration.workflow.read" or "collaboration.workflow.checkpoints" or
                "collaboration.workflow.progress" or "collaboration.workflow.retainedEvidence" or "collaboration.workflow.capacity" or
                "collaboration.workflow.directory";
            return new OperatorMcpOperation(descriptor.Id,
                descriptor.Description + " Sanitized presentation may omit fields/rewrite strings and IDs; owning load/review flags are not stdout body/hash proof.",
                !readOnly, Array.AsReadOnly(fields), Array.AsReadOnly(required)) { InputSchema = schema.Clone() };
        }).ToArray());

    internal static Launch ParseArguments(IReadOnlyList<string> args)
    {
        if (args.Count != 4 || args[0] != "owner-task" || args[2] != "--json-file")
            throw new ArgumentException("Use owner-task <exact collaboration.workflow ID> --json-file <absolute UTF8 JSON object file>.");
        var operation = args[1];
        if (!CommandDispatcher.OwnerTaskDescriptors.Any(item => item.Id == operation && item.Version == 1 && item.OwnerOnly))
            throw new ArgumentException("The task operation is not in the closed owning catalog.");
        var path = args[3];
        if (string.IsNullOrWhiteSpace(path) || path.Any(char.IsControl) || !Path.IsPathFullyQualified(path) ||
            path.StartsWith(@"\\", StringComparison.Ordinal) || OperatingSystem.IsWindows() && path.AsSpan(2).Contains(':'))
            throw new ArgumentException("The task argument file must be one absolute ordinary local path.");
        return new(operation, Path.GetFullPath(path));
    }

    internal static async Task<Request> ReadRequestAsync(IReadOnlyList<string> args, CancellationToken token)
    {
        var launch = ParseArguments(args);
        token.ThrowIfCancellationRequested();
        ScopedFilePolicy.RejectLinks(launch.JsonFile);
        // Deny writes/replacement while reading the bounded, explicit input. No global
        // settings, private enrollment or owner connection is touched during admission.
        using var input = new FileStream(launch.JsonFile, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (input.Length is < 2 or > OperatorMcpRegistry.MaximumArgumentBytes)
            throw new ArgumentException("The task JSON file exceeds its input bound.");
        var bytes = new byte[(int)input.Length];
        await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        var extra = new byte[1];
        if (await input.ReadAsync(extra, token).ConfigureAwait(false) != 0)
            throw new ArgumentException("The task JSON input changed while reading.");
        ScopedFilePolicy.RejectLinks(launch.JsonFile);
        var start = bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
        var text = StrictUtf8.GetString(bytes, start, bytes.Length - start);
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions
        { MaxDepth = 32, AllowDuplicateProperties = false });
        var arguments = document.RootElement.Clone();
        ValidateRequest(launch.Operation, arguments);
        return new(launch.Operation, arguments);
    }

    private static void ValidateRequest(string operation, JsonElement arguments)
    {
        var descriptor = CommandDispatcher.OwnerTaskDescriptors.SingleOrDefault(item => item.Id == operation &&
            item.Version == 1 && item.OwnerOnly) ?? throw new ArgumentException("Unknown owner task operation.");
        // Reuse the owning validators/schemas, including the same nested execute request.
        WorkflowSchema.Validate(arguments, descriptor.InputSchema);
        if (operation == "collaboration.workflow.execute")
            WorkflowSchema.Validate(arguments.GetProperty("request"), CerebralTaskWorkflowSchema.Request);
    }

    public static async Task<int> RunInstalledAsync(string[] args, CancellationToken token = default)
        => await RunInstalledWithAdmissionAsync(args, beforeCapture: null, token).ConfigureAwait(false);

    internal static async Task<int> RunInstalledWithAdmissionAsync(string[] args, Action? beforeCapture,
        CancellationToken token = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; lifetime.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            return await RunWithCaptureAsync(args,
                () => OperatorMcpRegistry.ForInstalledOwner(additionalOperations: OperatorOperations),
                Console.Out, Console.Error, lifetime.Token, beforeCapture).ConfigureAwait(false);
        }
        finally { Console.CancelKeyPress -= cancel; }
    }

    // Trusted composition only; never selected by argv/JSON. Unit checks use a throwing
    // capture factory to prove invalid/cancelled ingress cannot touch installed state.
    internal static async Task<int> RunWithCaptureAsync(IReadOnlyList<string> args,
        Func<OperatorMcpRegistry> captureOwner, TextWriter output, TextWriter diagnostics, CancellationToken token,
        Action? beforeCapture = null)
    {
        var dispatched = false;
        try
        {
            // All grammar, file and schema admission precedes installed-owner capture.
            var request = await ReadRequestAsync(args, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            beforeCapture?.Invoke();
            using var registry = captureOwner();
            return await RunPreparedAsync(request, registry, output, token,
                onDispatch: () => dispatched = true).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await diagnostics.WriteLineAsync(dispatched
                ? "Owner task response is unconfirmed after cancellation; inspect the original request. No retry occurred."
                : "Owner task cancelled before command dispatch; no Worker was started.");
            return dispatched ? 3 : 2;
        }
        catch (Exception error) when (error is ArgumentException or JsonException or IOException or InvalidOperationException or
            UnauthorizedAccessException or NotSupportedException)
        {
            // Input/enrollment errors can contain private paths. Never print a raw exception,
            // argument body, enrollment path, credential or alternate transport suggestion.
            await diagnostics.WriteLineAsync(dispatched
                ? "Owner task response could not be confirmed; inspect the original request. No fallback or retry occurred."
                : "Owner task input or enrolled owner connection is unavailable; no Worker was started, alternate transport selected or command sent.");
            return dispatched ? 3 : 2;
        }
    }

    // An already captured registry is a normal presentation dependency, not a new
    // authority factory. Tests supply explicitly unit-only registry responses here.
    internal static async Task<int> RunPreparedAsync(Request request, OperatorMcpRegistry registry,
        TextWriter output, CancellationToken token, Action? onDispatch = null)
    {
        ValidateRequest(request.Operation, request.Arguments);
        token.ThrowIfCancellationRequested();
        onDispatch?.Invoke();
        var result = await registry.CallAsync(request.Operation, request.Arguments.Clone(), token).ConfigureAwait(false);
        // Preserve existing sanitizer, result bounds and uncertainty policy. Fixed result
        // markers apply to stdio too; nested service flags do not attest these stdout bytes.
        var json = JsonSerializer.Serialize(result, new JsonSerializerOptions(CerebralJson.Options) { WriteIndented = false });
        await output.WriteLineAsync(json.AsMemory(), token).ConfigureAwait(false);
        await output.FlushAsync(token).ConfigureAwait(false);
        return result.ReconciliationRequired || result.State == "uncertain" ? 3
            : result.State is "completed" or "accepted" ? 0 : 1;
    }
}
