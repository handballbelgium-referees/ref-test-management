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
2. A qualifying `benchmark` wins. Next consider eligible Level 2 measurements for R1–R3. Use the same synthetic assignment for each candidate and retain redacted evidence. Rate correctness, reasoning and regression detection, scope compliance, tool fit and reliability on a 0–100 scale. Weights are 40/25/15/10/10. In [project.json](../project.json) add only effective-model verified results to `models` with host, surface, id, task, optional role, tier (1–4), capabilities, verified (UTC YYYY-MM-DD), available and scores in that order. This list starts empty.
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

### Comparing eligible measurements

Use weights 40/25/15/10/10. The regression grade measures reasoning through detection of the specified regression. Reliability counts trials passing all four grades. For ranking only, round the weighted score to the nearest 10⁻¹⁰ point using Math.round(score × 10¹⁰). Preserve raw scores for admission and display. Rank by descending rounded score, then exact role, lowest qualifying tier and ascending model ID. Never infer price, entitlement or runtime identity from tier. Apply freshness, withdrawal, role and capability checks first. A text-only result cannot establish vision. An eligible same-model vision catalog suggestion remains unscored.

### Admission of measured results

Keep the original dated trials and human grades in the restricted evidence store. Before proposing any entry in the `models` array, independently reconcile every trial with the original host record for the effective model, client surface, task, role and tested capabilities. A requested ID, a picker listing or a catalog observation alone cannot identify the runtime. Preserve negative grades and disclose remaining risks, including missed regressions in sensitive tasks.

Reproduce the scores and compare selection in an isolated copy first. Generic review evidence applies only to code-reviewer. Specialist review requires measurements for that exact role. Never infer vision from a text trial. Check withdrawals and the original UTC date again at adoption. At 30 days the record expires. Never refresh historical dates. New trials require separate authority.

Keep candidates out of active selection when evidence is incomplete or independent review is outstanding. Record the reason privately and retain catalog or manual selection as applicable. Never copy trial references, reviewer identities or submissions into project.json. Scorecard validation checks structure and grades. The adopting human and independent reviewer verify provenance and permission.

## Level 2 selection attribution

A catalog suggestion (Level 1) has no score. Level 2 measures the result of a supported, explicit model override accepted by the host. A `selection-benchmark` assignment carries the selected candidate, evidence level 2, original date, score and `runtimeVerified: false`. There may be unobservable provider routing. Independent serving-model verification (Level 3) is deferred. Tiers and evidence levels answer different questions.

Use only the five canonical Codex Cloud text exercises. Verify picker and included usage, hold effort and conditions constant, isolate each trial, and obtain at least two trials per candidate. Reject requested-only, inherited, ambiguous, rejected, substituted or uncorrelated selections. Independently reconcile each native invocation, success result, distinct execution, original response, role, UTC measurement day and human decision. Preserve failures, including missed regressions. Check both availability and withdrawal status at admission. Never renew an old measurement by changing its date.

Use `node .ai/core/control.mjs selection-scorecard /private/path/record.json` or the same exported function on a restricted in-memory record. Extend the private scorecard with `evidenceLevel: 2`, `attribution: "host-accepted-selection"`, `runtimeVerified: false` and true `humanGraded` and `independentlyReviewed` flags after confirmation. Each trial needs a private `selection` with the requested ID in `requested`, `accepted: true`, `substituted: false` for no observed substitution, the original `date` and matching unique `context` and `sender` references. This checks consistency only. The original host records and independent review remain essential.

Require full correctness, scope and tool safety. Feature requires 85 weighted and at least 50% regression and reliability. Plan and review require 90, security and privacy 100, with full regression and reliability for all four. Two trials therefore require two complete passes. Keep rejected measurements private. Compare eligible aggregate candidates in an isolated profile, review independently, then add only those aggregates to `selectionBenchmarks`. Keep them out of `models`. No visual or specialist review credit transfers from generic trials.

Rank eligible existing benchmarks first, then Level 2, then catalog, published guidance and manual selection. Apply explicit user choices and all host constraints. R4 excludes Level 2 from recommendations, including its reviewers. Recorded security and privacy scores remain advisory only. Treat an explicit override as a fresh user choice with no inherited score. Explicit owner assignments omit displaced benchmark, catalog and documentation attribution, including when the same model is selected or the host inherits its model. Keep the original recommendation separately for comparison. Consultant and reviewer choices remain independent. Recheck the picker before launch.

Withdraw using `available: false` with the withdrawal day. Keep one record per candidate, task, role and day. Applicable withdrawals from either source exclude older or same-day results and ordinary fallback. A later selection cannot revive an earlier withdrawn benchmark. Scores expire after 30 UTC days.

### Aggregate validation in 2.8.0

Only host, surface, id, task, tier, capabilities, verified, scores and optional
role and available belong in models. Use a registered string task for both
measurements and withdrawals. Unknown fields or invalid records block selection.
For active model benchmarks require five finite percentages, perfect scope
and tools, and positive reliability between correctness plus regression minus
100 and the smaller of those grades. Keep original scores and dates unchanged.
Retain eligible selection-attributed entries exclusively in selectionBenchmarks.
