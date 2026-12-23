# Drishti Remote — Project State & AI Handoff

> **This file is the single source of truth for the project.** Update it whenever architecture, status, commands, or decisions change. Other AIs/developers should read this first.

Last updated: 2026-12-24

## 1. What we are building

**Drishti Remote** (working name; दृष्टि = "vision/sight") is an open-source remote desktop application.

- **Now:** Windows 10/11 desktop app (host + controller in one app) with modern UI.
- **Later:** Linux and Android clients/hosts with the same core protocol.
- **License:** GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later). Chosen to keep the client and self-hosted server open, including when offered as a network service.
- **Repository:** public GitHub repository `drishti-remote`, with CI and release workflows under `.github/workflows/`.

### Product goals / modern features
- Remote screen viewing and mouse/keyboard control over LAN or internet.
- Hybrid connectivity:
  - **LAN discovery** (UDP broadcast) + **direct TCP** connections (no server required).
  - **Optional self-hosted rendezvous/relay server** for 9-digit ID connections and NAT fallback.
  - Direct UDP hole-punching is intended for internet P2P; relay is the guaranteed encrypted fallback. (Status: see roadmap below.)
- **In-app local relay controls** in Settings: Start, Pause/Resume, Stop, or Close a relay process on this PC. They require the .NET 11 runtime (both NETCore + ASP.NET Core 11 runtimes) and the packaged relay server DLL; otherwise the buttons stay disabled and explain what is missing. Pausing refuses new registrations/connect requests while existing relayed sessions continue.
- **Security:** end-to-end encryption (SRP-6a PAKE + AES-256-GCM), rotating one-time code for attended sessions, host approval required by default, opt-in unattended mode protected by a stored SRP verifier (no plaintext password stored).
- Multi-monitor selection, adaptive JPEG stream settings (quality/FPS/scale), cursor rendering, clipboard sync (plain text, PNG images ≤12 MiB, copied-file batches ≤8 files / 16 MiB each / 32 MiB total with resumable transfer and echo suppression), fullscreen viewer, session history, light/dark theme.
- **View-only sessions:** the controller can request watch-only access (`viewOnly` in the handshake); host enforcement disables input, clipboard sync, and file transfer for the whole session, and the controller enforces the same locally as a safeguard.
- GitHub Actions CI/release builds.

## 2. Agreed decisions (Q&A with owner)

