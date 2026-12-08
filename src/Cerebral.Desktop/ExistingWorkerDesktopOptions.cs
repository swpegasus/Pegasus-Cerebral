using System.IO;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Cerebral.Core;

namespace Cerebral.Desktop;

/// <summary>The original launcher-selected Worker process generation, not discovery authority.</summary>
public sealed record ExistingWorkerGeneration
{
    public int ProcessId { get; }
    public long ProcessStartUtcTicks { get; }
    public string Executable { get; }

    public ExistingWorkerGeneration(int processId, long processStartUtcTicks, string executable)
    {
        if (processId <= 0 || processStartUtcTicks <= 0 || processStartUtcTicks > DateTime.MaxValue.Ticks ||
            string.IsNullOrWhiteSpace(executable) || executable.Length > 2048 ||
            !Path.IsPathFullyQualified(executable) || executable.Any(char.IsControl) ||
            executable.StartsWith("\\\\", StringComparison.Ordinal) ||
            !Path.GetFullPath(executable).Equals(executable, StringComparison.Ordinal) ||
            executable.AsSpan(2).Contains(':') ||
            Path.GetFileName(executable).Length == 0)
            throw new ArgumentException("The original Worker process generation is incomplete.");
        _ = ExistingWorkerDesktopOptions.NormalizeLocalDirectory(Path.GetDirectoryName(executable)!);
        ProcessId = processId;
        ProcessStartUtcTicks = processStartUtcTicks;
        Executable = executable;
    }

