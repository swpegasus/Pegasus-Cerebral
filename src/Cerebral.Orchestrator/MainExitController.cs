using System.Windows.Forms;

namespace Cerebral.Orchestrator;

internal enum MainExitPhase
{
    ChoiceReady, GracePending, GraceExpired, GraceFailed, KeepOpen, CleanClosing, CleanClosed,
    ForceOwned, ForceOwnedFailed, ForceMainOnly, ForceMainOnlyFailed
}

// The deadline is monotonic and arbitrates against a late successful cleanup. It does not
// cancel a native callback, a Worker request, or any task already dispatched by Main.
internal sealed class MainExitDecision(TimeProvider? clock = null)
{
    internal static readonly TimeSpan GraceBudget = TimeSpan.FromSeconds(15);
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly object gate = new();
    private long started;
    private bool graceStarted;
    private bool failureNoticeDismissed;
    private MainExitPhase phase = MainExitPhase.ChoiceReady;

    internal MainExitPhase Phase { get { lock (gate) return phase; } }

    internal bool BeginGrace()
    {
        lock (gate)
        {
            if (graceStarted || phase is not (MainExitPhase.ChoiceReady or MainExitPhase.KeepOpen)) return false;
            started = time.GetTimestamp();
            graceStarted = true;
            phase = MainExitPhase.GracePending;
            return true;
        }
    }

    internal bool Expire()
    {
        lock (gate)
        {
            if (!graceStarted || phase is not (MainExitPhase.GracePending or MainExitPhase.CleanClosing) ||
                time.GetElapsedTime(started) < GraceBudget) return false;
            phase = MainExitPhase.GraceExpired;
            return true;
        }
    }

    internal bool TryGraceSucceeded()
    {
        lock (gate)
        {
            if (phase != MainExitPhase.GracePending) return false;
            if (time.GetElapsedTime(started) >= GraceBudget)
            { phase = MainExitPhase.GraceExpired; return false; }
            phase = MainExitPhase.CleanClosing;
            return true;
        }
    }

    internal void GraceFailed()
    {
        lock (gate)
            if (phase is MainExitPhase.GracePending or MainExitPhase.GraceExpired)
                phase = MainExitPhase.GraceFailed;
    }

    internal bool TryKeepOpen()
    {
        lock (gate)
        {
            if (phase is not (MainExitPhase.ChoiceReady or MainExitPhase.GracePending or MainExitPhase.GraceExpired or
                MainExitPhase.GraceFailed or MainExitPhase.ForceOwnedFailed)) return false;
            phase = MainExitPhase.KeepOpen;
            return true;
        }
    }

    internal bool TryForceOwned(bool capturedTargetReady)
    {
        lock (gate)
        {
            if (!capturedTargetReady || phase is not (MainExitPhase.ChoiceReady or MainExitPhase.GracePending or MainExitPhase.GraceExpired or
                MainExitPhase.GraceFailed or MainExitPhase.KeepOpen or MainExitPhase.CleanClosing)) return false;
            phase = MainExitPhase.ForceOwned;
            return true;
        }
    }

    internal void ForceOwnedFailed(bool mainTerminationAttempted = false)
    {
        lock (gate)
            if (phase == MainExitPhase.ForceOwned)
                phase = mainTerminationAttempted ? MainExitPhase.ForceMainOnlyFailed : MainExitPhase.ForceOwnedFailed;
    }

    internal bool TryForceMainOnly()
    {
        lock (gate)
        {
            if (phase is not (MainExitPhase.ChoiceReady or MainExitPhase.GracePending or MainExitPhase.GraceExpired or
                MainExitPhase.GraceFailed or MainExitPhase.KeepOpen or MainExitPhase.CleanClosing or
                MainExitPhase.ForceOwnedFailed)) return false;
            phase = MainExitPhase.ForceMainOnly;
            return true;
        }
    }

    internal void ForceMainOnlyFailed()
    {
        lock (gate)
            if (phase == MainExitPhase.ForceMainOnly) phase = MainExitPhase.ForceMainOnlyFailed;
    }

    // Dismisses only the independent notice. The failed effect and dirty state stay latched.
    internal bool TryDismissFailedTermination()
    {
        lock (gate)
        {
            if (phase != MainExitPhase.ForceMainOnlyFailed || failureNoticeDismissed) return false;
            failureNoticeDismissed = true;
            return true;
        }
    }

