# Themify: final engineering report

Date: 2026-12-04. Branch: `integration` @ the commit that adds this file. Review history: `docs/REVIEW_LOG.md` (12 reviews). Contract: `docs/ARCHITECTURE.md`.

## Summary

Themify is built, reviewed and integrated: the main app, the desktop runtime, the customization engine, the recovery watchdog and a standalone mod host that builds and runs the user's 8 mods. Every workstream passed independent review. Four failed first review and passed after a fix: core, engine, modhost and desktop. On the integrated branch the full build passes and all automated suites pass. Four live-session tests are skipped on purpose and need a supervised run (see "Not yet verified").

Themify is standalone. It never reads, writes, detects or depends on Windhawk. It builds the mods with its own llvm-mingw toolchain, runs them with its own runtime, and keeps their settings under `HKCU\Software\Themify`. The `Wh_*` names exist only so the mod sources compile unchanged.

## What was built

| Process | Tech | Role |
|---|---|---|
| `Themify.exe` | C# WinUI 3, MVVM | Dashboard, library, theme editor (undo/redo, autosave), mod settings generated from each mod's YAML, automation, backup/restore, settings |
| `Themify.Desktop.exe` | C# WinUI 3 + Win32 | Island space reservation, 25 widget types, launcher (Alt+Space), media (all GSMTC sessions, opt-in LRCLIB lyrics), notification center + quick controls, global mic mute (Ctrl+Shift+M), clipboard history, File Shelf with LAN share by QR, notes/to-do/calendar/timers/Pomodoro/alarms, performance overlay |
| `ThemifyEngine.exe` | C++20 | Capability probing, journaled apply, 15 s preview with automatic revert, baseline and history backups. Named-pipe IPC restricted to the current user |
| `ThemifyRecovery.exe` | C++20 | Finishes interrupted previews from the journal, retries failed restores, emergency restore hotkey Ctrl+Alt+Shift+F12 |
| `ThemifyModHost.exe` + `themify_modrt.dll` | C++23, llvm-mingw, MinHook | Windhawk-compatible mod API, targeted injection (AppContainer processes included), self-hosted Dynamic Island in a supervised child, crash-loop guard, game/anti-cheat skip, symbol cache per module build |

Staged layout: `out/Themify` (125 MB, both apps self-contained, 8 mod DLLs, catalogs). Build with `scripts/build-all.ps1` and test with `scripts/test-all.ps1`.

## Test results (integration, lead rerun)

| Suite | Passed | Failed | Skipped |
|---|---|---|---|
| Native engine/recovery (ctest) | 11 | 0 | 0 |
| Mod host (`native/modhost/test.ps1`) | 53 | 0 | 0 |
| Integration (engine over IPC, crash recovery, library, desktop hot-apply, mod settings round trip) | 12 | 0 | 4 |
| Core | 61 | 0 | 0 |
| Desktop + productivity | 160 | 0 | 0 |
| Static scan: no low-level keyboard/mouse hooks | 1 | 0 | 0 |

The 4 skipped tests change the live user session: live taskbar apply, the emergency hotkey, Island/Dock over the real taskbar, and real mod injection into explorer.exe.

## Performance (i7-13620H, 16 threads, Windows build 26300, 60 s idle, `scripts/perf.ps1`)

| Process | Idle CPU (% of machine) | Working set | Target |
|---|---|---|---|
| Themify.exe | 0.016 | 216 MB | pass |
| ThemifyEngine | 0 | 20 MB | pass |
| ThemifyModHost | 0.10 | 11 MB | pass |
| Desktop, tray only | 0 | 104 MB (50 MB private) | **fail** (target 80 MB) |
| Desktop, all utilities on, windows hidden | 0.19 | 185 MB | pass (< 0.5%) |

Cold start of Themify.exe: median about 0.6 s, against a target of about 2 s.

## Compared with Windhawk, NotchPixel and Notchify

