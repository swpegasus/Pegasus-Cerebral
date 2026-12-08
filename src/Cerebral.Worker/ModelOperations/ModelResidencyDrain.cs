namespace Cerebral.Worker.ModelOperations;

/// <summary>Waits for the owning runtime's atomic drain/idle/stop step. The callback is the existing
/// runtime authority; the loop cannot infer idleness, steal a pin, cancel work or prove physical release.</summary>
internal static class ModelResidencyDrain
{
    internal static async Task WaitAsync(Func<CancellationToken, Task<bool>> tryDrain,
        TimeSpan maximumWait, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(tryDrain);
        if (maximumWait <= TimeSpan.Zero || maximumWait > TimeSpan.FromSeconds(30))
            throw new ArgumentOutOfRangeException(nameof(maximumWait));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(maximumWait);
        while (true)
        {
            deadline.Token.ThrowIfCancellationRequested();
            if (await tryDrain(deadline.Token).ConfigureAwait(false)) return;
            await Task.Delay(25, deadline.Token).ConfigureAwait(false);
        }
    }
}
