# Third-party material and notices

## `mods/` — hosted mod sources

`mods/*.wh.cpp` are the mod sources the project owner provided (`Themes/` holds the original copies, left unmodified). Themify compiles and runs them through its own mod host (see `docs/ARCHITECTURE.md`). Each file keeps its original `==WindhawkMod==` header, including author credits and license. Those notices must stay intact.

| Mod id | Version | Header author | License (per header) |
|---|---|---|---|
| `windows-11-taskbar-styler` | 1.11.2 | m417z | GPL-3.0 |
| `windows-11-start-menu-styler` | 1.8 | m417z | GPL-3.0 |
| `windows-11-notification-center-styler` | 1.8 | m417z | GPL-3.0 |
| `dynamic-taskbar-transparency` | 0.3.9 | 11581 | GPL-3.0 |
| `taskbar-dock-animation` | 1.9.2 | Ph0en1x-dev | not stated |
| `translucent-windows` | 1.8.2 | Undisputed00x | not stated |
| `windows-animations` | 1.3.7 | ReDrag | MIT |
| `dynamic-island-for-windows` | 1.4.0 | Himanshu | MIT |

**Distribution note:** the GPL-3.0 mods are compiled into separate DLLs. Any binary release of those DLLs must ship with their complete corresponding source (this repo) and the GPL-3.0 text.

## Windhawk mod API

`native/modhost/include/windhawk_api.h` and `windhawk_utils.h` are Themify's own implementation of the public Windhawk mod API surface (function names and signatures), written so the mods compile unchanged. They contain no Windhawk engine code.

## `Refrences/`

Design mood-board images. Used only as visual inspiration and never shipped.

## Libraries

- MinHook (BSD-2-Clause): function hooking in `themify_modrt.dll`.
- nlohmann/json 3.11.3 (MIT): single-header JSON in the native engine/recovery, vendored at `native/third_party/nlohmann/` with its license.
- Microsoft.WindowsAppSDK, Microsoft.Data.Sqlite, CommunityToolkit.Mvvm (MIT): see the project files.
