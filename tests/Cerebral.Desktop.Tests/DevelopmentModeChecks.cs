using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Cerebral.Core;
using Cerebral.Desktop;

namespace Cerebral.Desktop.Tests;

internal static class DevelopmentModeChecks
{
    public static int Run()
    {
        var checks = 0;
        void Check(bool value, string message)
        {
            if (!value) throw new InvalidOperationException(message);
            checks++;
        }
        var strict = new DevelopmentModePreference(false, DevelopmentCertificateFailureBehavior.Prompt, "missing");
        var saved = strict with { Enabled = true };
        var unavailable = saved with { Issue = "development_preferences_unavailable" };
        Check(!DevelopmentMode.ResolveArguments([], strict).State.Enabled, "A clean launch enabled development mode.");
        Check(DevelopmentMode.ResolveArguments([], saved).State.Enabled, "An explicit saved development choice was lost.");
        Check(!DevelopmentMode.ResolveArguments([], unavailable).State.Enabled, "An unreadable setting enabled development mode.");
        var explicitChoice = DevelopmentMode.ResolveArguments(["--data", "fixture", "--dev-mode"], unavailable, "0", "prompt");
        Check(explicitChoice.State.Enabled && explicitChoice.State.Source == "command-line" &&
            explicitChoice.Arguments.SequenceEqual(["--data", "fixture"]), "Explicit launch choice or ordinary arguments changed.");
        Check(!DevelopmentMode.ResolveArguments(["--no-dev-mode"], saved, "1", "prompt").State.Enabled,
            "The strict launch flag did not override saved or inherited development mode.");
        Check(!DevelopmentMode.ResolveArguments([], saved, "0", "disableComponent").State.Enabled,
            "An inherited strict launch reverted to a saved development setting.");
        Check(DevelopmentMode.ResolveArguments([], strict, "1", "disableComponent").State is
            { Enabled: true, FailureBehavior: DevelopmentCertificateFailureBehavior.DisableComponent },
            "The owned child policy lost its explicit component failure choice.");
        foreach (var inheritance in new[] { ("yes", "prompt"), ("1", "invalid") })
            Check(!DevelopmentMode.ResolveArguments([], saved, inheritance.Item1, inheritance.Item2).State.Enabled,
                "Malformed inherited policy enabled development mode.");
        foreach (var flags in new[] { new[] { "--dev-mode", "--dev-mode" }, new[] { "--dev-mode", "--no-dev-mode" } })
        {
            var refused = false;
            try { DevelopmentMode.ResolveArguments(flags, strict); }
            catch (ArgumentException) { refused = true; }
            Check(refused, "An ambiguous launch policy was accepted.");
        }

        // This selector runs in its own test process. It never initializes or
        // reads the user's preference, and the session choice dies on exit.
        Check(!DevelopmentMode.Current.Enabled, "The isolated fixture did not begin with strict process defaults.");
        var original = new Border { Child = new TextBlock { Text = "Fixture content" } };
        var window = new Window { Title = "Configuration fixture", Content = original };
        DevelopmentModeBranding.Apply(window);
        Check(ReferenceEquals(window.Content, original) && !window.Title.Contains("[DEV MODE]", StringComparison.Ordinal),
            "Strict branding changed the normal window.");
        var direct = new ProcessStartInfo("owned-cerebral-fixture.exe") { UseShellExecute = false };
        DevelopmentMode.PropagateToChild(direct);
        Check(direct.Environment["PEGASUS_CEREBRAL_DEVELOPMENT_MODE"] == "0",
            "An owned strict child could silently inherit a saved development choice.");
        var observed = 0;
        Action failingObserver = () => throw new InvalidOperationException("Fixture presentation failure.");
        Action survivingObserver = () => observed++;
        DevelopmentMode.StateChanged += failingObserver;
        DevelopmentMode.StateChanged += survivingObserver;
        try { DevelopmentMode.EnableForSession(); }
        finally
        {
            DevelopmentMode.StateChanged -= failingObserver;
            DevelopmentMode.StateChanged -= survivingObserver;
        }
        Check(DevelopmentMode.Current.Enabled && observed == 1, "A presentation observer changed policy selection or blocked another observer.");
        DevelopmentModeBranding.Apply(window);
        Check(window.Title == "Configuration fixture [DEV MODE]" && window.Content is Grid root &&
            root.RowDefinitions.Count == 2 && root.Children.Contains(original),
            "Development branding lost the original content or visible warning layout.");
        var wrapped = window.Content;
        DevelopmentModeBranding.Apply(window);
        Check(ReferenceEquals(window.Content, wrapped), "Repeated branding nested the content again.");
        window.Title = "A different chat";
        Check(window.Title == "A different chat [DEV MODE]", "A dynamic title hid the development warning.");
        var shell = new ProcessStartInfo("owned-cerebral-fixture.exe") { UseShellExecute = true };
        DevelopmentMode.PropagateToChild(shell);
        Check(shell.ArgumentList.SequenceEqual(["--dev-mode"]), "Shell launch did not carry the explicit development choice.");
        DevelopmentMode.PropagateToChild(direct);
        Check(direct.Environment["PEGASUS_CEREBRAL_DEVELOPMENT_MODE"] == "1" &&
            direct.Environment["PEGASUS_CEREBRAL_DEVELOPMENT_CERTIFICATE_FAILURE"] == "prompt",
            "Direct launch lost the selected process policy.");
        window.Close();
        return checks;
    }
}