    internal static ExistingWorkerGeneration Parse(string processId, string ticks, string executable)
    {
        if (!int.TryParse(processId, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ||
            !long.TryParse(ticks, NumberStyles.None, CultureInfo.InvariantCulture, out var birth) ||
            processId != pid.ToString(CultureInfo.InvariantCulture) ||
            ticks != birth.ToString(CultureInfo.InvariantCulture))
            throw new ArgumentException("Use canonical positive decimal Worker PID and UTC birth ticks.");
        return new(pid, birth, executable);
    }
}

/// <summary>A fixed existing Worker generation and independent desktop storage; parsing has no writes.</summary>
public sealed record ExistingWorkerDesktopOptions(LocalWorkerEndpoint Endpoint, string WorkerDataDirectory,
    string DesktopDataDirectory, string InstallationId, ExistingWorkerGeneration WorkerGeneration)
{
    public static ExistingWorkerDesktopOptions? FromArguments(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (!args.Contains("--attach-existing", StringComparer.Ordinal)) return null;
        if (args.Length != 12 || args[0] != "--attach-existing" ||
            args.Skip(1).Take(5).Any(x => x is null || x.StartsWith("--", StringComparison.Ordinal)) ||
            args[6] != "--worker-pid" || args[8] != "--worker-start-utc-ticks" ||
            args[10] != "--worker-executable")
            throw new ArgumentException("Use the exact existing Worker attachment and ordered original process generation.");
        var endpoint = new LocalWorkerEndpoint(args[1], args[2]);
        endpoint.Validate();
        var worker = NormalizeLocalDirectory(args[3]);
        var desktop = NormalizeLocalDirectory(args[4]);
        if (!Directory.Exists(worker)) throw new ArgumentException("The existing Worker's data directory must already exist.");
        if (Overlaps(worker, desktop)) throw new ArgumentException("Private desktop state must be separate from Worker data.");
        if (OverlapsNormalUserData(desktop, InstallationPaths.CurrentUserDataDirectory))
            throw new ArgumentException("Use a private desktop state directory outside the normal Cerebral user data.");
        if (string.IsNullOrWhiteSpace(args[5]) || args[5].Length > 256 || args[5].Any(char.IsControl))
            throw new ArgumentException("Supply the exact existing Worker installation identity.");
        return new(endpoint, worker, desktop, args[5], ExistingWorkerGeneration.Parse(args[7], args[9], args[11]));
    }

    public string[] ToArguments()
    {
        ArgumentNullException.ThrowIfNull(Endpoint);
        ArgumentNullException.ThrowIfNull(WorkerGeneration);
        return
        [
            "--attach-existing", Endpoint.PipeName, Endpoint.InstanceId, WorkerDataDirectory, DesktopDataDirectory,
            InstallationId, "--worker-pid", WorkerGeneration.ProcessId.ToString(CultureInfo.InvariantCulture),
            "--worker-start-utc-ticks", WorkerGeneration.ProcessStartUtcTicks.ToString(CultureInfo.InvariantCulture),
            "--worker-executable", WorkerGeneration.Executable
        ];
    }

    public ExistingWorkerDesktopOptions WithDesktopState(string desktopDataDirectory)
    {
        var args = ToArguments(); args[4] = desktopDataDirectory;
        return FromArguments(args)!;
    }

    public bool SameWorker(ExistingWorkerDesktopOptions other) => other is not null &&
        Endpoint == other.Endpoint &&
        WorkerDataDirectory.Equals(other.WorkerDataDirectory, StringComparison.OrdinalIgnoreCase) &&
        InstallationId.Equals(other.InstallationId, StringComparison.Ordinal) &&
        WorkerGeneration.ProcessId == other.WorkerGeneration.ProcessId &&
        WorkerGeneration.ProcessStartUtcTicks == other.WorkerGeneration.ProcessStartUtcTicks &&
        WorkerGeneration.Executable.Equals(other.WorkerGeneration.Executable, StringComparison.OrdinalIgnoreCase);

    public static string NormalizeLocalDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory) || directory.Any(char.IsControl) ||
            directory.StartsWith("\\\\", StringComparison.Ordinal))
            throw new ArgumentException("Attach-existing paths must be absolute local directories.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (full.Equals(Path.TrimEndingDirectorySeparator(Path.GetPathRoot(full)!), StringComparison.OrdinalIgnoreCase) ||
            full.AsSpan(2).Contains(':')) throw new ArgumentException("Use a specific local directory, not a drive root or alternate stream.");
        for (var current = new DirectoryInfo(full); current is not null; current = current.Parent)
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Attach-existing storage cannot traverse links.");
        return full;
    }

    private static bool Overlaps(string first, string second) =>
        ScopedFilePolicy.IsWithin(first, second) || ScopedFilePolicy.IsWithin(second, first);

    internal static bool OverlapsNormalUserData(string candidate, string selectedUserRoot)
    {
        var legacyUserRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Pegasus", "Cerebral");
        return Overlaps(candidate, legacyUserRoot) || Overlaps(candidate, selectedUserRoot);
    }

    // The Worker identity is shared by desktop components and independent desktop state roots.
    public DesktopApplicationIdentity ApplicationIdentity
    {
        get
        {
            var fields = new[] { "attach-existing-generation-v2", Endpoint.PipeName, Endpoint.InstanceId,
                WorkerDataDirectory.ToUpperInvariant(), InstallationId,
                WorkerGeneration.ProcessId.ToString(CultureInfo.InvariantCulture),
                WorkerGeneration.ProcessStartUtcTicks.ToString(CultureInfo.InvariantCulture),
                WorkerGeneration.Executable.ToUpperInvariant() };
            var text = new StringBuilder();
            foreach (var identityPart in fields) text.Append(identityPart.Length).Append(':').Append(identityPart);
            return DesktopApplicationIdentity.Application("attach-existing:" +
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))));
        }
    }

    public string GetApplicationId(string component)
    {
        // Match DesktopApplicationInstance's identifier alphabet without opening any instance handles.
        if (string.IsNullOrWhiteSpace(component) || component.Any(x => !char.IsAsciiLetterOrDigit(x) && x is not '.' and not '-'))
            throw new ArgumentException("The component may contain only ASCII letters, digits, periods, and hyphens.", nameof(component));
        return "Pegasus.Cerebral." + component + ".Attached." +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(DesktopDataDirectory.ToUpperInvariant())));
    }
}

/// <summary>The immutable endpoint and Worker identity captured by an attached desktop window.</summary>
public sealed record ExistingLocalWorkerAttachment(LocalWorkerEndpoint Endpoint, string WorkerDataDirectory, string InstallationId);
