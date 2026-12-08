using System;
using System.IO;
using System.Linq;

namespace Cerebral.Core;

internal static class CanonicalLocalPathValidation
{
    internal static string CanonicalLocalPath(string value, bool directory)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 2048 || value.Any(char.IsControl)
            || value.StartsWith("\\", StringComparison.Ordinal) || value.StartsWith("/", StringComparison.Ordinal)
            || value.Length < 3 || !char.IsAsciiLetter(value[0]) || value[1] != ':' || value[2] != '\\'
            || value.AsSpan(2).Contains(':') || value.Contains('/')
            || value.Split('\\').Skip(1).Any(part => part is "." or ".." || part.EndsWith(' ') || part.EndsWith('.')))
            throw new InvalidDataException("Installed Worker paths must be bounded canonical local drive paths.");
        // Windows paths are validated lexically here so fixture validation does not need a filesystem.
        var normalized = directory ? value.TrimEnd('\\') : value;
        if (normalized.Length <= 3 || normalized.Contains("\\\\", StringComparison.Ordinal)
            || (!directory && normalized.EndsWith('\\')) || normalized.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0)
            throw new InvalidDataException("Installed Worker paths must name a local product file or directory.");
        foreach (var part in normalized.Split('\\').Skip(1))
        {
            var name = part.Split('.')[0].ToUpperInvariant();
            if (name is "CON" or "PRN" or "AUX" or "NUL" || name.Length == 4
                && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)) && name[3] is >= '1' and <= '9')
                throw new InvalidDataException("Installed Worker paths cannot use Windows device names.");
        }
        return normalized;
    }
}
