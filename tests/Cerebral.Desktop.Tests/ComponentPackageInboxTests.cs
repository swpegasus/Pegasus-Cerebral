using System.IO;
using System.Text;
using Cerebral.Core;

namespace Cerebral.Desktop.Tests;

internal static class ComponentPackageInboxTests
{
    internal static int Run()
    {
        var checks = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            checks++;
        }
        void Refuse(Action action, string message)
        {
            try { action(); }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or InvalidDataException)
            { checks++; return; }
            throw new InvalidOperationException(message);
        }
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "Cerebral-Component-Inbox-" + Guid.NewGuid().ToString("N")));
        var inbox = Path.Combine(root, "Plugins");
        Directory.CreateDirectory(root);
        Exception? primaryFailure = null;
        try
        {
            Check(ComponentPackageInbox.Scan(inbox).Count == 0, "A missing optional inbox must be empty.");
            Check(!Directory.Exists(inbox), "Discovery created a missing inbox.");
            Directory.CreateDirectory(inbox);
            Check(ComponentPackageInbox.Scan(inbox).Count == 0, "An empty inbox is valid.");
            var installed = Path.Combine(root, "installed-component.txt");
            File.WriteAllText(installed, "old installed data");
            var desktop = Path.Combine(inbox, "any-publisher-name.CerebralPlugin");
            var paired = Path.Combine(inbox, "unrelated-name.CerebralFeature");
            // These are intentionally NOT admitted packages. A folder row conveys only
            // a candidate path; selected package preparation owns archive validation.
            File.WriteAllText(desktop, "untrusted desktop candidate");
            File.WriteAllText(paired, "untrusted paired candidate");
            File.WriteAllText(Path.Combine(inbox, "notes.txt"), "ignored");
            Directory.CreateDirectory(Path.Combine(inbox, "nested"));
            File.WriteAllText(Path.Combine(inbox, "nested", "hidden.CerebralPlugin"), "not recursive");
            var rows = ComponentPackageInbox.Scan(inbox);
            Check(rows.Count == 2, "Only immediate supported package candidates should be listed.");
            Check(rows.Any(row => row.CanonicalPath == desktop && row.ExtensionKind == "CerebralPlugin"), "Desktop package not discovered.");
            Check(rows.Any(row => row.CanonicalPath == paired && row.ExtensionKind == "CerebralFeature"), "Feature package not discovered.");
            Check(rows.All(row => row.Length > 0 && row.InspectionError is null), "Readable candidate facts are incorrect.");
            Check(File.ReadAllText(installed) == "old installed data", "Discovery changed installed data.");
            File.AppendAllText(desktop, " newer bytes without installer rebuild");
            Check(ComponentPackageInbox.Scan(inbox).Single(row => row.CanonicalPath == desktop).Length > rows.Single(row => row.CanonicalPath == desktop).Length,
                "Refresh did not discover replaced component bytes.");
            File.Move(desktop, Path.Combine(root, "saved.CerebralPlugin"));
            Check(ComponentPackageInbox.Scan(inbox).Count == 1, "Removed inbox archive remained listed.");
            Check(File.ReadAllText(installed) == "old installed data", "Removing an archive changed installed data.");
            File.WriteAllBytes(Path.Combine(inbox, "empty.CerebralPlugin"), []);
            Directory.CreateDirectory(Path.Combine(inbox, "directory.CerebralFeature"));
            rows = ComponentPackageInbox.Scan(inbox);
            Check(rows.Count == 3 && rows.Count(row => row.InspectionError is not null) == 2,
                "Empty or directory-shaped candidates must be visibly unavailable.");
            Refuse(() => ComponentPackageInbox.Scan(installed), "A file was accepted as an inbox.");
            Refuse(() => ComponentPackageInbox.Scan("relative"), "A relative inbox was accepted.");
            if (OperatingSystem.IsWindows())
            {
                Refuse(() => ComponentPackageInbox.ValidateDirectory("//server/share/Plugins"), "Forward-slash UNC input was accepted.");
                Refuse(() => ComponentPackageInbox.ValidateDirectory("//?/C:/Plugins"), "Forward-slash device input was accepted.");
            }
            Refuse(() => ComponentPackageInbox.Scan(Path.GetPathRoot(root)!), "A drive root was accepted as an inbox.");
            Refuse(() => ComponentPackageInbox.Scan(Path.Combine(inbox, "..", "Plugins")), "Traversal was accepted.");
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try { ComponentPackageInbox.Scan(inbox, cancelled.Token); throw new InvalidOperationException("Cancellation was ignored."); }
            catch (OperationCanceledException) { checks++; }

            var marker = "[Cerebral]\nProduct=PegasusCerebral\nPortable=0\n[Setup]\nComponentsPendingOwnerConfiguration=1\nComponentPackageSource=" + inbox + "\n";
            byte[] Bytes(string value) => Encoding.UTF8.GetBytes(value);
            Check(ComponentPackageInbox.ParseInstallerSource(Bytes(marker)) == inbox, "The installed advisory source was lost.");
            Check(ComponentPackageInbox.ParseInstallerSource(Bytes("[Cerebral]\nProduct=PegasusCerebral\nPortable=0\n")) is null,
                "A marker with no pending component request should be ignored.");
            Check(ComponentPackageInbox.ParseInstallerSource(Bytes(marker.Replace("Configuration=1", "Configuration=0"))) is null,
                "A cleared hint should not offer components.");
            Refuse(() => ComponentPackageInbox.ParseInstallerSource(Bytes(marker.Replace("Portable=0", "Portable=1"))), "A portable marker started ordinary installed setup.");
            Refuse(() => ComponentPackageInbox.ParseInstallerSource(Bytes(marker.Replace("Product=PegasusCerebral", "Product=Other"))), "A foreign marker was accepted.");
            Refuse(() => ComponentPackageInbox.ParseInstallerSource(Bytes(marker + "componentpackagesource=" + inbox + "\n")), "Duplicate case-alias hint fields were accepted.");
            Refuse(() => ComponentPackageInbox.ParseInstallerSource(Bytes(marker.Replace("Configuration=1", "Configuration=yes"))), "An unsupported pending flag was accepted.");
            Refuse(() => ComponentPackageInbox.ParseInstallerSource(new byte[65_537]), "An oversized marker was accepted.");
            var unicode = new UnicodeEncoding(false, true, true);
            var encoded = unicode.GetPreamble().Concat(unicode.GetBytes(marker)).ToArray();
            Check(ComponentPackageInbox.ParseInstallerSource(encoded) == inbox, "The installer's Unicode marker was not read.");
            File.WriteAllBytes(Path.Combine(root, "installation.ini"), encoded);
            Check(ComponentPackageInbox.ReadInstallerSource(root) == inbox, "The held bounded marker read failed.");
            var crowded = Path.Combine(root, "crowded");
            Directory.CreateDirectory(crowded);
            for (var i = 0; i <= ComponentPackageInbox.MaximumCandidates; i++)
                File.WriteAllText(Path.Combine(crowded, i + ".CerebralPlugin"), "candidate");
            Refuse(() => ComponentPackageInbox.Scan(crowded), "Discovery silently truncated excessive candidates.");
            Check(File.ReadAllText(installed) == "old installed data", "Refusal changed installed data.");
        }
        catch (Exception failure) { primaryFailure = failure; throw; }
        finally
        {
            try
            {
                // This exact newly-created scratch child is the only recursive cleanup target.
                var parent = Path.GetFullPath(Path.GetTempPath());
                if (Path.GetDirectoryName(root) != Path.TrimEndingDirectorySeparator(parent) ||
                    !Path.GetFileName(root).StartsWith("Cerebral-Component-Inbox-", StringComparison.Ordinal))
                    throw new InvalidOperationException("The fixture cleanup target escaped its owned scratch root.");
                ScopedFilePolicy.RejectLinks(root);
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
            catch (Exception cleanup) when (primaryFailure is not null)
            {
                throw new AggregateException("The component inbox fixture failed and cleanup also failed.", primaryFailure, cleanup);
            }
        }
        return checks;
    }
}
