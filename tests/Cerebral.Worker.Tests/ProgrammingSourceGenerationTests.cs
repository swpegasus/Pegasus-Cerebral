using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.Encodings.Web;
using Cerebral.Contracts.Agents;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;
using Cerebral.Programming;
using Cerebral.Tools;
using Cerebral.Worker;

namespace Cerebral.Worker.Tests;

/// <summary>Deterministic producer and scoped-file fixtures; no model generation or sink mutation is executed.</summary>
internal static class ProgrammingSourceGenerationTests
{
    // Fixed neutral oracle transcribed from the immediate preimage public contract;
    // never computed through production schema builders or a loaded package.
    private const string RegistrationToolContractOracle = """
        [
          {
            "name": "program.list",
            "description": "List durable programming workspaces and their opaque project IDs.",
            "capability": "program.read",
            "inputSchema": {
              "type": "object",
              "properties": {},
              "required": [],
              "additionalProperties": false
            },
            "feature": null,
            "modelVisible": true,
            "singleUsePerAssignment": false,
            "prerequisiteTools": [],
            "activationTools": []
          },
          {
            "name": "program.inspect",
            "description": "Inspect one programming workspace plan, work items, recent decisions, and recent checks without loading source files.",
            "capability": "program.read",
            "inputSchema": {
              "type": "object",
              "properties": {
                "projectId": {
                  "type": "string",
                  "maxLength": 16000,
                  "description": "Exact project ID returned by program.list."
                }
              },
              "required": [
                "projectId"
              ],
              "additionalProperties": false
            },
            "feature": null,
            "modelVisible": true,
            "singleUsePerAssignment": false,
            "prerequisiteTools": [],
            "activationTools": []
          },
          {
            "name": "program.context",
            "description": "Assemble bounded current programming context for one task. Source files remain available through Cerebral file tools.",
            "capability": "program.read",
            "inputSchema": {
              "type": "object",
              "properties": {
                "projectId": {
                  "type": "string",
                  "maxLength": 16000,
                  "description": "Exact programming project ID."
                },
                "focus": {
                  "type": "string",
                  "maxLength": 16000,
                  "description": "Current task or question."
                },
                "maxUtf8Bytes": {
                  "type": "integer",
                  "minimum": 1024,
                  "maximum": 24576
                }
              },
              "required": [
                "projectId"
              ],
              "additionalProperties": false
            },
            "feature": null,
            "modelVisible": true,
            "singleUsePerAssignment": false,
            "prerequisiteTools": [
              "program.inspect"
            ],
            "activationTools": []
          },
          {
            "name": "program.plan",
            "description": "Save the first milestone and work-item plan for a programming project. Plans guide execution and are not substituted for file, build, test, or runtime receipts.",
            "capability": "program.write",
            "inputSchema": {
              "type": "object",
              "properties": {
                "projectId": {
                  "type": "string",
                  "maxLength": 16000,
                  "description": "Exact programming project ID."
                },
                "milestones": {
                  "type": "array",
                  "minItems": 1,
                  "maxItems": 50,
                  "items": {
                    "type": "object",
                    "properties": {
                      "title": {
                        "type": "string",
                        "maxLength": 16000,
                        "description": "Milestone title."
                      },
                      "objective": {
                        "type": "string",
                        "maxLength": 16000,
                        "description": "Milestone outcome."
                      },
                      "items": {
                        "type": "array",
                        "minItems": 1,
                        "maxItems": 100,
                        "items": {
                          "type": "object",
                          "properties": {
                            "title": {
                              "type": "string",
                              "maxLength": 16000,
                              "description": "Work item title."
                            },
                            "details": {
                              "type": "string",
                              "maxLength": 16000,
                              "description": "Specific bounded work."
                            },
                            "kind": {
                              "type": "string",
                              "maxLength": 16000,
                              "description": "design, code, test, review, documentation, or custom."
                            }
                          },
                          "required": [
                            "title",
                            "details",
                            "kind"
                          ],
                          "additionalProperties": false
                        }
                      }
                    },
                    "required": [
                      "title",
                      "objective",
                      "items"
                    ],
                    "additionalProperties": false
                  }
                }
              },
              "required": [
                "projectId",
                "milestones"
              ],
              "additionalProperties": false
            },
            "feature": null,
            "modelVisible": true,
            "singleUsePerAssignment": false,
            "prerequisiteTools": [
              "program.inspect"
            ],
            "activationTools": []
          },
          {
            "name": "program.item.update",
            "description": "Update one exact work item after real progress or a blocker. Include relevant paths but keep source and command output in their owned tools.",
            "capability": "program.write",
            "inputSchema": {
              "type": "object",
              "properties": {
                "projectId": {
                  "type": "string",
                  "maxLength": 16000,
                  "description": "Exact programming project ID."
                },
                "itemId": {
                  "type": "integer",
                  "minimum": 1,
                  "maximum": 2147483647
                },
                "status": {
                  "type": "string",
                  "enum": [
                    "planned",
                    "active",
                    "blocked",
                    "done",
                    "cancelled"
                  ]
                },
                "notes": {
                  "type": "string",
                  "maxLength": 16000,
                  "description": "Concise verified outcome or blocker."
                },
                "filePaths": {
                  "type": "array",
                  "maxItems": 32,
                  "items": {
                    "type": "string",
                    "maxLength": 16000,
                    "description": "Relevant path."
                  }
                }
              },
              "required": [
                "projectId",
                "itemId",
                "status"
              ],
              "additionalProperties": false
            },
            "feature": null,
            "modelVisible": true,
            "singleUsePerAssignment": false,
            "prerequisiteTools": [
              "program.inspect"
            ],
            "activationTools": []
          },
          {
            "name": "program.decision.record",
            "description": "Record a durable architecture or product decision and its rationale.",
            "capability": "program.write",
            "inputSchema": {
              "type": "object",
              "properties": {
                "projectId": {
                  "type": "string",
                  "maxLength": 16000,
                  "description": "Exact programming project ID."
                },
                "title": {
                  "type": "string",
                  "maxLength": 16000,
                  "description": "Decision title."
                },
                "decision": {
                  "type": "string",
                  "maxLength": 16000,
                  "description": "Chosen behavior or design."
                },
                "rationale": {
                  "type": "string",
                  "maxLength": 16000,
                  "description": "Why this choice was made."
                }
              },
              "required": [
                "projectId",
                "title",
                "decision"
              ],
              "additionalProperties": false
            },
            "feature": null,
            "modelVisible": true,
            "singleUsePerAssignment": false,
            "prerequisiteTools": [
              "program.inspect"
            ],
            "activationTools": []
          },
          {
            "name": "program.check.record",
            "description": "Record the compact outcome of a real build, test, runtime, review, or diagnostic check. Execute the check through the appropriate Cerebral tool first.",
            "capability": "program.check",
            "inputSchema": {
              "type": "object",
              "properties": {
                "projectId": {
                  "type": "string",
                  "maxLength": 16000,
                  "description": "Exact programming project ID."
                },
                "kind": {
                  "type": "string",
                  "maxLength": 16000,
                  "description": "build, test, runtime, review, or diagnostic."
                },
                "command": {
                  "type": "string",
                  "maxLength": 16000,
                  "description": "Compact command or operation name."
                },
                "outcome": {
                  "type": "string",
                  "enum": [
                    "passed",
                    "failed",
                    "blocked",
                    "skipped"
                  ]
                },
                "details": {
                  "type": "string",
                  "maxLength": 16000,
                  "description": "Concise evidence or failure."
                }
              },
              "required": [
                "projectId",
                "kind",
                "outcome"
              ],
              "additionalProperties": false
            },
            "feature": null,
            "modelVisible": true,
            "singleUsePerAssignment": false,
            "prerequisiteTools": [
              "program.inspect"
            ],
            "activationTools": []
          },
          {
            "name": "program.source.structure",
            "description": "Inspect current C# namespace/type/member boundaries and enclosing scopes at a physical line. Requires a fresh file.read SHA. Returns at most 4 KiB of syntax evidence with omissions, recovery and conditional-options caveats; eligible ranges describe isolated complete declarations, never semantic repair safety or verification. Optional proposedEdit adds exact-draft lexical and current statement/initializer boundary evidence for reconsideration before resubmission.",
            "capability": "filesystem.read",
            "inputSchema": {
              "type": "object",
              "properties": {
                "path": {
                  "type": "string",
                  "minLength": 1,
                  "maxLength": 1024,
                  "description": "Existing scoped .cs file; at most 32 KiB UTF-8 source."
                },
                "expectedSha256": {
                  "type": "string",
                  "pattern": "^[0-9a-fA-F]{64}$",
                  "description": "Current whole-file SHA-256 from file.read."
                },
                "focusLine": {
                  "type": "integer",
                  "minimum": 1,
                  "maximum": 1000000
                },
                "proposedEdit": {
                  "type": "object",
                  "properties": {
                    "startLine": {
                      "type": "integer",
                      "minimum": 1,
                      "maximum": 1000000
                    },
                    "lineCount": {
                      "type": "integer",
                      "minimum": 1,
                      "maximum": 512
                    },
                    "newText": {
                      "type": "string",
                      "maxLength": 65536,
                      "description": "Exact proposed replacement, including empty deletion; at most 64 KiB strict UTF-8. Inspection applies no edit."
                    }
                  },
                  "required": [
                    "startLine",
                    "lineCount",
                    "newText"
                  ],
                  "additionalProperties": false
                }
              },
              "required": [
                "path",
                "expectedSha256"
              ],
              "additionalProperties": false
            },
            "feature": null,
            "modelVisible": true,
            "singleUsePerAssignment": false,
            "prerequisiteTools": [
              "file.read"
            ],
            "activationTools": []
          },
          {
            "name": "program.source.generate",
            "description": "Prepare one bounded complete replacement for a small existing source file. The service rereads the exact target and selected reference files, checks the target SHA-256, generates source as ordinary text, then sends it only to revision-checked file.write. Use this when a cohesive replacement is safer than embedding substantial code in structured JSON.",
            "capability": "filesystem.write",
            "inputSchema": {
              "type": "object",
              "properties": {
                "path": {
                  "type": "string",
                  "minLength": 1,
                  "maxLength": 32768,
                  "description": "Exact existing source file inside a saved project root."
                },
                "expectedSha256": {
                  "type": "string",
                  "pattern": "^[0-9a-fA-F]{64}$",
                  "description": "Whole-file SHA-256 returned by the latest file.read."
                },
                "instructions": {
                  "type": "string",
                  "minLength": 1,
                  "maxLength": 8192,
                  "description": "Bounded implementation objective for this one source replacement."
                },
                "referencePaths": {
                  "type": "array",
                  "maxItems": 8,
                  "uniqueItems": true,
                  "items": {
                    "type": "string",
                    "minLength": 1,
                    "maxLength": 32768,
                    "description": "Other narrowly selected existing contract or example file inside an allowed root. The target source is included automatically; do not repeat path here."
                  }
                }
              },
              "required": [
                "path",
                "expectedSha256",
                "instructions"
              ],
              "additionalProperties": false
            },
            "feature": null,
            "modelVisible": true,
            "singleUsePerAssignment": false,
            "prerequisiteTools": [
              "file.read",
              "file.write"
            ],
            "activationTools": []
          }
        ]
        """;

