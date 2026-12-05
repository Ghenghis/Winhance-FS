# Contributing

Thank you for wanting to help. Please be respectful and constructive.

## Before you start

- Read [DEVELOPMENT.md](DEVELOPMENT.md) to build and test.
- Read [ARCHITECTURE.md](ARCHITECTURE.md) to see where code belongs.
- Check [FINAL_RELEASE_PLAN.md](FINAL_RELEASE_PLAN.md): the work for the next releases is listed there with an
  ID for each milestone.

## Rules for code

- **Core** holds interfaces and models only. No WPF types, no `System.Drawing`.
- **Infrastructure** implements Core interfaces. No WPF types, no `System.Drawing`. Use streams or byte arrays
  for binary data.
- **WPF** holds views and view models.
- The MCP server compiles some Infrastructure service files directly. A service it uses must not depend on WPF
  or on services the server does not have. The list is in `src/Winhance.Mcp/Winhance.Mcp.csproj`.
- C#: file-scoped namespaces, async for I/O, cancellation tokens for long work, log errors.
- No `TODO` comments and no `NotImplementedException` in shipped code.
- More detail: [CODE_QUALITY_STANDARDS_V2.md](CODE_QUALITY_STANDARDS_V2.md).

## Rules for features that touch files

- Preview before changing anything. Ask before deleting.
- Deletes go to the Recycle Bin.
- Never overwrite a file in place.
- Anything that can lose data needs a test that tries to make it lose data.

## Rules for documentation

- Describe only what exists. If a feature is planned, it belongs in the release plan, not in a guide.
- Check every claim against the code.
- Quote error messages exactly as the code writes them.
- Plain language and short sentences.

## Before you open a pull request

```powershell
cargo build --release --manifest-path src/Cargo.toml
cargo test  --release --manifest-path src/Cargo.toml
dotnet build Winhance.sln
dotnet test tests/Winhance.Tests
```

All four must pass. Add a line to `CHANGELOG.md` for anything a user can see.

Questions: [GitHub Discussions](https://github.com/Ghenghis/Winhance-FS/discussions).
