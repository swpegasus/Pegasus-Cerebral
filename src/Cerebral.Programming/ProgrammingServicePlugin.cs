using System.Text.Json;
using Cerebral.Contracts.Agents;
using Cerebral.Contracts.Context;
using Cerebral.Contracts.Workflows;
using Cerebral.Core;

namespace Cerebral.Programming;

public sealed class ProgrammingServicePlugin : IServicePlugin, IAgentHarnessModule, IServiceWorkflowContextModule, IWorkflowModule
{
    private readonly ProgrammingCompilerContextContribution compilerContext = new();
    public IReadOnlyList<IWorkflowContextContribution> ContextContributions => [compilerContext];
    string IWorkflowModule.Id => "pegasus.programming";
    IReadOnlyList<IWorkflowDefinition> IWorkflowModule.Workflows => [];
    IReadOnlyList<IWorkflowCommandHandler> IWorkflowModule.Commands => [compilerContext];
    public IReadOnlyList<IAgentHarness> Harnesses { get; } = [new ProgrammingAgentHarness(), new ProgrammingPreparedInterventionHarness(), new ProgrammingVerificationRetryHarness(), new ProgrammingVerificationRetryHarness(runArguments: true), new ProgrammingFinalizationProgressHarness(), new ProgrammingInterfacePresentationHarness(), new ProgrammingPrerequisiteProgressHarness(), new ProgrammingAgentHarness(staged: true), new ProgrammingTaskWorkflowAdapter()];
    private ProgrammingLibrary? library;
    private bool disposed;
    private Exception? disposeFailure;
    public IReadOnlyList<IToolExtension> ToolExtensions { get; private set; } = [];
    public IReadOnlyList<IServiceCommandExtension> CommandExtensions { get; private set; } = [];
    public void Initialize(IServicePluginHost host)
    {
        if (disposed || library is not null) throw new InvalidOperationException("Pegasus Programming is already initialized or disposed.");
        if (host is not IServiceOwnedDatabaseInventoryHostV1 resources) throw new InvalidOperationException("Pegasus Programming requires admitted database inventory resources.");
        library = new(host.DataDirectory, resources.AcquireDatabaseInventoryLibrary("projects"));
        ToolExtensions = [new ProgrammingTools(library)]; CommandExtensions = [new ProgrammingCommands(library)];
    }
    public void Dispose()
    {
        if (disposed) { if (disposeFailure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(disposeFailure).Throw(); return; }
        disposed = true;
        try { library?.Dispose(); library = null; }
        catch (Exception error) { disposeFailure = error; throw; }
        finally { ToolExtensions = []; CommandExtensions = []; }
    }

    private sealed class ProgrammingCommands(ProgrammingLibrary library) : IServiceCommandExtension
    {
        public IReadOnlyList<string> Operations { get; } = ["programming.status", "programming.list", "programming.create", "programming.inspect", "programming.plan", "programming.item.update", "programming.decision.record", "programming.check.record", "programming.context"];
        public async Task<object?> ExecuteAsync(string operation, JsonElement args, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested(); object result = operation switch
            {
                "programming.status" => await library.StatusAsync(cancellationToken).ConfigureAwait(false),
                "programming.list" => await library.ListAsync(cancellationToken).ConfigureAwait(false),
                "programming.create" => await library.CreateAsync(Text(args, "name"), Text(args, "rootPath"), Optional(args, "purpose"), cancellationToken).ConfigureAwait(false),
                "programming.inspect" => await library.InspectAsync(Text(args, "projectId"), cancellationToken).ConfigureAwait(false),
                "programming.plan" => await library.SavePlanAsync(Text(args, "projectId"), Plan(args), cancellationToken).ConfigureAwait(false),
                "programming.item.update" => await library.UpdateItemAsync(Text(args, "projectId"), Long(args, "itemId"), Text(args, "status"), Optional(args, "notes"), Strings(args, "filePaths"), cancellationToken).ConfigureAwait(false),
                "programming.decision.record" => await library.RecordDecisionAsync(Text(args, "projectId"), Text(args, "title"), Text(args, "decision"), Optional(args, "rationale"), cancellationToken).ConfigureAwait(false),
                "programming.check.record" => await library.RecordCheckAsync(Text(args, "projectId"), Text(args, "kind"), Optional(args, "command"), Text(args, "outcome"), Optional(args, "details"), cancellationToken).ConfigureAwait(false),
                "programming.context" => await library.ContextAsync(Text(args, "projectId"), Optional(args, "focus"), Integer(args, "maxUtf8Bytes", 16 * 1024), cancellationToken).ConfigureAwait(false),
                _ => throw new ArgumentException("Unknown programming command.")
            }; return ProgrammingLibraryJson.Element(result);
        }
    }

    private sealed class ProgrammingTools : IToolExtension
    {
        private readonly ProgrammingLibrary library;
        public ProgrammingTools(ProgrammingLibrary library) { this.library = library; }
        public IReadOnlyList<ToolDescriptor> Tools { get; } =
        [
            Tool("program.list", "List durable programming workspaces and their opaque project IDs.", "program.read",
                Schema("""
                {
                  "type": "object",
                  "properties": {},
                  "required": [],
                  "additionalProperties": false
                }
                """)),
            Tool("program.inspect", "Inspect one programming workspace plan, work items, recent decisions, and recent checks without loading source files.", "program.read",
                Schema("""
                {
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
                }
                """)),
            Tool("program.context", "Assemble bounded current programming context for one task. Source files remain available through Cerebral file tools.", "program.read",
                Schema("""
                {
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
                }
                """), ["program.inspect"]),
            Tool("program.plan", "Save the first milestone and work-item plan for a programming project. Plans guide execution and are not substituted for file, build, test, or runtime receipts.", "program.write",
                Schema("""
                {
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
                }
                """), ["program.inspect"]),
            Tool("program.item.update", "Update one exact work item after real progress or a blocker. Include relevant paths but keep source and command output in their owned tools.", "program.write",
                Schema("""
                {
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
                }
                """), ["program.inspect"]),
            Tool("program.decision.record", "Record a durable architecture or product decision and its rationale.", "program.write",
                Schema("""
                {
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
                }
                """), ["program.inspect"]),
            Tool("program.check.record", "Record the compact outcome of a real build, test, runtime, review, or diagnostic check. Execute the check through the appropriate Cerebral tool first.", "program.check",
                Schema("""
                {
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
                }
                """), ["program.inspect"]),
            Tool(ProgrammingSourceStructure.Name, "Inspect current C# namespace/type/member boundaries and enclosing scopes at a physical line. Requires a fresh file.read SHA. Returns at most 4 KiB of syntax evidence with omissions, recovery and conditional-options caveats; eligible ranges describe isolated complete declarations, never semantic repair safety or verification. Optional proposedEdit adds exact-draft lexical and current statement/initializer boundary evidence for reconsideration before resubmission.", "filesystem.read",
                Schema("""
                {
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
                }
                """), ["file.read"]),
            Tool("program.source.generate", "Prepare one bounded complete replacement for a small existing source file. The service rereads the exact target and selected reference files, checks the target SHA-256, generates source as ordinary text, then sends it only to revision-checked file.write. Use this when a cohesive replacement is safer than embedding substantial code in structured JSON.", "filesystem.write",
                Schema("""
                {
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
                }
                """), ["file.read", "file.write"])
        ];
         public async Task<ToolResult> ExecuteAsync(ToolCall call, ToolExecutionContext context, CancellationToken cancellationToken)
         {
             cancellationToken.ThrowIfCancellationRequested(); try
             {
                 if (call.Name == ProgrammingSourceStructure.Name)
                     return await ProgrammingSourceStructure.InspectAsync(call.Arguments, context, cancellationToken);
                 if (call.Name == "program.source.generate")
                     return await ProgrammingSourceGeneration.PrepareAsync(call.Arguments, context, cancellationToken);
                 var args = call.Arguments; object value = call.Name switch
                 {
                    "program.list" => await library.ListAsync(cancellationToken).ConfigureAwait(false), "program.inspect" => await library.InspectAsync(Text(args, "projectId"), cancellationToken).ConfigureAwait(false),
                    "program.context" => await library.ContextAsync(Text(args, "projectId"), Optional(args, "focus"), Integer(args, "maxUtf8Bytes", 16 * 1024), cancellationToken).ConfigureAwait(false),
                    "program.plan" => await library.SavePlanAsync(Text(args, "projectId"), Plan(args), cancellationToken).ConfigureAwait(false),
                    "program.item.update" => await library.UpdateItemAsync(Text(args, "projectId"), Long(args, "itemId"), Text(args, "status"), Optional(args, "notes"), Strings(args, "filePaths"), cancellationToken).ConfigureAwait(false),
                    "program.decision.record" => await library.RecordDecisionAsync(Text(args, "projectId"), Text(args, "title"), Text(args, "decision"), Optional(args, "rationale"), cancellationToken).ConfigureAwait(false),
                    "program.check.record" => await library.RecordCheckAsync(Text(args, "projectId"), Text(args, "kind"), Optional(args, "command"), Text(args, "outcome"), Optional(args, "details"), cancellationToken).ConfigureAwait(false),
                    _ => throw new ArgumentException("Unknown programming tool.")
                 }; return new ToolResult(true, ProgrammingLibraryJson.Serialize(value));
             }
             catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException) { return new ToolResult(false, ex.Message); }
         }
    }