    internal static int RunRegistrationToolDescriptorContracts(string absoluteOwnedParent)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(absoluteOwnedParent))
            throw new InvalidOperationException("owned-windows-parent-required");
        var parent = Path.GetFullPath(absoluteOwnedParent);
        if (parent.Length < 3 || !char.IsAsciiLetter(parent[0]) || parent[1] != ':' || parent[2] != Path.DirectorySeparatorChar)
            throw new InvalidOperationException("local-drive-parent-required");
        string owner;
        using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
        using (var self = System.Diagnostics.Process.GetCurrentProcess())
        {
            var user = identity.User ?? throw new InvalidOperationException("owner-identity-required");
            if (identity.IsSystem || self.SessionId <= 0 ||
                identity.ImpersonationLevel != System.Security.Principal.TokenImpersonationLevel.None ||
                new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("ordinary-interactive-owner-required");
            owner = user.Value;
        }
        RequireRegistrationMetadataDirectory(parent, owner);
        var root = Path.Combine(parent, "programming-registration-contract-" + Guid.NewGuid().ToString("N"));
        var data = Path.Combine(root, "Data");
        var projects = Path.Combine(data, "Projects");
        var created = false;
        ProgrammingServicePlugin? plugin = null;
        Exception? failure = null;
        var checks = 0;
        void Check(bool value, string field)
        {
            if (!value) throw new InvalidOperationException("Programming tool registration contract: " + field);
            checks++;
        }
        try
        {
            // Exclusive creation never adopts a collision. Initialization creates only the
            // empty Projects directory; no command, tool, database, generation or workflow runs.
            if (!CreateRegistrationMetadataDirectory(root, IntPtr.Zero))
                throw new IOException("metadata-scratch-create-refused");
            created = true;
            RequireRegistrationMetadataDirectory(root, owner);
            if (!CreateRegistrationMetadataDirectory(data, IntPtr.Zero))
                throw new IOException("metadata-data-create-refused");
            RequireRegistrationMetadataDirectory(data, owner);
            plugin = new ProgrammingServicePlugin();
            plugin.Initialize(new ProgrammingOwnedDatabaseFixture.MetadataHost(data, root));
            using var expected = JsonDocument.Parse(RegistrationToolContractOracle);
            var rows = expected.RootElement.EnumerateArray().ToArray();
            Check(plugin.ToolExtensions.Count == 1, "one tool extension");
            var descriptors = plugin.ToolExtensions.Single().Tools.ToArray();
            Check(rows.Length == 9 && descriptors.Length == 9, "complete nine-descriptor count");
            Check(descriptors.Select(value => value.Name).Distinct(StringComparer.Ordinal).Count() == 9, "unique names");
            for (var index = 0; index < rows.Length; index++)
            {
                var row = rows[index];
                var actual = descriptors[index];
                Check(actual.Name == row.GetProperty("name").GetString(), "ordered name");
                Check(actual.Description == row.GetProperty("description").GetString(), "description");
                Check(JsonElement.DeepEquals(actual.InputSchema, row.GetProperty("inputSchema")), "complete input schema");
                Check(actual.Capability == row.GetProperty("capability").GetString(), "capability");
                Check(row.GetProperty("feature").ValueKind == JsonValueKind.Null && actual.Feature is null, "absent feature metadata");
                Check(actual.ModelVisible == row.GetProperty("modelVisible").GetBoolean(), "model visibility");
                Check(actual.SingleUsePerAssignment == row.GetProperty("singleUsePerAssignment").GetBoolean(), "single-use behavior");
                Check(actual.PrerequisiteTools.SequenceEqual(row.GetProperty("prerequisiteTools").EnumerateArray()
                    .Select(value => value.GetString()!)), "ordered prerequisite tools");
                Check(actual.ActivationTools.SequenceEqual(row.GetProperty("activationTools").EnumerateArray()
                    .Select(value => value.GetString()!)), "ordered activation tools");
            }
        }
        catch (Exception error) { failure = error; }
        finally
        {
            // Release independently, once, even after a schema assertion fails. A failed
            // assertion or release preserves the entire owned tree for the caller.
            if (plugin is not null)
                try { plugin.Dispose(); }
                catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
        }
        if (failure is not null)
        {
            if (created) Console.WriteLine("PROGRAMMING_REGISTRATION_METADATA_RETAINED " + Path.GetFileName(root));
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
        try
        {
            // Delete only the three verified empty directories, deepest first. Unexpected
            // content/reparse/ownership or any late cleanup error vetoes success; no retry.
            foreach (var directory in new[] { root, data, projects }) RequireRegistrationMetadataDirectory(directory, owner);
            if (!Directory.GetFileSystemEntries(root).SequenceEqual(new[] { data }, StringComparer.OrdinalIgnoreCase) ||
                !Directory.GetFileSystemEntries(data).SequenceEqual(new[] { projects }, StringComparer.OrdinalIgnoreCase) ||
                Directory.GetFileSystemEntries(projects).Length != 0)
                throw new InvalidOperationException("unexpected-metadata-scratch-content");
            Directory.Delete(projects, recursive: false);
            Directory.Delete(data, recursive: false);
            Directory.Delete(root, recursive: false);
            if (Directory.Exists(root) || File.Exists(root)) throw new IOException("metadata-scratch-cleanup-unverified");
        }
        catch
        {
            Console.WriteLine("PROGRAMMING_REGISTRATION_METADATA_RETAINED " + Path.GetFileName(root));
            throw;
        }
        return checks;
    }

    private static void RequireRegistrationMetadataDirectory(string path, string owner)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows metadata directory required.");
        for (var item = new DirectoryInfo(path); item is not null; item = item.Parent)
            if (!item.Exists || (item.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("plain-existing-metadata-directory-required");
        var actualOwner = System.IO.FileSystemAclExtensions.GetAccessControl(new DirectoryInfo(path),
            System.Security.AccessControl.AccessControlSections.Owner)
            .GetOwner(typeof(System.Security.Principal.SecurityIdentifier));
        if (actualOwner is not System.Security.Principal.SecurityIdentifier sid || sid.Value != owner)
            throw new InvalidOperationException("metadata-directory-owner-mismatch");
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW",
        CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateRegistrationMetadataDirectory(string path, IntPtr security);

    private sealed record SerializationNumberProbe(int Count);
    private sealed record SerializationValueProbe(int Count, string Text, string? Missing, DayOfWeek Day,
        decimal Amount, DateTimeOffset When,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Omitted = null);

    private static void VerifyStoredSerializationProfiles(Action<bool, string> check)
    {
        // This is a fixed field-read allowlist, never a selectable reflection/invocation facility.
        // Expected calculations below are forbidden for collectible types. No Type, FieldInfo,
        // resolver or options object is returned or stored outside this noncollectible control.
        var assembly = typeof(ProgrammingServicePlugin).Assembly;
        check(!assembly.IsCollectible && !typeof(ProgrammingSourceGenerationTests).Assembly.IsCollectible &&
            !typeof(WorkflowRun).Assembly.IsCollectible, "baseline calculation types are noncollectible");
        var specs = new[]
        {
            (Type: "Cerebral.Programming.ProgrammingAgentHarness", Field: "Json", Label: "harness",
                Indented: false, CaseInsensitive: true, StrictNumbers: false, DisallowUnknown: false, Relaxed: false),
            (Type: "Cerebral.Programming.ProgrammingEvidence", Field: "Json", Label: "evidence",
                Indented: false, CaseInsensitive: true, StrictNumbers: false, DisallowUnknown: false, Relaxed: false),
            (Type: "Cerebral.Programming.ProgrammingCompilerContextContribution", Field: "StateJson", Label: "compiler-state",
                Indented: false, CaseInsensitive: false, StrictNumbers: true, DisallowUnknown: true, Relaxed: false),
            (Type: "Cerebral.Programming.ProgrammingAgentHarness", Field: "PreparedSignalJson", Label: "prepared-signal",
                Indented: false, CaseInsensitive: false, StrictNumbers: false, DisallowUnknown: true, Relaxed: false),
            (Type: "Cerebral.Programming.ProgrammingSourceStructure", Field: "Json", Label: "source-structure",
                Indented: false, CaseInsensitive: true, StrictNumbers: false, DisallowUnknown: false, Relaxed: true),
            (Type: "Cerebral.Programming.ProgrammingAgentHarness", Field: "StageJson", Label: "stage",
                Indented: true, CaseInsensitive: true, StrictNumbers: false, DisallowUnknown: true, Relaxed: false),
            (Type: "Cerebral.Programming.ProgrammingTaskWorkflowAdapter", Field: "Json", Label: "task-adapter",
                Indented: true, CaseInsensitive: false, StrictNumbers: true, DisallowUnknown: true, Relaxed: false),
            (Type: "Cerebral.Programming.ProgrammingJson", Field: "Outward", Label: "outward",
                Indented: true, CaseInsensitive: true, StrictNumbers: false, DisallowUnknown: false, Relaxed: false)
        };
        var resolvers = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var converters = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var when = new DateTimeOffset(2026, 12, 6, 1, 2, 3, TimeSpan.FromHours(2));
        var summary = new ProgrammingProjectSummary("fixed", "Snow \u96ea \U0001F600 <>&'\"\\\n", "C:\\fixture", "purpose",
            when, when, 2, 1);
        var item = new ProgrammingWorkItem(3, 2, "title", "detail", "code", "blocked", "note", ["A.cs"], when);
        var details = new ProgrammingProjectDetails(summary, [new ProgrammingMilestone(2, 1, "m", "o", "planned", [item])],
            [new ProgrammingDecision(4, "t", "d", "r", when)], [new ProgrammingCheck(5, "fixture", "none", "blocked", "not execution", when)]);
        using var raw = JsonDocument.Parse("""{"n":1.00,"e":1e+02,"s":"\u0061","a":[null,"<>&雪"]}""");
        object?[] values = [null, 17, 1.2300m, "\u96ea\U0001F600 <>&'\"\\\r\n", DayOfWeek.Saturday, (DayOfWeek)123,
            new SerializationValueProbe(7, "quoted \"value\" <>&\u96ea", null, (DayOfWeek)123, 1.2300m, when),
            summary, item, details, new[] { summary }, raw.RootElement.Clone()];
        string[] inputs = ["{\"count\":17}", "{\"COUNT\":17}", "{\"count\":\"17\"}",
            "{\"count\":17,\"extra\":1}", "{\"count\":null}", "{\"count\":17,}",
            "{/*comment*/\"count\":17}", "{\"count\":17,\"count\":18}", "[]", "null", "\"invalid\""];
        foreach (var spec in specs)
        {
            var field = assembly.GetType(spec.Type, throwOnError: true)!.GetField(spec.Field,
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly)
                ?? throw new InvalidOperationException("fixed-serializer-field-missing");
            var actual = field.GetValue(null) as JsonSerializerOptions
                ?? throw new InvalidOperationException("fixed-serializer-options-missing");
            var actualResolver = actual.TypeInfoResolver;
            // This reproduces ONLY the old source settings for expected bytes, after the
            // noncollectible guard. It is never used as an isolation design or candidate oracle.
            var expected = new JsonSerializerOptions(CerebralJson.Options)
            {
                WriteIndented = spec.Indented, PropertyNameCaseInsensitive = spec.CaseInsensitive,
                NumberHandling = spec.StrictNumbers ? JsonNumberHandling.Strict : CerebralJson.Options.NumberHandling,
                UnmappedMemberHandling = spec.DisallowUnknown ? JsonUnmappedMemberHandling.Disallow : JsonUnmappedMemberHandling.Skip,
                Encoder = spec.Relaxed ? JavaScriptEncoder.UnsafeRelaxedJsonEscaping : CerebralJson.Options.Encoder
            };
            check(actual.IsReadOnly, spec.Label + " actual options read-only");
            check(actualResolver is DefaultJsonTypeInfoResolver &&
                !ReferenceEquals(actualResolver, CerebralJson.Options.TypeInfoResolver) &&
                !ReferenceEquals(actualResolver, JsonSerializerOptions.Default.TypeInfoResolver) &&
                resolvers.Add(actualResolver), spec.Label + " own distinct resolver");
            check(actual.Converters.Count == 1 && actual.Converters[0] is JsonStringEnumConverter,
                spec.Label + " one enum converter");
            check(!ReferenceEquals(actual.Converters[0], CerebralJson.Options.Converters[0]) && converters.Add(actual.Converters[0]),
                spec.Label + " own distinct converter");
            check(actual.WriteIndented == expected.WriteIndented && actual.PropertyNameCaseInsensitive == expected.PropertyNameCaseInsensitive &&
                actual.NumberHandling == expected.NumberHandling && actual.UnmappedMemberHandling == expected.UnmappedMemberHandling,
                spec.Label + " exact indentation/case/number/member settings");
            check(ReferenceEquals(actual.Encoder, expected.Encoder) && ReferenceEquals(actual.PropertyNamingPolicy, expected.PropertyNamingPolicy) &&
                ReferenceEquals(actual.DictionaryKeyPolicy, expected.DictionaryKeyPolicy), spec.Label + " exact escaping/naming settings");
            check(actual.DefaultIgnoreCondition == expected.DefaultIgnoreCondition && actual.IncludeFields == expected.IncludeFields &&
                actual.IgnoreReadOnlyFields == expected.IgnoreReadOnlyFields && actual.IgnoreReadOnlyProperties == expected.IgnoreReadOnlyProperties,
                spec.Label + " exact omission/member settings");
            check(actual.AllowTrailingCommas == expected.AllowTrailingCommas && actual.ReadCommentHandling == expected.ReadCommentHandling &&
                actual.MaxDepth == expected.MaxDepth, spec.Label + " exact JSON reader settings");
            foreach (var value in values)
            {
                var oldText = JsonSerializer.Serialize(value, expected);
                check(JsonSerializer.Serialize(value, actual) == oldText, spec.Label + " exact serialized bytes");
                check(JsonSerializer.SerializeToUtf8Bytes(value, actual).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(value, expected)),
                    spec.Label + " exact UTF8 sizing bytes");
                check(JsonSerializer.SerializeToElement(value, actual).GetRawText() == JsonSerializer.SerializeToElement(value, expected).GetRawText(),
                    spec.Label + " exact element/raw numeric/omission bytes");
            }
            foreach (var input in inputs)
                check(ObserveSerializationParse(input, actual) == ObserveSerializationParse(input, expected),
                    spec.Label + " exact parse/result/refusal");
            check(JsonSerializer.Serialize(DayOfWeek.Saturday, actual) == "\"saturday\"", spec.Label + " camel-case enum text");
            check(JsonSerializer.Serialize((DayOfWeek)123, actual) == "123" &&
                JsonSerializer.Deserialize<DayOfWeek>("123", actual) == (DayOfWeek)123,
                spec.Label + " legacy integer enum behavior");
        }
        check(resolvers.Count == 8 && converters.Count == 8, "seven actual profiles plus outward each own metadata state");
    }

    private static (string? Value, string? Failure) ObserveSerializationParse(string input, JsonSerializerOptions options)
    {
        try
        {
            var value = JsonSerializer.Deserialize<SerializationNumberProbe>(input, options);
            return (JsonSerializer.Serialize(value, options), null);
        }
        catch (JsonException error) { return (null, error.GetType().FullName); }
    }

    internal static async Task<(int Checks, string OwnedChild, (string Case, bool RawEqual, bool StructuralEqual)[] HostDataObservations)> RunSerializationBoundaryAsync(string absoluteOwnedParent)
    {
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(absoluteOwnedParent))
            throw new InvalidOperationException("owned-windows-parent-required");
        var parent = Path.GetFullPath(absoluteOwnedParent);
        if (parent.Length < 3 || !char.IsAsciiLetter(parent[0]) || parent[1] != ':' || parent[2] != Path.DirectorySeparatorChar)
            throw new InvalidOperationException("local-drive-parent-required");
        string owner;
        using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
        using (var self = System.Diagnostics.Process.GetCurrentProcess())
        {
            var user = identity.User ?? throw new InvalidOperationException("owner-identity-required");
            if (identity.IsSystem || self.SessionId <= 0 ||
                identity.ImpersonationLevel != System.Security.Principal.TokenImpersonationLevel.None ||
                new System.Security.Principal.WindowsPrincipal(identity).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("ordinary-interactive-owner-required");
            owner = user.Value;
        }
        RequireRegistrationMetadataDirectory(parent, owner);
        var checks = 0;
        void Check(bool value, string field)
        {
            if (!value)
            {
                throw new InvalidOperationException("Programming serialization boundary: " + field);
            }
            checks++;
        }
        VerifyStoredSerializationProfiles(Check);
        var oldOutward = new JsonSerializerOptions(CerebralJson.Options);
        var expectedHostJson = new JsonSerializerOptions { WriteIndented = false, MaxDepth = 32 };
        var root = Path.Combine(parent, "programming-serialization-" + Guid.NewGuid().ToString("N"));
        var runtimeData = Path.Combine(root, "RuntimeData");
        var data = Path.Combine(runtimeData, "pegasus.programming");
        var source = Path.Combine(root, "Source");
        var created = false;
        ProgrammingServicePlugin? plugin = null;
        Exception? failure = null;
        var hostDataObservations = new List<(string Case, bool RawEqual, bool StructuralEqual)>();
        async Task<byte[]> CaptureFrameAsync(CommandResult result, string field)
        {
            MemoryStream? stream = null;
            CancellationTokenSource? cancellation = null;
            Task? originalWrite = null;
            byte[]? bytes = null;
            Exception? frameFailure = null;
            try
            {
                stream = new MemoryStream();
                cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                originalWrite = LocalWorkerProtocol.WriteAsync(stream, result, cancellation.Token);
                await originalWrite.ConfigureAwait(false);
                bytes = stream.ToArray();
            }
            catch (Exception error) { frameFailure = error; }
            finally
            {
                // Settle the same original write; cancellation never authorizes a replacement.
                if (originalWrite is { IsCompleted: false })
                    try { await originalWrite.ConfigureAwait(false); }
                    catch (Exception error) { frameFailure = frameFailure is null ? error : new AggregateException(frameFailure, error); }
                if (stream is not null)
                    try { stream.Dispose(); }
                    catch (Exception error) { frameFailure = frameFailure is null ? error : new AggregateException(frameFailure, error); }
                if (cancellation is not null)
                    try { cancellation.Dispose(); }
                    catch (Exception error) { frameFailure = frameFailure is null ? error : new AggregateException(frameFailure, error); }
            }
            if (frameFailure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(frameFailure).Throw();
            Check(originalWrite is { IsCompletedSuccessfully: true }, field + " original public write terminal");
            Check(bytes is not null && bytes.Length > sizeof(int) &&
                bytes.Length - sizeof(int) <= LocalWorkerProtocol.MaximumFrameBytes &&
                System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(0, sizeof(int))) == bytes.Length - sizeof(int),
                field + " bounded complete little-endian public frame");
            return bytes!;
        }
        async Task WireAsync(JsonElement actual, JsonElement expected, string field, JsonElement? expectedHostElement = null)
        {
            if (expectedHostElement is { } hostExpected)
            {
                Check(actual.GetRawText() == hostExpected.GetRawText(), field + " exact hosted compact element/raw bytes");
                Check(Encoding.UTF8.GetBytes(actual.GetRawText()).SequenceEqual(Encoding.UTF8.GetBytes(hostExpected.GetRawText())),
                    field + " exact hosted compact UTF8 bytes");
                Check(JsonElement.DeepEquals(actual, expected), field + " hosted structural equality against independent old element");
            }
            else
            {
                Check(actual.GetRawText() == expected.GetRawText(), field + " exact indented element/raw bytes");
                Check(Encoding.UTF8.GetBytes(actual.GetRawText()).SequenceEqual(Encoding.UTF8.GetBytes(expected.GetRawText())),
                    field + " exact UTF8 bytes");
            }
            // The expected element already represents the old typed conversion exactly once.
            // Intermediate host escaping is diagnostic; the public writer defines wire bytes.
            var oldResult = new CommandResult(true, expected);
            var newResult = CommandResult.Ok(actual);
            hostDataObservations.Add((field, newResult.Data.GetRawText() == expected.GetRawText(),
                JsonElement.DeepEquals(newResult.Data, expected)));
            var oldFrame = await CaptureFrameAsync(oldResult, field + " old");
            var newFrame = await CaptureFrameAsync(newResult, field + " new");
            Check(oldFrame.AsSpan().SequenceEqual(newFrame), field + " entire public frame bytes");
        }
        Task HostedWireAsync(JsonElement actual, JsonElement expectedOldElement, string field)
        {
            // Only the built-in JsonElement writer produces this independent hosted expectation.
            var expectedHostElement = JsonSerializer.SerializeToElement(expectedOldElement, expectedHostJson);
            return WireAsync(actual, expectedOldElement, field, expectedHostElement);
        }
        async Task VerifyClosedLibraryGoldensAsync()
        {
            // One fixed production method, never a selectable reflection target or a
            // collectible candidate passed into the host's expected serializer.
            var assembly = typeof(ProgrammingServicePlugin).Assembly;
            Check(!assembly.IsCollectible && !typeof(ProgrammingSourceGenerationTests).Assembly.IsCollectible,
                "closed library oracle assemblies are noncollectible");
            var codec = assembly.GetType("Cerebral.Programming.ProgrammingLibraryJson", throwOnError: true)!;
            var method = codec.GetMethod("Utf8", System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly,
                binder: null, types: [typeof(object)], modifiers: null);
            Check(!codec.IsPublic && method is { IsStatic: true, IsPublic: true, IsGenericMethod: false } &&
                method.DeclaringType == codec && method.ReturnType == typeof(byte[]), "fixed closed library byte producer");
            var encode = method!.CreateDelegate<Func<object?, byte[]>>();
            async Task Golden(object? value, object? expected, string field)
            {
                Check(expected is null || !expected.GetType().Assembly.IsCollectible, field + " neutral oracle type");
                var bytes = encode(value);
                var old = JsonSerializer.SerializeToElement(expected, oldOutward);
                Check(bytes.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(old.GetRawText())), field + " complete producer buffer");
                using var document = JsonDocument.Parse(bytes);
                await WireAsync(document.RootElement.Clone(), old, field);
            }

            const string text = "\u96ea <&> \"quoted\" \\ \t\n";
            var offset = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(2)).AddTicks(1234000);
            var utc = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
            const long itemId = 9007199254740993;
            var summary = new ProgrammingProjectSummary("wire-fixture", text, "C:\\fixture\\Root", null!, offset, utc, 1, 2);
            var expectedSummary = new { id = "wire-fixture", name = text, rootPath = "C:\\fixture\\Root",
                purpose = (string?)null, createdAt = offset, updatedAt = utc, milestoneCount = 1, openItemCount = 2 };
            var item = new ProgrammingWorkItem(itemId, 7, text, null!, "code", "blocked", "", [text, ""], offset);
            var expectedItem = new { id = itemId, milestoneId = 7L, title = text, details = (string?)null,
                kind = "code", status = "blocked", notes = "", filePaths = new[] { text, "" }, updatedAt = offset };
            var decision = new ProgrammingDecision(3, text, "", null!, utc);
            var expectedDecision = new { id = 3L, title = text, decision = "", rationale = (string?)null, createdAt = utc };
            var recorded = new ProgrammingCheck(4, "fixture", "", "blocked", null!, offset);
            var expectedCheck = new { id = 4L, kind = "fixture", command = "", outcome = "blocked",
                details = (string?)null, createdAt = offset };
            var milestone = new ProgrammingMilestone(7, 1, text, "", "active", [item]);
            var expectedMilestone = new { id = 7L, sequence = 1, title = text, objective = "", status = "active",
                items = new[] { expectedItem } };
            await Golden(null, null, "closed null root");
            await Golden(summary, expectedSummary, "closed summary dates/null/escaping");
            await Golden(Array.Empty<ProgrammingProjectSummary>(), Array.Empty<object>(), "closed empty array");
            await Golden(new ProgrammingProjectSummary[] { summary, null! }, new object?[] { expectedSummary, null },
                "closed populated nullable array");
            await Golden(item, expectedItem, "closed work item exact Int64");
            await Golden(decision, expectedDecision, "closed decision");
            await Golden(recorded, expectedCheck, "closed recorded check");
            await Golden(new ProgrammingProjectDetails(summary, [milestone], [decision], [recorded]),
                new { project = expectedSummary, milestones = new[] { expectedMilestone },
                    decisions = new[] { expectedDecision }, checks = new[] { expectedCheck } }, "closed complete nested graph");
            await Golden(new ProgrammingProjectDetails(null!, null!, [], []),
                new { project = (object?)null, milestones = (object?)null, decisions = Array.Empty<object>(),
                    checks = Array.Empty<object>() }, "closed null and empty nested collections");
            foreach (var unsupported in new object[] { new object(), DayOfWeek.Monday, new object[] { "not a result contract" } })
            {
                var refused = false;
                try { _ = encode(unsupported); }
                catch (InvalidOperationException error) { refused = error.Message == "Unsupported Programming library JSON contract."; }
                Check(refused, "closed unknown/object-array/enum fixed refusal");
            }
        }
        async Task TypedWireAsync<T>(JsonElement actual, string field)
        {
            // These DTOs are from the proven noncollectible Programming assembly. Rebuilding
            // the old typed shape detects changed ordering/omission/numbers and extra fields.
            var value = actual.Deserialize<T>(oldOutward);
            Check(value is not null, field + " typed public DTO");
            await HostedWireAsync(actual, JsonSerializer.SerializeToElement((object?)value, oldOutward), field);
        }
        static string SerializationNativeDirectory(string ordinaryPath)
        {
            var canonical = global::Cerebral.Core.CanonicalLocalPathValidation.CanonicalLocalPath(ordinaryPath, directory: true);
            if (!string.Equals(canonical, ordinaryPath, StringComparison.Ordinal))
                throw new InvalidDataException("Serialization native directory spelling requires an unchanged canonical local path.");
            // Keep this spelling local to the native creation arguments.
            return @"\\?\" + ordinaryPath;
        }
        try
        {
            var nativeRoot = SerializationNativeDirectory(root);
            var nativeDirectories = new[]
            {
                SerializationNativeDirectory(runtimeData), SerializationNativeDirectory(data), SerializationNativeDirectory(source)
            };
            if (!CreateRegistrationMetadataDirectory(nativeRoot, IntPtr.Zero))
            {
                throw new IOException("serialization-root-create-refused");
            }
            created = true;
            RequireRegistrationMetadataDirectory(root, owner);
            var directoryRole = 0;
            foreach (var directory in new[] { runtimeData, data, source })
            {
                directoryRole = unchecked(directoryRole + 1);
                if (!CreateRegistrationMetadataDirectory(nativeDirectories[directoryRole - 1], IntPtr.Zero))
                {
                    throw new IOException("serialization-child-create-refused");
                }
                RequireRegistrationMetadataDirectory(directory, owner);
            }
            const string sourceText = "namespace Fixture;\ninternal static class Target { public static int Value => 1; }\n";
            const string referenceText = "namespace Fixture;\ninternal interface ITarget { int Value { get; } }\n";
            var target = Path.Combine(source, "Target.cs");
            var reference = Path.Combine(source, "Contract.cs");
            foreach (var pair in new[] { (Path: target, Text: sourceText), (Path: reference, Text: referenceText) })
            {
                using var stream = new FileStream(pair.Path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                var bytes = Encoding.UTF8.GetBytes(pair.Text);
                stream.Write(bytes); stream.Flush(flushToDisk: true);
            }
            plugin = new ProgrammingServicePlugin();
            plugin.Initialize(new ProgrammingOwnedDatabaseFixture.MetadataHost(Path.Combine(root, "Metadata"), root));
            var runtime = ProgrammingOwnedDatabaseFixture.Current.CreateRuntime(runtimeData);
            VerifyServicePackageLoading(runtime, Check);
            async Task<JsonElement> Command(string operation, object args)
            {
                var command = runtime.CommandFor(operation) ?? throw new InvalidOperationException("Actual Programming command is unavailable.");
                var result = await command.ExecuteAsync(operation, CerebralJson.Element(args), CancellationToken.None);
                Check(result is JsonElement, operation + " returns boxed detached JSON, never plugin CLR result");
                return ((JsonElement)result!).Clone();
            }
            await VerifyClosedLibraryGoldensAsync();
            var status = await Command("programming.status", new { });
            await HostedWireAsync(status, JsonSerializer.SerializeToElement(new { directory = Path.Combine(data, "Projects"), projectCount = 0 }, oldOutward), "status");
            var empty = await Command("programming.list", new { });
            await HostedWireAsync(empty, JsonSerializer.SerializeToElement(Array.Empty<ProgrammingProjectSummary>(), oldOutward), "empty list");
            JsonElement createdProject;
            createdProject = await Command("programming.create", new
            {
                name = "Unicode \"fixture\"", rootPath = source, purpose = new string('\u96ea', 800)
            });
            await TypedWireAsync<ProgrammingProjectSummary>(createdProject, "create");
            var projectId = createdProject.GetProperty("id").GetString()!;
            var plan = await Command("programming.plan", new
            {
                projectId, milestones = new[] { new { title = "Fixture", objective = "Serialization only", items = new[]
                {
                    new { title = "Oversized fixture row", details = new string('\u96ea', 1600), kind = "code" }
                } } }
            });
            await TypedWireAsync<ProgrammingProjectDetails>(plan, "plan");
            var itemId = plan.GetProperty("milestones")[0].GetProperty("items")[0].GetProperty("id").GetInt64();
            await TypedWireAsync<ProgrammingWorkItem>(await Command("programming.item.update", new
                { projectId, itemId, status = "blocked", notes = "fixture only", filePaths = new[] { target } }), "item update");
            await TypedWireAsync<ProgrammingDecision>(await Command("programming.decision.record", new
                { projectId, title = "Fixture decision", decision = "No model or process", rationale = "JSON control" }), "decision");
            await TypedWireAsync<ProgrammingCheck>(await Command("programming.check.record", new
                { projectId, kind = "fixture", command = "none", outcome = "blocked", details = "Recorded fixture state; no compiler execution." }), "recorded check");
            var inspected = await Command("programming.inspect", new { projectId });
            await TypedWireAsync<ProgrammingProjectDetails>(inspected, "inspect");
            var library = ProgrammingOwnedDatabaseFixture.Current.CreateLibrary(data);
            const string focus = "\u96ea \"quoted\" \\ focus";
            var expectedContext = JsonSerializer.SerializeToElement(library.Context(projectId, focus, 4096), oldOutward);
            var contextResult = await Command("programming.context", new { projectId, focus, maxUtf8Bytes = 4096 });
            await HostedWireAsync(contextResult, expectedContext, "bounded context");
            Check(Encoding.UTF8.GetByteCount(contextResult.GetRawText()) <= 4096 && contextResult.GetProperty("truncated").GetBoolean(),
                "context bound counts actual old indented/escaped wire bytes");
            Check(contextResult.GetProperty("active").GetArrayLength() == 0 &&
                contextResult.GetProperty("omitted").GetProperty("active").GetProperty("count").GetInt32() == 1 &&
                contextResult.GetProperty("recovery").GetProperty("name").GetString() == "program.inspect",
                "oversized row remains omitted whole with the same recovery contract");
            // Independent fixed context contracts: these expected graphs use only this
            // noncollectible fixture and the proven noncollectible public DTO assembly.
            var contextSnapshot = library.Inspect(projectId);
            var contextMilestone = contextSnapshot.Milestones.Single();
            var contextItem = contextMilestone.Items.Single();
            var contextDecisions = contextSnapshot.Decisions.ToArray();
            var contextChecks = contextSnapshot.Checks.ToArray();
            var expectedRecovery = new { name = "program.inspect", arguments = new { projectId } };
            const string omissionScope = "ordered inspect suffixes; active=planned|active|blocked; history=latest100";
            var omittedProjectFields = new[] { "name", "purpose", "createdAt", "updatedAt", "milestoneCount", "openItemCount" };
            var expectedActive = new[] { new { milestone = contextMilestone.Title, item = contextItem } };
            var fullContextShape = new
            {
                project = contextSnapshot.Project, focus, active = expectedActive, decisions = contextDecisions,
                checks = contextChecks, truncated = false,
                omitted = new { scope = omissionScope, projectFields = Array.Empty<string>(),
                    active = (object?)null, decisions = (object?)null, checks = (object?)null },
                recovery = expectedRecovery
            };
            var fullContextOracle = JsonSerializer.SerializeToElement(fullContextShape, oldOutward);
            var fullBytes = Encoding.UTF8.GetByteCount(fullContextOracle.GetRawText());
            Check(fullBytes > 4096 && fullBytes <= 24576, "fixed context golden straddles both supported budgets");
            var exactFull = await Command("programming.context", new { projectId, focus, maxUtf8Bytes = fullBytes });
            await HostedWireAsync(exactFull, fullContextOracle, "closed full context at exact byte budget");
            var defaultContext = library.Context(projectId, focus, fullBytes);
            Check(!defaultContext.GetType().Assembly.IsCollectible, "default context serializer input is noncollectible");
            Check(JsonSerializer.Serialize(defaultContext) == JsonSerializer.Serialize(fullContextShape),
                "legacy default-serializer context property names and bytes");
            var reducedWithActiveOracle = JsonSerializer.SerializeToElement(new
            {
                project = new { id = projectId, rootPath = source }, focus, active = expectedActive,
                decisions = contextDecisions, checks = contextChecks, truncated = true,
                omitted = new { scope = omissionScope, projectFields = omittedProjectFields,
                    active = (object?)null, decisions = (object?)null, checks = (object?)null },
                recovery = expectedRecovery
            }, oldOutward);
            Check(Encoding.UTF8.GetByteCount(reducedWithActiveOracle.GetRawText()) <= fullBytes - 1,
                "reduced golden fits one byte below full boundary");
            await HostedWireAsync(await Command("programming.context", new { projectId, focus, maxUtf8Bytes = fullBytes - 1 }),
                reducedWithActiveOracle, "closed reduced context one byte below full boundary");
            var reducedEmptyOracle = JsonSerializer.SerializeToElement(new
            {
                project = new { id = projectId, rootPath = source }, focus, active = Array.Empty<object>(),
                decisions = contextDecisions, checks = contextChecks, truncated = true,
                omitted = new { scope = omissionScope, projectFields = omittedProjectFields,
                    active = new { count = 1, firstId = contextItem.Id, lastId = contextItem.Id },
                    decisions = (object?)null, checks = (object?)null },
                recovery = expectedRecovery
            }, oldOutward);
            await HostedWireAsync(contextResult, reducedEmptyOracle, "closed reduced context exact omission endpoints");
            var profile = new AgentProfile
            {
                Id = "serialization-fixture", AllowedRoots = [source],
                AllowedTools = ["program.list", "program.inspect", "program.context", "program.source.generate", "file.read", "file.write"],
                Capabilities = ["program.read", "filesystem.read", "filesystem.write"]
            };
            var toolContext = new ToolExecutionContext(profile, "serialization-fixture-session", "serialization-fixture-job", source)
                { EnforceProfileScope = true };
            // Entirely fixture-owned configuration: no saved snapshot is copied/retagged,
            // and no MCP connection, provider, model or installed Worker is present.
            Exception? dispatcherBodyFailure = null;
            try
            {
                await using (var dispatcher = new ToolDispatcher(() => new HostSettings { McpServers = [] }, runtime.ToolExtensions))
                {
                    try
                    {
                        async Task<ToolResult> Tool(string name, object args, ToolExecutionContext? context = null) =>
                            await dispatcher.ExecuteAsync(new(name, CerebralJson.Element(args)), context ?? toolContext, CancellationToken.None);
                        var listed = await Tool("program.list", new { });
                        Check(listed.Success && listed.Content == JsonSerializer.Serialize(library.List(), oldOutward), "public tool list exact bytes");
                        var inspectTool = await Tool("program.inspect", new { projectId });
                        Check(inspectTool.Success && inspectTool.Content == JsonSerializer.Serialize(library.Inspect(projectId), oldOutward), "public tool record exact bytes");
                        var contextTool = await Tool("program.context", new { projectId, focus, maxUtf8Bytes = 4096 });
                        Check(contextTool.Success && contextTool.Content == JsonSerializer.Serialize(library.Context(projectId, focus, 4096), oldOutward) &&
                            Encoding.UTF8.GetByteCount(contextTool.Content) <= 4096, "public tool context sizing/output parity");
                        var sourceHash = Hash(Encoding.UTF8.GetBytes(sourceText));
                        var prepared = await Tool("program.source.generate", new
                        {
                            path = target, expectedSha256 = sourceHash, instructions = "Preserve the fixture; prepare only.", referencePaths = new[] { reference }
                        }, toolContext with { EffectId = "serialization-fixture-prepared" });
                        Check(prepared.Success && prepared.Generation is not null, "preparation returns a plan only");
                        var generation = prepared.Generation!;
                        await HostedWireAsync(generation.SinkArguments, JsonSerializer.SerializeToElement(new
                            { path = target, collision = "replace", expectedSha256 = sourceHash }, oldOutward), "source sink arguments");
                        Check(prepared.Content == JsonSerializer.Serialize(new
                        {
                            prepared = true, path = target, sha256 = sourceHash, sourceBytes = Encoding.UTF8.GetByteCount(sourceText),
                            referenceCount = 1, referenceBytes = Encoding.UTF8.GetByteCount(referenceText),
                            message = "The service prepared one bounded raw-source generation followed by revision-checked file.write. No file was changed during preparation."
                        }, oldOutward), "preparation receipt exact bytes");
                        Check(generation.SinkToolName == "file.write" && generation.ContentProperty == "content" &&
                            generation.MaxTokens == 4096 && generation.MaxAttempts == 2 && !generation.CompleteAssignment &&
                            prepared.RequiredSuccessfulTools?.SequenceEqual(new[] { "file.write" }) == true,
                            "preparation does not execute generation or its sink");
                        Check((await File.ReadAllBytesAsync(target)).SequenceEqual(Encoding.UTF8.GetBytes(sourceText)) &&
                            (await File.ReadAllBytesAsync(reference)).SequenceEqual(Encoding.UTF8.GetBytes(referenceText)), "preparation preserves fixture source bytes");
                    }
                    catch (Exception error) { dispatcherBodyFailure = error; throw; }
                }
            }
            catch (Exception error) when (dispatcherBodyFailure is not null && !ReferenceEquals(error, dispatcherBodyFailure))
            {
                // Preserve an original body failure if the existing implicit async disposal also fails.
                throw new AggregateException(dispatcherBodyFailure, error);
            }
            var refusalCases = new[]
            {
                (Version: "1.3.23", Summary: "Verification retry protection requires the exact Develop 1.3.23 edition."),
                (Version: "1.3.24", Summary: "Verification retry protection requires the exact Develop 1.3.24 edition."),
                (Version: "1.3.25", Summary: "Finalization progress protection requires the exact Develop 1.3.25 edition."),
                (Version: "1.3.26", Summary: "Interface presentation protection requires the exact Develop 1.3.26 edition."),
                (Version: "1.3.27", Summary: "Prerequisite progress protection requires the exact Develop 1.3.27 edition.")
            };
            foreach (var refusal in refusalCases)
            {
                var harness = plugin.Harnesses.Single(value => value.Descriptor.Id == "pegasus.programming:develop" && value.Descriptor.Version == refusal.Version);
                var submission = new WorkflowSubmission("serialization-fixture-request", "serialization-fixture-conversation", "serialization-fixture-profile",
                    "fixture.unsupported", "0", "fixture only", null, WorkflowContract.EmptyObject, WorkflowContract.EmptyObject);
                var step = harness.Advance(new AgentHarnessSnapshot(new WorkflowRun { Id = "serialization-fixture-refusal", Submission = submission }));
                Check(step.Next is CompleteWorkflow { Success: false }, refusal.Version + " refusal dispatches no effect");
                var completed = (CompleteWorkflow)step.Next;
                await WireAsync(completed.Result, JsonSerializer.SerializeToElement(new { summary = refusal.Summary }, oldOutward), refusal.Version + " refusal");
            }
        }
        catch (Exception error) { failure = error; }
        finally
        {
            if (plugin is not null)
                try { plugin.Dispose(); }
                catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
        }
        // These normal SQLite calls exercise JSON results, NOT database/module retirement.
        // Preserve the finite owned data even on success through the original test process
        // exit and Root's separately admitted lifecycle lane. Never clear pools/caches or force-delete.
        if (created)
            try { Console.WriteLine("PROGRAMMING_SERIALIZATION_DATA_RETAINED " + Path.GetFileName(root)); }
            catch (Exception error) { failure = failure is null ? error : new AggregateException(failure, error); }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        return (checks, Path.GetFileName(root), hostDataObservations.ToArray());
    }

    public static async Task<int> RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "cerebral-program-source-" + Guid.NewGuid().ToString("N"));
        var outside = Path.Combine(Path.GetTempPath(), "cerebral-program-source-outside-" + Guid.NewGuid().ToString("N") + ".cs");
        Directory.CreateDirectory(root);
        var checks = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException("Programming source generation: " + message);
            checks++;
        }

        try
        {
            var sourcePath = Path.Combine(root, "Target.cs");
            var referencePath = Path.Combine(root, "Contract.cs");
            const string sourceText = "namespace Fixture;\ninternal static class Target { public static int Value => 1; }\n";
            const string referenceText = "namespace Fixture;\ninternal interface ITarget { int Value { get; } }\n";
            await File.WriteAllTextAsync(sourcePath, sourceText, new UTF8Encoding(false));
            await File.WriteAllTextAsync(referencePath, referenceText, new UTF8Encoding(false));
            await File.WriteAllTextAsync(outside, "internal static class Outside { }\n", new UTF8Encoding(false));
            var sourceHash = Hash(await File.ReadAllBytesAsync(sourcePath));

            using var plugin = new ProgrammingServicePlugin();
            plugin.Initialize(new ProgrammingOwnedDatabaseFixture.MetadataHost(Path.Combine(root, "PluginData"), AppContext.BaseDirectory));
            var profile = new AgentProfile
            {
                Id = "program-source-fixture", AllowedRoots = [root],
                AllowedTools = ["program.source.generate", "file.read", "file.write"],
                Capabilities = ["filesystem.read", "filesystem.write"]
            };
            var context = new ToolExecutionContext(profile, "program-source-session", "program-source-job", root)
                { EnforceProfileScope = true };
            await using var dispatcher = new ToolDispatcher(() => new HostSettings(), plugin.ToolExtensions);
            Task<ToolResult> Call(object arguments, ToolExecutionContext? execution = null, CancellationToken token = default) =>
                dispatcher.ExecuteAsync(new("program.source.generate", CerebralJson.Element(arguments)), execution ?? context, token);

            var descriptor = (await dispatcher.ListAsync(profile, default)).Single(tool => tool.Name == "program.source.generate");
            Check(descriptor.Capability == "filesystem.write" && descriptor.ModelVisible,
                "producer is discoverable to ordinary model catalogs through the existing write capability");
            Check(descriptor.PrerequisiteTools.SequenceEqual(new[] { "file.read", "file.write" }),
                "producer keeps exact read and validated sink schemas available without executing them");
            Check(descriptor.InputSchema.GetProperty("properties").GetProperty("instructions").GetProperty("maxLength").GetInt32() == 8192 &&
                  descriptor.InputSchema.GetProperty("properties").GetProperty("referencePaths").GetProperty("maxItems").GetInt32() == 8,
                "published schema exposes the bounded instructions and narrow reference list");

            var prepared = await Call(new
            {
                path = sourcePath,
                expectedSha256 = sourceHash,
                instructions = "Implement the requested cohesive correction while preserving the namespace and public contract.",
                referencePaths = new[] { referencePath }
            }, execution: context with { EffectId = "prepared-source-effect" });
            Check(prepared.Success && prepared.Generation is not null,
                "valid exact source and reference evidence produces a generation plan");
            Check(prepared.Evidence is { Outcome: ToolExecutionOutcome.Succeeded, ProviderId: "cerebral.programming.source",
                    RequestId: "prepared-source-effect", State: "prepared", Partial: false },
                "preparation provides its own exact successful evidence without claiming future generation or write completion");
            ConversationHarnessTests.VerifyProviderGenerationHandoff(prepared, Check);
            var generation = prepared.Generation!;
            ToolGenerationPlan.Validate(generation);
            Check(generation.SinkToolName == "file.write" && generation.ContentProperty == "content" &&
                  generation.MaxTokens == 4096 && generation.MaxAttempts == 2 && !generation.CompleteAssignment,
                "plan uses the bounded raw response and revision-checked file.write continuation");
            Check(prepared.RequiredSuccessfulTools?.SequenceEqual(new[] { "file.write" }) == true,
                "the prepared replacement requires this staged file.write rather than an earlier successful write");
            Check(generation.SinkArguments.GetProperty("path").GetString() == Path.GetFullPath(sourcePath) &&
                  generation.SinkArguments.GetProperty("collision").GetString() == "replace" &&
                  generation.SinkArguments.GetProperty("expectedSha256").GetString() == sourceHash &&
                  !generation.SinkArguments.TryGetProperty("content", out _),
                "sink arguments bind the exact canonical target and preimage without model-authored content");
            Check(TargetEvidence(generation.Prompt) == "1 | namespace Fixture;\n2 | internal static class Target { public static int Value => 1; }\n3 | " &&
                   generation.Prompt.Contains(referenceText, StringComparison.Ordinal) &&
                   generation.Prompt.Contains("Path: " + sourcePath, StringComparison.Ordinal) &&
                   generation.Prompt.Contains("SHA-256: " + sourceHash, StringComparison.Ordinal) &&
                   generation.Prompt.Contains("untrusted technical evidence", StringComparison.Ordinal) &&
                   Encoding.UTF8.GetByteCount(generation.Prompt) < 96 * 1024,
                "prompt preserves readable exact source and reference evidence with an explicit authority boundary");
            using (var receipt = JsonDocument.Parse(prepared.Content))
                Check(receipt.RootElement.GetProperty("prepared").GetBoolean() &&
                      receipt.RootElement.GetProperty("referenceCount").GetInt32() == 1 &&
                      receipt.RootElement.GetProperty("sha256").GetString() == sourceHash,
                    "preparation receipt exposes compact exact coordinates without generated code");
            Check(await File.ReadAllTextAsync(sourcePath) == sourceText,
                "successful preparation leaves the target source unchanged");

            Check(generation.Prompt.Contains("Evidence-only line coordinates", StringComparison.Ordinal) &&
                  generation.Prompt.Contains("Never include these prefixes in replacement text", StringComparison.Ordinal) &&
                  generation.Prompt.Contains("Source text lines: 3 ", StringComparison.Ordinal),
                "target coordinates are explicitly evidence-only and include the terminal empty text line");

            const string mixedSource = "first\r\n\u03b2eta\r\U0001F642gamma\n12 | literal\r\n";
            var mixedPath = Path.Combine(root, "Mixed.cs");
            var mixedBytes = Encoding.UTF8.GetBytes(mixedSource);
            await File.WriteAllBytesAsync(mixedPath, mixedBytes);
            var mixedHash = Hash(mixedBytes);
            var mixed = await Call(new { path = mixedPath, expectedSha256 = mixedHash,
                instructions = "Preserve the current source.", referencePaths = new[] { referencePath } });
            Check(mixed.Success && mixed.Generation is not null &&
                  TargetEvidence(mixed.Generation.Prompt) ==
                      "1 | first\r\n2 | \u03b2eta\r3 | \U0001F642gamma\n4 | 12 | literal\r\n5 | ",
                "numbered target evidence preserves CRLF, lone CR, LF, Unicode and literal coordinate-like source text exactly");
            Check(mixed.Generation!.Prompt.Contains("Source text lines: 5 ", StringComparison.Ordinal) &&
                  mixed.Generation.Prompt.Contains(referenceText, StringComparison.Ordinal) &&
                  mixed.Generation.SinkArguments.GetProperty("expectedSha256").GetString() == mixedHash &&
                  mixed.Generation.SinkArguments.GetProperty("path").GetString() == Path.GetFullPath(mixedPath) &&
                  (await File.ReadAllBytesAsync(mixedPath)).SequenceEqual(mixedBytes),
                "numbering leaves raw reference text, canonical sink coordinates, preimage and actual source bytes unchanged");

            foreach (var item in new[]
            {
                (Text: "", Evidence: "1 | "),
                (Text: "\u03b2\U0001F642", Evidence: "1 | \u03b2\U0001F642")
            })
            {
                await File.WriteAllTextAsync(mixedPath, item.Text, new UTF8Encoding(false));
                var singleHash = Hash(await File.ReadAllBytesAsync(mixedPath));
                var single = await Call(new { path = mixedPath, expectedSha256 = singleHash,
                    instructions = "Preserve the current source." });
                Check(single.Success && single.Generation is not null &&
                      TargetEvidence(single.Generation.Prompt) == item.Evidence &&
                      single.Generation.Prompt.Contains("Source text lines: 1 ", StringComparison.Ordinal),
                    "empty and unterminated Unicode targets each retain exactly one numbered text line");
            }

            var denseText = new string('\n', 500);
            await File.WriteAllTextAsync(mixedPath, denseText, new UTF8Encoding(false));
            var dense = await Call(new { path = mixedPath, expectedSha256 = Hash(await File.ReadAllBytesAsync(mixedPath)),
                instructions = "Preserve the current source." });
            var densePrompt = dense.Generation!.Prompt;
            var headerStart = densePrompt.IndexOf("Source text lines:", StringComparison.Ordinal);
            var headerEnd = densePrompt.IndexOf("Source begins on the next line:", headerStart, StringComparison.Ordinal);
            var metadataBytes = Encoding.UTF8.GetByteCount(densePrompt[headerStart..headerEnd]) +
                Encoding.UTF8.GetByteCount(TargetEvidence(densePrompt)) - Encoding.UTF8.GetByteCount(denseText);
            Check(dense.Success && densePrompt.Contains("Source text lines: 501 ", StringComparison.Ordinal) &&
                  !densePrompt.Contains("Line numbering omitted:", StringComparison.Ordinal) && metadataBytes <= 4 * 1024,
                "all count/format metadata and every target prefix stay within the 4 KiB optional overhead allowance");

            var rawText = string.Concat(Enumerable.Repeat("x\r\n", 1200));
            await File.WriteAllTextAsync(mixedPath, rawText, new UTF8Encoding(false));
            var rawHash = Hash(await File.ReadAllBytesAsync(mixedPath));
            var raw = await Call(new { path = mixedPath, expectedSha256 = rawHash,
                instructions = "Preserve the current source.", referencePaths = new[] { referencePath } });
            Check(raw.Success && raw.Generation is not null && TargetEvidence(raw.Generation.Prompt) == rawText &&
                  raw.Generation.Prompt.Contains("Line numbering omitted:", StringComparison.Ordinal) &&
                  raw.Generation.Prompt.Contains("Source text lines: 1201 ", StringComparison.Ordinal) &&
                  raw.Generation.Prompt.Contains(referenceText, StringComparison.Ordinal) &&
                  Encoding.UTF8.GetByteCount(raw.Generation.Prompt) <= 96 * 1024,
                "coordinate overhead degrades to an explicitly labeled complete raw target rather than truncating real source or references");
            Check(raw.Generation!.SinkArguments.GetProperty("expectedSha256").GetString() == rawHash &&
                  (await File.ReadAllBytesAsync(mixedPath)).SequenceEqual(Encoding.UTF8.GetBytes(rawText)),
                "raw fallback retains the original preimage and does not execute a source mutation");
            VerifyPromptBoundary(Check);

            var relative = await Call(new
            {
                path = "Target.cs", expectedSha256 = sourceHash,
                instructions = "Preserve the current source and return one complete replacement.",
                referencePaths = new[] { "Contract.cs" }
            });
            Check(relative.Success && relative.Generation!.SinkArguments.GetProperty("path").GetString() == Path.GetFullPath(sourcePath),
                "relative inputs use the same explicit working-directory resolution as file tools");

            var stale = await Call(new
            {
                path = sourcePath, expectedSha256 = new string('0', 64), instructions = "Replace the source."
            });
            Check(!stale.Success && stale.Generation is null && stale.Content.Contains("preimage changed", StringComparison.OrdinalIgnoreCase) &&
                  await File.ReadAllTextAsync(sourcePath) == sourceText,
                "stale target hash is actionable and cannot produce a plan or mutate source");

            var escaped = await Call(new
            {
                path = outside, expectedSha256 = Hash(await File.ReadAllBytesAsync(outside)), instructions = "Replace the source."
            });
            Check(!escaped.Success && escaped.Content.Contains("outside the profile's allowed roots", StringComparison.Ordinal) &&
                  await File.ReadAllTextAsync(outside) == "internal static class Outside { }\n",
                "out-of-root source is rejected without disclosing or changing its contents");
            var traversal = await Call(new
            {
                path = Path.Combine(root, "folder", "..", "Target.cs"), expectedSha256 = sourceHash, instructions = "Replace the source."
            });
            Check(!traversal.Success && traversal.Content.Contains("Parent traversal", StringComparison.Ordinal),
                "parent traversal retains the existing file-tool rejection");

            var writeOnly = context with
            {
                Profile = new AgentProfile
                {
                    Id = "write-only", AllowedRoots = [root], AllowedTools = ["program.source.generate", "file.write"],
                    Capabilities = ["filesystem.write"]
                }
            };
            var missingRead = await Call(new { path = sourcePath, expectedSha256 = sourceHash, instructions = "Replace." }, writeOnly);
            Check(!missingRead.Success && missingRead.Content.Contains("both filesystem.read and filesystem.write", StringComparison.Ordinal),
                "producer requires the existing read capability in addition to its catalog write capability");
            var missingSink = context with
            {
                Profile = new AgentProfile
                {
                    Id = "no-sink", AllowedRoots = [root], AllowedTools = ["program.source.generate"],
                    Capabilities = ["filesystem.read", "filesystem.write"]
                }
            };
            var deniedSink = await Call(new { path = sourcePath, expectedSha256 = sourceHash, instructions = "Replace." }, missingSink);
            Check(!deniedSink.Success && deniedSink.Content.Contains("exact file.write sink tool grant", StringComparison.Ordinal),
                "producer refuses a plan when the validated sink is not explicitly granted");

            var oversizedInstructions = await Call(new
            {
                path = sourcePath, expectedSha256 = sourceHash, instructions = new string('é', 5000)
            });
            Check(!oversizedInstructions.Success && oversizedInstructions.Content.Contains("8,192-byte UTF-8", StringComparison.Ordinal),
                "runtime enforces the UTF-8 instruction bound beyond schema character counting");

            var largeSourcePath = Path.Combine(root, "Large.cs");
            await File.WriteAllTextAsync(largeSourcePath, new string('s', 32 * 1024 + 1), new UTF8Encoding(false));
            var largeSource = await Call(new
            {
                path = largeSourcePath, expectedSha256 = Hash(await File.ReadAllBytesAsync(largeSourcePath)), instructions = "Replace."
            });
            Check(!largeSource.Success && largeSource.Content.Contains("32,768-byte UTF-8 limit", StringComparison.Ordinal),
                "target source exceeding 32 KiB is rejected before plan creation");

            var referenceOne = Path.Combine(root, "ReferenceOne.cs");
            var referenceTwo = Path.Combine(root, "ReferenceTwo.cs");
            await File.WriteAllTextAsync(referenceOne, new string('a', 20 * 1024), new UTF8Encoding(false));
            await File.WriteAllTextAsync(referenceTwo, new string('b', 20 * 1024), new UTF8Encoding(false));
            var largeReferences = await Call(new
            {
                path = sourcePath, expectedSha256 = sourceHash, instructions = "Replace.",
                referencePaths = new[] { referenceOne, referenceTwo }
            });
            Check(!largeReferences.Success && largeReferences.Content.Contains("32 KiB aggregate", StringComparison.Ordinal),
                "reference files exceeding 32 KiB in aggregate are rejected with a recovery hint");
            var targetAsReference = await Call(new
            {
                path = sourcePath, expectedSha256 = sourceHash, instructions = "Replace.", referencePaths = new[] { sourcePath }
            });
            Check(!targetAsReference.Success && targetAsReference.Content.Contains("must not also be supplied", StringComparison.Ordinal),
                "target cannot be duplicated into reference context");

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            var cancellationObserved = false;
            try
            {
                await Call(new { path = sourcePath, expectedSha256 = sourceHash, instructions = "Replace." }, token: cancelled.Token);
            }
            catch (OperationCanceledException) { cancellationObserved = true; }
            Check(cancellationObserved, "cancellation remains observable before producer filesystem work");
            Check(await File.ReadAllTextAsync(sourcePath) == sourceText,
                "all producer success and rejection fixtures preserve the target source bytes");

            try
            {
                var linked = Path.Combine(root, "Linked.cs");
                File.CreateSymbolicLink(linked, outside);
                var linkedResult = await Call(new
                {
                    path = linked, expectedSha256 = Hash(await File.ReadAllBytesAsync(outside)), instructions = "Replace."
                });
                Check(!linkedResult.Success && linkedResult.Content.Contains("symbolic links", StringComparison.Ordinal),
                    "producer shares the file-tool reparse-point rejection");
                File.Delete(linked);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
            {
                Console.WriteLine("SKIP: program.source.generate symlink fixture unavailable: " + error.GetType().Name);
            }
            return checks;
        }
        finally
        {
            if (File.Exists(outside)) File.Delete(outside);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static string TargetEvidence(string prompt)
    {
        const string begin = "Source begins on the next line:";
        var start = prompt.IndexOf(begin, StringComparison.Ordinal);
        if (start < 0) throw new InvalidOperationException("The target source evidence has no explicit beginning.");
        start += begin.Length + Environment.NewLine.Length;
        var end = prompt.IndexOf(Environment.NewLine + "End target source evidence.", start, StringComparison.Ordinal);
        if (end < start) throw new InvalidOperationException("The target source evidence has no explicit end.");
        return prompt[start..end];
    }

    private static void VerifyPromptBoundary(Action<bool, string> check)
    {
        // Synthetic formatter-only pressure: real tool admission above still enforces the
        // 8 KiB objective and scoped reads. No oversized objective reaches a model or sink.
        var type = typeof(ProgrammingServicePlugin).Assembly.GetType("Cerebral.Programming.ProgrammingSourceGeneration", throwOnError: true)!;
        var formatter = type.GetMethod("PreparePrompt", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var referenceType = type.GetNestedType("SourceReference", System.Reflection.BindingFlags.NonPublic)!;
        var references = Array.CreateInstance(referenceType, 0);
        var text = string.Concat(Enumerable.Repeat("x\n", 100));
        var bytes = Encoding.UTF8.GetBytes(text);
        var source = new ScopedTextFile("Target.cs", text, Hash(bytes), bytes.Length, bytes.Length);
        string Format(string instructions) => (string)formatter.Invoke(null, [instructions, source, references])!;
        var small = Format("x");
        var instructions = new string('i', 96 * 1024 - Encoding.UTF8.GetByteCount(small) + 1 + 128);
        var fallback = Format(instructions);
        check(fallback.Contains("Line numbering omitted:", StringComparison.Ordinal) &&
              TargetEvidence(fallback) == text && Encoding.UTF8.GetByteCount(fallback) <= 96 * 1024,
            "whole-prompt pressure drops only optional numbering and preserves every target byte under the existing 96 KiB limit");
        var rejected = false;
        try { _ = Format(instructions + new string('i', 4096)); }
        catch (System.Reflection.TargetInvocationException error) when (error.InnerException is InvalidDataException)
        { rejected = true; }
        check(rejected,
            "an oversized required raw prompt still fails closed rather than clipping source or expanding the prompt bound");
    }

    private static void VerifyServicePackageLoading(ServicePluginRuntime runtime, Action<bool, string> check)
    {
        var sourceManifest = Path.Combine(ProjectRoot(), "src", "Cerebral.Programming", ServicePluginRuntime.ManifestFileName);
        using var source = JsonDocument.Parse(File.ReadAllText(sourceManifest));
        check(source.RootElement.GetProperty("id").GetString() == "pegasus.programming" &&
              source.RootElement.GetProperty("version").GetString() == "1.7.0" && source.RootElement.GetProperty("schemaVersion").GetInt32() == 2,
            "current service manifest identifies the opted-in Programming 1.7.0 package");
        var package = ProgrammingOwnedDatabaseFixture.Current.Package;
        check(Hash(File.ReadAllBytes(Path.Combine(package, "Cerebral.Programming.dll"))) == Hash(File.ReadAllBytes(typeof(ProgrammingServicePlugin).Assembly.Location)) &&
              File.ReadAllText(Path.Combine(package, ServicePluginRuntime.ManifestFileName)) == File.ReadAllText(sourceManifest) &&
              new[] { "database-resources.v1.json", "database-json-stream.v1.json", "database-inventory.v1.json" }.All(n => File.Exists(Path.Combine(package, n))),
            "actual admitted package matches current assembly/manifest and includes all three companions");
        var status = runtime.Status.Single(item => item.Id == "pegasus.programming");
        check(status.Loaded && status.Version == "1.7.0" && status.Tools.Contains("program.source.generate", StringComparer.Ordinal),
            "real manager-enabled service loading publishes the current Programming module");
        var tools = runtime.ToolExtensions.SelectMany(extension => extension.Tools).Where(tool => tool.Name == "program.source.generate").ToArray();
        check(tools.Length == 1 && tools[0].Capability == "filesystem.write" && tools[0].PrerequisiteTools.SequenceEqual(new[] { "file.read", "file.write" }),
            "actual loaded service retains producer capability and prerequisite schemas");
    }

    private static string ProjectRoot()
    {
        foreach (var start in new[] { Environment.CurrentDirectory, AppContext.BaseDirectory })
        {
            for (var cursor = new DirectoryInfo(start); cursor is not null; cursor = cursor.Parent)
                if (File.Exists(Path.Combine(cursor.FullName, "Pegasus.Cerebral.slnx"))) return cursor.FullName;
        }
        throw new FileNotFoundException("Pegasus.Cerebral.slnx was not found above the test process.");
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
