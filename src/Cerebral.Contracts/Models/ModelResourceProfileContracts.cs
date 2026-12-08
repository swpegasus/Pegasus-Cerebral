namespace Cerebral.Contracts.Models;

/// <summary>Context allocation belongs to the backend instance, independently of engine A/B component slots.</summary>
public enum ModelContextAllocation { Unknown, SharedEqual, Independent }
public enum ModelComputePlacement { Unknown, Cpu, Gpu, Mixed }
public enum ModelMeasurementEvidence { DeterministicFixture, RealRuntime }
public enum ModelResourcePreference { MoreAgents, LargerContexts, Balanced }

/// <summary>Exact synthetic text-capacity profile. Nontext adapters use their typed operation profiles and memory demands;
/// a context budget never declares text support. Changing KV format or allocation changes the configuration digest.</summary>
public sealed record ModelResourceProfile(string ProfileId, ModelRuntimeSupportBinding Binding,
    string KvCacheFormat, ModelContextAllocation ContextAllocation, IReadOnlyList<int> ContextTokens);

/// <summary>Host-observed memory. Unified GPU and system memory are one pool and must never be added.</summary>
public sealed record ModelResourceMemory(long? SystemTotalBytes, long? SystemAvailableBytes,
    long? DeviceTotalBytes, long? DeviceAvailableBytes, bool Unified, string TopologyId,
    DateTimeOffset SampledAt)
{
    /// <summary>False requires an explicit host observation that this topology has no device pool.</summary>
    public bool DevicePresent { get; init; } = true;
}

/// <summary>Provider-reported placement only. Memory occupancy and graphics utilization cannot infer this value.</summary>
public sealed record ModelPlacementObservation(ModelComputePlacement Placement, string Source,
    int? GpuLayers = null, int? TotalLayers = null);

/// <summary>Intervals are monotonic elapsed TimeSpan ticks within one trial, not wall-clock timestamps.
/// A prepared context allocation is distinct from tokens actually exercised by synthetic work.</summary>
public sealed record ModelResourceRequestMeasurement(int Slot, long StartedTicks, long FinishedTicks,
    int AllocatedContextTokens, int InputTokens, int GeneratedTokens, double? PrefillMilliseconds,
    double? GenerationMilliseconds, bool TerminalConfirmed, bool LeaseReleaseConfirmed);

/// <summary>Workload evidence for exact pins only; neither an execution grant nor a hardware maximum.</summary>
public sealed record ModelResourceMeasurement(ModelResourceProfile Profile, ModelMeasurementEvidence Evidence,
    IReadOnlyList<ModelResourceRequestMeasurement> Requests, ModelResourceMemory Before,
    ModelResourceMemory After, ModelPlacementObservation Placement, bool UnknownOutcome);

public sealed record ModelResourceQualification(string State, string Reason, int PeakConcurrentRequests,
    int MinimumExercisedTokens, double? AggregateOutputTokensPerSecond);

public sealed record ModelResourceRecommendation(ModelResourceProfile Profile,
    ModelResourceQualification Qualification, bool CoordinatorTargetMet, string ContextBudgetExplanation);

/// <summary>Explicit synthetic work budget. Source is a fixed public corpus, never private conversation text.</summary>
public sealed record ModelSyntheticBenchmarkBudget(int ParallelRequests, int InputCharactersPerRequest,
    int MaximumOutputTokensPerRequest, TimeSpan MaximumDuration);
