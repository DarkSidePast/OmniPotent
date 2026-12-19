# OmniPotent Implementation Plan

## Phase 1 — Foundation
- [x] Solution and project structure
- [x] WPF startup
- [x] Dependency injection
- [x] MVVM
- [x] Logging
- [x] SQLite
- [x] Unit tests

## Phase 2 — Evidence
- [x] Evidence records
- [ ] Local evidence storage
- [ ] Integrity metadata
- [ ] Session timeline
- [x] Observation records (provider, model, evidence timestamp, and human-review metadata)
- [x] Review interface (human review of provider findings; no automatic verdicts)

## Phase 3 — Integrations
- [ ] Roblox read-only process monitoring
- [ ] Siege session supervision where supported
- [ ] Manual evidence import
- [ ] Session association
- Process classifiers, opt-in monitoring controls, and persisted session lifecycle are implemented; validate against installed games before marking detection complete.

## Phase 4 — Dashboard
- [x] Professional expanded dashboard
- [ ] Session overview
- [x] Evidence explorer
- [x] Assessment workflow (confirm/dismiss review status)
- [ ] Report export

## Phase 5 — Release
- [ ] Automated tests
- [ ] Security review
- [ ] Privacy review
- [ ] Documentation
- [ ] CI
- [ ] Release packaging

Only mark features complete after verification.

Visual analysis contracts, optional FFmpeg frame extraction, selectable local analysis providers, opt-in configuration, and SQLite-backed human review are implemented. SmolVLM2 is available only after the managed llama.cpp engine verifies its executable, model, projector, and server readiness; reported model paths are matched by the configured model filename and the server's actual ID is used for inference. Pixel Diff V1 remains a separately selected deterministic provider, not an AI model. See [Gameplay analysis status](./GAMEPLAY_ANALYSIS.md).
