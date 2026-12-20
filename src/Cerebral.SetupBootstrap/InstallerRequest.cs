using System.Security.Principal;
using System.IO;

namespace Cerebral.SetupBootstrap;

internal enum InstallerVerifierProfile { SignedOnly, UnsignedDevelopment }

/// <summary>
/// The only installer options the managed coordinator will pass to its fixed NSIS child.
/// Parsing this request does not authorize the caller, bundle, or installation source.
/// </summary>
internal sealed class InstallerRequest
{
    private const int MaximumRawTailCharacters = 4096;
    private const int MaximumSwitches = 16;
    private readonly Dictionary<string, string?> options;

    private InstallerRequest(Dictionary<string, string?> options) => this.options = options;

    internal bool Silent => options.ContainsKey("S");
    internal bool Portable => options.ContainsKey("PORTABLE");
    internal bool VerifyOnly => options.ContainsKey("VERIFY");
    internal string? InstallDirectory => Value("D");
    internal string? OwnerSid => Value("OWNER_SID");
    // One-launch request, consumed by the verifier. It is never an NSIS option
    // or evidence that an unsigned kit has passed admission.
    internal bool UnsignedDevelopmentRequested => options.ContainsKey("DEVELOPMENT");
    internal bool SelectUnsignedDevelopment(InstallerVerifierProfile profile)
    {
        if (!UnsignedDevelopmentRequested) return false;
        if (profile != InstallerVerifierProfile.UnsignedDevelopment)
            throw new InvalidDataException("Unsigned development setup is unavailable in this verifier profile.");
        return true;
    }

    internal static InstallerRequest ParseOriginalCommandLine(string commandLine, string expectedImage)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        if (string.IsNullOrEmpty(expectedImage) || commandLine.Length is < 1 or > 20000 ||
            commandLine.Any(character => character is '\r' or '\n' or '\0'))
            throw new InvalidDataException("The original installer command line is invalid.");

        int tail;
        string image;
        if (commandLine[0] == '"')
        {
            var end = commandLine.IndexOf('"', 1);
            if (end < 0) throw new InvalidDataException("The outer installer image quote is incomplete.");
            image = commandLine[1..end];
            tail = end + 1;
        }
        else if (commandLine.StartsWith(expectedImage, StringComparison.OrdinalIgnoreCase) &&
            (commandLine.Length == expectedImage.Length || commandLine[expectedImage.Length] == ' '))
        {
            image = commandLine[..expectedImage.Length];
            tail = expectedImage.Length;
        }
        else
        {
            tail = commandLine.IndexOf(' ');
            if (tail < 0) tail = commandLine.Length;
            image = commandLine[..tail];
        }

        var basename = Path.GetFileName(expectedImage);
        var imageMatches = Path.IsPathFullyQualified(image)
            ? Path.GetFullPath(image).Equals(expectedImage, StringComparison.OrdinalIgnoreCase)
            : image.Equals(basename, StringComparison.OrdinalIgnoreCase) ||
              image.Equals(@".\" + basename, StringComparison.OrdinalIgnoreCase);
        // A relative argv0 is only a spelling of the already-verified parent
        // image. It never selects the kit directory or resolves against cwd.
        if (!imageMatches ||
            tail < commandLine.Length && commandLine[tail] != ' ')
            throw new InvalidDataException("The original command names a different native installer.");
        while (tail < commandLine.Length && commandLine[tail] == ' ') tail++;
        return ParseRawTail(commandLine[tail..]);
    }

    /// <summary>
    /// Accepts the outer installer's exact raw option tail. NSIS treats an unquoted /D= path,
    /// including spaces, as the final argument; it must not pass through ArgumentList.
    /// </summary>
    internal static InstallerRequest ParseRawTail(string rawTail)
    {
        ArgumentNullException.ThrowIfNull(rawTail);
        if (rawTail.Length > MaximumRawTailCharacters || rawTail.Any(char.IsControl))
            throw new InvalidDataException("Installer arguments exceed their bound or contain controls.");

        var options = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var position = 0;
        while (position < rawTail.Length)
        {
            while (position < rawTail.Length && rawTail[position] == ' ') position++;
            if (position == rawTail.Length) break;

            // NSIS /D= is deliberately unquoted and consumes the entire remaining tail.
            if (rawTail.AsSpan(position).StartsWith("/D=", StringComparison.OrdinalIgnoreCase))
            {
                Add(options, "D", AbsolutePath(rawTail[(position + 3)..]));
                break;
            }

            var token = ReadOption(rawTail, ref position);
            if (token.Length < 2 || token[0] != '/')
                throw new InvalidDataException("An installer option is invalid.");
            var equals = token.IndexOf('=');
            var name = equals < 0 ? token[1..] : token[1..equals];
            var value = equals < 0 ? null : token[(equals + 1)..];
            switch (name.ToUpperInvariant())
            {
                case "S" or "PORTABLE" or "DESKTOP" or "VERIFY" when value is null:
                    Add(options, name, null);
                    break;
                case "TRUST" or "SKIPCORTEXINSTALL" or "SKIPPYTHONINSTALL" or
                     "PRESERVEWORKERMODELS" or "CACHEINSTALLSOURCE" or "CORTEXBEHAVIORPACKS"
                    when value is "0" or "1":
                    Add(options, name, value);
                    break;
                case "BUNDLEDPLUGINS" when value is "all" or "preserve":
                    Add(options, name, value);
                    break;
                case "DEVELOPMENT" when value is "1":
                    Add(options, name, value);
                    break;
                case "OWNER_SID" when value is not null:
                    Add(options, name, CanonicalSid(value));
                    break;
                case "DATA" or "PROJECTS" when value is not null:
                    Add(options, name, AbsolutePath(value));
                    break;
                default:
                    throw new InvalidDataException("An unknown or malformed installer option was refused.");
            }
        }

        if (options.TryGetValue("TRUST", out var trust) && trust == "1" &&
            (options.ContainsKey("PORTABLE") || Value(options, "SKIPCORTEXINSTALL") == "1"))
            throw new InvalidDataException("The selected installer options conflict.");
        if (Value(options, "SKIPCORTEXINSTALL") == "1" && Value(options, "CORTEXBEHAVIORPACKS") == "1")
            throw new InvalidDataException("The selected installer options conflict.");
        if (Value(options, "PRESERVEWORKERMODELS") == "1" && !options.ContainsKey("S"))
            throw new InvalidDataException("Preserving Worker models requires a silent update.");

        if (options.ContainsKey("VERIFY") && options.Count != 1)
            throw new InvalidDataException("Installer verification is a standalone request.");
        return new InstallerRequest(options);
    }

