namespace Cerebral.Desktop.Plugins;

internal partial class ScopedDesktopPluginHost : IDesktopFeatureInputHostV1
{
    private Func<string, string, DesktopConversationBinding, DesktopFeatureInputStateV1>? readFeatureInput;
    private Func<DesktopFeatureInputUpdateV1, DesktopFeatureInputStateV1>? replaceFeatureInput;
    private Func<bool>? featureInputCurrent;
    public event EventHandler<DesktopFeatureInputChangedEventArgs>? FeatureInputChanged;

    internal void BindFeatureInputs(
        Func<string, string, DesktopConversationBinding, DesktopFeatureInputStateV1> read,
        Func<DesktopFeatureInputUpdateV1, DesktopFeatureInputStateV1> replace, Func<bool> isCurrent)
    {
        Check();
        if (readFeatureInput is not null) throw new InvalidOperationException("Feature inputs are already bound.");
        readFeatureInput = read; replaceFeatureInput = replace; featureInputCurrent = isCurrent;
        // Reuse the scope's actual disposal lifetime, without adding a global event source.
        _ = lifetime.Token.Register(() => { readFeatureInput = null; replaceFeatureInput = null; featureInputCurrent = null; FeatureInputChanged = null; });
    }
    public DesktopFeatureInputStateV1 ReadFeatureInput(string slot, string actionId, DesktopConversationBinding binding)
    {
        Check();
        return (readFeatureInput ?? throw new NotSupportedException("Feature inputs are not published."))(slot, actionId, binding);
    }
    public DesktopFeatureInputStateV1 ReplaceFeatureInput(DesktopFeatureInputUpdateV1 update)
    {
        Check();
        return (replaceFeatureInput ?? throw new NotSupportedException("Feature inputs are not published."))(update);
    }
    internal void PublishFeatureInputChanged(DesktopFeatureInputChangedEventArgs args)
    {
        Check();
        // One faulty view cannot hide validated state or prevent other subscribed views reading it.
        foreach (var subscriber in FeatureInputChanged?.GetInvocationList() ?? [])
        {
            if (featureInputCurrent?.Invoke() != true) break;
            try { ((EventHandler<DesktopFeatureInputChangedEventArgs>)subscriber)(this, args); }
            catch (Exception error) when (error is not OutOfMemoryException)
            { if (featureInputCurrent?.Invoke() == true) source.ReportStatus("A feature input view could not refresh. Read its current action state."); }
        }
    }
}
