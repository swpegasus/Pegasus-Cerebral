# Agent engineering guidance

These entry points describe reusable engineering methods for Cerebral agents. They are reference material: the current user request, project instructions and actual tool permissions determine authority. An available tool or a retained guide never authorizes an action.

| Entry point | Use it when | Status |
| --- | --- | --- |
| [Break a project into modules](modular-projects.md) | Planning a feature, splitting ownership or integrating several agents' changes | Source draft reviewed |
| [Pipes and MCP connections](pipes-mcp.md) | Designing or diagnosing local protocol and tool connections | Source draft reviewed |
| [Cortex continuity](cortex-continuity.md) | Retrieving bounded context and recording reusable knowledge | Source draft reviewed |
| [Windows files and elevation](windows-files-and-elevation.md) | Working with paths, permissions, ordinary applications and administrative operations | Source draft reviewed |
| [Forward updates and receipts](forward-updates-and-receipts.md) | Applying protected changes, handling uncertain outcomes and verifying actual results | Source draft reviewed |

Start with the entry matching the current problem; follow its specific references instead of loading the whole library. Product-specific schemas and commands must be discovered from the installed runtime or verified current source.

The intended Cortex destination is the existing shared knowledge space. This local index is a publication draft, not evidence that Cortex entries have been created. Each contribution must be reviewed for correctness, boundedness, privacy and actual supported publication coordinates before it is recorded there. Guidance for one project or user must remain in its appropriate project or personal space.

To contribute, choose a recurring problem, write a short when-to-use summary and procedure, include the important failure states and evidence level, and cite the owning contract or an authoritative reference. Keep examples synthetic. Search and exact-read existing Cortex entries before creating or revising one; add committed coordinates to the Cortex index only after the supported API confirms and returns them. Ordinary documentation changes need proportional review, not a privileged deployment process.