    /// <summary>Builds a fixed NSIS tail, with the special /D= segment last and unquoted.</summary>
    internal string ToNsisRawTail()
    {
        if (VerifyOnly) return "/S /VERIFY";
        var parts = new List<string>();
        foreach (var name in new[] { "S", "TRUST", "OWNER_SID", "PORTABLE", "DATA", "PROJECTS", "DESKTOP",
                     "SKIPCORTEXINSTALL", "SKIPPYTHONINSTALL", "PRESERVEWORKERMODELS", "CACHEINSTALLSOURCE",
                     "CORTEXBEHAVIORPACKS", "BUNDLEDPLUGINS" })
        {
            if (!options.TryGetValue(name, out var value)) continue;
            var token = "/" + name + (value is null ? "" : "=" + value);
            parts.Add(token.Contains(' ') ? "\"" + token + "\"" : token);
        }
        if (InstallDirectory is { } destination) parts.Add("/D=" + destination);
        return string.Join(' ', parts);
    }

    // Verification is exclusive. Installation accepts only silent mode and a final directory.
    internal string ToStandaloneWorkerTail()
    {
        if (VerifyOnly) return ToNsisRawTail();
        if (options.Keys.Any(name => !name.Equals("S", StringComparison.OrdinalIgnoreCase) &&
                                     !name.Equals("D", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("A main-setup option cannot be used for standalone Worker setup.");
        return ToNsisRawTail();
    }

    private string? Value(string name) => Value(options, name);
    private static string? Value(Dictionary<string, string?> options, string name) =>
        options.TryGetValue(name, out var value) ? value : null;

    private static void Add(Dictionary<string, string?> options, string name, string? value)
    {
        if (options.Count >= MaximumSwitches || !options.TryAdd(name, value))
            throw new InvalidDataException("Installer options are duplicated or oversized.");
    }

    private static string ReadOption(string raw, ref int position)
    {
        if (raw[position] == '"')
        {
            var start = ++position;
            while (position < raw.Length && raw[position] != '"') position++;
            if (position == raw.Length) throw new InvalidDataException("An installer option quote is incomplete.");
            var value = raw[start..position++];
            if (position < raw.Length && raw[position] != ' ')
                throw new InvalidDataException("An installer option quote has a suffix.");
            return value;
        }

        var beginning = position;
        while (position < raw.Length && raw[position] != ' ')
        {
            if (raw[position] == '"') throw new InvalidDataException("An installer option quote is ambiguous.");
            position++;
        }
        return raw[beginning..position];
    }

    private static string CanonicalSid(string value)
    {
        if (value.Length is < 8 or > 184 || !value.StartsWith("S-1-", StringComparison.Ordinal) ||
            value[2..].Any(character => character is not ('-' or >= '0' and <= '9')))
            throw new InvalidDataException("The installer owner SID is invalid.");
        try
        {
            if (new SecurityIdentifier(value).Value != value)
                throw new InvalidDataException("The installer owner SID is noncanonical.");
        }
        catch (ArgumentException error) { throw new InvalidDataException("The installer owner SID is invalid.", error); }
        return value;
    }

    private static string AbsolutePath(string value)
    {
        if (value.Length is < 3 or > 240 || value.EndsWith(' ') || value.Contains('"') ||
            value.Any(char.IsControl) || value.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            value.StartsWith(@"\\.\", StringComparison.Ordinal) || !Path.IsPathFullyQualified(value))
            throw new InvalidDataException("An installer directory is not a bounded absolute path.");
        try
        {
            var root = Path.GetPathRoot(value) ?? throw new InvalidDataException("An installer directory has no root.");
            if (value[root.Length..].Any(character => character is ':' or '<' or '>' or '|' or '?' or '*') ||
                !Path.GetFullPath(value).Equals(value, StringComparison.OrdinalIgnoreCase) ||
                value.Split(Path.DirectorySeparatorChar).Any(part => part.EndsWith('.') || part.EndsWith(' ')))
                throw new InvalidDataException("An installer directory is noncanonical.");
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        { throw new InvalidDataException("An installer directory is invalid.", error); }
        return value;
    }
}
