# Architecture

Drishti Remote is a .NET 11 remote-desktop application split into a reusable protocol core, platform-specific capture/input code, an optional relay server, and an Avalonia desktop app that acts as both host and controller.

## Projects

| Project | Target | Responsibility |
|---|---|---|
| `src/DrishtiRemote.Core` | `net11.0` | Protocol, cryptography, transports, relay client, LAN discovery, handshake, host/controller session services, clipboard sync (text/images/copied files), bidirectional resumable file transfer, encrypted in-session chat, view-only session enforcement, settings/history persistence |
| `src/DrishtiRemote.Platform.Windows` | `net11.0-windows` | GDI `BitBlt` screen capture with cursor + SkiaSharp JPEG encoding, `SendInput` mouse/keyboard/text injection, Win32 clipboard (text, PNG/CF_DIB images, CF_HDROP copied files), Start with Windows registry helper, monitor enumeration |
| `src/DrishtiRemote.Server` | `net11.0` | ASP.NET Core minimal API: WebSocket rendezvous and encrypted-frame forwarding, health/info endpoints, landing page |
| `src/DrishtiRemote.App` | `net11.0-windows` | Avalonia 12 desktop UI (assembly name `DrishtiRemote`): views, view models, theme, composition, rotating logs |
| `tests/DrishtiRemote.Tests` | `net11.0-windows` | xUnit tests: SRP/channel/codecs, relay server, LAN discovery, file transfer and clipboard rules (images/copied files/limits/echo suppression), chat rules, view-only negotiation/enforcement, host/controller integration with fake platform services (including bidirectional chat and view-only chat), app `VirtualKeys` mapping, view-model/command state, headless Viewer/MainWindow/HostChat/Home view-model tests over real loopback sessions, rotating log/export and Settings log status |

`Core` depends on nothing in the repository. `Platform.Windows` and `Server` depend on `Core`. `App` depends on `Core` and `Platform.Windows`.

## Runtime view

```
┌──────────────────────────── Host PC ────────────────────────────┐        ┌──────────── Controller PC ────────────┐
│  Avalonia UI (MainWindow, ConsentDialog, ViewerWindow)          │        │  Avalonia UI (MainWindow, ViewerWindow) │
│      │ events / commands                                        │        │      │                                  │
│  MainWindowViewModel ──► HostService                            │        │  ConnectViewModel ──► ControllerService │
│                             │                                   │        │          │                              │
│              ┌──────────────┼────────────────┐                  │        │          │ direct TCP / relay WS        │
│          direct TCP     relay loop        LAN discovery         │        │          │                              │
│          listener       (RelayClient)     (UDP announce/listen)│        │          │                              │
│              │              │                  │                │        │          │                              │
│         TcpTransport     RelaySessionTransport (WebSocket)      │        │          │                              │
│              └──────────────┴──────────────────┴──► SessionHandshake (SRP-6a) ──► SecureChannel (AES-256-GCM)  │
└─────────────────────────────────────────────────────────────────┘        └────────────────────────────────────────┘
                                    │  direct: TCP 47821
                                    │  relay: WebSocket /ws/host + /ws/control on port 47800
                                    ▼
                       ┌──────────────────────────────────────┐
                       │  DrishtiRemote.Server (RelayHub)     │
                       │  registers host IDs, pairs callers,  │
                       │  forwards text + binary frames       │
                       │  cannot decrypt session traffic      │
                       └──────────────────────────────────────┘
```

## Host lifecycle

1. `Program.Main` initializes `AppLog` (`%APPDATA%\DrishtiRemote\logs`) and logs startup/exit. `App.OnFrameworkInitializationCompleted` loads `SettingsStore` (`%APPDATA%\DrishtiRemote\settings.json`), creates the Windows capture/input/clipboard services, `HostService`, `MainWindowViewModel`, and `MainWindow`.
2. When the window opens, `MainWindowViewModel.StartAsync` saves settings, applies the theme, builds `HostOptions.FromSettings`, and calls `HostService.StartAsync`.
3. `HostService` runs:
   - a **direct TCP listener** on `DirectPort` (default `47821`, all interfaces),
   - a **LAN discovery announcer/listener** on UDP `47825` (if enabled),
   - a **relay loop** (`RelayClient` → `ws://…/ws/host`) with exponential backoff while enabled.
