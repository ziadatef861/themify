# Performance

Measured by `scripts/perf.ps1` on 2026-12-04 12:02 - 13th Gen Intel(R) Core(TM) i7-13620H, 16 logical CPUs, 16 GB RAM, Windows build 26300. Release build from `out/Themify`. Throwaway data dir and HKCU test root; no mods enabled.

CPU % is of the whole machine (process CPU time / (window x logical CPUs)). WS = working set, Private = private bytes, sampled at the end of the window.

## Cold start (Themify.exe, process start to main window visible)

| Runs (ms) | Median | Target | Result |
|---|---|---|---|
| 600, 575, 604, 625, 604 | 604 ms | ~2 s (pass <= 2.5 s) | PASS |

## Idle (60 s window, after 10 s settle)

| Process / scenario | CPU % | WS MB | Private MB | Targets | Result |
|---|---|---|---|---|---|
| Themify.Desktop.exe (tray only) | 0 | 103.1 | 49.6 | CPU < 0.5 %, RSS < 80 MB | FAIL |
| ThemifyEngine.exe | 0 | 19.8 | 2.4 | CPU < 0.5 % | PASS |
| ThemifyModHost.exe | 0.117 | 10.9 | 1.9 | CPU < 0.5 % | PASS |
| Themify.exe | 0.011 | 213.3 | 124.9 | CPU < 0.5 % | PASS |
| Themify.Desktop.exe (widgets) | 0.008 | 104.4 | 50.4 | CPU < 0.5 % | PASS |
| Themify.Desktop.exe (all utilities, hidden) | 0.225 | 183.8 | 104.3 | CPU < 0.5 % | PASS |

Phase C hid 2 visible top-level window(s) of Themify.Desktop with ShowWindow(SW_HIDE) before sampling.

## Input latency sanity: low-level hooks

`scripts/scan-hooks.ps1`: **PASS**. PASS: no SetWindowsHookEx(WH_KEYBOARD_LL/WH_MOUSE_LL) outside mods/.

A WH_KEYBOARD_LL / WH_MOUSE_LL hook makes every keystroke and mouse move in the session wait on the hooking thread. The check is static (source outside `mods/`); Windows has no supported API to list which process owns a low-level hook at runtime. Mods are excluded because they run inside the processes they patch, not as Themify-owned hooks.

## Not measured here

- Startup with a large library (hundreds of themes) and on HDD/low-end CPUs.
- Island/dock animation frame times and GPU use (needs the mods enabled in the live session).
- ModHost cost while injected into explorer.exe and other processes (would alter the live session).


## Notes

- An earlier full run on the same build had Themify.Desktop exit in all three phases; a rerun (this table) and a manual start with the same desktop.json stayed up. Probable cause: another Themify.Desktop instance from a parallel workstream's tests holding the single-instance pipe `Themify.Desktop.v1` at the time. `perf.ps1` now prints the exit code if a process dies during sampling.
- Themify.Desktop tray-only working set (103 MB) misses the 80 MB target; private bytes are 50 MB, so most of the WS is shared WinAppSDK/XAML image pages.
