using Cerebral.Desktop;

namespace Cerebral.Orchestrator;

public sealed partial class OrchestratorWindow
{
    internal event EventHandler? FullExitRequested;

    private void RequestFullExit() => FullExitRequested?.Invoke(this, EventArgs.Empty);

    internal bool SemanticFullExitAvailable => FullExitRequested is not null && !Dispatcher.HasShutdownStarted;

    internal void RequestSemanticFullExit()
    {
        Dispatcher.VerifyAccess();
        if (!SemanticFullExitAvailable)
            throw new InvalidOperationException("Main's ordinary Exit handler is not ready. Use the tray Exit after startup finishes.");
        RequestFullExit();
    }

    internal SelectedLocalWorkerExitTarget? SnapshotSelectedWorkerForExit()
    {
        Dispatcher.VerifyAccess();
        return SelectedInstalledUserWorkerExitTarget;
    }

    internal bool UsesInstalledUserWorkerForExit => ServiceConnection.Transport == "installed-user-pipe";

    internal async Task PrepareForFullExitAsync(Task<LocalWorkerExitSession>? selectedWorker, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Required content is saved before asking its Worker to stop. The tray freezes editing
        // for this preparation, so a later keystroke cannot invalidate the acknowledged save.
        if (CurrentConversationId is { } id) RememberComposerDraft(id, prompt.Text, flush: false);
        composerDraftTimer.Stop();
        if (!FlushComposerDrafts())
            throw new InvalidOperationException("Your draft could not be saved. Cerebral stayed open with your text.");
        if (mainLayoutOwner is { IsCurrent: true } owner && mainLayoutSession is { Supported: true, Blocked: false, Dirty: true })
        {
            try { await FlushMainLayoutAsync(owner); }
            catch (Exception error)
            {
                ReportMainLayoutSaveFailure(error);
                throw new InvalidOperationException("Main layout could not be saved. Exit remains unconfirmed.", error);
            }
        }
        // Native settings and host callbacks may still need Worker and the UI dispatcher.
        // Retire them before either owner is stopped; a pending or failed retirement blocks Exit.
        await AwaitDesktopPluginsForFullExitAsync(token);
        token.ThrowIfCancellationRequested();
        // Explicit Exit controls the enrolled signed-in-user Worker, never a remote host or
        // the separately managed Windows service. X does not call this method.
        if (ServiceConnection.Transport != "installed-user-pipe") return;
        if (selectedWorker is null)
            throw new InvalidOperationException("The current selected Worker was not captured for Exit.");
        var session = await selectedWorker.WaitAsync(token);
        token.ThrowIfCancellationRequested();
        if (!await session.RequestGracefulAsync(token))
            throw new InvalidOperationException("The selected Worker did not confirm a clean exit.");
    }

    internal void ReportFullExitBlocked(Exception error) => SetStatus(
        "Cerebral stayed open because Exit could not finish. " + error.Message, true);

    internal void ReportPriorUncleanExit(int generations)
    {
        if (generations > 0)
            SetStatus($"The previous Cerebral desktop ended without confirmed cleanup ({generations} retained generation(s)). Inspect interrupted or uncertain Worker work before retrying anything; no work was replayed.", true);
    }
}
