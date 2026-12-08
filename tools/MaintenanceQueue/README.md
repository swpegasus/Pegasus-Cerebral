# Cerebral maintenance queue

This is a human-started, project-local administrator session. It installs no service,
scheduled task, startup entry or product payload. Launch the **Cerebral Maintenance
Queue (Administrator)** desktop shortcut and handle Windows UAC yourself. Keep its
monitor window open. Each submitted script runs as an independent hidden PowerShell
child process and inherits the monitor's administrator token. Closing the monitor
stops intake; it does not kill independent jobs.

The monitor checks its actual Windows token before initialization, prints
`Elevation verified` on success, and refuses intake with a Run as administrator
instruction otherwise. `Start-MaintenanceQueue.ps1 -CheckElevation` reports the
current token without starting a queue. The shortcut already requests UAC elevation.

While it is running, **scripts submitted by the configured Windows user are trusted
to run as administrator**. This is deliberately a general maintenance queue, not a
sandbox or a per-job consent mechanism. Other processes running as that same user
can also submit. Stop intake when maintenance is finished. The agent must continue
to obtain any separate product, data, credential or deployment authorization.

Source: `C:\CodexProjects\Pegasus Cerebral\tools\MaintenanceQueue`.
Runtime: `C:\CodexProjects\Pegasus Cerebral\MaintenanceQueue`.
The first administrator launch creates the runtime with administrator/System-owned
custody and read-only results, granting the configured user write access to incoming
only. It refuses an existing runtime root owned by an ordinary user. Do not precreate
the production runtime. The repository and its parent remain trusted user-owned paths;
this queue does not claim isolation from the submitting user.

## Submit and collect

Use PowerShell 7 from an ordinary session:

```powershell
& 'C:\CodexProjects\Pegasus Cerebral\tools\MaintenanceQueue\Submit-Job.ps1' `
    -Script 'C:\CodexProjects\Pegasus Cerebral\my-approved-job.ps1' `
    -Resources 'installed-cerebral'
```

After the first administrator initialization, submissions also work while the monitor
is closed. They remain pending until its next launch. Once running, the monitor
processes submissions automatically without asking the human to launch each job.
An elevated process must actually be running for execution; no unattended elevation,
service or scheduled startup is installed.

The helper copies the script and its argument array into a complete package, then
atomically renames it to `incoming\<id>.ready`. Uploads and loose scripts are never
executed, avoiding partially copied code. Do not manually reuse a job ID. Only the
script is sealed; it must use absolute paths for any separately trusted dependencies.
The monitor gives newly observed packages 750 ms to settle. Incomplete packages and
Windows sharing/lock/access failures remain pending with increasing retry delays, capped
at eight seconds between attempts. It displays waiting/retry status. This only retries
input admission before execution, never an accepted or uncertain process launch.
Persistent permission failures stay visibly pending; the monitor does not change
permissions or call them successful. Locked claim-directory moves use the same
never-accepted recovery path after access becomes available.
The monitor seals and verifies the script digest before execution. It never uses
`-Command`, `Invoke-Expression`, execution-policy bypass, or a shell command string.

Up to four independent jobs run concurrently. Jobs sharing any `-Resources` name wait
for one another. Use `installed-cerebral` for every Cerebral service/update job.
Each job must await its own writers and child work before exiting; these locks track
the submitted process, not arbitrary detached descendants or product work.

`running\<id>` holds the accepted script, request, native PID/start, supervisor
identity, stdout and stderr. After actual process exit, `outgoing\<id>` contains
`receipt.json`, `stdout.txt` and `stderr.txt`, with exit code and output SHA-256.
The monitor also shows live stdout/stderr, job starts and completion in its single
console window. Small writes are flushed for observation before process exit.
An exit code of zero proves process completion only; product success requires the
job's own evidence. An uncertain supervisor/launch remains in `running`, retaining
its resource lock, and is never retried or automatically deleted.

```powershell
& 'C:\CodexProjects\Pegasus Cerebral\tools\MaintenanceQueue\Get-Receipt.ps1' -Id '<id>'
& 'C:\CodexProjects\Pegasus Cerebral\tools\MaintenanceQueue\Collect-Receipt.ps1' `
    -Id '<id>' -Destination 'C:\CodexProjects\Pegasus Cerebral\build\my-collected-result' `
    -RemoveFromQueue
```

Collection verifies copied output hashes before requesting deletion. Only that exact
terminal result is removed by the elevated monitor. Rejected packages, accepted-ID
markers, interrupted jobs and startup archives are retained for diagnosis.
For a result archived during restart, pass `-ArchiveSession '<session-id>'` to
`Get-Receipt.ps1` or `Collect-Receipt.ps1`; collection of archived evidence does not
automatically delete it.
Scripts must emit minimal nonsecret output: stdout/stderr are preserved locally, not
filtered or uploaded. Avoid raw settings, credentials, tokens and unrelated private data.
Output is streamed to disk; jobs must bound their output and disk usage themselves.

## Startup and stopping

Startup gives the session a new ID and retains complete never-accepted incoming jobs
for processing. It moves old outgoing results and incomplete uploads/control files
into `archive\<new-session>` without deleting uncollected results. Accepted IDs are
durably fenced against replay. Existing running jobs are preserved. A single host
lock prevents two monitors; previous supervisor processes may finish independently.
An interrupted claim is returned to pending only after successful inventory proves
its ID has neither an accepted marker nor a running/outgoing publication. Accepted
or published claims remain excluded from recovery and replay.
Old uncertain jobs require an explicit disposition, never an automatic replay.

Run `Stop-Intake.ps1` to stop accepting jobs without killing them. Restart only after
checking interrupted/running work. No routine installation/update is executed merely
by launching this monitor. The first intended Cerebral job is a read-only diagnosis
of the refused Programming update, after review and an actual administrator-host check.

## PAO

The installed CLI is available as `pao.exe` through inherited PATH. Scripts may invoke
fixed typed CLI operations with separate arguments, for example `pao help pwsh`.
Direct child executables inherit elevation. PAO calls dispatched to its resident host
use that host's execution context and still obey PAO's independent root authorization;
an elevated CLI does not manufacture a PAO root code. No root code is stored by this queue.

## Verification

`Test-Queue.ps1` uses a distinct new disposable fixture and real ordinary-user hidden
PowerShell payloads. This is not administrator, protected ACL, UAC, service transition,
installed plugin or end-to-end product acceptance. The production launcher requires
an actual administrator token; the agent does not launch it or automate UAC.