    private static ToolDescriptor Tool(string name, string description, string capability, JsonElement schema, string[]? prerequisites = null) =>
        new(name, description, schema, capability) { PrerequisiteTools = prerequisites ?? [] };

    private static JsonElement Schema(string json)
    {
        // Initialization crosses the host boundary with detached JSON, never collectible
        // anonymous schema types in the host-global serializer metadata cache.
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
    private static IReadOnlyList<ProgrammingPlanMilestone> Plan(JsonElement args) => args.GetProperty("milestones").EnumerateArray().Select(m => new ProgrammingPlanMilestone(Text(m, "title"), Optional(m, "objective"), m.GetProperty("items").EnumerateArray().Select(i => new ProgrammingPlanItem(Text(i, "title"), Optional(i, "details"), Text(i, "kind"))).ToArray())).ToArray();
    private static string Text(JsonElement args, string name) => args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()! : throw new ArgumentException(name + " is required.");
    private static string Optional(JsonElement args, string name) => args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    private static long Long(JsonElement args, string name) => args.TryGetProperty(name, out var value) && value.TryGetInt64(out var result) ? result : throw new ArgumentException(name + " is required.");
    private static int Integer(JsonElement args, string name, int fallback) => args.TryGetProperty(name, out var value) && value.TryGetInt32(out var result) ? result : fallback;
    private static string[] Strings(JsonElement args, string name) => args.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "").ToArray() : [];
}
