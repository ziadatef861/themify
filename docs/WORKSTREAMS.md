# Workstreams

Integration branch: `integration`. Each workstream has its own branch `ws/<name>` and worktree `D:\Work\Themify-wt\<name>`. Only the lead merges into `integration`, and only after an independent review (see `docs/REVIEW_LOG.md`).

Rules for every workstream:
- Touch only the paths you own. If a shared contract (`docs/ARCHITECTURE.md`, `src/Themify.Core/Model/*`, `src/Themify.Core/Engine/IEngineClient.cs`, `src/Themify.Core/Services/Contracts.cs`, `src/Themify.Core/Services/Settings.cs`) needs a change, make the smallest additive change and list it at the top of your final report under "CONTRACT CHANGES".
- Never modify `Themes/`, `Refrences/`, or `mods/*.wh.cpp`.
- No placeholder or dead controls, no fake data in production paths. If something cannot work on this OS or without a dependency, report it as `Unavailable` with a reason, both in the UI and in your report.
- Do not apply customizations to the live Windows session in tests. Tests use `THEMIFY_DATA_DIR` and an HKCU test root (`HKCU\Software\ThemifyTest\<guid>`), cleaned up afterwards.
- Commit to your branch with clear messages. End each commit message with `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.

| Workstream | Branch | Owns |
|---|---|---|
| core | `ws/core` | `src/Themify.Core/**` (implementations), `tests/Themify.Core.Tests/**`, `schemas/**`, `catalog/**`, `tools/CatalogGen/**` |
| ui | `ws/ui` | `src/Themify.App/**` |
| engine | `ws/engine` | `native/engine/**`, `native/recovery/**`, `native/common/**`, `native/CMakeLists.txt`, `tests/native/**` |
| modhost | `ws/modhost` | `native/modhost/**`, `tools/fetch-llvm-mingw.ps1`, `tests/modhost/**` |
| desktop | `ws/desktop` | `src/Themify.Desktop/**` except productivity folders, `tests/Themify.Desktop.Tests/**` (shared) |
| productivity | `ws/productivity` | `src/Themify.Desktop/{Clipboard,Shelf,Overlay,Productivity}/**` |

Build entry points (must keep working):
- `dotnet build Themify.sln -c Debug`
- `dotnet test Themify.sln`
- `cmake -S native -B out/native -G Ninja -DCMAKE_BUILD_TYPE=Release && cmake --build out/native` (from a VS x64 dev shell)
- `powershell -ExecutionPolicy Bypass -File native/modhost/build.ps1` (llvm-mingw)

Desktop is split: `desktop` owns the process shell (`App.xaml*`, `MainWindow*`, `Runtime/**`, `Shell/**`, tray, activation pipe, settings watcher, utility discovery) and `Widgets/**`, `Launcher/**`, `Media/**`, `Notifications/**`, `QuickControls/**`. `productivity` owns `Clipboard/**`, `Shelf/**`, `Overlay/**`, `Productivity/**` and their tests under `tests/Themify.Desktop.Tests/<Area>/`. Utilities implement `Runtime/IDesktopUtility` and are discovered by reflection. Only `desktop` edits `Themify.Desktop.csproj`; `productivity` lists needed packages in its report.
| qa | `ws/qa` | `tests/integration/**`, `scripts/**` (build, test, perf and accessibility scripts) |
