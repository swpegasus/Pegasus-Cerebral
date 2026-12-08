using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Pegasus.SetupBootstrap.Shared;

/// <summary>
/// Reads only RCDATA from the product-admitted outer image as data. This code
/// does not admit the image, its publisher, or the adjacent product kit.
/// </summary>
internal sealed record EmbeddedBootstrapIdentity(string ReleaseVersion, EmbeddedBootstrapIdentity.ResourceRow Managed,
    EmbeddedBootstrapIdentity.ResourceRow Inner)
{
    private const uint LoadAsDataFileExclusive = 0x00000040;
    private const uint LoadAsImageResource = 0x00000020;
    private const int MaximumIdentityBytes = 65_536;
    private const long MaximumResourceBytes = 512L * 1024 * 1024;
    internal sealed record ResourceRow(int Id, string Name, long Bytes, string Sha256);

    internal static EmbeddedBootstrapIdentity ReadResourceData(NativeHandoff handoff, string admittedOuterPath,
        string admittedRelease, BootstrapProductRole role)
    {
        ArgumentNullException.ThrowIfNull(handoff);
        ArgumentNullException.ThrowIfNull(admittedOuterPath);
        ArgumentNullException.ThrowIfNull(admittedRelease);
        handoff.RequireStillOwned();
        if (!admittedOuterPath.Equals(handoff.ParentImagePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The product-admitted outer path differs from the native parent.");

        var module = LoadLibraryEx(admittedOuterPath, IntPtr.Zero,
            LoadAsDataFileExclusive | LoadAsImageResource);
        if (module == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        var verified = false;
        try
        {
            var identityResource = Resource(module, 103, MaximumIdentityBytes);
            var identityBytes = new byte[identityResource.Length];
            Marshal.Copy(identityResource.Address, identityBytes, 0, identityBytes.Length);
            var identity = Parse(identityBytes, admittedRelease, role);
            VerifyResource(module, identity.Managed);
            VerifyResource(module, identity.Inner);
            handoff.RequireStillOwned();
            verified = true;
            return identity;
        }
        finally
        {
            if (!FreeLibrary(module) && verified) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    internal HeldStageFiles HoldStageFiles(NativeHandoff handoff)
    {
        handoff.RequireStillOwned();
        FileStream? managed = null;
        FileStream? inner = null;
        try
        {
            managed = HoldStageFile(handoff.StagePath, Managed);
            inner = HoldStageFile(handoff.StagePath, Inner);
            handoff.RequireStillOwned();
            return new HeldStageFiles(managed, inner);
        }
        catch { inner?.Dispose(); managed?.Dispose(); throw; }
    }

    private static EmbeddedBootstrapIdentity Parse(byte[] bytes, string expectedRelease, BootstrapProductRole role)
    {
        if (bytes.Length is < 2 or > MaximumIdentityBytes ||
            bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            throw new InvalidDataException("The native bootstrap identity is empty, oversized or marked with a BOM.");
        try { _ = new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException error) { throw new InvalidDataException("The native bootstrap identity is not UTF-8.", error); }
        using var document = JsonDocument.Parse(bytes, new() { MaxDepth = 5 });
        var root = document.RootElement;
        RequireProperties(root, "contract", "version", "productRole", "releaseVersion", "resources");
        if (root.GetProperty("contract").GetString() != "pegasus.windows-installer.bootstrap" ||
            root.GetProperty("version").GetInt32() != 1 ||
            root.GetProperty("productRole").GetString() != RoleText(role))
            throw new InvalidDataException("The native bootstrap identity has the wrong v1 product role.");
        var release = root.GetProperty("releaseVersion").GetString();
        if (release is null || release.Length is < 1 or > 128 ||
            release.Any(character => character is < '!' or > '~') || release != expectedRelease)
            throw new InvalidDataException("The native bootstrap release differs from the signed kit.");
        var resources = root.GetProperty("resources");
        if (resources.ValueKind != JsonValueKind.Array || resources.GetArrayLength() != 2)
            throw new InvalidDataException("The native bootstrap resource set is not closed.");
        var managed = ParseResource(resources[0], 101, "managed-verifier.exe");
        var inner = ParseResource(resources[1], 102, "inner-installer.exe");
        return new EmbeddedBootstrapIdentity(release, managed, inner);
    }

    private static string RoleText(BootstrapProductRole role) => role switch
    {
        BootstrapProductRole.Cortex => "cortex",
        BootstrapProductRole.Cerebral => "cerebral",
        _ => throw new InvalidDataException("The native bootstrap product role is unknown.")
    };

    private static ResourceRow ParseResource(JsonElement element, int id, string name)
    {
        RequireProperties(element, "id", "name", "bytes", "sha256");
        var bytes = element.GetProperty("bytes").GetInt64();
        var digest = element.GetProperty("sha256").GetString();
        if (element.GetProperty("id").GetInt32() != id || element.GetProperty("name").GetString() != name ||
            bytes is < 1 or > MaximumResourceBytes || digest is not { Length: 64 } ||
            digest.Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException("A native bootstrap resource identity is invalid.");
        return new ResourceRow(id, name, bytes, digest);
    }

    private static void RequireProperties(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("A native bootstrap identity object is invalid.");
        var actual = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!actual.Add(property.Name))
                throw new InvalidDataException("A native bootstrap identity property is repeated.");
        if (!actual.SetEquals(names))
            throw new InvalidDataException("A native bootstrap identity property is unknown or missing.");
    }

    private static void VerifyResource(IntPtr module, ResourceRow expected)
    {
        var resource = Resource(module, expected.Id, checked((int)MaximumResourceBytes));
        if (resource.Length != expected.Bytes)
            throw new InvalidDataException("An embedded native bootstrap resource has a different length.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        for (var position = 0; position < resource.Length; position += buffer.Length)
        {
            var count = Math.Min(buffer.Length, resource.Length - position);
            Marshal.Copy(IntPtr.Add(resource.Address, position), buffer, 0, count);
            hash.AppendData(buffer, 0, count);
        }
        if (Convert.ToHexStringLower(hash.GetHashAndReset()) != expected.Sha256)
            throw new InvalidDataException("An embedded native bootstrap resource differs from its identity.");
    }

    private static ResourceView Resource(IntPtr module, int id, int maximum)
    {
        var resource = FindResource(module, new IntPtr(id), new IntPtr(10)); // RT_RCDATA
        if (resource == IntPtr.Zero) throw new InvalidDataException("A native bootstrap resource is absent.");
        var length = SizeofResource(module, resource);
        if (length is 0 or > int.MaxValue || length > maximum)
            throw new InvalidDataException("A native bootstrap resource exceeds its bound.");
        var loaded = LoadResource(module, resource);
        var address = loaded == IntPtr.Zero ? IntPtr.Zero : LockResource(loaded);
        if (address == IntPtr.Zero) throw new InvalidDataException("A native bootstrap resource cannot be retained.");
        return new ResourceView(address, checked((int)length));
    }

    private static FileStream HoldStageFile(string stagePath, ResourceRow row)
    {
        var path = Path.Combine(stagePath, row.Name);
        if (path.Length > 240 || (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("A protected native bootstrap file is linked or noncanonical.");
        var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!GetFileInformationByHandle(input.SafeFileHandle, out var information) ||
                (information.Attributes & 0x410) != 0 || information.Links != 1 || input.Length != row.Bytes ||
                !FinalPath(input.SafeFileHandle).Equals(path, StringComparison.OrdinalIgnoreCase) ||
                Convert.ToHexStringLower(SHA256.HashData(input)) != row.Sha256)
                throw new InvalidDataException("A protected native bootstrap file differs from its embedded resource.");
            input.Position = 0;
            return input;
        }
        catch { input.Dispose(); throw; }
    }

    private static string FinalPath(SafeFileHandle file)
    {
        var path = new StringBuilder(512);
        var length = GetFinalPathNameByHandle(file, path, (uint)path.Capacity, 0);
        if (length is < 8 or >= 512 || !path.ToString().StartsWith(@"\\?\", StringComparison.Ordinal))
            throw new InvalidDataException("A protected native bootstrap file has no stable path.");
        return path.ToString()[4..];
    }

    internal sealed class HeldStageFiles(FileStream managed, FileStream inner) : IDisposable
    {
        internal FileStream Managed { get; } = managed;
        internal FileStream Inner { get; } = inner;
        public void Dispose() { Inner.Dispose(); Managed.Dispose(); }
    }

    private readonly record struct ResourceView(IntPtr Address, int Length);
    [StructLayout(LayoutKind.Sequential)] private struct FileTime { internal uint Low, High; }
    [StructLayout(LayoutKind.Sequential)] private struct FileInformation
    { internal uint Attributes; internal FileTime Created, Accessed, Written; internal uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
    [DllImport("kernel32.dll", EntryPoint = "LoadLibraryExW", CharSet = CharSet.Unicode,
        ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool FreeLibrary(IntPtr module);
    [DllImport("kernel32.dll", EntryPoint = "FindResourceW", CharSet = CharSet.Unicode,
        ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr FindResource(IntPtr module, IntPtr name, IntPtr type);
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint SizeofResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr LoadResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr LockResource(IntPtr resource);
    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode,
        ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);
    [DllImport("kernel32.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);
}
