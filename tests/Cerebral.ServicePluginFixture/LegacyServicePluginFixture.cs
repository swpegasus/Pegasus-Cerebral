using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using Cerebral.Core;

namespace Cerebral.Worker.Tests;

/// <summary>Host-neutral fixture exercises actual collectible loading and dependency availability.</summary>
public sealed class DependencyFixturePlugin : IServicePlugin, IServiceCommandExtension
{
    private string? pluginId;
    private string? log;
    public IReadOnlyList<IToolExtension> ToolExtensions => [];
    private Func<object?>? observeDependencies;
    public IReadOnlyList<IServiceCommandExtension> CommandExtensions => pluginId == "overlay.consumer" ? [this] : [];
    public IReadOnlyList<string> Operations => ["overlay.consumer.observe"];
    public Task<object?> ExecuteAsync(string operation, JsonElement arguments, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (operation != "overlay.consumer.observe" || observeDependencies is null) throw new InvalidOperationException("Unknown fixture observation.");
        return Task.FromResult(observeDependencies());
    }
    public void Initialize(IServicePluginHost host)
    {
        pluginId = host.PluginId;
        log = Path.Combine(Path.GetDirectoryName(host.DataDirectory)!, "order.log");
        File.AppendAllLines(log, ["start " + pluginId]);
        if (pluginId == "f.failure") throw new InvalidOperationException("Deliberate dependency fixture initialization failure.");
        if (pluginId == "x.private-binding") _ = PrivateHostAssembly();
        if (pluginId == "feature.helper-loader")
            AssemblyLoadContext.GetLoadContext(typeof(DependencyFixturePlugin).Assembly)!
                .LoadFromAssemblyName(new AssemblyName("Cerebral.Worker.Tests"));
        var facet = host.GetType().GetInterface("Cerebral.Core.IServicePluginDependencyHostV1");
        if (facet is not null)
        {
            observeDependencies = () => facet.GetMethod("GetDependencySnapshot")!.Invoke(host, null);
            var snapshot = facet.GetMethod("GetDependencySnapshot")!.Invoke(host, null);
            File.WriteAllText(Path.Combine(host.DataDirectory, "dependency-availability.json"),
                JsonSerializer.Serialize(snapshot, CerebralJson.Options));
        }
        File.WriteAllLines(Path.Combine(host.DataDirectory, "dependency-state.txt"),
            host.Dependencies.Select(x => x.Id + ":" + x.Available + ":" + x.ResolvedVersion));
    }
    public void Dispose()
    {
        if (log is not null) File.AppendAllLines(log, ["stop " + pluginId]);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string PrivateHostAssembly()
    {
        // The old negative control still requests the exact undeclared private host assembly.
        // Resolve through this fixture's actual load context without adding a project reference.
        var context = AssemblyLoadContext.GetLoadContext(typeof(DependencyFixturePlugin).Assembly)!;
        return context.LoadFromAssemblyName(new AssemblyName("Cerebral.Tools"))
            .GetType("Cerebral.Tools.ToolDispatcher", throwOnError: true)!.FullName!;
    }
}

