using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cerebral.Contracts.Collaboration;
using Cerebral.Contracts.Plugins;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Engine.Workflows;

namespace Cerebral.Worker;

/// <summary>Code-free implemented compatibility, deliberately separate from a loaded service
/// provider and from per-caller role, review, grants or transport readiness.</summary>
internal sealed class WorkerHostFeatureCatalog
{
    internal sealed record ImplementedOperation(string ModuleId, string ModuleVersion,
        PluginFeatureOperationV1 Operation, WorkflowCommandDescriptor Native,
        string MappingSha256, string CodeSha256, string Generation);

    private readonly ImplementedOperation task;
    private WorkerHostFeatureCatalog(ImplementedOperation task) => this.task = task;

    internal static WorkerHostFeatureCatalog CreateImplemented()
    {
        var native = WorkerWorkflowEffects.CreateTaskWorkflowDescriptor();
        WorkflowSchema.ValidateSchema(native.InputSchema);
        WorkflowSchema.ValidateSchema(native.OutputSchema);
        WorkflowSchema.ValidateSchema(CerebralTaskWorkflowOperationContract.InputSchema);
        WorkflowSchema.ValidateSchema(CerebralTaskWorkflowOperationContract.OutputSchema);
        var code = Digest(CerebralJson.Element(new
        {
            worker = AssemblyDigest(typeof(WorkerWorkflowEffects).Assembly.Location),
            contracts = AssemblyDigest(typeof(CerebralTaskWorkflowOperationContract).Assembly.Location)
        }));
        var mapping = Digest(CerebralJson.Element(new
        {
            version = 1, module = WorkerWorkflowEffects.ModuleId,
            moduleVersion = WorkerWorkflowEffects.ModuleVersion,
            operation = CerebralTaskWorkflowOperationContract.Operation,
            nativeDescriptorSha256 = Digest(CerebralJson.Element(native)),
            nativeInputSha256 = PluginFeatureContractV1.ComputeSchemaSha256(native.InputSchema),
            nativeOutputSha256 = PluginFeatureContractV1.ComputeSchemaSha256(native.OutputSchema),
            implementationSha256 = code
        }));
        return new(new(WorkerWorkflowEffects.ModuleId, WorkerWorkflowEffects.ModuleVersion,
            CerebralTaskWorkflowOperationContract.Operation, native, mapping, code,
            Digest(CerebralJson.Element(new { version = 1, mapping }))));
    }

    internal ImplementedOperation? Find(PluginFeatureRequirementV1 requirement, out string code)
    {
        PluginFeatureContractV1.Validate(requirement);
        code = "unsupported";
        if (requirement.ProviderRuntime != "host") return null;
        code = "incompatible";
        if (requirement.ProviderId != task.ModuleId ||
            requirement.Operation != task.Operation ||
            !ServicePluginRuntime.DependencyCompatible(new ServicePluginDependency
            {
                Id = task.ModuleId, ExactVersion = requirement.ExactVersion,
                MinimumVersion = requirement.MinimumVersion,
                MaximumVersionExclusive = requirement.MaximumVersionExclusive
            }, task.ModuleVersion)) return null;
        code = "available";
        return task;
    }

    internal LocalWorkerFeatureRequirementStatus Inspect(PluginFeatureRequirementV1 requirement)
    {
        var operation = Find(requirement, out var code);
        return new(requirement.Key, operation is not null, code,
            operation?.ModuleVersion, operation?.Generation);
    }

    internal void RequireRegistered(IReadOnlyList<IWorkflowModule> originalModules, WorkflowRegistry registry)
    {
        // A matching caller-supplied DTO cannot substitute for the real host implementation.
        var owner = originalModules.OfType<WorkerWorkflowEffects>().SingleOrDefault();
        if (owner is null || !owner.HasImplementedTaskWorkflowCommand ||
            !registry.TryGetCommand(task.Native.Id, task.Native.Version, out var registered) ||
            !JsonElement.DeepEquals(CerebralJson.Element(registered.Descriptor), CerebralJson.Element(task.Native)))
            throw new InvalidDataException("The actual host task registration differs from its pre-code catalog.");
        if (!JsonElement.DeepEquals(CerebralJson.Element(WorkerWorkflowEffects.CreateTaskWorkflowDescriptor()),
                CerebralJson.Element(task.Native)))
            throw new InvalidDataException("The implemented host task descriptor changed after compatibility admission.");
    }

    private static string AssemblyDigest(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new InvalidDataException("The implemented host assembly has no exact code identity.");
        using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is < 1 or > 64 * 1024 * 1024)
            throw new InvalidDataException("The implemented host assembly exceeds its identity bound.");
        return Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
    }

    private static string Digest(JsonElement value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value.GetRawText()))).ToLowerInvariant();
}
