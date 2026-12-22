# Themify vs Windhawk, NotchPixel, Notchify

Acceptance checklist for reviews. Each row is a requirement on the named workstream.

| Feature / failure seen elsewhere | Source | Themify requirement | Owner |
|---|---|---|---|
| Engine DLL in every process even with mods off (192 processes measured here) | Windhawk, measured | Inject only where an enabled mod targets; unload on disable | modhost |
| 793 MB install, 542 MB compiler shipped to users | Windhawk, measured | Mods compiled at build time; no compiler shipped | modhost, qa |
| Mods silently break after Windows updates (missing PDBs) | Windhawk, KB5132061 | Symbol cache per module build; report "Symbols unavailable" | modhost |
| Anti-cheat risk | Windhawk reports | Never inject into processes with anti-cheat modules; exclusion list | modhost |
| Crash loops after a bad mod | Windhawk | Auto-disable after 2 crashes in 120 s | modhost |
| Island crash takes down the host | Windhawk (island in windhawk.exe) | Self-hosted mods in supervised child processes | modhost |
| Settings need admin, raw YAML, no preview/undo | Windhawk | HKCU, generated settings UI, preview + 15 s revert, undo/redo | core, ui, engine |
| Pill covers app title bars | Notchify | AppBar space reservation under the Island | desktop |
| 55% of a core while hidden | Notchify | Zero work when hidden/locked; measured < 0.5% | desktop, productivity, qa |
| System-wide keyboard lag | Notchify | No low-level hooks; RegisterHotKey only; scanned by QA | desktop, productivity, qa |
| Synced lyrics, media controls | both | GSMTC, all sessions selectable, LRCLIB opt-in | desktop |
| 20+ widgets | Notchify | ≥ 20 widget types with real data | desktop |
| Clipboard history with pin + drag-out | Notchify | Clipboard manager | productivity |
| File tray drag in/out | Notchify | File Shelf | productivity |
| Files to phone over Wi-Fi | NotchPixel | Shelf LAN share with QR + one-time token, receive opt-in | productivity |
| Global mic mute | NotchPixel | Hotkey muting all capture endpoints | desktop |
| FPS strip in fullscreen games | NotchPixel | Overlay game strip (FPS needs admin, stated honestly) | productivity |
| Notifications panel, stacking, swipe-to-dismiss | Notchify | Notification Center | desktop |
| Notch shape vs floating island, refresh rate, fullscreen hide | both | Already in the hosted Dynamic Island mod; exposed in its settings page | ui |
| Paid ($9.99 / one-time) | both | Themify: no account, no telemetry | — |
