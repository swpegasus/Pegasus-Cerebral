using System.Text.Json;
using System.Threading;
using Forms = System.Windows.Forms;

namespace Cerebral.Orchestrator;

// Exercises the actual controller message pump while the primary STA cannot pump.
// No external input, Worker, native termination, preferences or recovery file is used.
internal static class MainExitControllerWindowChecks
{
    internal static int Run()
    {
        using var primaryBlocked = new ManualResetEventSlim(false);
        var decision = new MainExitDecision();
        var keepOpenCalls = 0;
        var forceCalls = 0;
        if (!decision.BeginGrace()) return 1;
        using var controller = new MainExitController(decision,
            () => { Interlocked.Increment(ref forceCalls); return Task.CompletedTask; },
            () => Interlocked.Increment(ref forceCalls), () => false,
            () => { Interlocked.Increment(ref keepOpenCalls); primaryBlocked.Set(); });
        Task<bool>? interaction = null;
        try
        {
            controller.Ready.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            interaction = Task.Run(async () =>
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
                while (decision.Phase != MainExitPhase.GraceExpired)
                    await Task.Delay(25, deadline.Token).ConfigureAwait(false);
                // This fresh process owns only the controller Form. The check posts
                // its bounded action to that Form's owning UI thread.
                var forms = Forms.Application.OpenForms.Cast<Forms.Form>().ToArray();
                if (forms.Length != 1) throw new InvalidOperationException("Unexpected fixture Form count.");
                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                forms[0].BeginInvoke(new Action(() =>
                {
                    try
                    {
                        var buttons = forms[0].Controls.OfType<Forms.Button>().ToArray();
                        var keep = buttons.Single(b => b.Text == "Keep open");
                        var main = buttons.Single(b => b.Text.StartsWith("Quit Main only", StringComparison.Ordinal));
                        var owned = buttons.Single(b => b.Text == "Force quit Cerebral + Worker");
                        var available = forms[0].Visible && forms[0].IsHandleCreated &&
                            keep.Enabled && main.Enabled && !owned.Enabled;
                        if (available) keep.PerformClick();
                        completion.SetResult(available);
                    }
                    catch (Exception error) { completion.SetException(error); primaryBlocked.Set(); }
                }));
                return await completion.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            });
            var released = primaryBlocked.Wait(TimeSpan.FromSeconds(30));
            var controlsAvailable = interaction.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            var passed = released && controlsAvailable && Volatile.Read(ref keepOpenCalls) == 1 &&
                Volatile.Read(ref forceCalls) == 0 && decision.Phase == MainExitPhase.KeepOpen &&
                !decision.TryGraceSucceeded() && !decision.ConfirmCleanClosed();
            Console.WriteLine(JsonSerializer.Serialize(new {
                schema = "cerebral.exit-controller-message-pump/1",
                success = passed, keepOpenCalls, forceCalls,
                primaryReleasedByIndependentControl = released,
                realGraceDeadlineObserved = controlsAvailable,
                lateCleanRefused = decision.Phase != MainExitPhase.CleanClosed,
                externalInputInjected = false,
                actualWorkerOrModelStarted = false,
                nativeTerminationAttempted = false,
                recoveryFileMutated = false
            }));
            return passed ? 0 : 1;
        }
        catch
        {
            Console.Error.WriteLine("The isolated exit controller message-pump check failed.");
            return 1;
        }
        finally
        {
            // Observe the original bounded interaction before leaving its Form lifetime.
            if (interaction is not null)
            {
                try { interaction.GetAwaiter().GetResult(); }
                catch { }
            }
        }
    }
}
