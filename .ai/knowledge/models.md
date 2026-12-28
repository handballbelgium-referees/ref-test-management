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

Claude and Copilot suggestions come from public documentation. Neither subscription was tested here. [Anthropic's catalog](https://platform.claude.com/docs/en/models/overview) and the Claude Code configuration guide describe current versions. Check what each alias resolves to. Opus and Sonnet 5.6 require Claude Code 2.1.354 or newer. Fable can bill usage credits and has no default route. Check [Copilot availability](https://docs.github.com/en/copilot/reference/ai-models/supported-models) for your seat, organization and client. The table excludes Carbon and 6.3 Astra from Pro and excludes Carbon from GitHub.com. Treat the IDs as picker suggestions until confirmed.

## Evidence and refresh

1. An explicit current user choice takes precedence, including host inheritance. Record the requested and effective model separately. Role-only calls use [legacy preferences](../models.json).
2. A qualifying `benchmark` wins. Use the same synthetic assignment for each candidate and retain redacted evidence. Rate correctness, reasoning, scope compliance, tool fit and reliability on a 0–100 scale. Weights are 40/25/15/10/10. In [project.json](../project.json) add results to `models` with host, surface, id, task, optional role, tier (1–4), capabilities, verified (UTC YYYY-MM-DD), available and scores in that order. This list starts empty.
3. A `catalog` suggestion uses a matching project observation. Refresh each entry from the actual picker, recording host, surface, tier, id, capabilities and observed date. Use `preferFor` to specialize by a requested capability. Update only the observed client. Do not copy a client's capabilities across hosts.
4. For clients without observations, `usePublishedModels` permits `documentation` suggestions without special capabilities. Refresh the upstream catalog through a [reviewed upgrade](compatibility.md). Disable this option to require local evidence.
5. The evidence window is 30 days. Refresh sooner if client or policy changes. An expired observation blocks public fallback on its surface. A `manual` result requires human selection or permitted inline work. Never use a role default to bypass a missing task match.

Recheck discovery, model control, approval gates, handoffs and read-only review separately on each client. Record any unverified capability in the handoff.
