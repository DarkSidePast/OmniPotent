# CheaterWatch project guidance

## Stack and boundaries
- .NET 10, C#, WPF/MVVM, Generic Host, and SQLite. Python is optional for offline analysis.
- `CheaterWatch.Core` owns domain records and persistence contracts; it must not depend on WPF or Infrastructure.
- `CheaterWatch.Application` coordinates application queries and depends on Core.
- `CheaterWatch.Infrastructure` implements persistence with SQLite and depends on Core.
- `CheaterWatch.App` owns WPF presentation, dependency-injection composition, and application lifecycle.
- Game integration projects provide read-only process classification; monitoring is opt-in. Any future capture must be visible, user-authorized, and separate from process inspection.

## Engineering and safety
- Preserve working behavior and public Core contracts. Prefer the smallest clear change; avoid unnecessary abstractions and dependencies.
- Keep evidence provenance and timestamps. Do not fabricate evidence, sessions, observations, or statistics.
- Never inject into or manipulate game processes, inspect protected memory, or interfere with anti-cheat. Roblox monitoring must be read-only.
- Use asynchronous I/O and cancellation where appropriate. Keep database writes atomic and surface actionable failures.
- Do not add telemetry, background services, or unrelated features.

## Workflow
- Inspect relevant implementation, callers, tests, and `docs/IMPLEMENTATION_PLAN.md` before changing product behavior. Exclude generated `bin` and `obj` files.
- Build with `dotnet build CheaterWatch.sln --no-restore --verbosity minimal`.
- After a successful build, run `dotnet test CheaterWatch.sln --no-build --verbosity minimal`.
- Restore only after dependency-manifest changes or when validation reports missing packages.
- For WPF changes, launch the app and check affected navigation, empty/error states, and persistence.
- Review the complete diff when Git metadata is available. Do not commit, push, or release unless requested.
- Report modified files, validation results, and remaining limitations; never claim unverified success.
