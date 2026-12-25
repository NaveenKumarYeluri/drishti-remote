# Roadmap

Drishti Remote is at **v0.1.0 preview**: the Windows app, self-hosted relay, and tests work end-to-end. The roadmap below tracks what is done and what comes next.

## Done

### Core security and protocol
- SRP-6a (RFC 3526 group 14, SHA-256) client/host sessions and stored verifiers.
- AES-256-GCM `SecureChannel` with directional HKDF keys and counter nonces.
- One-time codes (40 bits, 5-minute rotation + rotate after use).
- Control message DTO/serializer, video frame codec, session packet codec.
- Host and controller handshakes with mutual proofs, approval flow, and user-facing errors.
- View-only session negotiation (`hello.viewOnly`, `accepted.viewOnly`, `session_info.viewOnly`) with host-side enforcement and controller-side defense-in-depth.
- Direct TCP transport with length-prefixed text/binary framing.
- WebSocket relay client and relay session transport.

### Relay server
- ASP.NET Core minimal API with `/ws/host`, `/ws/control`, `/healthz`, `/api/info`, landing page.
- Host registration by 9-digit ID, controller connect pairing, text and binary forwarding keyed by session GUID.
- Authorization: rejects relay attempts from unpaired sockets; size and rate limits.
- Pause mode (`relay_paused`) and loopback-only token-authenticated lifecycle control endpoint (`/internal/control`), used by the Windows app's local relay controls.
- Docker, docker-compose, and Caddy example.

### LAN and Windows platform
- UDP LAN discovery announcer/listener (broadcast + multicast, port 47825).
- GDI `BitBlt` capture with cursor compositing, monitor enumeration, frame hashing to skip unchanged frames, resize, SkiaSharp JPEG encoding.
- `SendInput` mouse, wheel, virtual keys with scan codes, extended keys, and Unicode text.
- Win32 clipboard get/set with retries: text (`CF_UNICODETEXT`), PNG images (registered `PNG` / `CF_DIB`/`CF_DIBV5` ↔ SkiaSharp PNG), and copied file lists (`CF_HDROP`).
- Start with Windows via current-user `Run` registry key.

### Host/controller services (Core)
- `HostService`: direct listener, LAN discovery, relay loop with backoff, OTP rotation, consent prompts, active sessions, history events, unattended handling.
- `ControllerService`: direct/relay connect, handshake, hello/session_info, frame/control/clipboard events, typed send helpers, file-transfer API with progress.
- Persistent settings, saved devices/address book (custom names, favorites, groups, optional per-device relay URL override, normalized and capped at 50), history, stored unattended verifier.
- Controller→host file transfer: encrypted 64 KiB chunks (`PacketKind.FileChunk`), 2 GiB cap, sanitized unique filenames in `Downloads\DrishtiRemote`, resumable staged partials (SHA-256 `resumeKey`, `file_accept.resumeOffset`, cancel/disconnect preservation, 14-day pruning), host-size verification.
- Host→controller file transfer: `host_file_start/complete/cancel` + `host_file_accept/reject/done/error`, viewer Receive/Decline prompt (60 s timeout, shows resume offset), encrypted 64 KiB chunks, 2 GiB cap, sanitized unique filenames, resumable staged partials in both directions, cancellation/cleanup, controller-size verification.
- Clipboard sync: plain text, PNG images (packet kind 5, ≤ 12 MiB), and copied file batches (≤ 8 files, ≤ 16 MiB each, ≤ 32 MiB total) over the resumable encrypted file path with `clipboardGroup`/`clipboardLast`; content-signature echo suppression, host→controller clipboard batches auto-accepted without prompts and applied after the final file, host polling `clipboard_get` answers for files/text/images, legacy text compatibility.
- In-session chat: `ControlTypes.Chat`/`ControlMessage.ChatText` with `ChatRules` normalization/2000-character limit, `ControllerService.SendChatAsync`/`ChatMessageReceived`, `HostSessionRunner.ChatMessageReceived`/`SendChatAsync`, `HostService.SendChatAsync`/`GetChatHistory`/`GetUnreadChatCount`/`MarkChatRead`/`ChatMessageAdded` and ephemeral per-session transcripts (max 200 lines) cleared on session end; chat stays available in view-only sessions and ignores invalid messages; legacy peers ignore unknown `chat` controls.
- View-only sessions: `ConsentPrompt.ViewOnly` and `ActiveHostSession.ViewOnly`/`CanOfferFiles`, host ignores input/clipboard text/image/file messages and rejects `file_start`/`SendFileAsync`, controller blocks typed input/clipboard/image/file helpers and rejects host file offers.

