# Roadmap

The plan for the remaining releases is [FINAL_RELEASE_PLAN.md](FINAL_RELEASE_PLAN.md). It lists every milestone
with what it delivers and how to check that it is done.

## Release train

| Release | Scope |
|---------|-------|
| 2.0.0 | Search inside files with OCR, Activity, Deleted Files, command palette and Memory Cleaner, plus the documentation, engine and UI hardening and the Drive Atlas and Memory Autopilot basics named in the plan |
| 2.1.0 | The feature gaps in Phase D and the rest of Phase H |
| 2.2.0 (final) | The rest of Phase G, release engineering (Phase E) and the full test sweeps |
| 2.3.0 | Only if 2.2.0 ships with a high-severity defect |

Rules that apply to every release:

- Every release gets a new version and a new tag. A published tag is never moved.
- Releases are not code-signed. Each download has a `.sha256` file. See
  [TROUBLESHOOTING.md](TROUBLESHOOTING.md#windows-warns-before-running-the-download-smartscreen).

## History

What each past release added is in [CHANGELOG.md](../CHANGELOG.md). The roadmap that led from 1.6 to 2.0 (written
2026-11-29) is in the git history of this file. The review it was based on is
[REVIEW-2026-11-29-v1.6.0.md](REVIEW-2026-11-29-v1.6.0.md).
