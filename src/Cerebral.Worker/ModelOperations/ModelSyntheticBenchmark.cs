using System.Text;
using Cerebral.Contracts;
using Cerebral.Contracts.Models;
using Cerebral.Core;

namespace Cerebral.Worker.ModelOperations;

/// <summary>The composition root supplies a session only after the ordinary resource and permission
/// admission and an idle-user-work check. This interface grants no provider or filesystem authority.</summary>
public interface IModelSyntheticBenchmarkSession
{
    ModelResourceProfile Profile { get; }
    IModelRuntimeAdapter Adapter { get; }
    ModelMeasurementEvidence Evidence { get; }
    ModelPlacementObservation Placement { get; }
    Task<ModelResourceMemory> ReadMemoryAsync(CancellationToken token);
    Task<bool> ConfirmLeaseReleasedAsync(PreparedModelMetadata metadata, CancellationToken token);
}

/// <summary>Runs fixed public synthetic text through an admitted adapter. Nontext adapters retain
/// their own typed operation codecs; having this runner never declares text support for them.</summary>
public static class ModelSyntheticBenchmark
{
    private const string Corpus = "Synthetic capacity sample: count the numbered objects and answer with a short summary. " +
        "A box contains red, blue, green and yellow blocks. Record the order and count each color. ";

    public static async Task<ModelResourceMeasurement> RunAsync(IModelSyntheticBenchmarkSession session,
        ModelSyntheticBenchmarkBudget budget, CancellationToken token, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(session); ArgumentNullException.ThrowIfNull(budget);
        var captured = session.Profile;
        ModelResourceProfiles.Validate(captured);
        // Own collection data before any awaits. Profile pins cannot change behind an active run.
        var profile = captured with { ContextTokens = Array.AsReadOnly(captured.ContextTokens.ToArray()) };
        if (budget.ParallelRequests != profile.ContextTokens.Count || budget.ParallelRequests is < 1 or > 16 ||
            budget.InputCharactersPerRequest is < 128 or > 262_144 ||
            budget.MaximumOutputTokensPerRequest is < 1 or > 4096 ||
            (long)budget.InputCharactersPerRequest * budget.ParallelRequests > 1_048_576 ||
            (long)budget.MaximumOutputTokensPerRequest * budget.ParallelRequests > 16_384 ||
            budget.MaximumDuration < TimeSpan.FromSeconds(1) || budget.MaximumDuration > TimeSpan.FromMinutes(2))
            throw new ArgumentException("Synthetic benchmark exceeds the explicit bounded work envelope.");
        var adapter = session.Adapter ?? throw new ArgumentException("An admitted adapter is required.");
        if (!adapter.Descriptor.ContentCapabilities.Contains("text", StringComparer.Ordinal) ||
            adapter.Descriptor.AdapterId != profile.Binding.AdapterId || adapter.Descriptor.Version != profile.Binding.AdapterVersion)
            throw new ArgumentException("This benchmark requires the exact admitted text adapter.");
        var evidence = session.Evidence;
        if (!Enum.IsDefined(evidence)) throw new ArgumentException("Unknown evidence level.");
        var placement = session.Placement;
        var time = clock ?? TimeProvider.System;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(budget.MaximumDuration);
        var before = await session.ReadMemoryAsync(deadline.Token).ConfigureAwait(false);
        var start = time.GetTimestamp();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readyCount = 0;
        var unknown = 0;
        var prompt = new StringBuilder(budget.InputCharactersPerRequest);
        while (prompt.Length < budget.InputCharactersPerRequest) prompt.Append(Corpus);
        prompt.Length = budget.InputCharactersPerRequest;
        var synthetic = prompt.ToString();
        var tasks = Enumerable.Range(0, budget.ParallelRequests).Select(RunRequestAsync).ToArray();
        ModelResourceRequestMeasurement[] results;
        try { results = await Task.WhenAll(tasks).ConfigureAwait(false); }
        catch
        {
            // Cancel sibling preparations on a structural failure; observe all original tasks.
            deadline.Cancel();
            try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { }
            throw;
        }
        // A post-run sample is observational cleanup, never a reason to start another trial.
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var after = await session.ReadMemoryAsync(cleanup.Token).ConfigureAwait(false);
        return new(profile, evidence, results, before, after, placement, unknown != 0);

        async Task<ModelResourceRequestMeasurement> RunRequestAsync(int slot)
        {
            IPreparedModelGeneration? preparation = null;
            PreparedModelMetadata? metadata = null;
            ModelGenerationResult? result = null;
            long began = 0, ended = 0;
            var released = false;
            try
            {
                var request = new ModelGenerationRequest(profile.Binding.ModelId,
                    [new ModelInputMessage("user", [new TextContentPart(synthetic)])],
                    profile.ContextTokens[slot], budget.MaximumOutputTokensPerRequest);
                preparation = await adapter.PrepareAsync(request, deadline.Token).ConfigureAwait(false);
                metadata = preparation.Metadata;
                if (metadata.ModelId != profile.Binding.ModelId || metadata.InstanceId != profile.Binding.InstanceId ||
                    metadata.AdapterId != profile.Binding.AdapterId || metadata.AdapterVersion != profile.Binding.AdapterVersion ||
                    metadata.EffectiveContext != profile.ContextTokens[slot])
                    throw new InvalidOperationException("Synthetic preparation differs from its admitted profile.");
                if (Interlocked.Increment(ref readyCount) == budget.ParallelRequests) ready.TrySetResult();
                await ready.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
                began = time.GetElapsedTime(start).Ticks;
                result = await preparation.GenerateAsync(null, deadline.Token).ConfigureAwait(false);
                ended = time.GetElapsedTime(start).Ticks;
            }
            catch
            {
                Interlocked.Exchange(ref unknown, 1);
                deadline.Cancel();
                throw;
            }
            finally
            {
                if (preparation is not null)
                {
                    // Dispose is necessary but is not physical-release or allocator-release proof.
                    try { await preparation.DisposeAsync().ConfigureAwait(false); }
                    catch { Interlocked.Exchange(ref unknown, 1); }
                    if (metadata is not null)
                    {
                        try
                        {
                            using var releaseDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                            released = await session.ConfirmLeaseReleasedAsync(metadata, releaseDeadline.Token).ConfigureAwait(false);
                        }
                        catch { released = false; }
                    }
                    if (!released) Interlocked.Exchange(ref unknown, 1);
                }
            }
            var terminal = result is not null && (result.Finish is ModelGenerationFinish.Stop or ModelGenerationFinish.Length ||
                result.Finish == ModelGenerationFinish.Cancelled && result.CancellationConfirmed);
            if (!terminal) Interlocked.Exchange(ref unknown, 1);
            return new(slot, began, ended, metadata!.EffectiveContext, metadata.InputTokens,
                result?.GeneratedTokens ?? 0, result?.PromptCache?.PromptProcessingMilliseconds,
                null, terminal, released);
        }
    }
}
