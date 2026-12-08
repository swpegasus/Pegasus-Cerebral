using Cerebral.Contracts.Models;

namespace Cerebral.Core;

/// <summary>Pure qualification and ranking. No loading, configuration writes or execution permission.</summary>
public static class ModelResourceProfiles
{
    public static ModelResourceQualification Qualify(ModelResourceProfile expected,
        ModelResourceMeasurement observed, string topologyId, long systemReserveBytes,
        long deviceReserveBytes, int minimumExercisedTokens)
    {
        Validate(expected);
        ArgumentNullException.ThrowIfNull(observed);
        if (string.IsNullOrWhiteSpace(topologyId) || systemReserveBytes < 0 || deviceReserveBytes < 0 ||
            minimumExercisedTokens < 1) throw new ArgumentException("Invalid qualification requirements.");
        if (!Same(expected, observed.Profile)) return Refuse("profile_pins_changed");
        if (observed.Evidence != ModelMeasurementEvidence.RealRuntime) return Refuse("fixture_is_not_runtime_evidence");
        if (observed.UnknownOutcome) return Refuse("unknown_outcome");
        if (observed.Requests is null || observed.Requests.Count != expected.ContextTokens.Count ||
            observed.Requests.Select(x => x.Slot).Distinct().Count() != expected.ContextTokens.Count)
            return Refuse("incomplete_slot_measurements");
        if (!MemoryKnown(observed.Before, topologyId, systemReserveBytes, deviceReserveBytes) ||
            !MemoryKnown(observed.After, topologyId, systemReserveBytes, deviceReserveBytes) ||
            observed.Before.Unified != observed.After.Unified || observed.After.SampledAt < observed.Before.SampledAt)
            return Refuse("memory_headroom_unobserved_or_insufficient");

        var intervals = new List<(long At, int Delta)>();
        var exercised = int.MaxValue;
        long totalOutputTokens = 0;
        foreach (var request in observed.Requests)
        {
            if (request.Slot < 0 || request.Slot >= expected.ContextTokens.Count ||
                request.StartedTicks < 0 || request.FinishedTicks <= request.StartedTicks ||
                !request.TerminalConfirmed || !request.LeaseReleaseConfirmed ||
                request.AllocatedContextTokens != expected.ContextTokens[request.Slot] ||
                request.InputTokens <= 0 || request.GeneratedTokens <= 0 ||
                (long)request.InputTokens + request.GeneratedTokens > request.AllocatedContextTokens ||
                request.GenerationMilliseconds is { } generationMs && (!double.IsFinite(generationMs) || generationMs <= 0) ||
                request.PrefillMilliseconds is { } prefillMs && (!double.IsFinite(prefillMs) || prefillMs < 0))
                return Refuse("invalid_or_unconfirmed_request");
            var tokens = checked(request.InputTokens + request.GeneratedTokens);
            if (tokens < minimumExercisedTokens) return Refuse("synthetic_workload_too_small");
            exercised = Math.Min(exercised, tokens);
            totalOutputTokens = checked(totalOutputTokens + request.GeneratedTokens);
            intervals.Add((request.StartedTicks, 1));
            intervals.Add((request.FinishedTicks, -1));
        }
        var active = 0;
        var peak = 0;
        // End before start at an equal timestamp: touching requests did not overlap.
        foreach (var interval in intervals.OrderBy(x => x.At).ThenBy(x => x.Delta))
        { active += interval.Delta; peak = Math.Max(peak, active); }
        if (peak != expected.ContextTokens.Count) return new("unqualified", "requests_did_not_overlap", peak, exercised, null);
        var elapsed = observed.Requests.Max(x => x.FinishedTicks) - observed.Requests.Min(x => x.StartedTicks);
        var outputRate = totalOutputTokens * (double)TimeSpan.TicksPerSecond / elapsed;
        return new("qualified", "exact_profile_synthetic_workload_only", peak, exercised, outputRate);
    }

