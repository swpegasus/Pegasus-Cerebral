namespace Cerebral.Worker.ModelOperations;

/// <summary>Hosts the existing single-operation durable queue. Root composition supplies normal
/// source-recovery/operator/runtime admission; this pump creates no independent resource policy.</summary>
public sealed class ModelOperationJobPump(ModelOperationJobs jobs, Func<bool> admissionOpen, EventHub events)
    : BackgroundService
{
    private string state = "waiting";
    public string State => Volatile.Read(ref state);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var recovered = false;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                if (!admissionOpen())
                {
                    Volatile.Write(ref state, "held");
                    await Task.Delay(250, stoppingToken).ConfigureAwait(false);
                    continue;
                }
                if (!recovered)
                {
                    jobs.ReconcileInterrupted();
                    recovered = true;
                }
                Volatile.Write(ref state, "ready");
                if (!await jobs.RunNextAsync(stoppingToken).ConfigureAwait(false))
                    await Task.Delay(250, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        { Volatile.Write(ref state, "stopped"); }
        catch
        {
            // A lost queue/store outcome is not a reason to retry another tick. Original records,
            // runtime leases and evidence remain available for explicit owner recovery.
            Volatile.Write(ref state, "faulted");
            events.Publish("models.operations.scheduler", null, new { state = "faulted", code = "queue_outcome_unconfirmed" });
        }
    }
}