| Topic | Decision |
|---|---|
| UI stack | **Avalonia 12.2.2 + .NET 11 (C#)**. Shared core library; Windows capture/input via Win32; cross-platform future. |
| Connectivity | **Hybrid.** LAN/direct without server; optional lightweight self-hosted rendezvous + relay server. Server footprint target: ~30–80 MB RAM idle. |
| Security | **Both modes, approval by default.** One-time code + host approval for attended; opt-in unattended with password/verifier. |
| Name | **Drishti Remote** (working name). Alternatives suggested: Doot Remote, Sahaj Remote. |
| License | **AGPL-3.0**. |
| Build environment | Owner's PC has limited RAM/CPU and other apps running. **Local builds must be capped**; GitHub Actions is the authoritative full build. |
| Server deployment | Self-hosted by user (Docker or single binary). No hosted service is bundled. Default local relay URL: `ws://127.0.0.1:47800`. |

## 3. Resource rules for AI/developers

- Owner's machine: Windows, no admin, no Node/Rust/Visual Studio. Installed **portable .NET 11 SDK** at `%USERPROFILE%\.dotnet\dotnet.exe` (version 11.0.101). Do not install large extra toolchains unless strictly necessary.
- Use `scripts/build.ps1` (caps MSBuild at 2 workers, disables shared compiler/MSBuild servers, disables telemetry) or equivalent env vars:
  - `DOTNET_CLI_TELEMETRY_OPTOUT=1`
  - `DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER=1`
  - `DOTNET_gcServer=0`
  - `dotnet build -m:2 -p:UseSharedCompilation=false`
- Prefer `dotnet build`/`dotnet test`; avoid restore loops. Full release publishing belongs in GitHub Actions.
- No secrets in repo. GitHub CLI (`gh`) is logged in on this machine; creating/pushing the public repo is allowed once build is green.
- **No personal data in git:** never commit real names, personal email addresses, local Windows user paths, device IDs, app settings/history, or credentials. Commits use the GitHub noreply address; `.gitignore` blocks app runtime data, local config/secrets, certificates, and build/test output. Branding assets live in `assets/branding/` and are linked into the app/server projects rather than duplicated.
- **Git commits:** owner requires meaningful, small commits — one feature or bug fix per commit, conventional commit prefixes (`feat(core):`, `fix(app):`, `build:`, `docs:`, `test:`, `ci:`). Never squash unrelated work into one commit. Commit only after the related build/tests pass (or clearly note WIP).

## 4. Repository layout

```
DrishtiRemote.slnx                     Solution (new XML solution format)
Directory.Build.props                  Shared MSBuild properties
global.json                            Pins .NET SDK feature band
AGENTS.md                              This file
README.md, LICENSE, docs/              User/developer documentation
assets/branding/                       Canonical brand icon: drishti-icon.svg, drishti.ico (multi-size), drishti-256.png
scripts/build.ps1                      Resource-capped local build helper
scripts/relay.ps1                      Local relay helper (foreground/background/status/stop)
src/
  DrishtiRemote.Core/                  net11.0 shared core:
    Security/                          Srp, SrpVerifier, OneTimeCode, SecureChannel, Hkdf
    Protocol/                          ControlMessage, SessionPackets, RelayControl, codecs
    Transport/                         ITransport, TcpTransport, RelayClient, RelaySessionTransport
    Session/                           SessionHandshake (host + controller), HandshakeErrors
    Net/                               LanDiscovery, EndpointParser
    Services/                          HostService, HostOptions, HostSessionRunner, ControllerService
    Storage/                           AppSettings, SettingsStore
  DrishtiRemote.Platform.Windows/      net11.0-windows Win32 screen capture (GDI+SkiaSharp), SendInput injection, clipboard, startup
  DrishtiRemote.Server/                net11.0 ASP.NET Core relay/rendezvous server (WebSockets)
  DrishtiRemote.App/                   net11.0-windows Avalonia desktop UI (AssemblyName DrishtiRemote):
    Program.cs, App.axaml(.cs)         DPI setup, log init, settings/host/view-model composition
    Styles/Theme.axaml                 Fluent theme overrides, Dark/Light ThemeDictionaries, button/card/chip styles
    ViewModels/                        MainWindow, Home, Connect, Sessions, Settings (+ LocalRelay), About, Viewer (+ ObservableObject/RelayCommand)
    Views/                             MainWindow, ConsentDialog, ViewerWindow
    Views/Pages/                       HomePage, ConnectPage, SessionsPage, SettingsPage, AboutPage
    Services/                          AppInfo, AppLog, RotatingLog, SessionDiagnostics, VirtualKeys, WindowAttention/CaptureExclusion/Sizing, DotnetRuntimeProbe, RelayServerLocator, LocalRelayService
tests/
  DrishtiRemote.Tests/                 xUnit v3 tests: crypto, protocol, server, integration with fake platform services
.github/workflows/                     ci.yml, release.yml
docs/                                  ARCHITECTURE.md, PROTOCOL.md, SELF_HOSTING.md, SECURITY.md, ROADMAP.md, CONTRIBUTING.md
```

## 5. Architecture (implemented design)

### 5.1 Transports
- `ITransport`: text frames (handshake/signaling) + binary frames (encrypted session packets). `ReceiveAsync` is pull-based.
- `TcpTransport`: 1-byte kind + 4-byte big-endian length + payload. Used for direct/LAN connections.
- `RelayClient` + `RelaySessionTransport`: persistent `ClientWebSocket` per app to the server.
  - Host WS `/ws/host`: registers `{deviceId, name, platform, version}`; receives `incoming`, `relay`, `peer_left`; sends `relay`, `close_session`, binary.
  - Controller WS `/ws/control`: sends `connect`, `relay`, `close_session`, binary; receives `session_created`, `connect_failed`, `relay`, `peer_left`.
  - Session binary frames over WS are `[16-byte session GUID][AES-GCM ciphertext+tag]`; server routes by GUID and forwards unchanged to the peer. Text handshake relay is base64 inside JSON `relay` messages.
  - Server maps only paired participants; rejects relay attempts from non-participants; limits message/session sizes.

### 5.2 Handshake (end-to-end, server cannot read content)
Wire text frames use `t`: `hello`, `challenge`, `proof`, `ok`, `error { code, message }` (handshake timeout 20s; approval timeout 60s in the app / 90s default in handshake layer).
1. Controller sends `{ t:"hello", v:1, auth:"code"|"password", name, viewOnly? }` (`viewOnly` defaults to false; older hosts ignore it).
2. Host chooses verifier: OTP-based (attended, fresh salt) or stored unattended verifier. Sends `{ t:"challenge", salt, b }` (or `error` with `connections_disabled` / `unattended_disabled`).
3. Controller sends `{ t:"proof", a, m1 }`; host verifies M1. Bad proof → `error { code:"auth_failed" }`.
4. Host sends `{ t:"ok", m2 }`; both verify and derive AES-256-GCM directional keys via HKDF-SHA256 from SRP key K.
5. Attended: host UI shows consent dialog (controller name, mode, 60s timeout, Deny default; title/subtitle/explanation and request log indicate view only when requested). On allow host sends encrypted control `accepted { viewOnly: <requested> }`, else `rejected { reason }` and closes. Unattended: host auto-accepts after SRP success, also carrying `ViewOnly`.
6. Controller sends encrypted `hello`; host replies `session_info { hostName, displays, capabilities, viewOnly }` (`supportsClipboard`/`supportsFileTransfer` false and `viewOnly:true` in view-only) and starts video pump. `HostHandshakeResult.ViewOnly` and `ControllerHandshakeResult.ViewOnly` expose the negotiated flag; `ControllerService` computes final view-only as `request.ViewOnly || handshake.ViewOnly || sessionInfo.ViewOnly`, so an older host ignoring the request still cannot receive input from the viewer.

### 5.3 SRP-6a parameters
- RFC 3526 2048-bit MODP group 14 (`g=2`), SHA-256, identity `"drishti"`.
- `k = SHA256(N | PAD(g))`; `x = SHA256(salt | SHA256(I | ":" | P))`; `v = g^x mod N`.
- `A = g^a`, `B = k*v + g^b`, `u = SHA256(PAD(A) | PAD(B))`.
- `M1 = SHA256((SHA256(N) XOR SHA256(g)) | SHA256(I) | salt | PAD(A) | PAD(B) | K)`.
- `M2 = SHA256(PAD(A) | M1 | K)`; `K = SHA256(PAD(S))`.
- Session keys: `HKDF-SHA256(ikm=K, info="drishti/c2h/v1" | "drishti/h2c/v1")`.
- OTP: 8 chars from unambiguous 32-char alphabet (`ABCDEFGHJKLMNPQRSTUVWXYZ23456789`), displayed `XXXX-XXXX`, 40 bits entropy, rotates every 5 minutes and after each successful attended session.
- Device ID: 9 digits, generated once and persisted.

### 5.4 Secure session frames
- `SecureChannel`: AES-256-GCM, 16-byte tag, implicit nonce = 4 zero bytes + 8-byte big-endian counter. Separate send/receive keys. Counter mismatch/tamper → `CryptographicException` and session closes.
- Plaintext packet layout: `[kind:1][payload]`
  - `1` VideoFrame: header `width u32, height u32, x i32, y i32, format u8 (0=JPEG), frameId u32, timestampMs i64` (all little-endian) + JPEG bytes.
  - `2` Control: UTF-8 JSON (`ControlMessage`, camelCase, nulls omitted).
  - `3` Clipboard: UTF-8 text.
  - `4` FileChunk: 16-byte transfer GUID + 8-byte little-endian file offset + 1..65536 data bytes (used in either direction).
  - `5` ClipboardImage: PNG bytes (8-byte PNG signature, 1..12 MiB `ClipboardRules.MaxImageBytes`); invalid/oversized packets are skipped by the decoder.
- Control types (controller→host): `hello`, `select_display`, `set_stream`, `mouse_move`, `mouse_button`, `mouse_wheel`, `key`, `text`, `clipboard_get`, `clipboard_set`, `ping`, `disconnect`, `file_start`, `file_complete`, `file_cancel`, and host-file responses `host_file_accept`, `host_file_reject`, `host_file_done`, `host_file_error`. `file_start` supports optional `clipboardGroup` (GUID) and `clipboardLast` for copied-file clipboard batches.
- Control types (host→controller): `session_info`, `accepted`, `rejected`, `pong`, `clipboard`, `notice`, `error`, `file_accept`, `file_done`, `file_error`, and host-initiated file transfer controls `host_file_start`, `host_file_complete`, `host_file_cancel`. `host_file_start` also supports optional `clipboardGroup`/`clipboardLast`.
- File transfer (both directions): one active transfer per direction, max 2 GiB, 64 KiB sequential chunks, sanitized unique final names in `Downloads\DrishtiRemote`, resumable staged partials under `<receive folder>\.drishti-partials\<sha256-hex>.part`, `session_info.supportsFileTransfer` advertises support. Offers carry `resumeKey` = SHA-256 hex of file contents (optional for legacy peers); receivers inspect staged partials and return `resumeOffset` in `file_accept`/`host_file_accept`, senders seek to it and report progress/results with `Resumed`; cancel/session teardown preserve non-empty resumable partials (empty and legacy ones are deleted), protocol/bad-key errors delete them, stale partials are pruned after 14 days, and final unique names are allocated at completion. Legacy senders/receivers without `resumeKey` keep direct-to-final-file behavior. Controller→host has no per-file prompt (covered by session approval); host→controller raises `HostFileOffered` (with `ResumeOffset`/`IsResume`), viewer shows Receive/Decline (banner notes resume percentage), auto-declines after 60 s. Clipboard copied-file batches (`clipboardGroup` set) have stricter limits (≤8 files, ≤16 MiB each, ≤32 MiB total per group, enforced on both sender and receiver): host→controller batches auto-accept without `HostFileOffered`/per-file completion events and raise `ClipboardFilesReceived` only after the final file is saved; controller→host batches are applied to the host clipboard (`SetFiles`) after the final file completes; failed/cancelled/rejected files clear the pending group without deleting earlier saved files. Regular host→controller transfers still prompt.
- Clipboard sync (both directions): `ClipboardRules` (Core/Protocol) holds limits (`MaxImageBytes=12 MiB`, `MaxFiles=8`, `MaxFileBytes=16 MiB`, `MaxFilesTotalBytes=32 MiB`), PNG signature validation, `TryValidateFiles`, `Read(IClipboardAccess)` snapshot with precedence files → image → text, and content signatures (`t:`/`i:`/`f:` + SHA-256 hex). Host polls ~700 ms and sends `clipboard { text }`, packet kind 5 for images, or a clipboard-file transfer batch; controller viewer polls ~700 ms and sends `clipboard_set { text }`, `SendClipboardImageAsync` (packet kind 5), or sequential clipboard-file transfers. Applied updates set the signature and a short timestamp window (`_clipboardAppliedAtMs`/`_clipboardAppliedTick`) so polls do not echo. Host `clipboard_get` answers text/image immediately, or launches a background task for file batches after updating its signature. View-only blocks clipboard text/image/file sync and polling on both sides; legacy peers ignore unknown packet kind 5 and optional fields.
- View-only enforcement (defense in depth): host ignores `mouse_*`/`key`/`text`/`clipboard_get`/`clipboard_set`, binary `ClipboardText`/`ClipboardImage`, and `FileChunk`; skips clipboard polling; answers `file_start` with `file_error` ("File transfer is disabled in view-only sessions."); `HostSessionRunner.SendFileAsync` fails; `ActiveHostSession.CanOfferFiles` hides per-session Send file. Controller typed input/clipboard/image/file helpers return `false`/fail, incoming clipboard text/image/`FileChunk` packets and clipboard file batches are ignored, and `host_file_start` is answered with `host_file_error`. `set_stream`/`select_display`/`ping` remain available.

### 5.5 Server
- ASP.NET Core minimal API, default `http://0.0.0.0:47800`, `/ws/host`, `/ws/control`, `/healthz`, `/api/info`, `/favicon.svg`, `/favicon.ico`, landing page (shows the brand mark).
- Pause mode: `RelayHub.IsPaused`/`SetPaused`; while paused new host registrations fail with `register_failed` code `relay_paused` and controller connects fail with `connect_failed` code `relay_paused`, while existing paired sessions keep relaying. `/healthz` reports `paused`; `ControllerErrors.Paused` maps `relay_paused` to a user message.
- Loopback lifecycle control: when `DRISHTI_CONTROL_TOKEN` is set, `POST /internal/control` accepts `{ action: "pause"|"resume"|"shutdown" }` with header `X-Drishti-Control-Token` (constant-time compare), loopback only (403 otherwise), not mapped when the env var is unset. `RelayControl` holds constants; `RelayServerEndpoints.MapRelayEndpoints(controlToken)`; `Program` passes `DRISHTI_CONTROL_TOKEN`. Shutdown uses `IHostApplicationLifetime.StopApplication` after a short delay; `HostOptions.ShutdownTimeout` is 2 s.
- TLS expected via reverse proxy (Caddy/Nginx) or Kestrel cert config; docs cover this.
- UDP hole-punch coordination (planned, not yet implemented): see roadmap.

### 5.6 Windows platform
- Screen capture: GDI `BitBlt` from screen DC into top-down 32bpp DIB section, cursor drawn with `DrawIconEx`, encoded/resized as JPEG with SkiaSharp 4.159.0 (`SKSamplingOptions` linear + linear mipmap). Monitor enumeration via `EnumDisplayMonitors`.
- Input: `SendInput` (absolute virtual-desktop mouse coordinates, virtual keys with scan codes, Unicode text events).
- Clipboard: Win32 `CF_UNICODETEXT` text get/set; images via registered `PNG` format or `CF_DIB`/`CF_DIBV5` decoded to PNG with SkiaSharp (24/32-bit BI_RGB/BI_BITFIELDS, mask extraction, top-down/bottom-up, alpha), and `SetImagePng` writes registered `PNG` + opaque 24-bit `CF_DIB`; copied files via `CF_HDROP` (`DROPFILES` UTF-16 double-null list, `DragQueryFile`); all with retries.
- Startup: `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`.

### 5.7 Core services
- `HostService`: starts a direct TCP listener, LAN discovery announcer/listener, and a persistent relay loop (with backoff); owns rotating OTP (5 min + after each attended session), active sessions, unattended verifier handling, consent prompts (`ConsentPrompt.Decision`, 60 s timeout, Deny default), and session history events. Raises `StateChanged`, `ConsentRequested`, `HistoryRecorded`.
- `HostSessionRunner`: per-session host pump. Starts video only after `session_info` is sent; handles control, input, clipboard polling (~700 ms via `ClipboardRules.Read` for text/PNG/validated copied files with signature echo suppression and applied-timestamp window), `clipboard_get` answers (`AnswerClipboardGetAsync`; files run as a background clipboard-file batch), clipboard set, ping/pong, stream/display changes, and receives controller→host file transfers (`file_start`/`FileChunk`/`file_complete`/`file_cancel`; clipboard batches carry `clipboardGroup`/`clipboardLast` and the final completion calls `SetFiles`) into `HostOptions.ReceivedFilesDirectory` (default `%USERPROFILE%\Downloads\DrishtiRemote`). Also sends host→controller files via `SendFileAsync(localPath, progress, ct, clipboardGroup, clipboardLast)` (`host_file_start` offer, waits for `host_file_accept`, streams `FileChunk`s, sends `host_file_complete`, awaits `host_file_done`/error; 30 s accept/completion waits); outgoing clipboard file batches use a per-batch gate. Takes `viewOnly` from `HostHandshakeResult.ViewOnly`; in view-only it ignores input/clipboard text/image/file packets, skips clipboard polling, rejects `file_start` and `SendFileAsync`, and reports `viewOnly:true` with clipboard/file capabilities false in `session_info`.
- `ControllerService`: connects direct or via relay, runs the SRP handshake (passing `request.ViewOnly` as hello `viewOnly`), sends `hello` and waits for `session_info` (preserving early frames), then exposes events (`VideoFrameReceived`, `ControlReceived`, `ClipboardReceived`, `ClipboardImageReceived`, `ClipboardFilesReceived`, `HostFileOffered`, `HostFileProgress`, `HostFileCompleted`, `Closed`), typed send helpers (`SetClipboardAsync`, `SendClipboardImageAsync`), `controller→host` `SendFileAsync(localPath, progress, ct, clipboardGroup, clipboardLast)` with `IProgress<FileTransferProgress>`, and host→controller receive handling (sanitizes, prompts via `HostFileOffer` for regular files, auto-accepts validated clipboard batches with per-group count/byte limits, saves into `ControllerConnectRequest.ReceivedFilesDirectory` or default receive folder, verifies offset/size, replies `host_file_accept`/`reject`/`done`/`error`, cleans partials; clipboard batches suppress per-file progress/completion and raise `ClipboardFilesReceived` on final completion). `HostService.SendFileAsync(sessionId, path, progress, ct)` routes to the active `HostSessionRunner`; `HostFileOffer` exposes `Accept()`/`Decline()`/`Decision` (plus internal clipboard group metadata). `IsViewOnly`/`Info.ViewOnly` are set when the request, handshake, or `session_info` says view-only; typed input/clipboard/image/file helpers then refuse locally, incoming clipboard/image/file chunks are ignored, and `host_file_start` is rejected with `host_file_error`.
- Connection quality/diagnostics: `ConnectionQualityRules` maps round-trip ping to Unknown/Excellent (≤40 ms)/Good (≤100 ms)/Fair (≤200 ms)/Poor with labels; `SessionDiagnostics` (App) builds a plain-text report (app version, status, host, transport, auth, quality, stream resolution/fps, frames/bytes received, duration, UTC timestamp).
- App logging (`App.Services`): `RotatingLogWriter` writes single-line timestamped entries to `%APPDATA%\DrishtiRemote\logs\drishti.log`, rolls at 512 KB (`drishti.1.log` … `drishti.4.log`, max 5 files), sanitizes control characters/newlines and caps level/category/message lengths; `AppLog` is the static facade initialized in `Program.Main` (no-op before init; `AppDomain.UnhandledException` hook). Logged: app start/exit, host start/restart/failure, consent requests and decisions, outgoing session established, recorded history entries, settings/security changes, and errors. Never log passwords, one-time codes, SRP material, clipboard contents (text/images/copied file lists), screen contents, or handshake secrets. `AppLog.BuildReport()`/`Export(destination)` combine retained files with header/version metadata.
- `HostOptions.FromSettings(AppSettings)` maps persisted settings to hosting options; `MainWindowViewModel` only restarts hosting when host-relevant options changed.
- In-app local relay (`App.Services`): `DotnetRuntimeProbe.Probe()` tries host paths in order (`DRISHTI_DOTNET_HOST`, `DOTNET_HOST_PATH`, running `dotnet.exe`, `DOTNET_ROOT`, `PATH`, Program Files, `%USERPROFILE%\.dotnet`, `%LOCALAPPDATA%\Microsoft\dotnet`) and runs `--list-runtimes`, requiring both `Microsoft.NETCore.App 11.x` and `Microsoft.AspNetCore.App 11.x` (`TryParseListRuntimes` picks highest 11.x each). `RelayServerLocator.Find()` prefers `relay\DrishtiRemote.Server.dll` under the app base, then the app folder, then walks up to `src/DrishtiRemote.Server/bin/{Debug|Release}/net11.0/DrishtiRemote.Server.dll` (Release first if base contains `\Release\`). `LocalRelayService` (`ILocalRelayService`) validates Relay URL is plain `ws://` root (port 1–65535, `http://` normalizes to ws), reports `LocalRelayStatus` (`LocalRelayState`: Unavailable/Stopped/Starting/Running/Paused/Stopping/Faulted + availability/URL problem flags and Can* command gates), refuses Start when runtime/server/URL/port unavailable, spawns `dotnet <server.dll>` with `DRISHTI_CONTROL_TOKEN=<random 24-byte hex>` and `DRISHTI_URLS=http://0.0.0.0:<port>`, drains stdout/stderr into a 12-line buffer for failure detail, polls `/healthz` for `service == "drishti-relay"` (12 s timeout), and implements Pause/Resume (control endpoint), Stop (graceful shutdown + 5 s wait then kill), Close (immediate `Kill(entireProcessTree)`), unexpected-exit detection, port-busy check, and kill-on-dispose. Logs lifecycle actions to `AppLog` category `Relay` without tokens. `UnavailableLocalRelayService` is the no-op default for tests.
- `AppSettings`/`SettingsStore`: `%APPDATA%\DrishtiRemote\settings.json` (device ID, display/controller name, relay URL, ports, toggles, stream defaults, theme, startup, saved devices (max 12), history, stored unattended SRP verifier).

### 5.8 Avalonia app
- Fluent theme (`RequestedThemeVariant` Dark/Light/Default from settings) + `Styles/Theme.axaml` custom Dark/Light brushes, typography classes, cards, chips, buttons (`primary`, `secondary`, `ghost`, `danger`, `dangerOutline`, `nav`, `mode`, `pill`). Sidebar nav uses "Segoe MDL2 Assets" glyphs; brand mark uses `assets/branding/drishti-256.png` in sidebar/About and `drishti.ico` for the exe, taskbar, and all windows.
- `MainWindow`: sidebar (This PC, Connect, Sessions, Settings, About), sidebar device summary footer, active-session banner with End session, `ContentControl` + `DataTemplate` page mapping. Owns queued modal `ConsentDialog`s (restores/foregrounds the window, flashes the taskbar button, allow/deny, 200 ms countdown, closes on timeout/cancel; view-only requests show a "Connection request — view only" title/subtitle/explanation and the request log notes "(view only)") and opens non-modal `ViewerWindow`. `WindowSizing.FitToWorkingArea` shrinks startup windows (or maximizes if the minimum size won't fit) so title-bar buttons stay visible on small/scaled laptops; `ViewerWindow` restores its pre-fullscreen state on exit and requests Windows `WDA_EXCLUDEFROMCAPTURE` so it is omitted from local screen capture.
- `HomeViewModel`/`HomePage`: formatted device ID, security code with 1 s countdown, copy/rotate commands, relay/direct/LAN status chips + details, Accept connections toggle, unattended status, active sessions list with per-session "Send file" button (multi-select picker, sequential queue, progress/completion notice; hidden and refused for view-only sessions, which are labeled "View only" and expose `ActiveHostSession.CanOfferFiles=false`), nearby LAN devices with one-click prefill to Connect, and this PC's **Your direct addresses** list (`ip:port` for each local IPv4 interface, private LAN ranges first, copy button; refreshed on host updates and every 5 s via `EndpointParser.FormatDirectEndpoints`/`GetLocalIPv4Addresses`).
- `ConnectViewModel`/`ConnectPage`: Relay (9-digit ID) vs Direct (host:port) mode cards, one-time code vs unattended password, View only ToggleSwitch (`IsViewOnly` → `ControllerConnectRequest.ViewOnly`, clears errors), controller name, Enter-to-connect, error/status, saved recent devices.
- `SessionsViewModel`/`SessionsPage`: history rows (direction, peer, mode, auth, outcome chip, duration, local time), clear history.
- `SettingsViewModel`/`SettingsPage`: device/display/controller names, regenerate device ID, hosting toggles, relay URL + direct port validation, **Local relay server** card (state chip, runtime-ready text, Refresh, error/problem box, Start / Pause-Resume / Stop / Close buttons via `LocalRelayViewModel`; disabled when runtime/server/URL unavailable; `MainWindowViewModel` constructs the real `LocalRelayService`, `SettingsViewModel.LoadFromSettings` calls `LocalRelay.Refresh()` so changing Relay URL re-evaluates, and dispose unwinds both), stream default sliders (JPEG 30-95, FPS 5-30, scale 25-100%), theme, Start with Windows (registry via `StartupManager`, rolled back with warning on failure), unattended password set/remove (min 8 chars, confirmation; stores only SRP verifier), Diagnostics & logs card (log folder path, Export logs via SaveFilePicker → `AppLog.Export`, Open logs folder, inline success/error status), save/apply with success/error status.
- `ViewerViewModel`/`ViewerWindow`: background JPEG decode with pending-frame coalescing (`Bitmap`), live stats chip (`Quality · WIDTH×HEIGHT · fps · ping`; clicking copies a `SessionDiagnostics` report to the clipboard without syncing it to the host), stream presets (Balanced 72q/18fps/1.0, High quality 90q/24fps/1.0, Text & office 82q/10fps/1.0, Low bandwidth 45q/10fps/0.75), display selection, clipboard sync (700 ms polling via `ClipboardRules.Read`: plain text, PNG images sent with `SendClipboardImageAsync`, and copied-file batches sent sequentially through `SendFileAsync` with a shared `clipboardGroup`; content-signature echo suppression; incoming host text/image/files applied via `SetText`/`SetImagePng`/`SetFiles` with `ClipboardFilesReceived` showing a "Clipboard file(s) received" notice), remote notice toast with 5 s auto-hide (rendered above the overlay so copy feedback is visible when disconnected), ended/lost overlay with a "Copy diagnostics" action, disconnect, "Send file" support (multi-select picker via `StorageProvider.OpenFilePickerAsync` plus drag-and-drop of files onto the viewer; files are queued one at a time, with progress/completion in the notice toast — "Resuming" when continuing a staged partial — and a Cancel send button), and host file offer banner (Receive/Decline, file name/size plus resume percentage when resuming, progress/completion/error toast; banner pointer input does not leak to remote mouse). Input: tunnel `KeyDown`/`KeyUp`/`TextInput`; printable text via `TextAsync`, shortcuts/modifiers/navigation keys via VK `KeyAsync` (extended flag); F11 toggles fullscreen, Esc exits fullscreen; AltGr text passes through; all held keys released on window deactivation; mouse coords mapped from letterboxed image rect to 0..1; wheel delta ×120. In view-only sessions (`IsViewOnly`): title/subtitle say view only, a `VIEW ONLY` warning chip renders over the video (visible in fullscreen), all remote mouse/keyboard/text handlers are suppressed while F11/Esc fullscreen and Disconnect still work, clipboard polling/sync and host-file offers are ignored, and Send file is hidden/refused (`CanSendFile=false`).
- `ConnectViewModel` saves successful targets to `SavedDevices`; `ViewerViewModel` records outgoing history once; `MainWindowViewModel` persists incoming/outgoing history and refreshes Sessions.

## 6. Roadmap / status checklist

### Phase 0 — Skeleton
- [x] Install portable .NET 11 SDK (11.0.101) at `%USERPROFILE%\.dotnet`
- [x] Create solution + core/server/platform/tests projects
- [x] Add Avalonia app project
- [x] Add `scripts/build.ps1`, Git repo, `.gitignore`, `global.json`

### Phase 1 — Core security & protocol
- [x] `Srp` (client/host/verifier)
- [x] `SecureChannel` (AES-GCM, directional keys, counters)
- [x] `ControlMessage` DTO + serializer + `SessionPacketCodec` / `VideoFrameCodec`
- [x] `ITransport`, `TcpTransport`
- [x] `SessionHandshake` (host + controller)
- [x] Unit tests for SRP, channel, codecs

### Phase 2 — Server
- [x] `RelayHub` + WS endpoints + health/info + landing page + favicon endpoints
- [x] `RelayClient` + `RelaySessionTransport` in Core
- [x] Tests for relay routing and unauthorized relay rejection

### Phase 3 — LAN + Windows platform
- [x] LAN discovery announcer/listener
- [x] Screen capture (monitors, cursor, JPEG, resize, frame hash)
- [x] Input injection (mouse, wheel, keys, Unicode text)
- [x] Clipboard + startup manager

### Phase 4 — Avalonia app
- [x] App project, theme resources, manifest, brand icon (exe/taskbar/window/sidebar/About) and README icon
- [x] Settings/session history persistence
- [x] HostService: direct listener, relay loop, OTP rotation, consent, sessions, banner
- [x] ControllerService: direct + relay connect, handshake
- [x] Main window + sidebar + pages (Home, Connect, Sessions, Settings, About)
- [x] Consent dialog + active-session banner + viewer window with input/clipboard/fullscreen
- [ ] End-to-end manual self-test on the owner's PC (same PC via localhost relay and direct) — service-level integration tests cover the full flow with fakes; app smoke-launch verified
- [ ] App-side unit tests (e.g. `VirtualKeys` mapping) — optional; test project currently targets net11.0

### Phase 5 — CI, docs, release
- [x] GitHub Actions `ci.yml` (build + test + server Docker build) — verified green on GitHub
- [x] GitHub Actions `release.yml` (Windows app zip, server win/linux binaries, GitHub release) — exercised by tag `v0.1.0-preview.1`; all three assets uploaded and locally smoke-tested (app launches, server `/healthz` + `/favicon.svg` + landing mark OK)
- [x] README, LICENSE (AGPL-3.0-or-later), SECURITY, ARCHITECTURE, PROTOCOL, SELF_HOSTING, ROADMAP, CONTRIBUTING
- [x] Dockerfile + docker-compose + Caddy example
- [x] Create/push public GitHub repo `https://github.com/NaveenKumarYeluri/drishti-remote`, verify CI run
- [x] Publish v0.1.0 pre-release (`v0.1.0-preview.1`) and verify release assets — published 2026-12-19; Windows app zip, relay win-x64/linux-x64 archives, app smoke-launched and relay `/healthz`/favicon checked from downloaded assets

### Phase 6 — post-MVP ideas
- [ ] UDP hole punching / direct P2P (LiteNetLib or custom reliable UDP; server UDP coordinator)
- [ ] Unattended service / Windows service mode, UAC elevation support
- [x] Controller → host file transfer (encrypted 64 KiB chunks, 2 GiB cap, safe receive folder, Viewer "Send file" action with multi-file queue/drag-and-drop/cancel, integration tests)
- [x] Host → controller file transfer (encrypted 64 KiB chunks via `host_file_*` controls, viewer Receive/Decline offer prompt, Host "Send file" per active session, integration tests)
- [x] Rotating privacy-safe app logs + Settings Diagnostics & logs export/open folder (5 × 512 KB files, sanitized single-line entries, never logs passwords/codes/clipboard/screen; tests)
- [x] View-only sessions (controller `View only` toggle, `viewOnly` handshake negotiation, host enforcement of input/clipboard/file blocking, consent/active-session/viewer view-only UI, controller-side legacy-host safeguard, tests)
- [x] In-app local relay controls (Settings card Start/Pause-Resume/Stop/Close/Refresh, .NET 11 runtime probe + server locator, loopback token control endpoint on server, pause mode refusing new registrations/connect requests, release workflow bundles framework-dependent `relay\` server in app zip, tests incl. real child relay process and UI smoke test)
- [x] Resumable file transfers (both directions: SHA-256 `resumeKey` on offers, staged `.drishti-partials` partials, `resumeOffset` in accept replies, sender seek/resume progress, cancel/session preservation, 14-day pruning, legacy peer fallback; tests)
- [x] Clipboard images & copied files (PNG packet kind 5 ≤12 MiB, `ClipboardRules` limits/validation/signatures, copied-file batches via resumable transfers with `clipboardGroup`/`clipboardLast`, host/controller echo suppression, host→controller batch auto-accept and `ClipboardFilesReceived`, Windows clipboard PNG/CF_DIB and CF_HDROP support, view-only blocking, legacy text compatibility; tests)
- [ ] Audio forwarding, chat, session recording, address book, Android/Linux hosts
- [ ] H.264/AV1 hardware encoding, WebRTC transport, code signing
- [ ] SPAKE2/Noise upgrade and external security audit

## 7. Build / test commands (resource-capped)

```powershell
# Build everything locally (max 2 workers, no shared compiler):
powershell -ExecutionPolicy Bypass -File scripts/build.ps1

# Or directly:
$env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER='1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$env:DOTNET_gcServer='0'
& "$env:USERPROFILE\.dotnet\dotnet.exe" build DrishtiRemote.slnx -m:2 -p:UseSharedCompilation=false

# Tests only
powershell -ExecutionPolicy Bypass -File scripts/build.ps1 -Target test -Project tests/DrishtiRemote.Tests

# Build a single project (e.g. the Avalonia app)
powershell -ExecutionPolicy Bypass -File scripts/build.ps1 -Target build -Project src/DrishtiRemote.App
```

Run relay locally (one command; builds server if missing; use `-Background`, `-Status`, `-Stop`, `-Port`, `-Build`):
```powershell
powershell -ExecutionPolicy Bypass -File scripts/relay.ps1
powershell -ExecutionPolicy Bypass -File scripts/relay.ps1 -Background
powershell -ExecutionPolicy Bypass -File scripts/relay.ps1 -Status
powershell -ExecutionPolicy Bypass -File scripts/relay.ps1 -Stop
```
State/logs: `%LOCALAPPDATA%\DrishtiRemote\relay.pid`, `relay.log`, `relay.err.log`; default `/healthz` at `http://127.0.0.1:47800/healthz`.

Run server directly:
```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project src/DrishtiRemote.Server -c Debug --no-build
```
Default server: `http://127.0.0.1:47800` (host/controller relay URL `ws://127.0.0.1:47800`).

Run app locally (after build):
```powershell
& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project src/DrishtiRemote.App -c Debug --no-build
```

App data: `%APPDATA%\DrishtiRemote\settings.json` and rotating logs in `%APPDATA%\DrishtiRemote\logs\` (`drishti.log` active + `drishti.1.log`–`drishti.4.log`, 512 KB per file; export writes a user-chosen copy).

## 8. Current status / notes for next AI

- Repository history was scrubbed of personal data: the original repo was renamed privately to `NaveenKumarYeluri/drishti-remote-precleanup` and replaced with a fresh public repo `NaveenKumarYeluri/drishti-remote` pushed from the clean local history (all commits authored as `NaveenKumarYeluri <246624554+NaveenKumarYeluri@users.noreply.github.com>`). CI is green through the `v0.1.0-preview.1` release (Windows build + tests and Docker image `/healthz` smoke on ASP.NET Core 11); the private precleanup archive was deleted.
- Toolchain: .NET 11 SDK 11.0.101, Avalonia 12.2.2, SkiaSharp 4.159.0, xUnit v3 4.0.4 via Microsoft Testing Platform (TRX report extension 2.5.3), GitHub Actions at current majors (checkout v7, setup-dotnet v6, upload-artifact v7, download-artifact v8, build-push-action v7, setup-buildx-action v4, action-gh-release v3).
- All 5 projects build cleanly (0 warnings) with the capped build on net11.0 / net11.0-windows; full test suite: **420 passed, 0 failed** (app `VirtualKeys` mapping, Settings/Connect/Sessions view-model and command tests, local relay tests (`LocalRelayTests`: runtime list parsing, server locator, Relay URL validation, runtime/server/URL gates, view-model states/commands, Settings refresh, real child relay start/pause/resume/stop/close and busy-port fault), rotating log/AppLog/Settings log status tests, connection quality/diagnostics formatting tests, file-transfer receive-file allocation tests, clipboard rules/signature/precedence tests and clipboard image/copied-file sync integration tests (limits, echo suppression, view-only blocking), view-only handshake/integration/view-model tests, `EndpointParser` direct-address/relay-URL/direct-endpoint formatting tests, `RelayHub` pause/control-token tests, plus C# codec/rules/integration tests including host→controller transfers). The test project targets `net11.0-windows` and references the App project; `scripts/build.ps1 -Target test` builds first, then runs `dotnet test --project/--solution --no-build` (MTP mode does not accept MSBuild switches).
- CI is green on `a8ed09f` (run `51307585426`: Windows build + **394 tests** including relay pause/control-endpoint and local relay controls, Docker image `/healthz` smoke); previous green `638a8e2` (run `50701978221`, 362 tests including view-only handshake/integration/view-model tests), `57dacd8` (run `50699017659`, 355 tests) and `f391f2b` (run `50567105957`, 341 tests); `v0.1.0-preview.1` remains at `ca1203e`. `tests/DrishtiRemote.Tests/App/ViewModelTests.cs` covers `SettingsViewModel` validation/clamping/password/id flows, `ConnectViewModel` mode/auth/saved-device flows, `SessionsViewModel` row/outcome/duration mapping and clear-command state, and `RelayCommand`/`AsyncRelayCommand` state. `tests/DrishtiRemote.Tests/App/DiagnosticsTests.cs` covers `ConnectionQualityRules` thresholds/labels and `SessionDiagnostics` byte/duration/text formatting (feature in `4e63520`). App smoke-launched for 8 s after the diagnostics change: stayed running with no stdout/stderr output.
- Consent-window attention and viewer capture exclusion: `WindowAttention` restores minimized windows (`SW_RESTORE`, preserving maximized state), attempts foreground activation, and flashes the taskbar button via `FlashWindowEx`; `MainWindow` invokes it when a new consent prompt arrives. `WindowCaptureExclusion` calls `SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)` on `ViewerWindow` open (best-effort; Windows 10 2004+). The test project now targets `net11.0-windows` and references `DrishtiRemote.App`; `tests/DrishtiRemote.Tests/App/VirtualKeysTests.cs` covers letter/digit/numpad/function/OEM/extended/modifier mappings.
- Local relay helper `scripts/relay.ps1`: PowerShell 5.1 script that builds `DrishtiRemote.Server` (capped MSBuild, only when DLL missing unless `-Build`), runs it in the foreground or `-Background` (hidden, PID in `%LOCALAPPDATA%\DrishtiRemote\relay.pid`, stdout/stderr to `relay.log`/`relay.err.log`, waits for `/healthz`), and supports `-Status` and `-Stop` (validates PID command line contains `DrishtiRemote.Server`); `-Port` sets `DRISHTI_URLS=http://0.0.0.0:<port>`; idempotent if already running. Tested locally: start -> health `onlineHosts: 1` with Windows app registered -> second `-Background` reports existing -> `-Status` ok -> `-Stop` closes port -> `-Status` exits 1. Left running in background for user's Android test at first, then stopped before developing the in-app local relay controls to free port `47800`. Minimal runtime note: ASP.NET Core Runtime 11 (x64) runs both built app and relay DLLs (desktop app needs only `Microsoft.NETCore.App`; relay needs `.NETCore.App` + `AspNetCore.App`); release zips are self-contained. README and `docs/SELF_HOSTING.md` updated; no C# changes (368 tests unchanged).
- Local direct addresses on This PC (feature after `0cbccef`): `EndpointParser.GetLocalIPv4Addresses` filters down/loopback/tunnel adapters, loopback/link-local/0.0.0.0 addresses; `EndpointParser.FormatDirectEndpoints(addresses, port)` validates port, dedupes `ip:port`, orders private LAN ranges first; `HomeViewModel.LocalDirectAddresses`/`HasLocalDirectAddresses`/`CopyLocalDirectAddressCommand` refresh on every host update and every 5 s; `HomePage` shows a "YOUR DIRECT ADDRESSES" box with a Copy button per address. Tests added in `EndpointParserTests`; local capped build 0 warnings/0 errors, **368 tests pass**; app smoke-launched 6 s (PID running, window "Drishti Remote", logs show startup + hosting-started).
- Controller → host file transfer is implemented (commits `aa4c6cd` core/tests, `bd78dbd` viewer UI, `e76a658` docs): `PacketKind.FileChunk` (24-byte header: GUID + int64 offset + 64 KiB payload), `file_start`/`file_accept`/`file_complete`/`file_done`/`file_error`/`file_cancel` controls, `FileTransferRules` sanitization/limits, `ControllerService.SendFileAsync` with progress/cancellation, host receive path in `HostSessionRunner` (default `%USERPROFILE%\Downloads\DrishtiRemote`, 2 GiB cap, one active transfer, partial file deleted on cancel/error/session end), and the Viewer "Send file" toolbar action. The viewer now sends multiple files sequentially (multi-select picker or drag-and-drop onto the video surface), shows per-file progress with a Cancel send action, and stops the queue on cancel/disconnect. Tests: `FileTransferTests` and `FileTransferIntegrationTests`. Manual UI transfer test on the owner's PC is still pending.
- Host → controller file transfer is implemented (commits `30f57ed` core/tests, `ad66201` app UI): host-side controls `host_file_start`/`host_file_complete`/`host_file_cancel`, controller replies `host_file_accept`/`host_file_reject`/`host_file_done`/`host_file_error`; `FileTransferRules.CreateUniqueReceiveFile` shared by both receivers; `HostFileOffer` (Accept/Decline/Decision, 60 s auto-decline); `ControllerService` raises `HostFileOffered`/`HostFileProgress`/`HostFileCompleted`, validates names/sizes/offsets, saves into `ReceivedFilesDirectory` (default `Downloads\DrishtiRemote`), and deletes partials; `HostSessionRunner.SendFileAsync` waits 30 s for accept and completion; `HostService.SendFileAsync(sessionId, …)` routes via active runner map; This PC active sessions have a "Send file" button (multi-select, sequential queue, progress/final notice in HomeViewModel); ViewerWindow shows a Receive/Decline offer banner and receive progress/completion toast. Tests: `HostFileTransferIntegrationTests` (send/unique names/zero-byte/decline/cancel cleanup/concurrent busy/unknown session/missing file) and `FileTransferTests.CreateUniqueReceiveFile_CreatesFolderAndAvoidsCollisions`. Host session is registered before `RunAsync` starts so an early `SendFileAsync` finds the runner. App smoke-launched for 8 s after UI change: stayed running with no stdout/stderr output. Manual UI test of host→controller send on the owner's PC is still pending.
- Rotating privacy-safe logs + Settings export implemented (commit `e606a9d`, docs `docs: document rotating app logs and Settings log export`): `Services/RotatingLog.cs` (`RotatingLogWriter`: single-line `[UTC ISO-8601] [LEVEL] [Category] message [| ExceptionType: message]`, control characters/newlines flattened, length caps, 512 KB roll, max 5 files, oldest-to-newest report/export, IO failures swallowed) and `Services/AppLog.cs` (static facade, `%APPDATA%\DrishtiRemote\logs`, no-op before init). `Program.Main` initializes logging, logs start/exit, and hooks `AppDomain.UnhandledException`; `MainWindowViewModel` logs host start/restart/failure, consent request+decision, outgoing session established, history records, and save errors; `SettingsViewModel` logs settings applied and security changes. Settings **Diagnostics & logs** card shows the log folder, **Export logs** (SaveFilePicker → header/version + retained files text report) and **Open logs folder**, with inline success/error status. Never logs passwords, one-time codes, SRP material, clipboard text, screen content, or file bytes. Tests: `tests/DrishtiRemote.Tests/App/LoggingTests.cs` (sanitization/truncation, rotation order/caps, unwritable directory, report/export validation, `AppLog` lifecycle/no-op, Settings log status/directory notification). Local build 0 warnings/0 errors, **355 tests pass**; app smoke-launched 8 s: stayed running, no stdout/stderr, wrote `drishti.log` with starting-version and hosting-started entries.
- View-only sessions implemented (commits `2ddc1c1` core, `eb4c10b` app): controller `View only` toggle on Connect (`ConnectViewModel.IsViewOnly` → `ControllerConnectRequest.ViewOnly`); `hello { viewOnly }` parsed into `AuthContext.ViewOnly`; consent prompt/dialog labeled view only; `accepted { viewOnly }` and `session_info { viewOnly, supportsClipboard:false, supportsFileTransfer:false }`; `HostHandshakeResult.ViewOnly`/`ControllerHandshakeResult.ViewOnly`; host blocks mouse/keyboard/text/clipboard/file packets, skips clipboard polling, rejects `file_start`/`SendFileAsync`, labels `ActiveHostSession` ("View only", `CanOfferFiles=false`, hides Send file); controller computes `request.ViewOnly || handshake.ViewOnly || sessionInfo.ViewOnly` and locally blocks typed input/clipboard/file helpers, incoming clipboard/`FileChunk`, and `host_file_start` (legacy-host safeguard); viewer shows `VIEW ONLY` chip, suppresses input/clipboard/offers/Send file, keeps F11/Esc fullscreen and Disconnect. Tests: `SessionHandshakeTests` (attended/unattended view-only + default false), `ViewOnlyIntegrationTests` (direct session full-blocking + legacy host fallback), `ViewModelTests` (ViewOnly toggle/connect request, active session subtitle/CanOfferFiles). Local build 0 warnings/0 errors, **362 tests pass**; app smoke-launched 8 s: stayed running, no stdout/stderr, wrote startup and hosting-started log entries (smoke logs removed).
- Brand icon added under `assets/branding/` (SVG source, multi-size ICO with 16–256 px entries, 256 px PNG); linked as Avalonia resources for exe/taskbar/window/sidebar/About and embedded in the server for `/favicon.svg`, `/favicon.ico`, landing-page brand mark, and README header. App smoke-launched via `dotnet src/DrishtiRemote.App/bin/Debug/net11.0-windows/DrishtiRemote.dll` for 8 s: stayed running, created default `settings.json`, no stderr output. Manual interactive E2E (consent dialog, viewer input/clipboard, file transfer, theme switch, LAN list, relay via local server) not yet performed.
- App build notes: `NoWarn` includes `AVLN3001` (windows are constructed in code with view models, never via the runtime XAML loader); tests suppress `xUnit1051` (explicit per-operation timeouts/cancellation instead of threading the test token through every helper). No `Panel.ZIndex`; visual order is document order. `WindowsClipboard` is an instance class (`new WindowsClipboard()`); view models keep a static instance for copy/sync. Avalonia 12 uses `SKSamplingOptions` for SkiaSharp 4 resizing and `PlaceholderText` instead of `Watermark`. App/server projects link canonical branding files from `assets/branding/` (don't duplicate binaries in project folders).
- Next steps: manual interactive E2E across two PCs (consent dialog, viewer input/clipboard text/images/copied files, bidirectional file transfer, theme switch, LAN discovery, relay via local server, Settings Export logs/Open logs folder dialogs) still pending; next feature candidates are in-session chat, saved devices & address book, view-model tests for Viewer/MainWindow flows (including host file offer/progress states), and Phase 6 ideas.
- `README.md` and `docs/ROADMAP.md` updated separately as features land. Current status: **resumable file transfers** completed in commit `7a676fc` (`ControlMessage.ResumeKey`/`ResumeOffset`; `FileTransferRules.ComputeResumeKeyAsync` SHA-256 hex, `TryValidateResumeKey`, `GetPartialPath`, `InspectResumableOffset`, `OpenResumablePartial`, `FinalizeResumablePartial`, `DiscardResumablePartial`, `PruneStalePartials` under `.drishti-partials`; `FileTransferProgress.Resumed`/`FileTransferResult.Resumed`; `HostFileOffer.ResumeOffset`/`IsResume`/`ResumeKey`; both services stage/resume, preserve on cancel/teardown, delete on protocol/write errors, validate offsets, keep direct-to-final legacy offers; Viewer/Home notices show "Resuming"; 411 tests at that commit; CI green on run `51316368279`). Docs updated: README, docs/PROTOCOL.md, ARCHITECTURE.md, SECURITY.md, ROADMAP.md.
- **Clipboard images & copied files** implemented in commit `a7675b5` (CI run `51459134752` green: Windows build + **420 tests** + Docker `/healthz` smoke): `ClipboardRules` (`MaxImageBytes=12 MiB`, `MaxFiles=8`, `MaxFileBytes=16 MiB`, `MaxFilesTotalBytes=32 MiB`, PNG signature validation, existing-file validation, `Read` precedence files → image → text, `t:`/`i:`/`f:` SHA-256 signatures); `IClipboardAccess` default `GetImagePng`/`SetImagePng`/`GetFiles`/`SetFiles`; `PacketKind.ClipboardImage=5` + `SessionPacket.ClipboardImage` codec; `SecureSession.SendClipboardImageAsync`; `ControlMessage.ClipboardGroup`/`ClipboardLast` on `file_start`/`host_file_start`; `HostFileOffer` internal clipboard metadata; `ControllerService` events `ClipboardImageReceived`/`ClipboardFilesReceived`, `SendClipboardImageAsync`, `SendFileAsync(..., clipboardGroup, clipboardLast)`, auto-accept of host→controller clipboard file batches (no `HostFileOffered`/per-file completion events, per-group count/byte validation, `ClipboardFilesReceived` after final save, failure/cancel cleanup); `HostSessionRunner` clipboard polling/apply for text/image/copied files, `clipboard_get` answers incl. background file batch, clipboard file groups applied via `SetFiles` after final file, failure/cancel cleanup, outgoing clipboard batch gate; `WindowsClipboard` PNG/`CF_DIB`/`CF_DIBV5` ↔ PNG and `CF_HDROP`/`DROPFILES` file lists; `ViewerViewModel` image/file clipboard polling/upload/apply with signature echo suppression and notices; view-only blocks image/file sync both sides; tests in `ClipboardRulesTests`, `SessionPacketTests`, `ClipboardSyncIntegrationTests` (both directions, batch count/size limits, echo suppression, view-only blocking) and `FakeClipboard` expanded.
- In-app local relay controls implemented (commits: relay pause/control endpoint, app local relay controls, release zip bundles `relay\`, docs): Settings **Local relay server** card works on the owner's PC. UI smoke-tested via UI Automation on debug app PID 11892: Settings showed "Stopped" + "Runtime ready: .NET 11.0.1 + ASP.NET Core 11.0.1", Start enabled and Pause/Stop/Close disabled; clicking Start started relay PID on port 47800 (healthz `paused:false`, host re-registered `onlineHosts:1`); Pause -> healthz `paused:true` + UI "Paused"/"Resume"; Resume -> `paused:false`/UI "Running"; Stop -> UI "Stopped", healthz failed/port released; Start then Close -> UI "Stopped" with "closed ... active sessions were disconnected", port 47800 released, app log recorded started/paused/resumed/stopped/force-closed entries. Release workflow now publishes the framework-dependent `DrishtiRemote.Server` into `publish/app/relay` before zipping `DrishtiRemote-win-x64.zip`; the dev locator falls back to `src/DrishtiRemote.Server/bin/{Debug|Release}/net11.0/`. `tests/DrishtiRemote.Tests/Server/RelayHubTests.cs` covers control-token auth/pause/resume/paused registration+connect refusal/existing session relay/resumed host registration; `RelayTestHarness` maps control endpoint with token `test-control-token`. `tests/DrishtiRemote.Tests/App/LocalRelayTests.cs` covers probe parsing, locator, URL parsing, runtime/server/URL gate states, view-model Start/Pause/Resume/Stop/Close/Refresh states, Settings refresh-on-load/URL-change, and real child-process lifecycle tests (start/pause/resume/stop with healthz checks, close kill, busy-port fault). Docs updated: README (feature bullet, quick start zip/relay contents, relay section in-app controls, endpoints), docs/SELF_HOSTING.md (in-app controls section, control-token/env and paused troubleshooting/endpoints), docs/ARCHITECTURE.md (relay pause/control endpoint, SettingsViewModel/LocalRelay composition), docs/ROADMAP.md, AGENTS.md. Local capped build 0 warnings/0 errors, 394 tests pass; CI green on `a8ed09f` (run `51307585426`, 394 tests). README now includes a novice-friendly "Relay server: beginner's step-by-step" guide: checks Settings card states, Option A when .NET 11 runtime is installed (in-app Start/Pause/Resume/Stop/Close, firewall, healthz, Android/controller relay URL, approval), Option B when .NET is not installed or only older .NET 8/9/10 is present (B1 standalone self-contained `DrishtiRelay-win-x64.zip` -> `DrishtiRemote.Server.exe` without .NET; B2 install ASP.NET Core Runtime 11 x64 + Refresh; B3 Docker), troubleshooting table, plus developer options/endpoints retained; quick start step 3 points to it. `docs/SELF_HOSTING.md` adds a beginner quick decision guide linking to the README section. Example LAN IP in README changed to generic `192.168.1.50`; test fixtures in `EndpointParserTests`/`LocalRelayTests` use generic `10.20.30.40` instead of the owner's LAN IP. Local capped test run after these edits: 394 passed; CI green on `fb760c4` (run `51310401283`, 394 tests + Docker `/healthz` smoke). Smoke-test app PID 11892 was stopped before rebuilding; no app process left running.