### Avalonia desktop app
- Fluent theme with custom dark/light palettes, sidebar shell, five pages.
- This PC: formatted device ID, rotating security code, copy/rotate, relay/direct/LAN chips, accept toggle, unattended status, active sessions (view-only sessions are labeled and hide Send file) with per-session Chat and Send file (multi-select queued sequentially, progress/completion notice), chat unread counts on session buttons and an app-wide unread-chat banner, host chat window (`HostChatWindow`/`HostChatViewModel`, Enter-to-send, ephemeral transcript, read marking while focused), nearby LAN devices.
- Connect: relay vs direct, code vs password, View only toggle, validation, Enter to connect, and an address book card: saved devices sorted favorites → named groups → ungrouped → most recent, star toggle, group chips, search box, group filter pills (All, Favorites, groups, Ungrouped), inline editor (display name, group, favorite, optional per-device relay URL for relay devices with ws/wss validation), Use/Edit/Remove, and a hint showing when a device ID will use its saved relay server.
- Sessions: history with direction, mode, auth, outcome, duration.
- Settings: names, regenerate device ID, hosting toggles, relay URL + port validation, Local relay server card (Start / Pause-Resume / Stop / Close / Refresh with runtime/package/URL gates and status/details), stream default sliders, theme, Start with Windows, unattended password set/remove, Diagnostics & logs card (log folder, Export logs via save picker, Open logs folder).
- Consent dialog with 60-second countdown and Deny default; view-only requests are labeled in the title, subtitle, and explanation; incoming requests restore/foreground the main window and flash its taskbar button.
- Viewer window: background JPEG decode with frame coalescing, live stats chip with connection quality (Excellent/Good/Fair/Poor from round-trip ping) that copies a plain-text session diagnostics report (also available from the ended/lost overlay), presets, display selection, clipboard sync (text, PNG images, and copied files with notices/echo suppression), encrypted in-session chat (toolbar toggle, side panel with transcript/input/Enter-to-send, unread count and notice toast, keys isolated from remote input while typing), text/keyboard/mouse input, fullscreen, disconnect and ended overlays, Send file (multi-select or drag-and-drop, queued sequentially) with resuming progress/completion toast and cancel, host file offer prompt with Receive/Decline (resume percentage shown) and progress/completion toast, and Windows capture exclusion so the viewer does not appear in local captures. In view-only sessions the viewer shows a VIEW ONLY badge and suppresses input, clipboard sync (including images/files), file offers, and Send file while keeping stream controls, fullscreen, Disconnect, and chat.
- About page with license and repository link.
- In-app updates: **Settings → Updates** card showing the installed version and last check time, opt-in **Check for updates automatically** toggle (off by default) with daily/weekly/monthly/custom-day scheduling, optional beta channel (pre-releases), optional automatic download (still asks before restarting), manual **Check now**, release notes/size, verified SHA-256 download with progress/cancel, **Skip this version**, and **Restart and install** via a hidden PowerShell/robocopy helper that replaces the app folder and restarts the app while keeping `%APPDATA%` settings/devices/history.
- Session recording: viewer toolbar **Record / Stop recording** button and a fullscreen-visible `REC mm:ss` chip; local-only `.drishtirec` files (versioned metadata, timestamped JPEG frames, validated footer, `.part` atomic rename, 4 GiB/500,000-frame caps) saved to `%USERPROFILE%\Videos\DrishtiRemote\Recordings`, auto-saved on disconnect/close, allowed in view-only sessions; **Settings → Recordings** lists recent files, opens the folder, and plays recordings in a built-in player (play/pause, seek slider, frame info).

