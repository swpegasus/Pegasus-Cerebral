using System.IO;
using System.Security.Cryptography;
using System.Text;
using Cerebral.Core;
using Cerebral.Desktop.Plugins;

namespace Cerebral.Desktop;

/// <summary>
/// A private, versioned Main-to-Configuration plugin owner binding. The twelve
/// attach-existing arguments select the original Worker generation and Configuration UI state.
/// This suffix selects the managed plugin roots and Main's product path projection;
/// it does not select Configuration preferences or its singleton state.
/// </summary>
public sealed class ConfigurationManagedPluginOwnerBinding
{
    public const string ArgumentName = "--managed-plugin-owner-v1";

    public string MainUiStateRoot { get; }
    public string CatalogRoot { get; }
    public string PluginDataRoot { get; }
    public string MainInstallDirectory { get; }
    public string MainBaseDirectory { get; }
    public bool MainPortable { get; }
    public string WorkerBindingSha256 { get; }
    public string OwnerBindingId { get; }

    private ConfigurationManagedPluginOwnerBinding(string mainUiStateRoot, string catalogRoot,
        string pluginDataRoot, string mainInstallDirectory, string mainBaseDirectory, bool mainPortable,
        string workerBindingSha256)
    {
        MainUiStateRoot = mainUiStateRoot;
        CatalogRoot = catalogRoot;
        PluginDataRoot = pluginDataRoot;
        MainInstallDirectory = mainInstallDirectory;
        MainBaseDirectory = mainBaseDirectory;
        MainPortable = mainPortable;
        WorkerBindingSha256 = workerBindingSha256;
        OwnerBindingId = Hash("managed-plugin-owner-v1", MainUiStateRoot.ToUpperInvariant(),
            CatalogRoot.ToUpperInvariant(), PluginDataRoot.ToUpperInvariant(),
            MainInstallDirectory.ToUpperInvariant(), MainBaseDirectory.ToUpperInvariant(),
            MainPortable ? "true" : "false", WorkerBindingSha256);
    }

