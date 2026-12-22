# Test plan

Owner: QA workstream (`ws/qa`). Entry points:

| Command | What it does |
|---|---|
| `scripts/build-all.ps1` | `dotnet build Themify.sln -c Release`, CMake/Ninja engine + recovery inside `vcvars64.bat`, `native/modhost/build.ps1`, then stages `out/Themify/` (Themify.exe, Themify.Desktop.exe, ThemifyEngine.exe, ThemifyRecovery.exe, ThemifyModHost.exe, themify_modrt.dll, mods/, catalog/). Summary table, exit 1 on any failed step. |
| `scripts/test-all.ps1` | ctest (native), `native/modhost/test.ps1`, `dotnet test` per test project (Core, Desktop, Integration), `scripts/scan-hooks.ps1`. Pass/fail/skip per suite. |
| `scripts/perf.ps1` | Cold start (median of 5), 60 s idle CPU + working set per process and Desktop scenario, writes `docs/PERF.md`. |
| `scripts/a11y.ps1` | UI Automation walk of every page of Themify.exe (names, focusability, Tab reachability, screenshot), writes `docs/A11Y.md`. |
| `scripts/scan-hooks.ps1` | Fails if Themify source outside `mods/` installs `WH_KEYBOARD_LL` / `WH_MOUSE_LL`. |

Isolation rules every automated test follows: `THEMIFY_DATA_DIR` = temp dir, `THEMIFY_REG_ROOT` / `THEMIFY_MODS_REGROOT` = `HKCU\Software\ThemifyTest\<guid>` (deleted afterwards), engine on a private pipe (`--pipe Themify.Engine.test.<guid>`). Engine tests also assert the live `Explorer\Advanced\ShowTaskViewButton` value did not change. Nothing reads or writes Windhawk's registry, files or tools.

## Covered automatically

| Area | Suite | Test |
|---|---|---|
| Core services (library, composer, settings, mods, preview) | Themify.Core.Tests | owned by `core` |
| Desktop runtime, utilities, productivity | Themify.Desktop.Tests | owned by `desktop` / `productivity` |
| Engine protocol, apply/revert, timeout, keep, busy, partial failure, recovery, baseline, mod settings | ctest (`tests/native`) | owned by `engine` |
| Mod API runtime, injection into ThemifyTestTarget, hooks, symbols, settings change, crash auto-disable | `native/modhost/test.ps1` | owned by `modhost` |
| Engine ping + capabilities over the real pipe; every Unavailable/Failed property has a reason | Integration `EngineTests.Ping_and_capabilities` | QA |
| Preview session on a test-root-only key times out and reverts; journal removed | `EngineTests.Preview_times_out_and_reverts` | QA |
| Keep path survives the deadline | `EngineTests.Keep_persists_past_deadline` | QA |
| Explicit revert deletes a value that did not exist before | `EngineTests.Explicit_revert_restores_missing_value` | QA |
| Engine killed mid-preview, ThemifyRecovery restores from the journal | `EngineTests.Engine_killed_mid_preview_then_recovery_restores` | QA |
| Error responses (`no_session`, bad component) do not kill the engine | `EngineTests.Unknown_method_and_bad_params_are_errors_not_crashes` | QA |
| Theme duplicate → export → delete → import round trip (ThemeLibrary on disk) | `LibraryTests.Import_export_round_trip` | QA |
| Import rejects non-zip and zip-slip packages | `LibraryTests.Import_rejects_non_zip_and_path_traversal` | QA |
| Preset + user-owned key survive a library restart; re-applying the preset reports the conflict | `LibraryTests.Composition_persists_across_restarts` | QA |
| desktop.json edit hot-applied by Themify.Desktop, visible in desktop-status.json, no restart | `DesktopTests.Desktop_json_change_is_hot_reloaded` | QA |
| Malformed desktop.json does not crash the tray host | `DesktopTests.Malformed_desktop_json_does_not_crash` | QA |
| ModManager write → SettingsChanged event → Wh_ModSettingsChanged in the target → status.json Running | `ModTests.Settings_write_signals_running_mod_and_status_reports_it` | QA |
| No low-level input hooks in Themify code | `scan-hooks.ps1` | QA |
| Startup, idle CPU, RSS | `perf.ps1` → `docs/PERF.md` | QA |
| Names / focus / Tab order on every page, screenshot at current DPI | `a11y.ps1` → `docs/A11Y.md` | QA |

"Restart" in the composition test is a new `ThemeLibrary` instance over the same data dir (library.db has pooling off, so only on-disk state is visible), not a new OS process.

## Skipped on purpose (would change the live user session)

Present as `[Fact(Skip = ...)]` with the reason, so they show in every run:

- `EngineTests.Live_apply_changes_real_taskbar` - applying `native.*` without the registry sandbox.
- `EngineTests.Emergency_hotkey_restores_baseline` - `ThemifyRecovery --emergency` restores the real baseline and unloads mods.
- `DesktopTests.Island_and_dock_render_over_taskbar` - hosted mods patch explorer.exe.
- `ModTests.Real_mod_injects_into_explorer` - real mods inject into user processes.

## Manual (on a test account or VM)

1. Apply a built-in theme for real, confirm taskbar/Start/Explorer change, wait out the 15 s preview: everything reverts.
2. Preview, then kill ThemifyEngine in Task Manager: ThemifyRecovery reverts within its watch interval and shows a balloon.
3. Ctrl+Alt+Shift+F12 emergency restore after enabling several mods.
4. Enable Island and Dock: they appear over the real taskbar; disable: they disappear, explorer.exe unpatched (no crash, no restart needed).
5. Sign out/in with Recovery registered at logon and a pending journal: reverted at logon.
6. Narrator walk of every page (reading order, live region on preview countdown).

## Unverified on this machine

- Other DPI scales (125/150/175/200%), per-monitor DPI moves, monitor hot-plug.
- Elevated paths (`elevation_required` / UAC prompt) - tests run unelevated.
- ARM64, Windows 10, Windows 11 builds other than the one in `docs/PERF.md`.
- Startup with a large library; low-end hardware.
- Symbol download from the Microsoft symbol server when offline/proxied (modhost test has `-SkipNetwork`).

## Last full run (ws/qa @ merge of integration e52c2cf + all ws/* heads, 2026-12-04)

| Suite | Passed | Failed | Skipped |
|---|---|---|---|
| native (ctest) | 11 | 0 | 0 |
| modhost test.ps1 (ws/modhost 48918c0, provisional: AppContainer rework in progress) | 30 | 2 | 0 |
| Themify.Integration.Tests | 11 | 1 | 4 |
| Themify.Core.Tests | 61 | 0 | 0 |
| Themify.Desktop.Tests | 158 | 0 | 0 |
| scan-hooks | 1 | 0 | 0 |

Failures: modhost "Wh_ModAfterInit called after init", "symbol cache keyed per module version"; integration `EngineTests.Unknown_method_and_bad_params_are_errors_not_crashes` (engine returns `{}` for an unknown component instead of `bad_params`).
