using System.Security.Cryptography;
using System.Text.Json;
using System.Text;

namespace Cerebral.Contracts.Workflows;

/// <summary>Bounds for an opaque request proposed by a workflow definition. A host adapter
/// must validate the actual caller and resolve a registered target before any effect is saved.</summary>
public static class WorkflowCommandPreparationContract
{
    public const int MaximumRequestBytes = 64 * 1024;
    public const int MaximumRequestDepth = 16;
    public const int MaximumRequestNodes = 4096;
    public const string SourceDecisionDomain = "cerebral.workflow.command-preparation/source-decision/1";
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JsonSerializerOptions PersistenceJson = new(JsonSerializerDefaults.Web);

    public static WorkflowStep FreezeStep(WorkflowStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (step.Next is not PrepareWorkflowCommand action ||
            string.IsNullOrWhiteSpace(action.PreparationKind) || action.PreparationKind.Length > 128 ||
            action.PreparationKind.Any(character => !char.IsAsciiLetterOrDigit(character) &&
                character is not ('.' or '-' or '_' or ':' or '/')) ||
            action.PreparationVersion is < 1 or > 65535)
            throw new ArgumentException("The registered command preparation kind or version is invalid.");
        if (step.State.ValueKind == JsonValueKind.Undefined ||
            JsonSerializer.SerializeToUtf8Bytes(step.State, PersistenceJson).Length > WorkflowContract.MaximumStateBytes)
            throw new ArgumentException("The workflow continuation state exceeds its bound.");
        return new(step.State.Clone(), action with { Request = FreezeRequest(action.Request) });
    }

    public static JsonElement FreezeRequest(JsonElement request)
    {
        if (request.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("A command preparation request must be a JSON object.");
        var nodes = 0;
        void Visit(JsonElement value, int depth)
        {
            if (depth > MaximumRequestDepth || ++nodes > MaximumRequestNodes)
                throw new ArgumentException("The command preparation request exceeds its depth or node bound.");
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    var names = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var property in value.EnumerateObject())
                    {
                        _ = StrictUtf8.GetByteCount(property.Name);
                        if (!names.Add(property.Name))
                            throw new ArgumentException("The command preparation request contains a duplicate property.");
                        Visit(property.Value, depth + 1);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var child in value.EnumerateArray()) Visit(child, depth + 1);
                    break;
                case JsonValueKind.String:
                    _ = StrictUtf8.GetByteCount(value.GetString()!);
                    break;
                case JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null:
                    break;
                default:
                    throw new ArgumentException("The command preparation request contains an undefined value.");
            }
        }
        try { Visit(request, 0); }
        catch (EncoderFallbackException error)
        { throw new ArgumentException("The command preparation request contains invalid Unicode.", error); }
        var frozen = request.Clone();
        if (JsonSerializer.SerializeToUtf8Bytes(frozen, PersistenceJson).Length > MaximumRequestBytes)
            throw new ArgumentException("The command preparation request exceeds its UTF-8 byte bound.");
        return frozen;
    }

    /// <summary>Identity of the whole original pure transition, before provider resolution.
    /// This hash identifies replay; it does not authorize a command or a plugin.</summary>
    public static string ComputeSourceDecisionSha256(WorkflowRun run,
        WorkflowDefinitionDescriptor definition, WorkflowStep frozenStep)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(definition);
        var step = FreezeStep(frozenStep);
        if (run.Revision < 1 || step.Next is not PrepareWorkflowCommand prepare ||
            run.Submission.DefinitionId != definition.Id ||
            run.Submission.DefinitionVersion != definition.Version)
            throw new ArgumentException("A prepared command requires an original definition transition.");
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("domain", SourceDecisionDomain);
            writer.WriteString("runId", run.Id);
            writer.WriteNumber("sourceBaseRevision", run.Revision);
            writer.WriteString("definitionId", definition.Id);
            writer.WriteString("definitionVersion", definition.Version);
            writer.WritePropertyName("state"); step.State.WriteTo(writer);
            writer.WriteString("preparationKind", prepare.PreparationKind);
            writer.WriteNumber("preparationVersion", prepare.PreparationVersion);
            writer.WritePropertyName("request"); prepare.Request.WriteTo(writer);
            writer.WriteEndObject();
        }
        return Convert.ToHexStringLower(SHA256.HashData(stream.GetBuffer().AsSpan(0, checked((int)stream.Length))));
    }
}

/// <summary>Host-derived original identity before looking up a provider or current run binding.</summary>
public sealed record WorkflowCommandPreparationIdentity(string OriginScope, string IntentKey,
    string ClientIntentSha256, string Origin);

/// <summary>The host-resolved exact registered target and an opaque captured admission stamp.</summary>
public sealed record WorkflowCommandPreparationAdmission(WorkflowHostCommandRequest Request,
    string AdmissionStamp);

/// <summary>One serial feature command awaiting its own original outcome. It never restores a
/// child barrier or creates a second executor.</summary>
public sealed record WorkflowPendingPreparedCommand(string RequestId, string EffectId,
    string AdmissionStamp, int MaximumExecutionMilliseconds, bool CancellationRequested = false);
