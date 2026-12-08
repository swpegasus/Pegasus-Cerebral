# Response balance

Use this skill when a Pegasus Cerebral assignment cannot leave enough room for the next useful response, or when the next run needs more retained input context.

- Call `conversation.response-balance` with `responseSharePercent` from 5 through 50.
- The percentage applies only to the next model generation in the current durable assignment.
- A larger response share leaves less room for retained input. A smaller share leaves more room for input.
- The command never enlarges the loaded model context and cannot override required-input or safety reserves.
- After a Length outcome, use Cerebral's exact prepared input, effective-context, response-budget, and safety-reserve counts. Increase the response share only when the same measured input leaves unused output capacity; otherwise compact reducible context or split the work.
- Regenerate the same unfinished logical action. Never execute partial model output or repeat a completed tool effect.

The equivalent user shorthand is `go@N`; plain `go` keeps the conversation's last accepted balance.
