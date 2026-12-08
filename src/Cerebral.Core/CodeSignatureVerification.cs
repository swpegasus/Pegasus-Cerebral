using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Win32.SafeHandles;

namespace Cerebral.Core;

public enum CodeSignatureVerificationState { Trusted, Bypassed, Refused }
public sealed record CodeSignatureVerificationResult(CodeSignatureVerificationState State,
    string? PublisherSha256 = null, string? Issue = null)
{
    public bool IsTrusted => State == CodeSignatureVerificationState.Trusted;
}

/// <summary>Product code-signature verification on a caller-retained file. This neither imports
/// trust nor changes file permissions. Development bypass is explicit and never reports trust.</summary>
public static class CodeSignatureVerification
{
    public static CodeSignatureVerificationResult VerifyHeldFile(FileStream held, string canonicalPath)
    {
        ArgumentNullException.ThrowIfNull(held);
        if (!held.CanRead || held.SafeFileHandle.IsClosed || held.SafeFileHandle.IsInvalid ||
            !Path.IsPathFullyQualified(canonicalPath) || !Path.GetFullPath(held.Name).Equals(canonicalPath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Code verification requires the exact retained file and canonical path.");
        return VerifyHeldFile(held.SafeFileHandle, canonicalPath);
    }

    /// <summary>The caller must already bind this native file handle to the canonical path and
    /// retain its file/parent custody. The verifier neither resolves nor reopens another file.</summary>
    public static CodeSignatureVerificationResult VerifyHeldFile(SafeFileHandle held, string canonicalPath)
    {
        ArgumentNullException.ThrowIfNull(held);
        if (held.IsClosed || held.IsInvalid || !Path.IsPathFullyQualified(canonicalPath) ||
            !Path.GetFullPath(canonicalPath).Equals(canonicalPath, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Code verification requires an open retained file and canonical path.");
        if (DevelopmentMode.Current.Enabled) return new(CodeSignatureVerificationState.Bypassed, Issue: "development_mode");
        if (!OperatingSystem.IsWindows()) return new(CodeSignatureVerificationState.Refused, Issue: "authenticode_requires_windows");
        var name = Marshal.StringToHGlobalUni(canonicalPath);
        var info = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
        var data = new TrustData { Size = (uint)Marshal.SizeOf<TrustData>(), Ui = 2, Choice = 1,
            Info = info, StateAction = 1, Flags = 0x1000 /* cache-only URL retrieval, no network */ };
        var action = new Guid("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");
        var retained = false;
        try
        {
            held.DangerousAddRef(ref retained);
            Marshal.StructureToPtr(new TrustFile { Size = (uint)Marshal.SizeOf<TrustFile>(), Name = name,
                File = held.DangerousGetHandle() }, info, false);
            var status = WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            if (status != 0) return new(CodeSignatureVerificationState.Refused, Issue: "authenticode_status_" + unchecked((uint)status).ToString("x8"));
            var provider = WTHelperProvDataFromStateData(data.State);
            var signer = provider == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvSignerFromChain(provider, 0, false, 0);
            if (signer == IntPtr.Zero) return Refused();
            var signed = Marshal.PtrToStructure<ProviderSigner>(signer);
            if (signed.Size < Marshal.SizeOf<ProviderSigner>() || signed.Certificates is < 1 or > 128 || signed.Chain == IntPtr.Zero) return Refused();
            var cert = Marshal.PtrToStructure<ProviderCertificate>(signed.Chain);
            if (cert.Size < Marshal.SizeOf<ProviderCertificate>() || cert.Certificate == IntPtr.Zero) return Refused();
            var context = Marshal.PtrToStructure<CertificateContext>(cert.Certificate);
            if (context.Bytes is < 1 or > 65536 || context.Encoded == IntPtr.Zero) return Refused();
            var bytes = new byte[checked((int)context.Bytes)]; Marshal.Copy(context.Encoded, bytes, 0, bytes.Length);
            using var leaf = X509CertificateLoader.LoadCertificate(bytes);
            var eku = leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>().SingleOrDefault();
            if (eku is null || !eku.EnhancedKeyUsages.Cast<Oid>().Any(oid => oid.Value == "1.3.6.1.5.5.7.3.3")) return Refused();
            return new(CodeSignatureVerificationState.Trusted, leaf.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant());
        }
        catch (Exception error) when (error is CryptographicException or InvalidOperationException or ArgumentException or NotSupportedException)
        { return Refused(); }
        finally
        {
            try { if (data.State != IntPtr.Zero) { data.StateAction = 2; _ = WinVerifyTrust(new IntPtr(-1), ref action, ref data); } }
            finally { Marshal.FreeHGlobal(info); Marshal.FreeHGlobal(name); if (retained) held.DangerousRelease(); }
        }
    }

    private static CodeSignatureVerificationResult Refused() => new(CodeSignatureVerificationState.Refused, Issue: "authenticode_publisher_unavailable");
    [StructLayout(LayoutKind.Sequential)] private struct NativeFileTime { internal uint Low, High; }
    [StructLayout(LayoutKind.Sequential)] private struct TrustFile { internal uint Size; internal IntPtr Name, File, Subject; }
    [StructLayout(LayoutKind.Sequential)] private struct TrustData
    { internal uint Size; internal IntPtr Policy, Client; internal uint Ui, Revocation, Choice; internal IntPtr Info; internal uint StateAction; internal IntPtr State, Url; internal uint Flags, Context; internal IntPtr Settings; }
    [StructLayout(LayoutKind.Sequential)] private struct ProviderSigner { internal uint Size; internal NativeFileTime VerifyTime; internal uint Certificates; internal IntPtr Chain; }
    [StructLayout(LayoutKind.Sequential)] private struct ProviderCertificate { internal uint Size; internal IntPtr Certificate; }
    [StructLayout(LayoutKind.Sequential)] private struct CertificateContext { internal uint Encoding; internal IntPtr Encoded; internal uint Bytes; }
    [DllImport("wintrust.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);
    [DllImport("wintrust.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);
    [DllImport("wintrust.dll", ExactSpelling = true)] [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint index, [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterIndex);
}