    internal void CleanCloseRefused()
    {
        lock (gate)
            if (phase == MainExitPhase.CleanClosing) phase = MainExitPhase.GraceFailed;
    }

    internal bool ConfirmCleanClosed()
    {
        lock (gate)
        {
            if (phase != MainExitPhase.CleanClosing) return false;
            if (time.GetElapsedTime(started) >= GraceBudget)
            { phase = MainExitPhase.GraceExpired; return false; }
            phase = MainExitPhase.CleanClosed;
            return true;
        }
    }
}

// This form has its own STA message pump. Main's dispatcher may be synchronously stuck in a
// native plugin Dispose; a WPF dialog or the existing tray menu would then be unusable.
internal sealed class MainExitController : IDisposable
{
    private readonly MainExitDecision decision;
    private readonly Func<Task> forceOwned;
    private readonly Action forceMainOnly;
    private readonly Func<bool> mainTerminationAttempted;
    private readonly Action keepOpen;
    private readonly Thread thread;
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Form? form;
    private Label? message;
    private Button? ownedButton;
    private Button? mainOnlyButton;
    private Button? keepButton;
    private int ownedReady;
    private int disposed;

    internal MainExitDecision Decision => decision;
    internal Task Ready => ready.Task;

    internal MainExitController(MainExitDecision decision, Func<Task> forceOwned,
        Action forceMainOnly, Func<bool> mainTerminationAttempted, Action keepOpen)
    {
        this.decision = decision;
        this.forceOwned = forceOwned;
        this.forceMainOnly = forceMainOnly;
        this.mainTerminationAttempted = mainTerminationAttempted;
        this.keepOpen = keepOpen;
        thread = new Thread(Run) { IsBackground = true, Name = "Cerebral Main exit control" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    internal void SetOwnedReady() { Interlocked.Exchange(ref ownedReady, 1); Update(); }
    internal void ReportGraceFailure() => Update();
    internal void ReportGraceComplete() => Post(() => form?.Close());
    internal void BringForward() => Post(() => { form?.Show(); form?.Activate(); });

    private void Run()
    {
        try { RunForm(); }
        catch (Exception error) { ready.TrySetException(error); }
    }

    private void RunForm()
    {
        using var window = new Form
        {
            Text = "Exit Pegasus Cerebral", Width = 650, Height = 235,
            StartPosition = FormStartPosition.CenterScreen, ShowInTaskbar = true,
            FormBorderStyle = FormBorderStyle.FixedDialog, ControlBox = false, TopMost = true
        };
        var note = new Label { Left = 18, Top = 18, Width = 604, Height = 78,
            Text = "Cerebral is finishing its saved work and owned Worker shutdown. Force quit remains available if cleanup stalls. Unfinished outcomes will remain unconfirmed." };
        var keep = new Button { Left = 18, Top = 115, Width = 138, Height = 34, Text = "Keep open" };
        var owned = new Button { Left = 165, Top = 115, Width = 240, Height = 34,
            Text = "Force quit Cerebral + Worker", Enabled = false };
        var main = new Button { Left = 414, Top = 115, Width = 190, Height = 34,
            Text = "Quit Main only…" };
        var timer = new System.Windows.Forms.Timer { Interval = 250 };
        window.Controls.AddRange([note, keep, owned, main]);
        form = window; message = note; keepButton = keep; ownedButton = owned; mainOnlyButton = main;
        keep.Click += (_, _) =>
        {
            if (decision.TryDismissFailedTermination()) { window.Close(); return; }
            if (decision.TryKeepOpen()) { keepOpen(); RefreshControls(); }
        };
        owned.Click += async (_, _) =>
        {
            if (MessageBox.Show(window,
                "Force quit targets the exact selected Cerebral Worker, then this desktop. Child cleanup, unsaved drafts and unfinished work may remain uncertain; recovery stays dirty. Continue?",
                "Force quit Cerebral and selected Worker", MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning) != DialogResult.Yes) return;
            if (!decision.TryForceOwned(Volatile.Read(ref ownedReady) == 1)) return;
            RefreshControls();
            try
            {
                await forceOwned();
                // A successful native self-termination never returns here. No second force is sent.
                decision.ForceOwnedFailed(mainTerminationAttempted());
            }
            catch (Exception) { decision.ForceOwnedFailed(mainTerminationAttempted()); }
            RefreshControls();
        };
        main.Click += (_, _) =>
        {
            if (MessageBox.Show(window,
                "Only this Cerebral desktop will stop. The selected Worker, its model processes, unsaved drafts and unfinished work may remain. The next launch will report an unclean exit. Continue?",
                "Quit Main only", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            if (!decision.TryForceMainOnly()) return;
            RefreshControls();
            try { forceMainOnly(); }
            catch (Exception) { decision.ForceMainOnlyFailed(); RefreshControls(); }
        };
        timer.Tick += (_, _) => { decision.Expire(); RefreshControls(); };
        window.Shown += (_, _) => { timer.Start(); RefreshControls(); ready.TrySetResult(); };
        window.FormClosed += (_, _) => { timer.Stop(); ready.TrySetCanceled(); };
        if (Volatile.Read(ref disposed) == 0) Application.Run(window);
        else ready.TrySetCanceled();
        timer.Dispose();
        form = null; message = null; keepButton = null; ownedButton = null; mainOnlyButton = null;
    }

    private void RefreshControls()
    {
        if (message is null) return;
        var phase = decision.Phase;
        message.Text = phase switch
        {
            MainExitPhase.GraceExpired => "Graceful exit exceeded its 15 second budget. The original cleanup may still be running. Force quit is available; no work will be replayed.",
            MainExitPhase.GraceFailed => "Graceful exit failed. Main remains open and its recovery marker is dirty. You can keep it open or explicitly force quit.",
            MainExitPhase.KeepOpen => "Main remains open. The original cleanup may still be pending; choosing Keep open did not cancel it. Force quit remains available.",
            MainExitPhase.ForceOwnedFailed => "The exact Worker force outcome was not confirmed. Quit Main only if you accept that Worker and model state may remain unknown.",
            MainExitPhase.ForceOwned => "The selected Worker force attempt is in progress. Its original exit has not yet been confirmed.",
            MainExitPhase.ForceMainOnlyFailed => "The native Main termination attempt was not confirmed. Dismiss closes only this notice; Main and its recovery state remain. Use Task Manager to inspect this exact process. No second termination was sent.",
            MainExitPhase.ChoiceReady => "Graceful exit has not started. Use Exit in the tray to start it, or choose an explicit force option. Unfinished work remains unconfirmed.",
            MainExitPhase.CleanClosing => "Graceful cleanup completed. Main is closing; Force quit remains available if its close callback stalls.",
            _ => "Cerebral is finishing its saved work and owned Worker shutdown. Force quit remains available if cleanup stalls. Unfinished outcomes will remain unconfirmed."
        };
        keepButton!.Text = phase == MainExitPhase.ForceMainOnlyFailed ? "Dismiss" : "Keep open";
        keepButton.Enabled = phase is MainExitPhase.ChoiceReady or MainExitPhase.GracePending or MainExitPhase.GraceExpired or
            MainExitPhase.GraceFailed or MainExitPhase.ForceOwnedFailed or MainExitPhase.ForceMainOnlyFailed;
        ownedButton!.Enabled = Volatile.Read(ref ownedReady) == 1 && phase is
            MainExitPhase.ChoiceReady or MainExitPhase.GracePending or MainExitPhase.GraceExpired or MainExitPhase.GraceFailed or
            MainExitPhase.KeepOpen or MainExitPhase.CleanClosing;
        mainOnlyButton!.Enabled = phase is MainExitPhase.ChoiceReady or MainExitPhase.GracePending or MainExitPhase.GraceExpired or
            MainExitPhase.GraceFailed or MainExitPhase.KeepOpen or MainExitPhase.CleanClosing or
            MainExitPhase.ForceOwnedFailed;
    }

    private void Update() => Post(RefreshControls);
    private void Post(Action action)
    {
        var current = Volatile.Read(ref form);
        if (Volatile.Read(ref disposed) != 0 || current is not { IsHandleCreated: true, IsDisposed: false }) return;
        try { current.BeginInvoke(action); }
        catch (InvalidOperationException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        var current = Volatile.Read(ref form);
        if (current is not { IsHandleCreated: true, IsDisposed: false }) return;
        try { current.BeginInvoke(new Action(current.Close)); }
        catch (InvalidOperationException) { }
    }
}
