# Development

How to build and test Winhance-FS from source. For how the parts fit together, read
[ARCHITECTURE.md](ARCHITECTURE.md) first.

## What you need

- Windows 10 or 11, x64
- .NET 9 SDK
- Rust (stable, MSVC toolchain) with Cargo
- Python 3, only for the MCP smoke test, the end-to-end UI tests in `tests/e2e` and the tests of the
  experimental Python tools

## Build

Build the Rust engine first. The app and the C# tests load `nexus_core.dll`.

```powershell
git clone https://github.com/Ghenghis/Winhance-FS.git
cd Winhance-FS

cargo build --release --manifest-path src/Cargo.toml
dotnet build Winhance.sln
```

`src/NexusCore.targets` copies `src/target/release/nexus_core.dll` next to the app. If you skip the Cargo step,
the build still succeeds, prints a note, and the app reports the search engine as missing.

Infrastructure only:

```powershell
dotnet build src/Winhance.Infrastructure
```

## Test

```powershell
cargo test --release --manifest-path src/Cargo.toml
dotnet test tests/Winhance.Tests
```

MCP server protocol smoke test:

```powershell
python tests/e2e/mcp_smoke.py
```

The other scripts in `tests/e2e` drive the real app through UI automation. They take over the desktop, so run
one at a time and do not use the PC while one runs. See `tests/e2e/README.md`.

Some engine tests need Administrator rights and a real drive. They are marked ignored and are run by name, for
example:

```powershell
cargo test --release --manifest-path src/Cargo.toml -- --ignored deleted_files_on_disk
```

## Run

`Winhance.exe` asks for Administrator rights when it starts. To debug it, start Visual Studio or your terminal
as Administrator.

Two environment variables point the app and the MCP server at other index files, so tests do not touch your
own:

| Variable | Replaces |
|----------|----------|
| `WINHANCE_FS_INDEX` | `%LOCALAPPDATA%\Winhance-FS\search-index.bin` |
| `WINHANCE_CONTENT_INDEX` | `%LOCALAPPDATA%\Winhance-FS\content-index.bin` |

## Release build

```powershell
scripts/release.ps1 -Version X.Y.Z
```

This makes a portable zip in `artifacts/release/`. The MCP server alone:

```powershell
dotnet publish src/Winhance.Mcp -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

Published releases are built by the workflows in `.github/workflows`. Releases are not code-signed. Each file
gets a `.sha256` next to it.

## Where things are

| Path | What |
|------|------|
| `src/Winhance.Core` | Interfaces and models |
| `src/Winhance.Infrastructure` | Services |
| `src/Winhance.WPF` | The app |
| `src/Winhance.Mcp` | The MCP server |
| `src/nexus_core` | The Rust engine |
| `tests/Winhance.Tests` | C# tests |
| `tests/e2e` | End-to-end UI tests and the MCP smoke test |
| `scripts` | Build, test and release scripts |
| `docs` | Documentation |

`src/nexus_cli`, `src/nexus_ai` and `src/nexus_mcp` are earlier Python tools. They are experimental and are not
needed to build or run the app.
