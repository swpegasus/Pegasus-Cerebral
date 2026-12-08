using System.Text.Json;
using System.Text.Json.Serialization;
using Cerebral.Core;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Cerebral.OperatorMcp.Tests")]

namespace Cerebral.Client;

/// <summary>Read-only installed desktop binding for SDK/operator clients. Discovery is an untrusted
/// generation selector; LocalWorkerClient proves the actual pipe peer and native argv on every call.
/// This path never starts a Worker, acquires a writer lock, or falls back to a service or HTTP.</summary>
public static class InstalledUserWorkerConnection
{
    private const int MaximumBytes = 16 * 1024;
    private static readonly JsonSerializerOptions Json = new(CerebralJson.Options)
    {
        PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true, MaxDepth = 8
    };
    private sealed record Discovery(int Version, string Product, LocalWorkerEndpoint Endpoint,
        string DataDirectory, string Executable, int ProcessId, long ProcessStartUtcTicks);

    public static LocalWorkerExpectedOwner Capture()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Installed desktop discovery requires Windows.");
        InstalledUserWorkerAdmission.RequireOrdinaryUserToken();
        var binding = InstalledWorkerBindingStore.ReadRegisteredUser()
            ?? throw new UnauthorizedAccessException("The installed desktop Worker enrollment is unavailable.");
        var caller = InstalledWorkerWindows.ReadCurrentProcessIdentity();
        InstalledUserWorkerAdmission.RequireOwnerClient(binding, caller);
        var path = Path.Combine(binding.DataDirectory, "local-pipe.json");
        // This declaration is not authority. Even replacement between read and connect must
        // satisfy protected enrollment and the captured kernel generation/arguments in the SDK.
        ScopedFilePolicy.RejectLinks(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length is < 2 or > MaximumBytes) throw new InvalidDataException("Installed Worker discovery exceeds its bound.");
        var bytes = new byte[(int)input.Length]; input.ReadExactly(bytes);
        var expected = Parse(bytes, binding, caller);
        if (InstalledWorkerBindingStore.ReadRegisteredUser() != binding)
            throw new UnauthorizedAccessException("Installed desktop Worker enrollment changed during discovery.");
        return expected;
    }

    internal static LocalWorkerExpectedOwner Parse(byte[] bytes, InstalledUserWorkerBinding binding,
        InstalledWorkerProcessIdentity caller)
    {
        binding.Validate(); InstalledUserWorkerAdmission.RequireOwnerClient(binding, caller);
        if (bytes.Length is < 2 or > MaximumBytes) throw new InvalidDataException("Installed Worker discovery exceeds its bound.");
        try
        {
            using var document = JsonDocument.Parse(bytes, new() { MaxDepth = 8 });
            RequireUnique(document.RootElement);
            var value = document.RootElement.Deserialize<Discovery>(Json)
                ?? throw new InvalidDataException("Installed Worker discovery is empty.");
            if (value.Version != 1 || value.Product != LocalWorkerProtocol.Product ||
                value.ProcessId <= 0 || value.ProcessStartUtcTicks <= 0 || value.ProcessStartUtcTicks > DateTime.MaxValue.Ticks ||
                !InstalledWorkerBinding.PathEquals(binding.DataDirectory, value.DataDirectory, true) ||
                !InstalledWorkerBinding.PathEquals(binding.WorkerExecutable, value.Executable, false))
                throw new UnauthorizedAccessException("Installed Worker discovery differs from protected enrollment.");
            InstalledUserWorkerAdmission.RequireEndpoint(binding, value.Endpoint);
            return new(value.Endpoint, value.ProcessId, value.ProcessStartUtcTicks, binding.WorkerExecutable,
                caller.AccountSid, caller.SessionId, binding.DataDirectory,
                [binding.WorkerExecutable, "--installed-user-pipe", "--data", binding.DataDirectory,
                    "--pipe-name", value.Endpoint.PipeName, "--pipe-instance", value.Endpoint.InstanceId]);
        }
        catch (JsonException) { throw new InvalidDataException("Installed Worker discovery is not a valid closed document."); }
    }

    private static void RequireUnique(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            { if (!names.Add(property.Name)) throw new InvalidDataException("Installed Worker discovery repeats a field."); RequireUnique(property.Value); }
        }
        else if (value.ValueKind == JsonValueKind.Array) foreach (var item in value.EnumerateArray()) RequireUnique(item);
    }
}
