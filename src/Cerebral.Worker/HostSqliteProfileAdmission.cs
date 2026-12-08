using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace Cerebral.Worker;

// One byte-level admission contract for the host and the offline packaging gates.
// Callers own every file stream and its physical namespace custody. This class
// neither opens a path nor loads or initializes the SQLite provider.
internal static class HostSqliteProfileAdmission
{
    internal const string FileName = "sqlite-provider.v1.json";
    internal const string ProfileId = "cerebral.sqlite";
    internal const string ProfileVersion = "1.0.0";
    internal static readonly string[] ManagedNames =
        ["Microsoft.Data.Sqlite", "SQLitePCLRaw.batteries_v2", "SQLitePCLRaw.core", "SQLitePCLRaw.provider.e_sqlite3"];

    // Finite approved vendor cohort. These same rows govern package admission
    // and the running host; generated profile hashes alone are never authority.
    private static readonly IReadOnlyDictionary<string, (long Length, string Sha256, string? FullName)> Expected =
        new Dictionary<string, (long, string, string?)>(StringComparer.Ordinal)
        {
            ["Microsoft.Data.Sqlite"] = (177464, "1078d41c6c0f2cee48a8b706e3a54ce145705993f19f703d2b3bdf2abcc59088", "Microsoft.Data.Sqlite, Version=10.0.10.0, Culture=neutral, PublicKeyToken=adb9793829ddae60"),
            ["SQLitePCLRaw.batteries_v2"] = (5120, "bc69777001eb4db81c580f62835396f67e74aaa381eef446193a904499d5310b", "SQLitePCLRaw.batteries_v2, Version=2.1.13.3146, Culture=neutral, PublicKeyToken=8226ea5df37bcae9"),
            ["SQLitePCLRaw.core"] = (51200, "50c999a1ab2afeacc93bce5ac2948d3bb630d99d23efc3cfcbd8bc11d3426eb7", "SQLitePCLRaw.core, Version=2.1.13.3146, Culture=neutral, PublicKeyToken=1488e028ca7ab535"),
            ["SQLitePCLRaw.provider.e_sqlite3"] = (36864, "02ad639f45a26de1919ffbb6696bdb399ad01afc149970a163c3867162f310b3", "SQLitePCLRaw.provider.e_sqlite3, Version=2.1.13.3146, Culture=neutral, PublicKeyToken=9c301db686d0bd12"),
            ["e_sqlite3"] = (1978880, "b7385d722c83fb52142a00477a726723745916d22a555711ee89834c1111fb2e", null)
        };

    internal sealed record AssetRow(string Name, string RelativePath, long Length, string Sha256, bool Managed);
    internal sealed record ProfileRows(string Rid, IReadOnlyList<AssetRow> Managed, AssetRow Native);
    internal sealed record VerifiedAsset(AssemblyName? Identity, Guid? ModuleId);

    internal static ProfileRows Parse(ReadOnlyMemory<byte> input, string targetRid)
    {
        if (input.Length is < 1 or > 16384 || targetRid != "win-x64") throw Invalid();
        using var document = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 6 });
        var value = document.RootElement;
        Members(value, "schemaVersion", "profileId", "profileVersion", "rid", "managed", "native");
        if (!value.GetProperty("schemaVersion").TryGetInt32(out var version) || version != 1 ||
            Text(value, "profileId") != ProfileId || Text(value, "profileVersion") != ProfileVersion ||
            Text(value, "rid") != targetRid) throw Invalid();
        var managed = value.GetProperty("managed");
        if (managed.ValueKind != JsonValueKind.Array || managed.GetArrayLength() != ManagedNames.Length) throw Invalid();
        var names = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<AssetRow>(ManagedNames.Length);
        foreach (var item in managed.EnumerateArray())
        {
            var row = ReadRow(item, true);
            if (!ManagedNames.Contains(row.Name, StringComparer.Ordinal) || !names.Add(row.Name) ||
                row.RelativePath != row.Name + ".dll") throw Invalid();
            rows.Add(row);
        }
        if (!names.SetEquals(ManagedNames)) throw Invalid();
        var native = ReadRow(value.GetProperty("native"), false);
        if (native.Name != "e_sqlite3" || native.RelativePath is not
            ("e_sqlite3.dll" or "runtimes/win-x64/native/e_sqlite3.dll")) throw Invalid();
        return new ProfileRows(targetRid, rows.AsReadOnly(), native);
    }

    private static AssetRow ReadRow(JsonElement item, bool managed)
    {
        Members(item, "name", "path", "length", "sha256");
        var name = Text(item, "name"); var relative = Text(item, "path"); var sha = Text(item, "sha256");
        if (!Relative(relative) || sha.Length != 64 || sha.Any(c => c is not (>= 'a' and <= 'f' or >= '0' and <= '9')) ||
            !item.GetProperty("length").TryGetInt64(out var length) || length is < 1 or > 64 * 1024 * 1024 ||
            !Expected.TryGetValue(name, out var expected) || length != expected.Length || sha != expected.Sha256 ||
            managed != (expected.FullName is not null)) throw Invalid();
        return new AssetRow(name, relative, length, sha, managed);
    }

    internal static VerifiedAsset Verify(AssetRow row, Stream stream)
    {
        if (!stream.CanRead || !stream.CanSeek || stream.Length != row.Length ||
            !Expected.TryGetValue(row.Name, out var expected) ||
            expected.Length != row.Length || expected.Sha256 != row.Sha256 ||
            row.Managed != (expected.FullName is not null)) throw Invalid();
        stream.Position = 0;
        if (Convert.ToHexStringLower(SHA256.HashData(stream)) != row.Sha256) throw Invalid();
        stream.Position = 0;
        AssemblyName? identity = null; Guid? module = null;
        if (row.Managed)
        {
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            if (!pe.HasMetadata) throw Invalid();
            var reader = pe.GetMetadataReader(); var definition = reader.GetAssemblyDefinition();
            identity = new AssemblyName { Name = reader.GetString(definition.Name), Version = definition.Version,
                CultureName = definition.Culture.IsNil ? string.Empty : reader.GetString(definition.Culture) };
            var publicKey = reader.GetBlobBytes(definition.PublicKey);
            if (publicKey.Length != 0) identity.SetPublicKey(publicKey);
            module = reader.GetGuid(reader.GetModuleDefinition().Mvid);
            if (identity.Name != row.Name || identity.FullName != expected.FullName) throw Invalid();
        }
        stream.Position = 0;
        return new VerifiedAsset(identity, module);
    }

    internal static bool Relative(string value) => value.Length is > 0 and <= 240 && !value.Contains('\\') &&
        value.Split('/').All(part => part.Length > 0 && part is not ("." or "..") && !part.EndsWith('.') && !part.EndsWith(' ') &&
        part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && !part.Contains(':') && !DeviceName(part));

    private static bool DeviceName(string part)
    {
        var stem = part.Split('.')[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && stem[3] is >= '1' and <= '9';
    }

    internal static void Members(JsonElement value, params string[] expected)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var names = value.EnumerateObject().Select(property => property.Name).ToArray();
        if (names.Length != expected.Length || names.Distinct(StringComparer.Ordinal).Count() != names.Length ||
            !names.ToHashSet(StringComparer.Ordinal).SetEquals(expected)) throw Invalid();
    }

    internal static string Text(JsonElement value, string name)
    {
        var item = value.GetProperty(name);
        if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: <= 512 } text) throw Invalid();
        return text;
    }

    private static InvalidDataException Invalid() => new("The approved host SQLite profile or cohort differs.");
}
