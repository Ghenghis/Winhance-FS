# Winhance-FS documentation

Start with the [main README](../README.md): what it does, in moving pictures.

## For users

| Page | What it covers |
|------|----------------|
| [Illustrated guide (index.html)](index.html) | The HTML user guide: every feature with screenshots, colour legends, diagrams and step-by-step instructions. Open it in a browser; it works offline. Pages are in `guide/`, shared style in `assets/`; after adding or renaming a page or screenshot run `python docs/assets/update_nav.py` |
| [README](../README.md) | What it does, moving pictures, installation |
| [FEATURES.md](FEATURES.md) | Every feature in detail: options, shortcuts, limits |
| [Interactive tour (tour.html)](tour.html) | Try the main ideas with made-up data; works offline |
| [TROUBLESHOOTING.md](TROUBLESHOOTING.md) | Error messages and their fixes: SmartScreen warning, missing engine, damaged index, OCR languages, Administrator rights |
| [DESTRUCTIVE_ACTIONS.md](DESTRUCTIVE_ACTIONS.md) | Every action that deletes, overwrites or ends something: what it asks, where the data goes, undo, test |
| [PRIVACY.md](PRIVACY.md) | What is read, what is stored and where, how to delete it, what uses the network |
| [MCP.md](MCP.md) | The MCP server for AI assistants: setup, tools, troubleshooting |
| [MCP_TOOLS.md](MCP_TOOLS.md) | Every MCP tool and argument, generated from the program |
| [FILE_MANAGER.md](FILE_MANAGER.md) | The nine File Manager tabs, with links to each description |
| [BATCH_RENAME.md](BATCH_RENAME.md) | Batch Rename rules |
| [FILE_ORGANIZER.md](FILE_ORGANIZER.md) | Smart Organizer |
| [CHANGELOG](../CHANGELOG.md) | What changed in each release |

## For developers

| Page | What it covers |
|------|----------------|
| [ARCHITECTURE.md](ARCHITECTURE.md) | Projects and layers, the engine DLL and its JSON interface, the MCP server, every index and log file |
| [RUST_BACKEND.md](RUST_BACKEND.md) | The engine module by module: file formats, limits, failure modes |
| [DEVELOPMENT.md](DEVELOPMENT.md) | Building and testing |
| [CONTRIBUTING.md](CONTRIBUTING.md) | How to contribute |
| [CODE_QUALITY_STANDARDS_V2.md](CODE_QUALITY_STANDARDS_V2.md) | Coding standards |
| [PERFORMANCE.md](PERFORMANCE.md) | Measured speed, memory and limits, with the machine and date |
| [UPDATE-RELEASE-GUIDE.md](UPDATE-RELEASE-GUIDE.md) | How the in-app update check finds a release |

## Planning and history

| Page | What it covers |
|------|----------------|
| [FINAL_RELEASE_PLAN.md](FINAL_RELEASE_PLAN.md) | The plan for 2.0.0, 2.1.0 and the final 2.2.0 |
| [ROADMAP.md](ROADMAP.md) | The release train in short |
| [REVIEW-2026-11-29-v1.6.0.md](REVIEW-2026-11-29-v1.6.0.md) | The end-to-end review of 1.5.0 that started the 1.6 to 2.0 work (a dated record) |

## Retired pages

These pages described designs from January 2026 that were not built as written. Each now holds a short note and
a link to the current page. The old text is in the git history.

[FEATURES.md](FEATURES.md), [STORAGE.md](STORAGE.md), [FAST_STORAGE_SEARCH.md](FAST_STORAGE_SEARCH.md),
[EPIC_FEATURES.md](EPIC_FEATURES.md), [AGENTS.md](AGENTS.md), [MCP_INTEGRATION.md](MCP_INTEGRATION.md),
[THEMING.md](THEMING.md),
[PARALLEL_DEVELOPMENT_GUIDE.md](PARALLEL_DEVELOPMENT_GUIDE.md), and the HTML pages in `visual/` and `agents/`.

## Links

- [GitHub Issues](https://github.com/Ghenghis/Winhance-FS/issues)
- [GitHub Discussions](https://github.com/Ghenghis/Winhance-FS/discussions)
- [Original Winhance](https://github.com/memstechtips/Winhance) by memstechtips
