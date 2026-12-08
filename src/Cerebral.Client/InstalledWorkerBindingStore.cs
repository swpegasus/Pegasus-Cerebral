using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Cerebral.Core;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Cerebral.Client;

/// <summary>In-memory result of the protected joint reader, not a JSON contract.
/// The enrollment documents are parsed separately; callers must not deserialize an observation.</summary>
public sealed record InstalledUserWorkerFenceObservation(InstalledUserWorkerBinding? UserBinding,
    RetainedGenerationFenceLocator? Locator, InstalledWorkerBinding? ServiceBinding = null)
{
    public InstalledUserWorkerGenerationCarrier? RequiredGeneration { get; init; }

    public InstalledUserWorkerFenceObservation(InstalledUserWorkerBinding? UserBinding,
        RetainedGenerationFenceLocator? Locator, InstalledWorkerBinding? ServiceBinding,
        InstalledUserWorkerGenerationCarrier? RequiredGeneration)
        : this(UserBinding, Locator, ServiceBinding)
    {
        this.RequiredGeneration = RequiredGeneration;
    }
}

/// <summary>Read-only machine enrollment. User preferences, arbitrary files and command arguments
/// cannot replace this authority source. No enrollment or transport activation is performed here.</summary>
public static class InstalledWorkerBindingStore
{
    public const string RegistryPath = @"Software\Pegasus\Cerebral\LocalTransport";
    public const string BindingValueName = "BindingJson";
    public const string UserBindingValueName = "UserBindingJson";
    public const string RetainedFenceLocatorValueName = "RetainedGenerationFenceLocatorJson";
    private const uint RegSz = 1;
    private const int MaximumRegistryBytes = InstalledWorkerBinding.MaximumDocumentBytes * 2 + 2;
    private static readonly UnicodeEncoding StrictUnicode = new(false, false, true);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static InstalledWorkerBinding? ReadRegistered() =>
        ReadRegisteredValue(BindingValueName, static bytes => InstalledWorkerBinding.Parse(bytes), allowMissingValue: false);

    /// <summary>Independent desktop enrollment. Absence is a provisioning gate; the service
    /// document is never interpreted as a substitute for this value.</summary>
    public static InstalledUserWorkerBinding? ReadRegisteredUser() =>
        ReadRegisteredValue(UserBindingValueName, static bytes => InstalledUserWorkerBinding.Parse(bytes), allowMissingValue: true);

    /// <summary>One protected-key observation of the independent user enrollment and sticky
    /// transition locator. A missing user enrollment never hides a present locator.</summary>
    public static InstalledUserWorkerFenceObservation ReadRegisteredUserFence() =>
        ReadRegisteredUserFence(includeServiceWithoutLocator: false);

