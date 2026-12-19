# AI Engineering Workflow

## Primary agent
GitHub Copilot Agent Mode.

## Working model
Copilot owns implementation execution within the repository's engineering and safety constraints.

The user owns consequential external actions:
- Git commits and pushes.
- Releases and publication.
- Destructive changes to user data.
- External account or service changes.

## Standard task
Use the `implement-next-milestone` prompt to begin the next incomplete roadmap milestone.

For a focused task, describe the desired behavior and let Copilot inspect, implement, test, and report.

## Verification
A task is not complete merely because code was generated.

Completion requires relevant builds, tests, and an honest report of remaining limitations.
