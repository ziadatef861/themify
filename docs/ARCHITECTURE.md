# Themify architecture (contract)

This file is the contract shared by every workstream. Change it only on the integration branch.

## Processes

| Process | Tech | Role |
|---|---|---|
| `Themify.exe` (`src/Themify.App`) | C# WinUI 3, unpackaged, self-contained WinAppSDK | Main app: navigation, library, editor, settings, backup UI |
| `Themify.Desktop.exe` (`src/Themify.Desktop`) | C# WinUI 3 + Win32 interop | Desktop runtime: Island, dock, launcher, widgets, clipboard, shelf, overlay, productivity, quick controls. Tray host. |
| `ThemifyEngine.exe` (`native/engine`) | C++20, Win32 | Customization engine: capability probing, snapshot, apply, revert, baseline backup. Named-pipe server. |
| `ThemifyRecovery.exe` (`native/recovery`) | C++20, Win32 | Watchdog: finishes interrupted previews from the on-disk journal, emergency-restore hotkey. Runs at logon. |

| `ThemifyModHost.exe` + `themify_modrt.dll` + `mods/*.dll` (`native/modhost`) | C++23, llvm-mingw (same toolchain the mods were written for) | Builds and runs the mods in `mods/*.wh.cpp` without Windhawk: Windhawk-compatible API runtime, injector, self-hosted mods. |

Shared C# library: `src/Themify.Core` (no UI types). Both C# executables reference it.

## Mod host

