# Framework compatibility

The portable runtime is vendored from [the template](https://github.com/KristofGilis/ai-enterprise-template) at the revision in [the lock](../framework.lock.json). Only core JavaScript and JSON are shared. [The profile](../project.json) is project-owned. Root AGENTS.md, the delivery plan template, audit report template, existing approval policy and provider ownership checks remain authoritative.

For a reviewed upgrade, compare the pinned files against the target revision, check local drift first, copy approved core resources, regenerate LF-normalized SHA-256 hashes and rerun both Node suites. Never run the generic starter installer over this checkout. Roll back core files and lock together.

Use `node .ai/core/control.mjs route codex cli "change consent" RefTestManagement.Ui/src/app` and inspect the resulting owner, risk, checks and reviewers. Substitute claude or github-copilot and the actual host surface. Keywords and paths are suggestions. For mixed work split packages by owner and retain every applicable review requirement. Unknowns require investigation. No credentials, host API or automatic dispatch are involved.
