# Adoption baseline

On 2026-12-28 the clean main checkout at ec3ea5f8f63abb6829748803909d64229aa4b684 passed both checks below with Node 24.22.3.

- `node .ai/scripts/sync.mjs --check` found 16 synchronized outputs.
- `node --test tests/ai-workflow.test.mjs` passed 90 tests with subprocess support.

Preserve AGENTS.md as shared policy, the skill-owned plan and report templates, the three legacy model roles and the generator's collision checks. Expand the model role list, scope map and skill discovery without altering human approval or Git authority. Host model IDs, review independence and cloud pause/resume require separate live evidence.