Measured on this machine or taken from reported issues (see `docs/COMPETITIVE.md`):

- **Injection:** Windhawk loaded its DLL into 192 processes even with mods off. Themify injects only where an enabled mod targets, and unloads when a mod is disabled.
- **Install size:** Windhawk is 793 MB, 542 MB of it a compiler. Themify stages at 125 MB with mods compiled ahead of time.
- **Settings:** Windhawk keeps settings in HKLM, which needs admin. Themify keeps everything in HKCU and adds preview with a 15 s revert, undo/redo and generated settings forms.
- **Idle CPU:** Notchify was reported at 55% of a core while hidden. Themify Desktop measured 0.19% of the machine with every utility on.
- **Keyboard lag:** Notchify was reported to cause system-wide keyboard lag. Themify uses no low-level hooks anywhere (checked by a static scan) and registers hotkeys with RegisterHotKey only.
- **Covering apps:** Notchify's pill covers app title bars. Themify reserves screen space under the Island with an AppBar.
- **No telemetry, no account.** Logs stay in `%LOCALAPPDATA%\Themify\logs`.

## Known limitations

- **Desktop memory:** tray-only working set is 104 MB against the 80 MB target. The rest is shared WinAppSDK/XAML pages. Reaching 80 MB would need WinUI to start only when the first utility is enabled.
- **Do Not Disturb:** Windows has no documented API for it, so it shows as Unavailable.
- **CPU temperature:** needs administrator rights (WMI), so it shows as Unavailable.
- **Dynamic Taskbar Transparency:** resolves 2 of its 3 symbols on build 26300 (`ExperienceToggleButton::UpdateVisualStates` is missing).
- **Installing under Program Files:** AppContainer injection needs ACLs on the runtime DLL and mods folder. A per-user install works. Under Program Files the installer must set those ACLs, or ShellExperienceHost and SearchHost are skipped with the reason `appContainerAccess`.
- **AppContainer write access:** packaged apps can write to the per-mod Storage key and folder, the runtime status files and the mod logs. AppContainer runtimes need this; it is documented in ARCHITECTURE.md.
- **LAN share:** the token expires after 10 minutes but is not single-use.
- **Tray toggles:** enabling or disabling a utility from the tray lasts for the session only. The App persists enable flags.
- **Desktop `quit` command:** it exits before writing its reply line. The process still exits cleanly.
- **Light/dark switch:** the App writes `AppsUseLightTheme` directly on explicit user action. The change is not journaled.

## Not yet verified

These need the user present, because they change the running Windows session:

- Real mod injection into explorer.exe, ShellExperienceHost (Notification Center Styler) and SearchHost. The AppContainer path is verified only against a test AppContainer process.
- Island and Dock drawing over the real taskbar, and AppBar reservation with the Island mod enabled.
- Live engine apply to the taskbar, and the emergency restore hotkey.

Not covered on this machine:

- Keyboard Tab order (needs an interactive console).
- Other DPI scales, mixed-DPI multi-monitor, monitor hot-plug.
- DDC/CI brightness on external monitors.
- ARM64 and Windows 10.
- Large theme libraries.
- Offline symbol download.

A manual checklist is in `docs/TEST_PLAN.md`.

## Process

- Seven workstreams ran in git worktrees under `D:\Work\Themify-wt`, each on its own `ws/<name>` branch, plus a `ws/fixes` branch for integration defects.
- The lead reviewed each branch independently: read the diff, rebuilt, and reran the tests. Defects went back to the owning agent, and only PASS work was merged into `integration`. The full suite was rerun after every merge.
- Reference assets (`Refrences/`, `Themes/`) and mod sources (`mods/*.wh.cpp`) were not modified. Licenses and authors are listed in `docs/THIRD_PARTY.md`. Some mods are GPL-3.0, which governs redistributing the built DLLs.
- `main` still holds the baseline. Merge `integration` into `main` once the user has done the supervised live run.
