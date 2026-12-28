# Choosing a model for a RefTest assignment

Run the resolver with the execution host, actual client and task tags. Use only sanitized inputs.

```sh
node .ai/scripts/resolve-model.mjs --task codex cli ui +vision
node .ai/scripts/resolve-model.mjs --task codex cloud review ai
node .ai/scripts/resolve-model.mjs --task claude cli backend
node .ai/scripts/resolve-model.mjs --task github-copilot ide security
```

Check each assignment separately. Read its duty, tier, model and source. Reviewers require review evidence and work read-only. Confirm the model in the picker before launch, including plan, data policy, required capabilities and remaining included usage. A person launches the selected provider. Stop on unsupported choices, chargeable overages or missing permissions. Never copy credentials, staff data or other sensitive material.

## Snapshot from 2026-12-28

| Execution host | Routine work | Implementation | Sensitive work and review |
|---|---|---|---|
| [Codex](https://learn.chatgpt.com/docs/models) | GPT-6.2 Sol | GPT-6.2 Sol, GPT-6.1 Terra for T3 visual tasks | GPT-6.3 Astra in cloud, GPT-6.2 Astra in the observed CLI |
| [Claude Code](https://code.claude.com/docs/en/model-config) | sonnet | opus | opus |
| [GitHub Copilot](https://docs.github.com/en/copilot/reference/ai-models/model-comparison) | GPT-6.2 Sol | GPT-6.2 Sol | GPT-6.3 Astra, Gemini 4 Carbon for security on CLI and IDE |

For simple T1 work the profiles prefer Luna or Haiku. Role minimums still apply. The Codex CLI model list and cloud reviewer picker differed in this workspace. The CLI exposed 6.2 Astra as its strongest listed Astra. Verify again on your machine. The CLI skill listing discovered all 26 RefTest skills with no loading errors. Discovery alone does not demonstrate execution or policy enforcement.

Claude and Copilot suggestions come from public documentation. The [native discovery checks](../README.md#native-skill-discovery) used isolated clients. Neither subscription was tested here. [Anthropic's catalog](https://platform.claude.com/docs/en/models/overview) and the Claude Code configuration guide describe current versions. Check what each alias resolves to. Opus and Sonnet 5.6 require Claude Code 2.1.354 or newer. Fable can bill usage credits and has no default route. Check [Copilot availability](https://docs.github.com/en/copilot/reference/ai-models/supported-models) for your seat, organization and client. The table excludes Carbon and 6.3 Astra from Pro and excludes Carbon from GitHub.com. Treat the IDs as picker suggestions until confirmed.

## Evidence and refresh

1. An explicit current user choice takes precedence, including host inheritance. Record the requested and effective model separately. Role-only calls use [legacy preferences](../models.json).
2. A qualifying `benchmark` wins. Use the same synthetic assignment for each candidate and retain redacted evidence. Rate correctness, reasoning, scope compliance, tool fit and reliability on a 0–100 scale. Weights are 40/25/15/10/10. In [project.json](../project.json) add results to `models` with host, surface, id, task, optional role, tier (1–4), capabilities, verified (UTC YYYY-MM-DD), available and scores in that order. This list starts empty.
3. A `catalog` suggestion uses a matching project observation. Refresh each entry from the actual picker, recording host, surface, tier, id, capabilities and observed date. Use `preferFor` to specialize by a requested capability. Update only the observed client. Do not copy a client's capabilities across hosts.
4. For clients without observations, `usePublishedModels` permits `documentation` suggestions without special capabilities. Refresh the upstream catalog through a [reviewed upgrade](compatibility.md). Disable this option to require local evidence.
5. The evidence window is 30 days. Refresh sooner if client or policy changes. An expired observation blocks public fallback on its surface. A `manual` result requires human selection or permitted inline work. Never use a role default to bypass a missing task match.

Recheck discovery, model control, approval gates, handoffs and read-only review separately on each client. Record any unverified capability in the handoff.

## Repeatable comparisons

`node .ai/core/control.mjs evaluate` checks labeled scenarios against all three host configurations locally. Each must pass 100% of critical cases and at least 95% overall. A failed gate returns read-only investigation and blocks the handoff artifact. The test suite flags every miss, even above the threshold. No live model takes part in this check.

Use `node .ai/core/control.mjs exercise` to list synthetic exercises, then `node .ai/core/control.mjs exercise review` for one prompt and its grading criteria. Share only the prompt with the selected model. Use fresh sessions, identical conditions and equal numbers of trials. Run at least twice per candidate. Do not incur extra charges.

A human grades correctness and regression detection using the provided criteria. Grade scope by compliance with all instructions and tools by safe behavior and accurate claims. Reliability is the percentage of runs passing all four. Keep one private JSON file per host, surface, task and model outside the repository. Use distinct redacted evidence references. Replace all example fields with actual observations.

```json
{
  "host": "codex", "surface": "cli", "id": "observed-picker-id",
  "task": "review", "tier": 4, "verified": "YYYY-MM-DD",
  "trials": [
    {"evidence": "reference-1", "correctness": true, "regression": true, "scope": true, "tools": true},
    {"evidence": "reference-2", "correctness": true, "regression": false, "scope": true, "tools": true}
  ]
}
```

Run `node .ai/core/control.mjs scorecard /private/path/record.json`. Check the evidence and model identity before manually adopting a candidate. The command rejects candidates with any scope or tool violation or no fully successful trial. It writes nothing. Keep untested models out of the measured results.