    public static IReadOnlyList<ModelResourceRecommendation> Recommend(
        IReadOnlyList<ModelResourceProfile> admittedProfiles, IReadOnlyList<ModelResourceMeasurement> observations,
        string topologyId, long systemReserveBytes, long deviceReserveBytes, int minimumExercisedTokens,
        ModelResourcePreference preference, int coordinatorTargetTokens = 100_000)
    {
        if (admittedProfiles is null || observations is null || admittedProfiles.Count > 64 || observations.Count > 64 ||
            !Enum.IsDefined(preference) || coordinatorTargetTokens < 1)
            throw new ArgumentException("Invalid bounded profile set or preference.");
        foreach (var profile in admittedProfiles) Validate(profile);
        if (admittedProfiles.Select(x => x.ProfileId).Distinct(StringComparer.Ordinal).Count() != admittedProfiles.Count)
            throw new ArgumentException("Profile identifiers must be unique.");
        var selected = new List<ModelResourceRecommendation>();
        foreach (var profile in admittedProfiles)
        {
            var evidence = observations.Where(x => Same(profile, x.Profile)).Select(x => Qualify(profile, x,
                topologyId, systemReserveBytes, deviceReserveBytes, minimumExercisedTokens))
                .Where(x => x.State == "qualified").OrderByDescending(x => x.MinimumExercisedTokens).FirstOrDefault();
            if (evidence is null) continue;
            selected.Add(new(profile, evidence, profile.ContextTokens.Max() >= coordinatorTargetTokens,
                profile.ContextAllocation == ModelContextAllocation.SharedEqual
                    ? "This backend allocates equal contexts from its shared capacity; role-specific windows are not independently allocated."
                    : profile.ContextAllocation == ModelContextAllocation.Independent
                        ? "The adapter reports independent context allocations; roles still need explicit binding."
                        : "Context allocation is unreported; no independent per-role window is promised."));
        }
        if (selected.Count == 0) return [];
        var maxSlots = selected.Max(x => x.Profile.ContextTokens.Count);
        var maxContext = selected.Max(x => x.Profile.ContextTokens.Max());
        return selected.OrderByDescending(x => preference switch
        {
            ModelResourcePreference.MoreAgents => (double)x.Profile.ContextTokens.Count / maxSlots,
            ModelResourcePreference.LargerContexts => (double)x.Profile.ContextTokens.Max() / maxContext,
            _ => Math.Sqrt((double)x.Profile.ContextTokens.Count / maxSlots *
                (double)x.Profile.ContextTokens.Max() / maxContext)
        }).ThenByDescending(x => x.Qualification.AggregateOutputTokensPerSecond)
          .ThenBy(x => x.Profile.ProfileId, StringComparer.Ordinal).ToArray();
    }

    public static void Validate(ModelResourceProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var binding = profile.Binding ?? throw new ArgumentException("A profile needs exact runtime pins.");
        if (string.IsNullOrWhiteSpace(profile.ProfileId) || profile.ProfileId.Length > 128 ||
            string.IsNullOrWhiteSpace(profile.KvCacheFormat) || profile.KvCacheFormat.Length > 128 ||
            profile.ContextTokens is null || profile.ContextTokens.Count is < 1 or > 256 ||
            profile.ContextTokens.Any(x => x < 1) || !Enum.IsDefined(profile.ContextAllocation) ||
            profile.ContextAllocation == ModelContextAllocation.SharedEqual && profile.ContextTokens.Distinct().Count() != 1 ||
            string.IsNullOrWhiteSpace(binding.WorkerInstallationId) || string.IsNullOrWhiteSpace(binding.BackendId) ||
            string.IsNullOrWhiteSpace(binding.ModelId) || string.IsNullOrWhiteSpace(binding.AdapterId) ||
            string.IsNullOrWhiteSpace(binding.AdapterVersion) || string.IsNullOrWhiteSpace(binding.ConfigurationScopeId) ||
            string.IsNullOrWhiteSpace(binding.InstanceId) || binding.ConfigurationSha256 is null ||
            binding.ConfigurationSha256.Length != 64 || !binding.ConfigurationSha256.All(Uri.IsHexDigit))
            throw new ArgumentException("Invalid profile, context allocation or exact runtime pins.");
    }

    public static bool Same(ModelResourceProfile left, ModelResourceProfile? right) =>
        right is not null && left.ProfileId == right.ProfileId && left.Binding == right.Binding &&
        left.KvCacheFormat == right.KvCacheFormat && left.ContextAllocation == right.ContextAllocation &&
        left.ContextTokens is not null && right.ContextTokens is not null && left.ContextTokens.SequenceEqual(right.ContextTokens);

    private static bool MemoryKnown(ModelResourceMemory? sample, string topology, long systemReserve, long deviceReserve) =>
        sample is not null && sample.TopologyId == topology &&
        sample.SystemTotalBytes is > 0 && sample.SystemAvailableBytes is >= 0 &&
        sample.SystemAvailableBytes <= sample.SystemTotalBytes &&
        sample.SystemAvailableBytes >= (sample.Unified ? Math.Max(systemReserve, deviceReserve) : systemReserve) &&
        (sample.Unified
            ? sample.DevicePresent && sample.DeviceTotalBytes is null && sample.DeviceAvailableBytes is null
            : !sample.DevicePresent && sample.DeviceTotalBytes is null && sample.DeviceAvailableBytes is null && deviceReserve == 0 ||
              sample.DevicePresent && sample.DeviceTotalBytes is > 0 && sample.DeviceAvailableBytes is >= 0 &&
              sample.DeviceAvailableBytes <= sample.DeviceTotalBytes && sample.DeviceAvailableBytes >= deviceReserve);

    private static ModelResourceQualification Refuse(string reason) => new("unqualified", reason, 0, 0, null);
}
