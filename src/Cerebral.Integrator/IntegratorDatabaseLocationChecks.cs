using System.IO;
using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;
using Cerebral.Core;
using Cerebral.Desktop;

namespace Cerebral.Integrator;

/// <summary>Deterministic handoff admission/protocol checks. No windows, processes, databases or saved files.</summary>
internal static class IntegratorDatabaseLocationChecks
{
    internal static int Run()
    {
        var checks = 0;
        void Check(bool valid, string label)
        {
            if (!valid) throw new InvalidOperationException(label);
            checks++;
        }
        void Refuse(Action action, string label)
        {
            try { action(); }
            catch (Exception error) when (error is InvalidDataException or ArgumentException or IOException)
            { checks++; return; }
            throw new InvalidOperationException(label);
        }
        // Construct path values only. These fixtures never create/read the selected directories.
        var scratch = Path.Combine(Path.GetTempPath(), "Cerebral.DatabaseLocationContract");
        var data = Path.Combine(scratch, "Data");
        var program = Path.Combine(scratch, "Program");
        var target = Path.Combine(scratch, "Diagnostic");
        var executable = Path.Combine(program, "Cerebral.Integrator.exe");
        var paths = DesktopInstancePaths.ForSource(data, program);
        var plan = new DatabaseLocationHandoff.Plan(1, 12345, 1, executable, data, target,
            DatabaseLocations.MissingSelection, 0, "fresh", true, false, program);
        DatabaseLocationHandoff.ValidatePlan(plan, executable, paths); checks++;
        DatabaseLocationHandoff.ValidatePlan(plan with { SelectionSha256 = new string('a', 64), Revision = 7 }, executable, paths); checks++;
        Refuse(() => DatabaseLocationHandoff.ValidatePlan(plan with { Version = 2 }, executable, paths), "Unknown plan version admitted.");
        Refuse(() => DatabaseLocationHandoff.ValidatePlan(plan with { ParentPid = 0 }, executable, paths), "Uncertain parent admitted.");
        Refuse(() => DatabaseLocationHandoff.ValidatePlan(plan with { ParentStartedUtcTicks = 0 }, executable, paths), "Missing parent generation admitted.");
        Refuse(() => DatabaseLocationHandoff.ValidatePlan(plan with { SourceLocal = false }, executable, paths), "Different desktop mode admitted.");
        Refuse(() => DatabaseLocationHandoff.ValidatePlan(plan with { Portable = true }, executable, paths), "Different portable binding admitted.");
        Refuse(() => DatabaseLocationHandoff.ValidatePlan(plan with { DataDirectory = target }, executable, paths), "Retargeted protected data root admitted.");
        Refuse(() => DatabaseLocationHandoff.ValidatePlan(plan with { InstallDirectory = target }, executable, paths), "Different installation admitted.");
        Refuse(() => DatabaseLocationHandoff.ValidatePlan(plan with { DesktopExecutable = Path.Combine(program, "other.exe") }, executable, paths), "Different parent image admitted.");
        Refuse(() => DatabaseLocationHandoff.ValidatePlan(plan with { SelectionSha256 = "MISSING" }, executable, paths), "Malformed CAS token admitted.");
        Refuse(() => DatabaseLocationHandoff.ValidatePlan(plan with { SelectionSha256 = new string('A', 64) }, executable, paths), "Noncanonical CAS token admitted.");
        Refuse(() => DatabaseLocationHandoff.ValidatePlan(plan with { Admission = "merge" }, executable, paths), "Unapproved admission admitted.");
        Refuse(() => DatabaseLocationHandoff.ValidatePlan(plan with { DatabaseDirectory = Path.Combine(data, "models", "bad") }, executable, paths), "Model directory admitted as database root.");
        Refuse(() => DatabaseLocationHandoff.ValidatePlan(plan with { Revision = -1 }, executable, paths), "Negative revision admitted.");
        Check(DatabaseLocationHandoff.RootArguments(plan).SequenceEqual(["--source-local", data]), "Explicit nondefault source root was lost.");
        Check(DatabaseLocationHandoff.RootArguments(plan with { SourceLocal = false }).Length == 0, "Normal reopen acquired unexpected action arguments.");
        Check(DatabaseLocationHandoff.RootArguments(plan with { SourceLocal = false, Portable = true }).SequenceEqual(["--portable-package"]), "Portable reopen lost its fixed selector.");
        var child = new ProcessStartInfo(executable) { UseShellExecute = false };
        DatabaseLocationHandoff.ApplyRootBindingToChild(child, plan);
        Check(child.Environment[DesktopInstancePaths.SourceDataEnvironmentVariable] == data &&
              child.Environment[DesktopInstancePaths.SourceProgramEnvironmentVariable] == program &&
              child.Environment[ConnectionStore.ProcessLocalDataEnvironmentVariable] == Path.Combine(data, "Desktop"),
            "Source reopen lost its exact data, program or connection root.");
        DatabaseLocationHandoff.ApplyRootBindingToChild(child, plan with { SourceLocal = false });
        Check(!child.Environment.ContainsKey(DesktopInstancePaths.SourceDataEnvironmentVariable) &&
              !child.Environment.ContainsKey(DesktopInstancePaths.SourceProgramEnvironmentVariable) &&
              !child.Environment.ContainsKey(ConnectionStore.ProcessLocalDataEnvironmentVariable), "Ordinary reopen inherited a stale source root.");
        using var owner = WindowsIdentity.GetCurrent();
        string Response(DatabaseLocationHandoff.Plan current, bool offline = true, string? root = null,
            long? revision = null, bool? readOnly = null, string? state = null, string? ownerId = null) =>
            JsonSerializer.Serialize(new
            {
                version = 1, ownerId = ownerId ?? owner.User!.Value, dataDirectory = current.DataDirectory,
                databaseDirectoryPath = root ?? current.DatabaseDirectory,
                revision = revision ?? current.Revision + 1, admission = current.Admission, offline,
                readOnlyAdmitted = readOnly ?? current.Admission == "existing",
                storageState = state ?? (current.Admission == "existing" ? "existing" : "fresh-empty")
            });
        DatabaseLocationHandoff.RequireSelectedResponse(Response(plan), plan); checks++;
        var existing = plan with { Admission = "existing" };
        DatabaseLocationHandoff.RequireSelectedResponse(Response(existing), existing); checks++;
        Refuse(() => DatabaseLocationHandoff.RequireSelectedResponse(Response(plan, offline: false), plan), "Online result admitted.");
        Refuse(() => DatabaseLocationHandoff.RequireSelectedResponse(Response(plan, root: data), plan), "Wrong root result admitted.");
        Refuse(() => DatabaseLocationHandoff.RequireSelectedResponse(Response(plan, revision: 4), plan), "Unexpected revision admitted.");
        Refuse(() => DatabaseLocationHandoff.RequireSelectedResponse(Response(plan, readOnly: true), plan), "Fresh result misrepresented as existing admission.");
        Refuse(() => DatabaseLocationHandoff.RequireSelectedResponse(Response(existing, readOnly: false), existing), "Existing result without read-only admission accepted.");
        Refuse(() => DatabaseLocationHandoff.RequireSelectedResponse(Response(existing, state: "fresh-empty"), existing), "Wrong storage state admitted.");
        Refuse(() => DatabaseLocationHandoff.RequireSelectedResponse(Response(plan, ownerId: "different-owner"), plan), "Different data owner admitted.");
        string? Read(string input) => DatabaseLocationHandoff.ReadLineBoundedAsync(new StringReader(input), CancellationToken.None).GetAwaiter().GetResult();
        Check(Read("READY\r\n") == "READY", "CRLF protocol line was not recognized.");
        Check(Read("CLOSED\n") == "CLOSED", "Close acknowledgment was not recognized.");
        Check(Read("") is null, "Parent EOF was not cancellation.");
        Refuse(() => Read("CLOSED"), "Unterminated acknowledgment admitted.");
        Refuse(() => Read(new string('x', 16 * 1024 + 1) + "\n"), "Oversized protocol message admitted.");
        Console.WriteLine($"Database location handoff: {checks} deterministic plan, result and bounded protocol checks passed; no process, window, database or installed-state operation.");
        return 0;
    }
}