    public static ConfigurationManagedPluginOwnerBinding CreateForMain(ExistingWorkerDesktopOptions main,
        ExistingWorkerDesktopOptions child, string actualCatalogRoot, string actualPluginDataRoot,
        DesktopInstancePaths mainPaths)
    {
        ArgumentNullException.ThrowIfNull(mainPaths);
        main = RequireOptions(main);
        child = RequireOptions(child);
        if (!SameWorker(main, child))
            throw new ArgumentException("Main and Configuration must retain the same existing Worker generation.");
        var mainRoot = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(main.DesktopDataDirectory);
        var catalog = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(actualCatalogRoot);
        var data = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(actualPluginDataRoot);
        var install = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(mainPaths.InstallDirectory);
        var baseDirectory = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(mainPaths.BaseDirectory);
        if (!mainPaths.DataDirectory.Equals(mainRoot, StringComparison.OrdinalIgnoreCase) ||
            !mainPaths.UserDataDirectory.Equals(mainRoot, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The selected Main product paths do not match its private UI state.");
        ValidateRoots(mainRoot, child, catalog, data);
        return new(mainRoot, catalog, data, install, baseDirectory, mainPaths.Portable, Fingerprint(child));
    }

    /// <summary>Accepts the original-generation attachment and optional closed managed v1 suffix.</summary>
    public static ConfigurationManagedPluginOwnerLaunch ParseAttachedArguments(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length is not (12 or 20))
            throw new ArgumentException("Configuration requires the twelve original-generation attachment arguments or one complete managed plugin owner v1 suffix.");
        var options = ExistingWorkerDesktopOptions.FromArguments(args.Take(12).ToArray())
            ?? throw new ArgumentException("Configuration requires an explicit existing Worker binding.");
        if (args.Length == 12) return new(options, null);
        if (args[12] != ArgumentName)
            throw new ArgumentException("Configuration received an unknown managed plugin owner suffix.");
        var mainRoot = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(args[13]);
        var catalog = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(args[14]);
        var data = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(args[15]);
        var install = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(args[16]);
        var baseDirectory = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(args[17]);
        var portable = args[18] switch
        {
            "true" => true,
            "false" => false,
            _ => throw new ArgumentException("Managed plugin owner has an invalid Main portability value.")
        };
        var supplied = ParseSha256(args[19]);
        ValidateRoots(mainRoot, options, catalog, data);
        var expected = Fingerprint(options);
        if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(supplied), Convert.FromHexString(expected)))
            throw new ArgumentException("Managed plugin owner does not match the attached Worker generation.");
        return new(options, new(mainRoot, catalog, data, install, baseDirectory, portable, expected));
    }

    /// <summary>Rechecks the immutable binding immediately before constructing launch arguments.</summary>
    public void RequireForChild(ExistingWorkerDesktopOptions child)
    {
        child = RequireOptions(child);
        ValidateRoots(MainUiStateRoot, child, CatalogRoot, PluginDataRoot);
        _ = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(MainInstallDirectory);
        _ = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(MainBaseDirectory);
        if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(WorkerBindingSha256),
                Convert.FromHexString(Fingerprint(child))))
            throw new ArgumentException("Managed plugin owner no longer matches the attached Worker generation.");
    }

    public void AppendArguments(ICollection<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        foreach (var value in new[] { ArgumentName, MainUiStateRoot, CatalogRoot, PluginDataRoot,
                     MainInstallDirectory, MainBaseDirectory, MainPortable ? "true" : "false", WorkerBindingSha256 })
            arguments.Add(value);
    }

    /// <summary>Projects, models, tools, and shared roots remain current Worker settings.</summary>
    public DesktopProductPaths ProductPaths(string? projectsDirectory = null, string? modelDirectory = null,
        string? toolsDirectory = null, string? sharedDirectory = null) =>
        DesktopInstancePaths.ForManagedPluginOwnerSnapshot(MainUiStateRoot, MainInstallDirectory,
            MainBaseDirectory, MainPortable).ProductPaths(projectsDirectory, modelDirectory, toolsDirectory, sharedDirectory);

    private static ExistingWorkerDesktopOptions RequireOptions(ExistingWorkerDesktopOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return ExistingWorkerDesktopOptions.FromArguments(options.ToArguments())!;
    }

    private static void ValidateRoots(string mainRoot, ExistingWorkerDesktopOptions child, string catalog, string data)
    {
        mainRoot = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(mainRoot);
        catalog = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(catalog);
        data = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(data);
        var childRoot = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(child.DesktopDataDirectory);
        var workerRoot = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(child.WorkerDataDirectory);
        var selectedUserRoot = InstallationPaths.CurrentUserDataDirectory;
        if (Overlaps(mainRoot, childRoot) || Overlaps(mainRoot, workerRoot) ||
            ExistingWorkerDesktopOptions.OverlapsNormalUserData(mainRoot, selectedUserRoot) ||
            Overlaps(catalog, childRoot) || Overlaps(data, childRoot) ||
            Overlaps(catalog, workerRoot) || Overlaps(data, workerRoot) ||
            ExistingWorkerDesktopOptions.OverlapsNormalUserData(catalog, selectedUserRoot) ||
            ExistingWorkerDesktopOptions.OverlapsNormalUserData(data, selectedUserRoot))
            throw new ArgumentException("Managed plugin ownership must be separate from Configuration UI, Worker data, and normal user data.");
        // The Main supplies its actual roots. They may live outside Main UI state;
        // containment cannot be inferred from the child process or current directory.
        if (Overlaps(catalog, data))
            throw new ArgumentException("The managed plugin catalog and data roots must be separate.");
    }

    private static bool SameWorker(ExistingWorkerDesktopOptions first, ExistingWorkerDesktopOptions second) =>
        first.SameWorker(second);

    private static bool Overlaps(string first, string second) =>
        ScopedFilePolicy.IsWithin(first, second) || ScopedFilePolicy.IsWithin(second, first);

    private static string Fingerprint(ExistingWorkerDesktopOptions options) =>
        Hash("existing-worker-binding-v2", options.Endpoint.PipeName, options.Endpoint.InstanceId,
            options.WorkerDataDirectory.ToUpperInvariant(), options.InstallationId,
            options.WorkerGeneration.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            options.WorkerGeneration.ProcessStartUtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture),
            options.WorkerGeneration.Executable.ToUpperInvariant());

    private static string ParseSha256(string value)
    {
        if (value is null || value.Length != 64 || value.Any(character => !Uri.IsHexDigit(character)))
            throw new ArgumentException("Managed plugin owner requires an exact Worker binding fingerprint.");
        return value.ToUpperInvariant();
    }

    private static string Hash(params string[] fields)
    {
        var text = new StringBuilder();
        foreach (var field in fields) text.Append(field.Length).Append(':').Append(field);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
}

public sealed record ConfigurationManagedPluginOwnerLaunch(ExistingWorkerDesktopOptions Options,
    ConfigurationManagedPluginOwnerBinding? OwnerBinding);