4. A 5-minute timer rotates the attended one-time code and raises `StateChanged`. The code also rotates after each successful attended session.
5. Each accepted direct connection or relay `incoming` offer starts a host session task:
   - `HostService` creates a `ConsentPrompt` for attended requests (with `ViewOnly` copied from the controller's `hello`) and raises `ConsentRequested`; the UI restores/foregrounds the main window, flashes its taskbar button, and shows a queued modal `ConsentDialog` with a 60-second countdown. The dialog title, subtitle, and explanation state when the request is view only. The prompt's `Decision` task completes on Allow/Deny, dialog close (Deny), timeout (Deny), or host stop.
   - `SessionHandshake.AcceptAsHostAsync` runs SRP, verifies the controller proof, waits for approval (recording `ViewOnly` on the handshake result for both attended and unattended paths), then sends encrypted `accepted { viewOnly }`.
   - `HostService` creates `ActiveHostSession` (exposing `ViewOnly` and `CanOfferFiles = !ViewOnly`; the Home page subtitle appends "· View only" and per-session Send file is hidden) and `HostSessionRunner` with the view-only flag. The runner waits for encrypted `hello`, sends `session_info` advertising `viewOnly`, `supportsClipboard = false`, and `supportsFileTransfer = false` for view-only, and only then starts the video pump and command loop.
   - The session records history on exit (`completed`, `rejected`, `approval_timeout`, `auth_failed`, `connection_lost`, …) via `HistoryRecorded`.

Host status (`HostStatus`) exposes relay state/message, direct listener state/error, LAN state, active sessions, discovered LAN devices, device ID, and current code for the Home page.

## Controller lifecycle

1. `ConnectViewModel` validates input, builds a `ControllerConnectRequest` (mode, target, auth mode, secret, controller name, view-only flag, relay URL, direct port) and creates a `ControllerService`. For relay targets, `RelayUrl` uses the saved device's per-device relay server override when one is set, otherwise the app's default Relay URL; `RelayRouteHint` displays the override on the Connect page. Saved devices support a custom name, group, favorite flag, and optional relay URL override (validated with `EndpointParser.TryNormalizeRelayUrl`), with search, group filter pills (All, Favorites, named groups, Ungrouped), and inline editing (`EditSavedDeviceCommand`/`SaveSavedDeviceCommand`/`CancelSavedDeviceCommand`); `AppSettings.Normalize()` trims/sanitizes and caps the list at 50 entries.
2. `ControllerService.ConnectAsync`:
   - **Direct:** parses `host[:port]` with `EndpointParser`, opens `TcpTransport.ConnectAsync(host, port)`, then runs `SessionHandshake.ConnectAsControllerAsync(..., viewOnly: request.ViewOnly)`.
   - **Relay:** opens a controller WebSocket to `/ws/control`, sends `connect { targetId, requestId, controllerName }`, waits for `session_created` (or `connect_failed` with a code such as `offline`, `host_busy`, `rate_limited`), then wraps the WebSocket in a `RelaySessionTransport` whose text frames ride inside base64 `relay` JSON messages and binary frames are prefixed with the 16-byte session GUID.
   - After `accepted`, sends encrypted `hello`, then waits for `session_info` while buffering any video frames that arrive early.
   - Computes `ViewOnly = request.ViewOnly || handshake.ViewOnly || sessionInfo.ViewOnly == true` and exposes `IsViewOnly` for local enforcement.
3. On success, `MainWindowViewModel` creates a `ViewerViewModel`, opens a non-modal `ViewerWindow`, saves/moves the target to the front of `SavedDevices` (preserving any custom name, group, favorite flag, and relay URL override; storing the override when it differs from the app Relay URL), and returns. On failure the controller is disposed and the error message is shown inline.
4. `ViewerViewModel` decodes JPEG frames on a background worker, displays stats, runs ping and clipboard timers, and forwards input. Clipboard polling (`ClipboardRules.Read`, ~700 ms) synchronizes text (`clipboard_set`), PNG images (packet kind 5), and copied files (a sequential batch of resumable transfers sharing one `clipboardGroup`); content signatures suppress echoes, and the host/controller apply incoming clipboard updates against an applied-signature timestamp window. Host clipboard copied-file batches arrive via `ControllerService.ClipboardFilesReceived` and are saved automatically under the receive folder before the viewer sets the local clipboard and shows a notice; images arrive via `ClipboardImageReceived`. For view-only sessions it suppresses input, clipboard polling/images/files, host-file offers, and file sending, and shows view-only wording in the title/subtitle; `ViewerWindow` blocks remote input while keeping fullscreen and Disconnect working. The toolbar "Send file" button opens a file picker and streams the chosen file through `ControllerService.SendFileAsync`, showing progress and the result in the viewer notice toast. Outgoing history is recorded once when the session ends or the viewer closes.

## Session pump

- **Host video:** `IScreenCapture.CaptureFrame` produces a JPEG for the selected display (cursor composited, optional resize, frame hash to skip unchanged frames). The runner targets `DefaultMaxFps`, sends `VideoFrame` packets, and responds to `set_stream` (quality 30–95, max FPS 5–30, scale 0.25–1.0) and `select_display`.
- **Host input:** `IInputSink` maps normalized screen coordinates to the virtual desktop, injects mouse buttons/wheel, maps virtual-key + extended flag to scan codes, and sends Unicode text via `KEYEVENTF_UNICODE`.
- **Clipboard:** `ClipboardRules` defines limits (PNG image ≤ 12 MiB; copied files ≤ 8 files, ≤ 16 MiB each, ≤ 32 MiB total), validates existing regular files, selects one clipboard type per snapshot (files → image → text), and derives SHA-256 content signatures (`t:`/`i:`/`f:`) for echo suppression. The host polls ~700 ms and pushes changes: text as `clipboard { text }`, images as packet kind 5 (`ClipboardImage`, PNG bytes), copied files as a batch of resumable transfers (`file_start`/`host_file_start` with `clipboardGroup` + `clipboardLast`), and answers `clipboard_get` with the highest-precedence local type. Controller viewers poll ~700 ms and send `clipboard_set { text }`, packet kind 5, or a sequential clipboard-file batch via `SendFileAsync(..., clipboardGroup, clipboardLast)`. Applied updates record the signature and a short timestamp window so polls ignore the local change instead of echoing it. Host→controller clipboard file batches auto-accept without a Receive/Decline prompt, suppress per-file progress/completion events, and raise `ClipboardFilesReceived` once the batch is saved; the viewer sets the local clipboard only after the final file completes. Controller→host batches are saved into the host receive folder and applied to the host clipboard when the last file completes. Failure/cancellation clears the pending group; saved files remain ordinary received files and resumable partials are preserved on cancellation. Legacy text-only peers ignore the new packet kind/optional fields.
- **Chat:** both directions send encrypted `chat { chatText }` control messages. Messages are normalized (CRLF/CR → LF, control characters other than tab/newline stripped, outer whitespace trimmed) and capped at 2000 characters; blank, oversized, or malformed messages are rejected or ignored. Host transcripts (max 200 lines) and unread counts are in-memory only, cleared on session end, and never logged; the viewer's chat input bypasses remote keyboard/text tunneling so chat typing never reaches the host as remote input. Chat remains available in view-only sessions.
- **Ping:** controllers send `ping { id }` every 2 seconds; the host replies `pong { id, hostTimeMs }` to display round-trip latency.
- **File transfer (controller → host):** `file_start { transferId, fileName, fileSize, resumeKey }` offers one file (≤ 2 GiB); `resumeKey` is the SHA-256 hash of the contents. The host sanitizes the name, opens a staged partial under `<receive folder>\.drishti-partials\<hash>.part` (resuming at its existing length if valid, otherwise 0), and replies `file_accept { resumeOffset }`. The controller seeks to `resumeOffset` and sends `FileChunk` packets (64 KiB) in exact offset order and `file_complete`; the host verifies the byte count, closes the partial, moves it to a collision-free file in its receive folder (default `Downloads\DrishtiRemote`), and replies `file_done` with the final name. Cancel/session teardown preserve non-empty resumable partials (empty ones and legacy non-`resumeKey` partials are deleted); protocol/write errors delete the partial. Staged partials older than 14 days are pruned. The controller reports progress via `IProgress<FileTransferProgress>` with `Resumed` set when resuming, and `FileTransferResult` carries `Resumed`.
- **File transfer (host → controller):** the host's This PC page opens a picker per active session and streams chosen files sequentially via `HostService.SendFileAsync(sessionId, …)`. Each file starts with `host_file_start` (including `resumeKey`); `ControllerService` validates the offer and resume key, inspects any staged partial to compute `ResumeOffset`, and raises `HostFileOffered`; the viewer's Receive/Decline decision (60-second timeout) shows the resume percentage on the banner. On accept the controller opens/creates the staged partial and replies `host_file_accept { resumeOffset }`; the host seeks to that offset, sends `FileChunk` packets and `host_file_complete`, and the controller verifies offset order and size, closes the partial, moves it to a unique final name in its receive folder, and replies `host_file_done` (or `host_file_error`); host cancellation sends `host_file_cancel` and preserves a non-empty resumable partial for the next attempt. Only one transfer per direction is active at a time. Legacy offers without `resumeKey` still work with the old direct-to-final-file behavior.
- **View-only sessions:** when negotiated, `HostSessionRunner` ignores mouse/button/wheel/key/text controls, clipboard get/set controls, binary clipboard text/image packets, clipboard-file batches, and file chunks; it skips clipboard polling, rejects `file_start` with `file_error`, and refuses `SendFileAsync` with "File transfer is disabled in view-only sessions." Video, `set_stream`, `select_display`, ping/pong, and encrypted in-session `chat` remain available. `ControllerService` independently blocks its typed input/clipboard/image/file helpers, ignores incoming clipboard text/image packets and file packets, and rejects host file offers. The host UI labels view-only requests in the consent dialog and request log, marks view-only active sessions, and hides per-session Send file; the viewer displays a `VIEW ONLY` badge and suppresses input, clipboard images/files, and file transfer while keeping chat usable.
- **Shutdown:** `disconnect`, socket close, or a security error aborts the receive/send pumps, disposes the channel, removes the session, and raises UI events.

## Threading model

- Avalonia UI and all view models run on the UI thread. `HostService`/`ControllerService` events may fire from worker threads; `MainWindowViewModel` marshals them with `Dispatcher.UIThread.Post`.
- Host sessions each own async tasks for receive, video pump, and clipboard polling. `SecureChannel` serializes encrypt and decrypt with separate locks; frames must be sent/received in the same order (counter-based nonce).
- The controller receive loop dispatches packets by kind (`Video`, `Control`, `Clipboard`, `ClipboardImage`, `FileChunk`); `FileChunk` packets feed an accepted host→controller transfer (including automatically accepted clipboard-file batches), and controller→host file-transfer controls complete pending `SendFileAsync` operations. The host receive loop additionally consumes `FileChunk` packets for controller→host transfers (including clipboard-file batches applied on the final file) and `host_file_*` responses for its outgoing sends. `ViewerViewModel` keeps only the newest pending frame and decodes on a single background task, posting decoded `Bitmap`s to the UI.
- The relay loop reconnects with backoff after disconnects and never blocks the UI.

## Relay server

`RelayHub` tracks connected hosts by 9-digit device ID and controllers by socket. Controllers ask to connect to a host; the server creates a random session GUID, notifies the host with an `incoming` offer and the controller with `session_created`. From then on:

- Text `relay` messages are forwarded only between the two paired sockets.
- Binary frames are `[16-byte session GUID][ciphertext]`; the server routes by GUID and forwards bytes unchanged.
- Relay attempts from sockets not paired for that session GUID are rejected (`forbidden`).
- Limits: 8 sessions per host, 30 pending connects per minute per host, 16 MiB WebSocket messages, 2 MiB base64 text relay payloads, 32 KiB receive buffer.
- `RelayHub` exposes a paused mode: when paused, new host registrations fail with `register_failed: relay_paused` and new controller connect requests fail with `connect_failed: relay_paused`, while already paired sessions keep relaying. `/healthz` reports `paused`.
- When launched by the Windows app, the server receives `DRISHTI_CONTROL_TOKEN` and maps a loopback-only `POST /internal/control` endpoint (`pause`, `resume`, `shutdown`), authorized by the matching `X-Drishti-Control-Token` header with constant-time comparison. Without the environment variable the endpoint is not mapped.
- `/favicon.svg` and `/favicon.ico` serve the embedded brand icon; `/healthz` and `/api/info` report online host and active session counts. The landing page is static HTML.

The server keeps no database; restarting it drops registrations and active sessions (clients reconnect).

## Security boundaries

- The relay is untrusted for confidentiality/integrity: session keys come from SRP-6a between endpoints, and all post-handshake content is AES-256-GCM sealed.
- Pre-handshake text frames travel in plaintext and contain only public SRP values and a controller display name. They never contain the secret.
- Attended codes are 40-bit one-time values valid for at most 5 minutes (and single successful use). Unattended mode stores only `salt` + SRP verifier; the password is not persisted.
- Host approval is required by default and Deny is the default action and focus.
- View-only sessions are enforced on the host for the whole session (input, clipboard text/images/copied files, and file transfer are ignored or rejected even if a modified controller sends them) and locally on the controller as a safeguard against older hosts. The consent dialog clearly marks view-only requests so the host user knows the difference. Clipboard image/file sync validates payloads and limits independently on the receiver, and automatic clipboard-file saves stay inside the sanitized receive folder with collision-free names.
- Direct TCP is unauthenticated at the network layer but the SRP handshake authenticates the session before any screen data leaves the host.

## Platform abstractions and future targets

`IScreenCapture`, `IInputSink`, `IClipboardAccess`, `IStartupManager`, and `ITransport` isolate OS-specific code. `HostService` and `ControllerService` depend only on the abstractions, which is why integration tests run them with in-memory fakes. Linux/Android hosts can implement the same interfaces and reuse `Core` unchanged.

## App composition

- `App.axaml` sets Fluent theme + `Styles/Theme.axaml`; `ViewModels/MainWindowViewModel` composes `HomeViewModel`, `ConnectViewModel`, `SessionsViewModel`, `SettingsViewModel`, and `AboutViewModel`.
- `MainWindow.axaml` uses a fixed sidebar and a `ContentControl` mapped to page controls with `DataTemplate`s. It owns the queued consent dialogs, opens viewer windows, and opens per-session host chat windows (`HostChatWindow`/`HostChatViewModel`, keyed by session ID so reopening focuses the existing window). The content area shows both an active-session banner and an unread-chat banner; Home's active-session cards add **Chat** (with unread count) and **Send file** actions, and `HomeViewModel` shows transient chat notices.
- `HostChatViewModel` mirrors `HostService.GetChatHistory` into `ChatDisplayLine` bubbles (max 200), sends via `HostService.SendChatAsync`, marks messages read when the window is active, updates `IsActive`/history when `HostService.StateChanged` fires, and shows "This session has ended." when the session ends. `HostChatWindow` handles Enter-to-send, focuses the message box on open, scrolls to the newest message, and disposes its view model on close.
- `ViewerViewModel` exposes the chat state (`IsChatOpen`, `IsChatPanelVisible` = open and not fullscreen, `ChatLines`, `ChatInput`, `SendChatCommand`, `ChatStatusText`, unread count/button text); incoming host chat messages append bubbles, increment unread counts while hidden, and show a notice toast. `ViewerWindow` renders the chat panel beside the video surface, toggles it from the toolbar/close button, scrolls to new lines, and bypasses remote keyboard/text tunneling while `ChatInputBox` is focused (releasing any held remote keys on chat focus; F11/Esc and fullscreen focus handling still work).
- `SettingsViewModel` validates and writes settings, calls `StartupManager` for Windows startup (rolling back on failure), and calls `ApplySettingsAsync`. The view model restarts the host only when host-relevant options changed, re-applies the theme immediately, and refreshes dependent pages. It also exposes `LocalRelay` (a `LocalRelayViewModel`) backed by `LocalRelayService` in the app composition: the service probes for a .NET 11 host with both `Microsoft.NETCore.App` and `Microsoft.AspNetCore.App` (checking `DOTNET_HOST_PATH`/`DRISHTI_DOTNET_HOST`, the running host, `DOTNET_ROOT`, `PATH`, and standard install folders), locates `relay\DrishtiRemote.Server.dll` (or dev build output), spawns the relay with a random per-launch control token on the port from **Relay URL**, polls `/healthz`, and supports pause/resume, graceful stop, force-close, and automatic shutdown on app exit. Missing runtime, missing server files, or an unsupported Relay URL disable the controls and show the reason.
- `ViewerWindow` attaches tunnel handlers for `KeyDown`, `KeyUp`, and `TextInput`, tracks held keys, releases all keys when the window is deactivated, maps mouse coordinates from the letterboxed image rect to 0..1, and toggles fullscreen with F11 / Esc. In view-only sessions it ignores remote input events (while keeping F11/Esc fullscreen and the Disconnect action) and shows a `VIEW ONLY` warning chip over the video surface. On Windows it requests `WDA_EXCLUDEFROMCAPTURE` display affinity so the viewer is not captured by a local host session (avoiding same-PC mirror recursion and keeping remote sessions private on a controller PC).

## Headless view-model testing

- `tests/DrishtiRemote.Tests/TestUiDispatcher.cs` starts a background thread that binds `Dispatcher.UIThread` and pumps `RunJobs()` every few milliseconds; a module initializer starts it and tests call `TestUiDispatcher.WaitReady()` before touching a view model. `DispatcherTimer` instances are safe to create/start/stop off the UI thread, but timers never tick under the test pump, so tests drive time-based behavior explicitly (for example `ViewerViewModel.PollClipboardNow()`).
- `tests/DrishtiRemote.Tests/App/ViewModelTestHarness.cs` provides temp folders, valid JPEGs, direct-loopback host/controller startup, session waits and `AsyncRelayCommand` completion waits. Tests never assert on decoded `Bitmap` frames (Avalonia requires a platform render interface); they assert on core `VideoFramePacket` sizes and `FakeScreenCapture`/`FakeInputSink`/`FakeClipboard` state instead.
- `ViewerViewModel` has an `internal` constructor taking `IClipboardAccess` (the public constructor uses `WindowsClipboard`) so tests can inject `FakeClipboard`; `DrishtiRemote.App` exposes internals to `DrishtiRemote.Tests`. File-send final notices are applied after the sending state is cleared under a notice gate so progress callbacks posted to the UI loop cannot overwrite the final toast.
- The headless tests cover viewer presentation/presets/displays/input, clipboard sync both ways with echo suppression and diagnostics copy, send-file queues/cancel/partial failures, host file offers/decline/resume, chat/unread/fullscreen/history cap, disconnect and overlay mappings, main-window navigation/hosting/settings/consent/history/outgoing viewer/unread banners/multi-session end-all, the host chat window, and home page state.

## Logging and log export

- `Program.Main` calls `AppLog.Initialize()` before starting Avalonia, logging the app version and registering an `UnhandledException` handler; startup failures and normal exit are also logged.
- `RotatingLogWriter` (App `Services`) emits one sanitized line per entry: `[ISO-8601 UTC] [LEVEL] [Category] message [| ExceptionType: message]`. Control characters/newlines become spaces; level ≤ 5, category ≤ 32, message ≤ 2000, exception detail ≤ 500 characters. It rolls the active file at 512 KB, keeping at most 5 files (`drishti.log` + `drishti.1.log` … `drishti.4.log`), deleting the oldest. IO failures are swallowed so logging never breaks a session or the UI.
- `AppLog` is a no-op until initialized (safe for tests and early startup), writes to `%APPDATA%\DrishtiRemote\logs`, and builds/exports a combined text report containing a header (export UTC timestamp, app version, file count) and each retained file.
- `MainWindowViewModel` logs host lifecycle, consent request/decision, outgoing session establishment, history records, and settings/host errors. `SettingsViewModel` logs settings applied and security changes (unattended access toggle, device ID regeneration).
- Privacy rule: operational metadata only — never passwords, one-time codes, SRP verifiers/ephemeral values, clipboard contents (text, images, or copied file lists), chat message contents, screen contents, or file bytes.
- Settings page **Diagnostics & logs** card shows the log folder path, offers **Export logs** (SaveFilePicker → `AppLog.Export`, status message reports the chosen file name) and **Open logs folder** (Explorer), with inline success/error status.