### Tests and tooling
- xUnit coverage (`net11.0-windows`, references App): SRP, OTP, SecureChannel, codecs (including clipboard image packets), clipboard rules (PNG validation, file limits, signatures/precedence, group fields), chat rules (normalization, control-character stripping, 2000-character limit, message round-trip/legacy payload), file transfer rules/chunks (including resumable staged partials, resume keys, pruning, collisions), TCP transport, handshake (including view-only negotiation), relay server (including pause mode and control-endpoint auth), relay client, LAN discovery, endpoint parsing, settings, app `VirtualKeys` mapping, app view models (`SettingsViewModel`, `ConnectViewModel`, `SessionsViewModel`, `LocalRelayViewModel`, `UpdateViewModel`, `RecordingPlayerViewModel`, `RecordingsViewModel`, `AddressBook` saved-device sorting/filtering/editing/relay-route UI), session recording tests (`SessionRecorderTests`: metadata/frame/footer writing and validation, timestamps, no-frame cleanup, invalid frames, unique/explicit names, dispose finalization, corrupt/truncated/unsupported/trailing-data rejection; `RecordingPlayerViewModelTests`: metadata/open, deterministic playback/advance/end/restart, seek bounds, invalid file; `RecordingsViewModelTests`: listing/order/filtering, refresh/error reporting, Settings injection, default folder; viewer recording tests: frame capture/UI state/notices, toggle default folder, auto-save on session end/dispose, view-only support, start failure; plus headless viewer/MainWindow/HostChat/Home view-model tests over real loopback sessions (`ViewerViewModelTests`: labels, presets, display selection, input/coalescing, clipboard both ways with echo suppression and diagnostics copy, send-file queue/cancel/partial failures, host file offers/decline/resume, chat/unread/fullscreen/200-line cap, disconnect/host-ended/connection-lost/security/disposed overlays and history; `MainWindowViewModelTests`: navigation refreshes, hosting start/apply/restart rules, settings/unattended password/allow-incoming flows, startup opt-in update checks and restart installer exit, consent allow/deny, incoming/outgoing history, saved device connect, unread chat banner, multi-session summaries and end-all; `HostChatViewModelTests`: read marking, incremental mirror/cap, normalization/validation, ended-session handling; `HomeViewModelTests`: chips/countdown, callbacks/notices, active sessions, view-only blocking, send-file success/partial/failure paths; plus a background dispatcher pump and shared loopback harness), in-app update tests (`UpdateVersionTests`: tag parsing and SemVer ordering/pre-releases/build metadata; `UpdateRulesTests`: intervals and due checks; `GitHubUpdateServiceTests`: release selection/channels/assets, rate-limit/network/parse errors, checksum verification and mismatch discard, safe zip extraction/traversal rejection, staging reuse, cleanup, hidden PowerShell installer arguments; `UpdateViewModelTests`: opt-in defaults, preference persistence/reload, check/up-to-date/error statuses, skip version until newer, download progress/cancel/failure, automatic download, restart/exit only on success, due-check scheduling and toggle-on catch-up; `UpdateSettingsTests`: defaults/normalization/persistence), address-book settings normalization/persistence (`AddressBookSettingsTests`), local relay runtime probing/server locating/service lifecycle (including a real child relay process start/pause/resume/stop/close), command state, connection quality/diagnostics formatting, rotating log writer (sanitization, rotation, unwritable directory, report/export, `AppLog` lifecycle) and Settings log status, view-only handshake/connect/active-session UI tests, and host/controller integration (including controller→host and host→controller file send/decline/cancel/busy/invalid offers, resumable cancel-and-retry in both directions, legacy offers, clipboard image/copied-file sync with limits and echo suppression, bidirectional chat with unread/history/validation/teardown in full-control and view-only sessions, and view-only host/controller enforcement including clipboard image/file blocking and a legacy-host fallback) with fake platform services.
- Resource-capped `scripts/build.ps1`.
- GitHub Actions CI (Windows build + tests, server Docker image + health smoke test) and release workflow (app zip with framework-dependent `relay\` server, server win/linux archives, GitHub release).

## Next (post-preview priorities)

1. **Interactive self-test matrix** on multiple Windows 10/11 machines and display scaling setups (100–200% DPI, multi-monitor, mixed monitors).
2. **Broader app-side automated tests**: `VirtualKeys` mapping, Settings/Connect/Sessions/AddressBook/LocalRelay view models, and viewer/main-window/host-chat/home view models (presets, clipboard, file queue/offers, chat, overlays, history, consent, unread banners) are covered headlessly; remaining candidates are window-level UI tests (drag/drop, focus isolation, fullscreen restore) where Avalonia supports them.
3. **UX polish**: clearer first-run guidance, connection quality indicator + copyable diagnostics (done), rotating log files + export from Settings (done).
4. **Hardening**: pin GitHub Actions by commit SHA, code-sign the Windows app and sign update packages/checksums, dependency review, fuzzing of parsers and relay server, and an external security audit.
5. **Networking**: UDP hole punching for direct P2P across NATs, relay fallback ordering, IPv6 support, HTTP proxy support.
6. **Windows service / unattended mode**: run without an interactive desktop session (session 0 capture limitations), auto-start as a service, UAC elevation support.
7. **Multi-platform**: Linux host/controller (X11/Wayland + uinput/Portal), Android client, shared UI core.

## Later / ideas

- Audio forwarding.
- H.264/AV1/hardware encoding and WebRTC transport.
- Multiple simultaneous viewers on one host, controller-to-controller sessions.
- Custom themes and localization.
- SPAKE2/Noise upgrade path and post-quantum key exchange exploration.

## How items get prioritized

Security and correctness first (audit issues, crypto, relay authorization). Then real-world connectivity (NAT traversal, stability, reconnect). Then feature breadth (file transfer, audio, Linux/Android). Small, well-tested commits with conventional messages keep each step reviewable.
