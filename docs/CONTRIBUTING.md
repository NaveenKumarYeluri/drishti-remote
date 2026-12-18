# Contributing to Drishti Remote

Thanks for helping improve Drishti Remote! The project is an early preview; small, focused contributions are easiest to review and merge.

## Ground rules

- By contributing, you agree your contributions are licensed under **AGPL-3.0-or-later**.
- Be respectful and constructive. Do not test remote-access features against machines you do not own or have explicit permission to control.
- Never commit secrets, personal device IDs from others, or generated certificates.
- Keep the relay model honest: the server must never need or receive plaintext session content, secrets, or screen data.

## Development environment

- **.NET 10 SDK** (the repository pins `10.0.100` with `rollForward: latestFeature` in `global.json`).
- Windows 10/11 for building/running the app and Windows platform project.
- Optional: Docker for building the relay image locally.
- No Node, Rust, or Visual Studio workload is required. .NET 10 includes MSBuild.

## Build and test

The owner's PC is resource-constrained, so prefer the capped helper script:

```powershell
# Build everything (max 2 workers, no shared compiler servers)
powershell -ExecutionPolicy Bypass -File scripts/build.ps1

# Run tests
powershell -ExecutionPolicy Bypass -File scripts/build.ps1 -Target test -Project tests/DrishtiRemote.Tests

# Build only the app
powershell -ExecutionPolicy Bypass -File scripts/build.ps1 -Target build -Project src/DrishtiRemote.App
```

Without the script:

```powershell
dotnet build DrishtiRemote.slnx -m:2 -p:UseSharedCompilation=false
dotnet test tests/DrishtiRemote.Tests/DrishtiRemote.Tests.csproj -m:2 -p:UseSharedCompilation=false
```

The authoritative full build runs in GitHub Actions (`.github/workflows/ci.yml`). Docker image builds and tests run there as well.

## Commit conventions

Commits should be **small and meaningful**: one feature or bug fix per commit. Do not squash unrelated changes together. Use conventional prefixes:

- `feat(core):`, `feat(app):`, `feat(platform):`, `feat(server):` — new behavior
- `fix(core):`, `fix(app):`, `fix(platform):`, `fix(server):` — bug fixes
- `test(core):` / `test:` — test-only changes
- `build:` — build scripts, project files, Docker, dependencies
- `ci:` — GitHub Actions workflows
- `docs:` — documentation and `AGENTS.md`

Commit only after the related build and tests pass. If a commit is intentionally WIP, say so in the commit body.

## Code style

- C# with nullable enabled and implicit usings (`Directory.Build.props`). File-scoped namespaces, `sealed` classes by default, records for immutable data.
- Prefer clear names over abbreviations. Keep XML doc comments on public types/methods where they clarify behavior.
- Async methods take and pass `CancellationToken` where cancellation matters; use `ConfigureAwait(false)` in library code (`Core`, `Server`, `Platform.Windows`).
- Keep window/view-model events marshaled to the UI thread through `Dispatcher.UIThread`.
- Never block the UI thread on network or disk work. `SecureChannel` frames must be sent in order.
- Protocol changes must update `docs/PROTOCOL.md` and keep backward compatibility or bump the protocol version.
- Avalonia XAML: reflection bindings are enabled (`AvaloniaUseCompiledBindingsByDefault=false`). Use `DynamicResource` theme brushes, no hard-coded dark-only colors in controls, and keep `AVLN3001` suppressed only for windows constructed in code with view models.

## Testing

- Tests use **xUnit.net v3** with the **Microsoft Testing Platform** runner (`global.json` → `test.runner`); the test project builds as an executable. In CI, TRX output is enabled with the `Microsoft.Testing.Extensions.TrxReport` package (`--report-trx`).
- Put core/protocol tests under `tests/DrishtiRemote.Tests/`.
- Service-level integration tests should use the fakes in `Services/ServiceTestFakes.cs` (in-memory screen capture, input sink, clipboard) and real loopback TCP/WebSocket servers on free ports (`TestPorts`).
- Tests must not require a display, real screen capture, or admin rights.
- Add or update tests for bug fixes when practical. Note manual verification in the PR description if it cannot be automated.

## Pull requests / patches

1. Fork the repository and create a topic branch.
2. Keep the change scoped to one feature or fix with clear commits.
3. Run the build and tests before opening the PR.
4. Describe what changed, how it was verified (commands, manual steps), and any security implications.
5. Update `AGENTS.md` and `docs/` if architecture, commands, protocol, or status changed.

## Security issues

Do **not** open a public issue for vulnerabilities. Follow [SECURITY.md](SECURITY.md) and use GitHub private security advisories.

## Adding UI

- Follow `Styles/Theme.axaml` for buttons, cards, chips, labels, and typography. Use MDL2 glyphs (`TextBlock Classes="glyph"`) rather than image assets.
- Keep pages inside a `ScrollViewer` with `Margin="30,26,30,30"` and `MaxWidth` consistent with existing pages.
- Add new pages by creating a view model, a `UserControl` under `Views/Pages/`, a `DataTemplate` in `MainWindow.axaml`, and sidebar/navigation entries as needed.
- Ensure new settings validate input, save through `SettingsStore`, and restart hosting only when host options change.
