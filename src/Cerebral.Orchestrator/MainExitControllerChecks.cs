namespace Cerebral.Orchestrator;

// Pure decisions only. No Form, Main, Worker, marker or native process is opened.
internal static class MainExitControllerChecks
{
    private sealed class Clock : TimeProvider
    {
        internal long Seconds;
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    internal static int Verify()
    {
        var checks = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            checks++;
        }

        var clock = new Clock();
        var choice = new MainExitDecision(clock);
        Check(choice.Phase == MainExitPhase.ChoiceReady && !choice.Expire() &&
            !choice.TryGraceSucceeded(),
            "Opening force choices does not start or fail graceful exit.");
        clock.Seconds = 60;
        Check(!choice.Expire() && choice.TryKeepOpen() && choice.Phase == MainExitPhase.KeepOpen,
            "Time spent viewing force choices does not consume a grace deadline.");
        clock.Seconds = 120;
        Check(choice.BeginGrace() && !choice.BeginGrace() && choice.Phase == MainExitPhase.GracePending,
            "After a pre-grace Keep open, one normal Exit starts the sole grace attempt.");
        clock.Seconds = 134;
        Check(choice.TryGraceSucceeded() && choice.ConfirmCleanClosed(),
            "The deadline starts at actual normal Exit, not when force choices opened.");

        clock.Seconds = 0;
        var clean = new MainExitDecision(clock);
        Check(clean.BeginGrace() && !clean.TryForceOwned(false) && clean.Phase == MainExitPhase.GracePending,
            "An unproven selected Worker cannot be force-quit.");
        clock.Seconds = 14;
        Check(clean.TryGraceSucceeded() && clean.ConfirmCleanClosed() &&
            clean.Phase == MainExitPhase.CleanClosed && !clean.TryForceMainOnly(),
            "Only timely completed grace and actual close can become clean.");

        clock.Seconds = 20;
        var expired = new MainExitDecision(clock);
        Check(expired.BeginGrace(), "Only a normal exit starts the expired case's deadline.");
        clock.Seconds = 35;
        Check(expired.Expire() && !expired.TryGraceSucceeded() &&
            !expired.ConfirmCleanClosed() && expired.Phase == MainExitPhase.GraceExpired,
            "A result at the deadline cannot authorize a late clean close.");
        Check(expired.TryForceMainOnly() && !expired.TryForceMainOnly() &&
            expired.Phase == MainExitPhase.ForceMainOnly,
            "An unproven selected target leaves one explicit Main-only force choice.");

        var kept = new MainExitDecision(clock);
        Check(kept.BeginGrace() && kept.TryKeepOpen() && !kept.TryGraceSucceeded() &&
            kept.Phase == MainExitPhase.KeepOpen,
            "Keep open rejects a late clean result without claiming to cancel the original task.");
        Check(kept.TryForceOwned(true) && !kept.TryForceOwned(true) &&
            !kept.TryForceMainOnly(),
            "Keep open retains one exact-original owned force; no new target or second effect is admitted.");

        var keptUnproven = new MainExitDecision(clock);
        Check(keptUnproven.BeginGrace() && keptUnproven.TryKeepOpen() && !keptUnproven.TryForceOwned(false) &&
            keptUnproven.TryForceMainOnly(),
            "Without captured original identity, Keep open offers only the warned Main-only exit.");

        var pending = new MainExitDecision(clock); // Original grace Task may never complete.
        Check(pending.BeginGrace() && pending.TryForceOwned(true) && !pending.TryForceOwned(true) &&
            !pending.TryGraceSucceeded() && pending.Phase == MainExitPhase.ForceOwned,
            "Force can be selected once without awaiting a stuck grace Task.");
        pending.ForceOwnedFailed();
        Check(pending.Phase == MainExitPhase.ForceOwnedFailed && pending.TryForceMainOnly(),
            "Unconfirmed exact-Worker force retains only an explicit Main-only escape.");

        var nativeUnconfirmed = new MainExitDecision(clock);
        Check(nativeUnconfirmed.TryForceOwned(true), "A captured original permits one owned-force selection.");
        nativeUnconfirmed.ForceOwnedFailed(mainTerminationAttempted: true);
        Check(nativeUnconfirmed.Phase == MainExitPhase.ForceMainOnlyFailed &&
            !nativeUnconfirmed.TryForceMainOnly() && nativeUnconfirmed.TryDismissFailedTermination() &&
            !nativeUnconfirmed.TryDismissFailedTermination() && !nativeUnconfirmed.BeginGrace() &&
            !nativeUnconfirmed.ConfirmCleanClosed(),
            "A failed native Main termination permits one notice dismissal, without retry or clean exit.");

        var refused = new MainExitDecision(clock);
        Check(refused.BeginGrace() && refused.TryGraceSucceeded(), "A timely success may begin Main close.");
        refused.CleanCloseRefused();
        Check(refused.Phase == MainExitPhase.GraceFailed && !refused.ConfirmCleanClosed(),
            "A refused required close stays unclean.");

        var race = new MainExitDecision(clock);
        Check(race.BeginGrace() && race.TryGraceSucceeded() && race.TryForceMainOnly() && !race.ConfirmCleanClosed(),
            "Force wins against a close that has not yet confirmed completion.");

        var slowClose = new MainExitDecision(clock);
        Check(slowClose.BeginGrace(), "Slow close begins one actual grace budget.");
        clock.Seconds += 14;
        Check(slowClose.TryGraceSucceeded(), "Main may begin closing before the overall deadline.");
        clock.Seconds++;
        Check(!slowClose.ConfirmCleanClosed() && slowClose.Phase == MainExitPhase.GraceExpired &&
            slowClose.TryForceMainOnly(),
            "A late Main shutdown cannot retroactively confirm a clean recovery marker.");

        var stalledClose = new MainExitDecision(clock);
        Check(stalledClose.BeginGrace(), "Stalled close begins one actual grace budget.");
        clock.Seconds += 15;
        Check(stalledClose.TryGraceSucceeded() == false && stalledClose.Phase == MainExitPhase.GraceExpired,
            "The same overall deadline applies before Main enters its close callback.");
        var blockedClose = new MainExitDecision(clock);
        Check(blockedClose.BeginGrace(), "Blocked close begins one actual grace budget.");
        clock.Seconds += 14;
        Check(blockedClose.TryGraceSucceeded(), "A timely Main close may still be pending.");
        clock.Seconds++;
        Check(blockedClose.Expire() && blockedClose.Phase == MainExitPhase.GraceExpired &&
            !blockedClose.ConfirmCleanClosed(),
            "The independent timer fences a blocked close at the same deadline.");

        var attempts = 0;
        var selfExit = new MainNativeSelfExit(() => { attempts++; return false; });
        var firstFailed = false; var repeatRejected = false;
        try { selfExit.TerminateOnce(); }
        catch (System.ComponentModel.Win32Exception) { firstFailed = true; }
        try { selfExit.TerminateOnce(); }
        catch (InvalidOperationException) { repeatRejected = true; }
        Check(firstFailed && repeatRejected && attempts == 1 && selfExit.Attempted,
            "An injected native termination failure must never retry the effect.");
        return checks;
    }
}
