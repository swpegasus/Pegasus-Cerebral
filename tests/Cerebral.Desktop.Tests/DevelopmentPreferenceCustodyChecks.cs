using System.IO;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Cryptography;
using Cerebral.Core;

namespace Cerebral.Desktop.Tests;

// Only pure ACL decisions and owned scratch paths: never initialize the global
// DevelopmentMode policy or read/write the signed-in user's saved preference.
internal static class DevelopmentPreferenceCustodyChecks
{
    public static int Run()
    {
        var checks = 0;
        void Check(bool value, string message)
        {
            if (!value) throw new InvalidOperationException(message);
            checks++;
        }
        var flags = BindingFlags.NonPublic | BindingFlags.Static;
        MethodInfo Method(string name) => typeof(DevelopmentMode).GetMethod(name, flags)
            ?? throw new InvalidOperationException("Development preference fixture seam is unavailable: " + name);
        var rule = Method("DirectoryRuleSafe");
        var owner = Method("DirectoryOwnerSafe");
        var retain = Method("RetainPreferenceDirectory");
        var read = Method("ReadPreferenceFile");
        const string selectedOwner = "S-1-5-21-1-2-3-1001";
        const string foreign = "S-1-5-21-1-2-3-1002";
        const string trustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
        bool Safe(string trustee, FileSystemRights rights, bool inheritOnly, bool nearest) =>
            (bool)rule.Invoke(null, [trustee, rights, inheritOnly, nearest, selectedOwner])!;
        foreach (var principal in new[] { selectedOwner, "S-1-5-18", "S-1-5-32-544", trustedInstaller })
        {
            Check((bool)owner.Invoke(null, [principal, selectedOwner])!, "A trusted directory owner was refused.");
            Check(Safe(principal, FileSystemRights.FullControl, false, true), "A trusted directory writer was refused.");
        }
        Check(!(bool)owner.Invoke(null, [foreign, selectedOwner])!, "A foreign directory owner was trusted.");
        Check(!(bool)owner.Invoke(null, [null, selectedOwner])!, "A missing directory owner was trusted.");
        foreach (var right in new[] { FileSystemRights.Delete, FileSystemRights.DeleteSubdirectoriesAndFiles,
            FileSystemRights.ChangePermissions, FileSystemRights.TakeOwnership })
        {
            Check(!Safe(foreign, right, false, true), "A foreign preference-directory replacement right was admitted.");
            Check(!Safe(foreign, right, false, false), "A foreign ancestor replacement right was admitted.");
        }
        Check(!Safe(foreign, FileSystemRights.Write, false, true), "A foreign nearest-directory writer was admitted.");
        Check(!Safe(foreign, FileSystemRights.Write, true, true), "An inheritable foreign creation policy was admitted.");
        Check(Safe(foreign, FileSystemRights.Write, false, false), "Ancestor creation rights were confused with replacement rights.");
        Check(Safe(foreign, FileSystemRights.ReadAndExecute, false, true), "Read-only directory access was refused.");
        Check(Safe("S-1-3-0", FileSystemRights.FullControl, true, true), "Inherit-only creator-owner policy was refused.");
        Check(!Safe("S-1-3-0", FileSystemRights.FullControl, false, true), "An effective creator-owner replacement rule was admitted.");

        // Windows is the product custody contract. Other platforms still run
        // the pure policy checks, without claiming native no-delete evidence.
        if (!OperatingSystem.IsWindows()) return checks;
        // Temp may intentionally admit other local execution accounts. Inherit
        // the ordinary user's LocalApplicationData policy without changing any
        // ACL; a foreign writer here must still fail the production admission.
        var scratchParent = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var scratch = Path.Combine(scratchParent, "cerebral-dev-custody-" + Guid.NewGuid().ToString("N"));
        var directory = Path.Combine(scratch, "Preference");
        var moved = Path.Combine(scratch, "Moved preference");
        var path = Path.Combine(directory, "preference.v1.json");
        Directory.CreateDirectory(directory);
        DevelopmentModePreference Read(string file) => (DevelopmentModePreference)read.Invoke(null, [file])!;
        try
        {
            var absent = Read(path);
            Check(!absent.Enabled && absent.Issue is null && absent.Sha256 == "missing",
                "An absent scratch preference was not the disabled missing state.");
            var bytes = System.Text.Encoding.UTF8.GetBytes("{\"version\":1,\"enabled\":true,\"failureBehavior\":\"prompt\"}");
            File.WriteAllBytes(path, bytes);
            var saved = Read(path);
            Check(saved.Enabled && saved.Issue is null && saved.Sha256 == Convert.ToHexStringLower(SHA256.HashData(bytes)),
                "An owned scratch preference did not pass the bounded reader.");
            using ((IDisposable)retain.Invoke(null, [directory])!)
            {
                var refused = false;
                try { Directory.Move(directory, moved); }
                catch (IOException) { refused = true; }
                catch (UnauthorizedAccessException) { refused = true; }
                Check(refused && Directory.Exists(directory) && !Directory.Exists(moved),
                    "Retained preference-directory custody allowed rename/replacement.");
                Check(Read(path) == saved, "Nested read custody changed the admitted preference.");
            }
            Directory.Move(directory, moved);
            Check(!Directory.Exists(directory) && File.Exists(Path.Combine(moved, "preference.v1.json")),
                "Preference-directory custody was not released deterministically.");
            Directory.Move(moved, directory);
            File.WriteAllText(path, "{\"version\":1,\"enabled\":true,\"enabled\":true,\"failureBehavior\":\"prompt\"}");
            var duplicate = Read(path);
            Check(!duplicate.Enabled && duplicate.Issue == "development_preferences_unavailable",
                "Malformed scratch preference enabled development mode.");
            File.WriteAllText(path, new string('x', 4097));
            Check(!Read(path).Enabled && Read(path).Issue == "development_preferences_unavailable",
                "An oversized scratch preference enabled development mode.");
            File.Delete(path);
            Directory.CreateDirectory(path);
            Check(!Read(path).Enabled && Read(path).Issue == "development_preferences_unavailable",
                "A directory at the preference-file path was treated as missing.");
            return checks;
        }
        finally
        {
            var selectedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(scratchParent)) + Path.DirectorySeparatorChar;
            if (Path.GetFullPath(scratch).StartsWith(selectedRoot, StringComparison.OrdinalIgnoreCase))
                Directory.Delete(scratch, true);
        }
    }
}
