using System.Text;
using System.Text.Json;
using Cerebral.Client;
using Cerebral.Core;

/// <summary>Pure installed discovery parsing. No live registry, native peer or signed-in enrollment is consulted.</summary>
internal static class InstalledUserWorkerConnectionTests
{
    internal static void Run(Action<bool, string> check)
    {
        var binding = new InstalledUserWorkerBinding(1, "11111111111111111111111111111111", "S-1-5-21-1-2-3-1001",
            @"C:\Program Files\Pegasus\Cerebral\Applications\Worker\Cerebral.Worker.exe", @"C:\ProgramData\Pegasus\Cerebral");
        var caller = new InstalledWorkerProcessIdentity(123, binding.OwnerSid, @"C:\fixture\operator.exe", 2);
        var endpoint = new LocalWorkerEndpoint("Pegasus.Cerebral.User." + binding.BindingId, "22222222222222222222222222222222");
        var json = JsonSerializer.Serialize(new { version = 1, product = LocalWorkerProtocol.Product, endpoint,
            dataDirectory = binding.DataDirectory, executable = binding.WorkerExecutable, processId = 456,
            processStartUtcTicks = 638900000000000000L }, new JsonSerializerOptions(CerebralJson.Options) { WriteIndented = false });
        var owner = InstalledUserWorkerConnection.Parse(Encoding.UTF8.GetBytes(json), binding, caller);
        check(owner.ProcessId == 456 && owner.AccountSid == binding.OwnerSid && owner.SessionId == 2 &&
            owner.DataDirectory == binding.DataDirectory && owner.Endpoint == endpoint &&
            owner.NativeArgv.SequenceEqual(new[] { binding.WorkerExecutable, "--installed-user-pipe", "--data",
                binding.DataDirectory, "--pipe-name", endpoint.PipeName, "--pipe-instance", endpoint.InstanceId }),
            "installed MCP discovery captures exact enrolled desktop generation and fixed native startup arguments");
        void Reject(string source, InstalledUserWorkerBinding? changedBinding = null, InstalledWorkerProcessIdentity? changedCaller = null)
        {
            try { InstalledUserWorkerConnection.Parse(Encoding.UTF8.GetBytes(source), changedBinding ?? binding, changedCaller ?? caller); }
            catch (Exception error) when (error is InvalidDataException or UnauthorizedAccessException or ArgumentException)
            { check(true, "changed, uncertain or untrusted installed desktop discovery refuses before SDK binding"); return; }
            throw new InvalidOperationException("Invalid desktop discovery was accepted.");
        }
        Reject(json.Replace("\"processId\":456", "\"processId\":0", StringComparison.Ordinal));
        Reject(json.Replace("\"processStartUtcTicks\":638900000000000000", "\"processStartUtcTicks\":0", StringComparison.Ordinal));
        Reject(json.Replace("\"version\":1", "\"version\":1,\"version\":1", StringComparison.Ordinal));
        Reject(json.Replace("\"version\":1", "\"version\":1,\"callerSid\":\"forged\"", StringComparison.Ordinal));
        Reject(json.Replace(endpoint.PipeName, "Pegasus.Cerebral.Service.forged", StringComparison.Ordinal));
        Reject(json, binding with { DataDirectory = @"C:\DifferentData" });
        Reject(json, binding with { WorkerExecutable = @"C:\Other\Cerebral.Worker.exe" });
        Reject(json, changedCaller: caller with { AccountSid = "S-1-5-21-1-2-3-1002" });
        Reject(json, changedCaller: caller with { SessionId = 0 });
        Reject(json.Replace("\"product\":\"" + LocalWorkerProtocol.Product + "\"", "\"product\":\"other\"", StringComparison.Ordinal));
        Reject(json.Replace("\"pipeName\":", "\"pipeName\":\"forged\",\"pipeName\":", StringComparison.Ordinal));
    }
}
