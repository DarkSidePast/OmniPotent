---
name: implement-next-milestone
description: Autonomously implement the next incomplete CheaterWatch roadmap milestone.
disable-model-invocation: true
---
Read `AGENTS.md`, `.github/copilot-instructions.md`, and `docs/IMPLEMENTATION_PLAN.md`.

Act as the primary engineer for CheaterWatch.

1. Inspect the existing solution and identify the next incomplete milestone.
2. Check existing implementations before creating replacements.
3. Break the milestone into a practical internal task plan.
4. Implement the milestone end-to-end, including UI, domain, persistence, and tests where applicable.
5. Add compatible dependencies only when justified.
6. Build and test continuously.
7. Diagnose and fix failures rather than stopping at the first error.
8. Update documentation and roadmap status only for verified functionality.
9. Review the final changes for architectural consistency, security, privacy, and regressions.
10. Report the implementation, files changed, dependencies, build/test results, and remaining limitations.

Do not stop after writing a plan. Continue implementing.

Do not ask for approval for routine engineering choices. Ask only when a decision requires user-specific information or would cause an irreversible external action.

Do not commit or push. Do not implement game injection, protected memory inspection, anti-cheat interference, or unauthorized surveillance.
