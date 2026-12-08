using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Cerebral.Worker")]

namespace Cerebral.Core;

internal interface ICortexTaskWorkflowAdmission
{
    void Revalidate(ToolExecutionContext context);
}

internal interface ICortexTaskWorkflowDispatchObserver
{
    void OnDispatch(ToolExecutionContext context);
}

/// <summary>One private host admission. Property ordering is canonical; number tokens remain exact.
/// Issuance freezes detached bytes and rejects duplicate properties. JSON cannot restore this object.</summary>
internal enum CortexTaskWorkflowPurpose { Task, RetainedCopyRead, RetainedCopyRelease }

public sealed class CortexTaskWorkflowAuthority
{
    private readonly string sessionId, runId, projectId, serverId, writeNamespace, providerFingerprint, tool, payloadHash, profileHash, descriptorHash;
    private readonly string? effectId;
    private readonly ICortexTaskWorkflowAdmission admission;
    private int dispatched;
    private readonly CortexTaskWorkflowPurpose purpose;
    // Read-only projection of an already-issued opaque purpose, never a caller-selected grant.
    public bool PreservesExactReadArguments => purpose == CortexTaskWorkflowPurpose.RetainedCopyRead;
    internal bool IsRetainedCopyRelease => purpose == CortexTaskWorkflowPurpose.RetainedCopyRelease;

    internal CortexTaskWorkflowAuthority(ToolExecutionContext context, string tool, JsonElement payload,
        ToolDescriptor acceptedDescriptor, ICortexTaskWorkflowAdmission admission,
        CortexTaskWorkflowPurpose purpose = CortexTaskWorkflowPurpose.Task)
    {
        if (!context.EnforceProfileScope || context.FullAccess ||
            context.Cortex is not { WriteNamespace: not null, ProviderFingerprint: not null } scope ||
            scope.ProviderFingerprint == "unavailable" || (purpose == CortexTaskWorkflowPurpose.Task
                ? tool is not ("cortex_task" or "cortex_read")
                : purpose == CortexTaskWorkflowPurpose.RetainedCopyRead ? tool != "cortex_read"
                : purpose != CortexTaskWorkflowPurpose.RetainedCopyRelease || tool != "cortex_knowledge"))
            throw new UnauthorizedAccessException("An exact protected task workflow context is required.");
        this.purpose = purpose;
        if (purpose != CortexTaskWorkflowPurpose.Task)
            CortexOperationPolicy.ValidateRetainedPurpose(tool, payload, purpose);
        sessionId = context.SessionId; runId = context.JobId; effectId = context.EffectId;
        projectId = scope.ProjectId; serverId = scope.ServerId; writeNamespace = scope.WriteNamespace;
        providerFingerprint = scope.ProviderFingerprint; this.tool = tool;
        payloadHash = Hash(payload.Clone()); profileHash = Hash(CerebralJson.Element(context.Profile));
        descriptorHash = Hash(CerebralJson.Element(acceptedDescriptor));
        this.admission = admission;
    }

    public void Require(string requestedTool, JsonElement payload, ToolExecutionContext context)
    {
        if (context.SessionId != sessionId || context.JobId != runId || context.EffectId != effectId ||
            !context.EnforceProfileScope || context.FullAccess ||
            context.Cortex is not { } scope || scope.ProjectId != projectId ||
            scope.ServerId != serverId || scope.WriteNamespace != writeNamespace ||
            scope.ProviderFingerprint != providerFingerprint ||
            requestedTool != tool || Hash(payload) != payloadHash ||
            Hash(CerebralJson.Element(context.Profile)) != profileHash)
            throw new UnauthorizedAccessException("The exact host-issued task workflow request or admitted ceiling changed.");
        if (purpose != CortexTaskWorkflowPurpose.Task)
            CortexOperationPolicy.ValidateRetainedPurpose(requestedTool, payload, purpose);
        admission.Revalidate(context);
    }

    public void RequireDescriptor(ToolDescriptor descriptor)
    {
        if (Hash(CerebralJson.Element(descriptor)) != descriptorHash)
            throw new UnauthorizedAccessException("The original accepted task tool descriptor changed.");
    }

    public void ConsumeDispatch(string requestedTool, JsonElement payload, ToolExecutionContext context)
    {
        Require(requestedTool, payload, context);
        if (Interlocked.CompareExchange(ref dispatched, 1, 0) != 0)
            throw new UnauthorizedAccessException("The exact task workflow dispatch admission was already spent.");
        // An observer refusal does not restore the one-use dispatch authority.
        if (admission is ICortexTaskWorkflowDispatchObserver observer)
            observer.OnDispatch(context);
    }

    private static string Hash(JsonElement payload)
    {
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes))
        {
            var nodes = 0;
            void Write(JsonElement value, int depth)
            {
                if (depth > 32 || ++nodes > 4096)
                    throw new ArgumentException("Task workflow admission payload exceeds its bounded shape.");
                if (value.ValueKind == JsonValueKind.Object)
                {
                    var fields = value.EnumerateObject().OrderBy(field => field.Name, StringComparer.Ordinal).ToArray();
                    if (fields.Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() != fields.Length)
                        throw new ArgumentException("Duplicate task workflow JSON properties are refused.");
                    writer.WriteStartObject();
                    foreach (var field in fields) { writer.WritePropertyName(field.Name); Write(field.Value, depth + 1); }
                    writer.WriteEndObject();
                }
                else if (value.ValueKind == JsonValueKind.Array)
                {
                    writer.WriteStartArray(); foreach (var item in value.EnumerateArray()) Write(item, depth + 1); writer.WriteEndArray();
                }
                else value.WriteTo(writer);
            }
            Write(payload, 0);
        }
        if (bytes.Length > 64 * 1024) throw new ArgumentException("Task workflow admission payload is too large.");
        return Convert.ToHexString(SHA256.HashData(bytes.ToArray()));
    }
}
