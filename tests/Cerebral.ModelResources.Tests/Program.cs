using Cerebral.Contracts.Models;
using Cerebral.Core;

var checks = 0;
void Check(bool value, string name) { if (!value) throw new Exception(name); checks++; }
void Reject(Action action, string name) { try { action(); } catch (ArgumentException) { checks++; return; } throw new Exception(name); }
var now = DateTimeOffset.UtcNow;
var pins = new ModelRuntimeSupportBinding("installation", "backend", "adapter", "1", "model", "profile/1", new string('a', 64), "instance");
ModelResourceProfile Profile(string id, params int[] contexts) => new(id, pins with { ConfigurationSha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id))) },
    "f16", ModelContextAllocation.SharedEqual, contexts);
var memory = new ModelResourceMemory(1_000_000, 400_000, 2_000_000, 500_000, false, "topology", now);
ModelResourceMeasurement Measurement(ModelResourceProfile profile) => new(profile, ModelMeasurementEvidence.RealRuntime,
    profile.ContextTokens.Select((context, slot) => new ModelResourceRequestMeasurement(slot, slot, 10_000_000 + slot,
        context, 500, 50, 10, 100, true, true)).ToArray(), memory, memory, new(ModelComputePlacement.Unknown, "unreported"), false);
ModelResourceQualification Qualify(ModelResourceProfile p, ModelResourceMeasurement m) =>
    ModelResourceProfiles.Qualify(p, m, "topology", 100_000, 100_000, 512);

var two = Profile("two", 65_536, 65_536);
var measured = Measurement(two);
Check(Qualify(two, measured).State == "qualified", "overlapping complete profile");
Check(Qualify(two, measured with { Evidence = ModelMeasurementEvidence.DeterministicFixture }).Reason == "fixture_is_not_runtime_evidence", "fixture cannot qualify");
Check(Qualify(two, measured with { UnknownOutcome = true }).State == "unqualified", "unknown outcome");
Check(Qualify(two, measured with { Profile = two with { KvCacheFormat = "q8" } }).Reason == "profile_pins_changed", "KV pins");
Check(Qualify(two, measured with { Profile = two with { Binding = pins with { InstanceId = "other" } } }).State == "unqualified", "instance pins");
Check(Qualify(two, measured with { After = memory with { SystemAvailableBytes = 99_999 } }).State == "unqualified", "RAM reserve");
Check(Qualify(two, measured with { After = memory with { DeviceAvailableBytes = 99_999 } }).State == "unqualified", "device reserve");
Check(Qualify(two, measured with { After = memory with { TopologyId = "other" } }).State == "unqualified", "topology pins");
Check(Qualify(two, measured with { Requests = measured.Requests.Select(x => x with { LeaseReleaseConfirmed = false }).ToArray() }).State == "unqualified", "release required");
Check(Qualify(two, measured with { Requests = measured.Requests.Select(x => x with { TerminalConfirmed = false }).ToArray() }).State == "unqualified", "terminal required");
Check(Qualify(two, measured with { Requests = measured.Requests.Select(x => x with { GenerationMilliseconds = double.NaN }).ToArray() }).State == "unqualified", "finite rate");
var sequential = measured.Requests.Select(x => x with { StartedTicks = x.Slot * 10, FinishedTicks = (x.Slot + 1) * 10 }).ToArray();
Check(Qualify(two, measured with { Requests = sequential }).Reason == "requests_did_not_overlap", "touching intervals");
Check(Qualify(two, measured with { Requests = [measured.Requests[0], measured.Requests[0]] }).State == "unqualified", "duplicate slot");
Check(ModelResourceProfiles.Qualify(two, measured, "topology", 0, 0, 551).Reason == "synthetic_workload_too_small", "context allocation is not exercised workload");
var unified = memory with { Unified = true, DeviceTotalBytes = null, DeviceAvailableBytes = null, SystemAvailableBytes = 150_000 };
Check(Qualify(two, measured with { Before = unified, After = unified }).State == "qualified", "unified reserve uses max not sum");
var cpu = memory with { DevicePresent = false, DeviceTotalBytes = null, DeviceAvailableBytes = null };
Check(ModelResourceProfiles.Qualify(two, measured with { Before = cpu, After = cpu }, "topology", 100_000, 0, 512).State == "qualified", "CPU profile without GPU");
Reject(() => ModelResourceProfiles.Validate(two with { ContextTokens = [32_768, 65_536] }), "shared equal forbids invented role budgets");
Reject(() => ModelResourceProfiles.Validate(two with { Binding = pins with { InstanceId = null } }), "unbound profile");
var one = Profile("one", 131_072);
var many = Profile("many", 32_768, 32_768, 32_768, 32_768);
var profiles = new[] { one, two, many };
var evidence = profiles.Select(Measurement).ToArray();
IReadOnlyList<ModelResourceRecommendation> Rank(ModelResourcePreference preference) =>
    ModelResourceProfiles.Recommend(profiles, evidence, "topology", 100_000, 100_000, 512, preference);
Check(Rank(ModelResourcePreference.MoreAgents)[0].Profile.ProfileId == "many", "prefer agents");
Check(Rank(ModelResourcePreference.LargerContexts)[0].Profile.ProfileId == "one", "prefer context");
Check(Rank(ModelResourcePreference.MoreAgents)[0].CoordinatorTargetMet == false, "100k target not hard minimum");
Check(Rank(ModelResourcePreference.MoreAgents)[0].ContextBudgetExplanation.Contains("equal contexts"), "shared backend explanation");
Check(Qualify(two, measured).AggregateOutputTokensPerSecond is > 99 and < 101, "aggregate wall-time output rate");
checks += await BenchmarkChecks.RunAsync();
checks += await AdmissionChecks.RunAsync();
checks += await RecoveryChecks.RunAsync();
checks += CommandInputChecks.Run();
checks += await RegistryChecks.RunAsync();
Console.WriteLine($"PASS {checks} model resource policy/benchmark fixture checks; no hardware/model inference performed.");