`mods/<id>.wh.cpp` are the mod sources (copied from the user's installed set; original headers and license notices kept). Each compiles to `<id>.dll` against Themify's own `windhawk_api.h` / `windhawk_utils.h` (same signatures as Windhawk's public mod API, our implementation) and links `themify_modrt.dll`.

- **Settings:** `HKCU\Software\Themify\Mods\<id>\Settings`, same value naming as Windhawk (`theme`, `controlStyles[0].target`, ints as DWORD, strings as REG_SZ). Defaults come from the mod's `==WindhawkModSettings==` YAML. After a write, the writer sets the named event `Local\Themify.Mod.<id>.SettingsChanged`; the runtime calls `Wh_ModSettingsChanged` (or re-inits if the mod has none).
- **Storage:** `Wh_Get/Set*Value` → `HKCU\Software\Themify\Mods\<id>\Storage`; `Wh_GetModStoragePath` → `%LOCALAPPDATA%\Themify\mods\<id>\storage`.
- **Hooks:** MinHook. `Wh_ApplyHookOperations` commits queued hooks. Symbols (`WindhawkUtils::HookSymbols`, `Wh_FindFirstSymbol`): PDB fetched from the Microsoft public symbol server by CodeView GUID/age, cached in `%LOCALAPPDATA%\Themify\symbols`, read with DbgHelp.
- **Injection:** `ThemifyModHost.exe` runs in the user session, enumerates processes, and injects `themify_modrt.dll` into processes matching an enabled mod's `@include`/`@exclude` (same integrity level, or an AppContainer process of the same user; protected/PPL, elevated, excluded and anti-cheat processes are skipped and reported, see below). Before the first injection into an AppContainer process (ShellExperienceHost, SearchHost), the host grants ALL APPLICATION PACKAGES (S-1-15-2-1) and ALL RESTRICTED APPLICATION PACKAGES (S-1-15-2-2), on Themify's own objects only: read+execute on `themify_modrt.dll`, the mods folder and `symbols` (read-only, so AppContainers cache their own downloads in their package temp folder); read on `HKCU\<root>`; read+write plus a low mandatory label on `<id>\Storage`, `mods\<id>\storage`, `mods\rt` and `logs\mods`. AppContainer runtimes get settings changes through the registry change notification on `HKCU\<root>`. The runtime loads the matching mod DLLs and calls `Wh_ModInit` → `Wh_ModAfterInit`; unload via the runtime's `Local\Themify.ModHost.Unload.<pid>` event, which in an AppContainer lives in the package's namespace (the host opens it through `GetAppContainerNamedObjectPath`). Runtime event names carry a suffix for non-default registry roots, so test hosts and `--unload-all` only reach runtimes of their own root.
- **Which processes:** matching follows Windhawk: case-insensitive, `%env%` expanded, `*` crosses `\`, `?` one character; a pattern with `\` matches the full image path, otherwise the file name. Per-mod user overrides `<id>\Include` / `<id>\Exclude` (REG_SZ, `|`-separated; `IModManager.GetProcessOverrides` / `SetProcessOverridesAsync`): a non-empty Include replaces the header `@include`, Exclude adds to `@exclude` (exclude always wins over include within a mod). Built-in exclusions are skipped unless the root's DWORD `InjectIntoCriticalProcesses` / `InjectIntoIncompatiblePrograms` / `InjectIntoGames` is 1 (a mod's own @include, even one naming the exe, does not lift them): Windhawk's critical system processes (`%systemroot%\system32\{csrss,dwm,lsass,…}.exe`), incompatible programs (VirtualBox, plus Themify's addition MSYS2/Cygwin: `*\Git\usr\bin\*`, `*\msys64\*`, or `msys-2.0.dll` / `cygwin1.dll` loaded or imported, because their fork() emulation needs an unchanged address space and an injected Git-for-Windows `bash.exe` exited 0xC0000142) and game folders (Steam, Epic, Riot, … and `*\steamapps\common\*`). Always skipped: Themify's own processes (`Themify.exe`, `Themify.Desktop.exe`, `ThemifyEngine.exe`, `ThemifyRecovery.exe`, `ThemifyModHost.exe`, anything directly in the host's folder), processes with the Microsoft-signed-only mitigation, protected, elevated, non-x64 and anti-cheat processes. `ThemifyModHost.exe --check <image path>` prints the built-in verdict. A failed injection is remembered per process instance (pid + creation time) and never retried.
- **New processes:** like Windhawk, the runtime hooks `CreateProcessInternalW` in every process it is loaded in. A child that an enabled mod targets and that passes the same rules is created suspended, gets a user APC on its initial thread that loads `themify_modrt.dll` (ntdll delivers it before the entry point), and is resumed unless the caller asked for `CREATE_SUSPENDED`; the runtime then runs `Wh_ModInit` on that thread before the program's own code. The host scans all processes once at start, then injects only new processes that were not created by an injected parent (AppContainer children are always left to the host, which grants them access first).
- **Safe / gaming mode:** `<root>\SafeMode`=1 (DWORD) treats every mod as disabled: runtimes unload, nothing is injected, self-hosted mods stop, status.json shows `SafeMode`. `<root>\GamingMode`=1 stops injection into new processes (host and CreateProcess hook); loaded runtimes stay; processes started meanwhile are injected when it returns to 0. Both are picked up through the registry change notification.
- **Symbols:** one process per PDB (named mutex) downloads and parses it; the others wait for the cache file. A download is accepted only if complete (Content-Length), and a PDB DbgHelp reads only as exports is rejected and downloaded again. `symcheck.exe --dump <module>` (tests/modhost) prints every name the resolver produces.
- **Self-hosted mods:** a mod that is its own overlay app rather than a patch to another process (its `@include` names its original host exe, `windhawk.exe` for Dynamic Island) runs inside `ThemifyModHost.exe` itself.
- **Enabled set:** `HKCU\Software\Themify\Mods\<id>\Enabled` (DWORD). Status written by the host to `%LOCALAPPDATA%\Themify\mods\status.json` (`{<id>: {status, error, processes:[pid]}}`).
- **Standalone:** Themify never reads, writes, detects or depends on a Windhawk installation (registry, files, compiler, engine). It builds the mods with its own llvm-mingw toolchain and runs them with its own runtime. `Wh_*` names exist only so mod sources compile unchanged. Each mod is loaded at most once per process (the runtime refuses a second load of the same id).

Themify Island = the hosted `dynamic-island-for-windows` mod; Themify Dock = `taskbar-dock-animation` + Taskbar Styler dock presets. Their settings pages are generated from the mods' settings YAML.

## Data locations (`%LOCALAPPDATA%\Themify\`)

| Path | Owner | Content |
|---|---|---|
| `settings.json` | App | `AppSettings` (validated by `schemas/settings.schema.json`) |
| `desktop.json` | App writes, Desktop watches (never writes) | `DesktopRuntimeSettings`: per-utility enable flag + config |
| `desktop-state.json` | Desktop (atomic write) | `DesktopState { utilities: { <utilityId>: {...} } }`: Desktop-owned runtime state: widget instances + per-monitor placement, launcher pins/groups/usage/recents/layout, media placement/view. Seeded once from those fields of an existing `desktop.json` (read-only). The App may read it. |
| `desktop-status.json` | Desktop (atomic write) | `{<utilityId>: {status, reason}}` |
| `library.db` | Core | SQLite: themes index, favorites, recent, history, activity |
| `themes/<id>.themify` | Core | Installed theme packages |
| `drafts/<id>.json` | Core | Editor autosave |
| `productivity.db` | Desktop | SQLite: notes, todos, reminders, alarms, clipboard history |
| `recovery/journal.json` | Engine (write), Recovery (read/finish) | Pending preview session: previous values + deadline |
| `backups/<snapshotId>.json` | Engine | Baseline and history snapshots |
| `logs/*.log` | all | Local logs only. No telemetry. |

## Theme model

`.themify` = ZIP: `theme.json` (validated by `schemas/theme.schema.json`), optional `preview.png`, optional `assets/*` (wallpapers, cursors, sounds).

```
ThemeDocument { schemaVersion: 1, id, name, author, description, category, tags[],
  components: { <componentId>: ComponentConfig },
  monitorOverrides: [ { monitorDeviceId, components: {...} } ],
  appRules: [ { processName, components: {...} } ] }
ComponentConfig { presetId?: string, properties: { <key>: JSON value }, ownership: { <key>: "preset:<id>" | "user" } }
```

Composition rule: applying a component preset only writes keys of *that* component. A key whose owner is `user` is never overwritten by a preset; `ThemeComposer` reports it as a `PropertyConflict` and the UI asks. Keys from different presets that target the same backend property (e.g. two presets that both set `mod.translucent-windows.*`) are reported as cross-component conflicts.

## Component ids

Windows components: `taskbar`, `startMenu`, `explorer`, `windows`, `notificationCenter`, `quickSettings`, `contextMenu`, `desktop`, `wallpaper`, `desktopIcons`, `cursors`, `sounds`, `lockScreen`, `animations`, `colors`.
Desktop runtime utilities: `island`, `dock`, `launcher`, `widgets`, `notifications`, `clipboard`, `shelf`, `overlay`, `media`, `productivity`.

Property keys are `<backend>.<name>`; backends: `native` (engine applies via documented APIs/registry), `mod` (engine writes Themify-hosted mod settings under `HKCU\Software\Themify\Mods\<id>\Settings` and signals the mod; key form `mod.<modId>.<settingName>`), `runtime` (Themify.Desktop applies, no engine involvement).

## Support status

`Supported | VersionGated | Experimental | Unavailable | Failed` — per *property*, not per component. A component's displayed status is derived from its properties. `Experimental` properties may only be applied through a preview session.

## Engine IPC

Named pipe `\\.\pipe\Themify.Engine.v1`, DACL restricted to the current user SID + SYSTEM. Message frame: 4-byte little-endian length, then UTF-8 JSON. One request → one response, in order.

Request `{"id":1,"method":"...","params":{...}}`
Response `{"id":1,"ok":true,"result":{...}}` or `{"id":1,"ok":false,"error":{"code":"...","message":"..."}}`

| Method | Params | Result |
|---|---|---|
| `engine.ping` | – | `{version, elevated, osBuild}` |
| `engine.capabilities` | – | `{components:[{id, properties:[{key, type, support, reason?, requiresElevation, requiresRestart}]}]}` |
| `component.read` | `{component, keys?:[key]}` | `{properties:{key:value}}` (the component's native properties, plus any `keys`, e.g. `mod.<id>.<setting>`; absent = `null`) |
| `session.begin` | `{changes:[{component, properties:{}}], mode:"preview"\|"persist", timeoutSeconds}` | `{sessionId, state, applied:[key], failed:[{key, code, message}]}` |
| `session.status` | `{sessionId}` | `{state, secondsRemaining}` |
| `session.keep` | `{sessionId}` | `{state:"Kept"}` |
| `session.revert` | `{sessionId}` | `{state:"Reverted", failed:[...]}` |
| `backup.createBaseline` | `{label?}` | `{snapshotId}` |
| `backup.list` | – | `{snapshots:[{id, label, createdUtc, components:[...]}]}` |
| `backup.restore` | `{snapshotId, components?:[]}` | `{restored:[key], failed:[...]}` |

Capability `type`: `bool`, `int`, `string`, `color` (`"#RRGGBB"`), `object`, or `enum:a,b,c` (the allowed string values).

`session.begin` states: `preview` → `PreviewActive` (then `Kept`/`Reverted` on keep/revert/deadline). `persist` never leaves a session open: `Kept` when at least one key applied (failed keys are listed in `failed`), `Failed` when none did. Any mode with nothing applied → `Failed`, no open session. `session.status` reports the last session's final state after it ends.

Snapshots: the first engine start creates `backups/baseline.json` (id `baseline`, label "Baseline (before Themify)"). `backup.restore` `components` may include `mods` (all `HKCU\Software\Themify\Mods\*\Settings`, restored exactly: values added later are removed).

Error codes: `unknown_method`, `bad_params`, `unsupported`, `elevation_required`, `elevation_denied`, `apply_failed`, `no_session`, `session_busy`, `internal`.

Before applying, the engine writes the previous value of every touched key to `recovery/journal.json` (write temp + `MoveFileEx` replace + flush). In `preview` mode the engine itself reverts at the deadline unless `session.keep` arrives; if the engine dies, `ThemifyRecovery.exe` reverts from the journal. On `keep` the journal is removed; on `revert` (or deadline/recovery) it is removed once every key is restored. Keys that fail to restore stay in the journal as `{retry: true, attempts, deadlineUnix, entries}`; `ThemifyRecovery.exe` retries them (even while the engine runs) up to 3 times with backoff, then logs them to `logs/recovery.log` and removes the journal. `session.begin` returns `session_busy` while such a retry journal is pending. Only keys the session touched are restored, so unrelated settings are preserved.

## Preview states (UI)

`Simulated → Ready → Applying → PreviewActive(awaiting confirmation, 15 s) → Kept | Reverted | Failed`. The UI shows `Kept`/`PreviewActive` only after the engine's response confirms it.

## Desktop runtime config

`desktop.json` → `DesktopRuntimeSettings { utilities: { <utilityId>: { enabled, preset, config:{...} } } }`. Themify.Desktop watches the file and hot-applies. The App never talks to Desktop through any other channel except launching it and a single-instance activation pipe `\\.\pipe\Themify.Desktop.v1` (`{"cmd":"show"|"reload"|"quit"|"openUtility","utility":"..."}`).

- Desktop never writes `desktop.json`; its own state goes to `desktop-state.json` (see Data locations). Tray toggles of a utility apply to the running session only; the App persists enable flags.
- Activation pipe framing: one UTF-8 JSON line per connection (`{"cmd":...,"utility":...}\n`, max 4 KB); the reply is one line, `{"ok":true}` or `{"ok":false,"error":"..."}`. DACL: current user only. Diagnostic command `{"cmd":"snapshot","utility":"<dir>"}` renders every visible Desktop window to PNG in `<dir>` (default `<data root>\snapshots`).
- `utilities.island.config.reserveSpace` (bool; default on when the hosted `dynamic-island-for-windows` mod is enabled): Desktop registers an invisible top-edge AppBar sized from the mod's settings so maximized windows start below the Island; height 0 while a fullscreen app runs; removed when off or on exit.