    /// <summary>Selected-root and unknown-target entries also inspect any independent
    /// service enrollment; an owner-user-only entry does not require one.</summary>
    public static InstalledUserWorkerFenceObservation ReadRegisteredUserFence(bool includeServiceWithoutLocator)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Installed Worker enrollment requires Windows.");
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(RegistryPath, writable: false);
        if (key is null) return new(null, null);
        ValidateProtection(key.Handle);
        var locatorBytes = ReadValue(key.Handle, RetainedFenceLocatorValueName, allowMissingValue: true);
        var userBytes = ReadValue(key.Handle, UserBindingValueName, allowMissingValue: true);
        var inspectService = locatorBytes is not null || includeServiceWithoutLocator;
        var serviceBytes = inspectService ? ReadValue(key.Handle, BindingValueName, allowMissingValue: true) : null;
        var observation = ParseFenceObservation(userBytes, locatorBytes, serviceBytes, includeServiceWithoutLocator);
        // Same-key rereads detect an observed replacement; they do not assert an atomic
        // registry transaction or make a missing locator a durable absence proof.
        if (!Equal(userBytes, ReadValue(key.Handle, UserBindingValueName, allowMissingValue: true)) ||
            !Equal(locatorBytes, ReadValue(key.Handle, RetainedFenceLocatorValueName, allowMissingValue: true)) ||
            (inspectService && !Equal(serviceBytes, ReadValue(key.Handle, BindingValueName, allowMissingValue: true))))
            throw new IOException("Installed Worker enrollment changed during admission.");
        ValidateProtection(key.Handle);
        return observation;
    }

    // This exact classifier is used by the protected-key reader and its byte-only
    // fixtures; no caller-supplied observation is accepted by the production gate.
    internal static InstalledUserWorkerFenceObservation ParseFenceObservation(byte[]? userBytes,
        byte[]? locatorBytes, byte[]? serviceBytes, bool includeServiceWithoutLocator)
    {
        var (user, requiredGeneration) = ParseOwnerUserRole(userBytes);
        var locator = locatorBytes is null ? null : RetainedGenerationFenceLocator.Parse(locatorBytes);
        InstalledWorkerBinding? service = null;
        if ((locatorBytes is not null || includeServiceWithoutLocator) && serviceBytes is not null)
            service = InstalledWorkerBinding.Parse(serviceBytes);
        return new(user, locator, service, requiredGeneration);
    }

    // The protected UserBindingJson value has one owner-user role. Select its exact
    // version parser before inspecting the notice. Each selected public parser rejects
    // deep duplicates and unknown fields; malformed or future documents never fall back.
    private static (InstalledUserWorkerBinding? User, InstalledUserWorkerGenerationCarrier? Required)
        ParseOwnerUserRole(byte[]? bytes)
    {
        if (bytes is null) return (null, null);
        if (bytes.Length is < 2 or > InstalledUserWorkerBinding.MaximumDocumentBytes)
            throw new InvalidDataException("Installed user Worker enrollment is empty or oversized.");
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Installed user Worker enrollment must be an object.");
            if (!root.TryGetProperty("version", out var version))
                throw new InvalidDataException("Installed user Worker enrollment has no exact version.");
            return version.GetRawText() switch
            {
                "1" => (InstalledUserWorkerBinding.Parse(bytes), null),
                "2" => (null, InstalledUserWorkerGenerationCarrier.Parse(bytes)),
                _ => throw new InvalidDataException("Installed user Worker enrollment version is unsupported.")
            };
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Installed user Worker enrollment is not a valid versioned document.",
                new FormatException(error.GetType().Name));
        }
    }

    private static bool Equal(byte[]? first, byte[]? second) =>
        first is null ? second is null : second is not null && first.AsSpan().SequenceEqual(second);

    internal static InstalledWorkerBinding? ReadOptionalRegisteredService() =>
        ReadRegisteredValue(BindingValueName, static bytes => InstalledWorkerBinding.Parse(bytes), allowMissingValue: true);

    private static T? ReadRegisteredValue<T>(string valueName, Func<byte[], T> parse, bool allowMissingValue) where T : class
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Installed Worker enrollment requires Windows.");
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(RegistryPath, writable: false);
        if (key is null) return null;
        ValidateProtection(key.Handle);
        var bytes = ReadValue(key.Handle, valueName, allowMissingValue);
        var result = bytes is null ? null : parse(bytes);
        ValidateProtection(key.Handle);
        return result;
    }

    private static byte[]? ReadValue(SafeRegistryHandle handle, string valueName, bool allowMissingValue)
    {
        uint size = 0;
        var status = RegQueryValueEx(handle, valueName, IntPtr.Zero, out var type, null, ref size);
        if (status == 2 && allowMissingValue) return null;
        if (status != 0) throw ReadError(status);
        if (type != RegSz || size is < 4 or > MaximumRegistryBytes || (size & 1) != 0)
            throw new InvalidDataException("Installed Worker enrollment must contain a bounded REG_SZ document.");
        var bytes = new byte[checked((int)size)];
        status = RegQueryValueEx(handle, valueName, IntPtr.Zero, out type, bytes, ref size);
        if (status != 0) throw ReadError(status);
        if (type != RegSz || size != bytes.Length || bytes[^1] != 0 || bytes[^2] != 0)
            throw new InvalidDataException("Installed Worker enrollment changed or has invalid string framing. Read it again before connecting.");
        try
        {
            var value = StrictUnicode.GetString(bytes, 0, bytes.Length - 2);
            if (value.Contains('\0')) throw new InvalidDataException("Installed Worker enrollment contains invalid string framing.");
            return StrictUtf8.GetBytes(value);
        }
        catch (DecoderFallbackException)
        {
            throw new InvalidDataException("Installed Worker enrollment contains invalid Unicode.");
        }
        catch (EncoderFallbackException)
        {
            throw new InvalidDataException("Installed Worker enrollment contains invalid Unicode.");
        }
    }

    [SupportedOSPlatform("windows")]
    private static void ValidateProtection(SafeRegistryHandle handle) =>
        MachineRegistryProtection.RequireProtectedEnrollmentKey(handle);

    // Safe inherited path registration and strict LocalTransport enrollment
    // share the reader, while retaining their distinct admission policies.
    [SupportedOSPlatform("windows")]
    internal static void RequireMachinePathProtection(SafeRegistryHandle handle) =>
        MachineRegistryProtection.RequireMachinePathKey(handle);

    private static IOException ReadError(int status) => new("Installed Worker enrollment is incomplete, unavailable or changed during reading.", new Win32Exception(status));

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "RegQueryValueExW")]
    private static extern int RegQueryValueEx(SafeRegistryHandle key, string name, IntPtr reserved, out uint type,
        [Out] byte[]? data, ref uint size);
}
