// ==WindhawkMod==
// @id              themify-test-mod
// @name            Themify test mod
// @description     Exercises the mod API inside ThemifyTestTarget.exe only
// @version         1.0
// @author          Themify
// @include         ThemifyTestTarget.exe
// @architecture    x86-64
// @compilerOptions -luser32
// ==/WindhawkMod==

// ==WindhawkModSettings==
/*
- intSetting: 5
  $name: Int
- strSetting: "hello"
  $name: String
- boolSetting: true
- netSymbols: false
  $description: >-
    Resolve a user32.dll symbol from the
    public symbol server.
- obj:
  - inner: 11
    $name: Inner
  - label: abc
  $name: Object
- items:
  - - target: "first"
      $name: Target
    - styles: ["s0", "s1"]
  $name: Items
- strings: ["", "x"]
*/
// ==/WindhawkModSettings==

#include <windhawk_utils.h>

#include <string>

using Add_t = int(WINAPI*)(int, int);
Add_t Add_Original;
int WINAPI Add_Hook(int a, int b) { return Add_Original(a, b) + 100; }

using Internal_t = int (*)(int);
Internal_t Internal_Original;
int Internal_Hook(int x) { return Internal_Original(x) + 1000; }

void* g_user32Symbol;

void RecordSettings() {
    Wh_SetIntValue(L"s_int", Wh_GetIntSetting(L"intSetting"));
    Wh_SetIntValue(L"s_bool", Wh_GetIntSetting(L"boolSetting"));
    Wh_SetIntValue(L"s_obj", Wh_GetIntSetting(L"obj.inner"));
    Wh_SetIntValue(L"s_missing", Wh_GetIntSetting(L"doesNotExist"));
    auto put = [](PCWSTR value, PCWSTR setting) { Wh_SetStringValue(value, setting); };
    WindhawkUtils::StringSetting str(Wh_GetStringSetting(L"strSetting"));
    put(L"s_str", str);
    auto label = WindhawkUtils::StringSetting::make(L"obj.label");
    put(L"s_label", label);
    WindhawkUtils::StringSetting target(Wh_GetStringSetting(L"items[%d].target", 0));
    put(L"s_target", target);
    WindhawkUtils::StringSetting style(Wh_GetStringSetting(L"items[%d].styles[%d]", 0, 1));
    put(L"s_style1", style);
    WindhawkUtils::StringSetting s1(Wh_GetStringSetting(L"strings[%d]", 1));
    put(L"s_strings1", s1);
}

BOOL Wh_ModInit() {
    Wh_Log(L"init in pid %lu", GetCurrentProcessId());
    Wh_SetIntValue(L"initCount", Wh_GetIntValue(L"initCount", 0) + 1);
    RecordSettings();

    // Storage round trip.
    bool ok = Wh_SetStringValue(L"tmp_str", L"round trip");
    WCHAR buf[64];
    ok = ok && Wh_GetStringValue(L"tmp_str", buf, ARRAYSIZE(buf)) == 10 && !wcscmp(buf, L"round trip");
    ULONGLONG bin = 0x1122334455667788ull, binOut = 0;
    ok = ok && Wh_SetBinaryValue(L"tmp_bin", &bin, sizeof(bin));
    ok = ok && Wh_GetBinaryValue(L"tmp_bin", &binOut, sizeof(binOut)) == sizeof(binOut) && binOut == bin;
    ok = ok && Wh_DeleteValue(L"tmp_str") && Wh_GetStringValue(L"tmp_str", buf, ARRAYSIZE(buf)) == 0;
    ok = ok && Wh_GetIntValue(L"neverSet", 77) == 77;
    WCHAR path[MAX_PATH];
    ok = ok && Wh_GetModStoragePath(path, ARRAYSIZE(path)) && GetFileAttributesW(path) != INVALID_FILE_ATTRIBUTES;
    Wh_SetIntValue(L"storageOk", ok);
    Wh_SetStringValue(L"storagePath", path);

    auto add = (Add_t)GetProcAddress(GetModuleHandleW(nullptr), "TestTarget_Add");
    Wh_SetIntValue(L"hookSet", WindhawkUtils::SetFunctionHook(add, Add_Hook, &Add_Original));

    if (HMODULE lib = GetModuleHandleW(L"ThemifyTestLib.dll")) {
        WindhawkUtils::SYMBOL_HOOK hooks[] = {{{L"TestLib_Internal"}, &Internal_Original, Internal_Hook}};
        Wh_SetIntValue(L"symLocal", WindhawkUtils::HookSymbols(lib, hooks, ARRAYSIZE(hooks)));
    }

    if (Wh_GetIntSetting(L"netSymbols")) {
        // Same undecorated form the Translucent Windows mod uses.
        WindhawkUtils::SYMBOL_HOOK hooks[] = {
            {{L"__int64 __cdecl RealDefWindowProcWorker(struct tagWND *,unsigned int,unsigned __int64,__int64,unsigned long)"},
             &g_user32Symbol, nullptr, true}};
        WindhawkUtils::HookSymbols(GetModuleHandleW(L"user32.dll"), hooks, ARRAYSIZE(hooks));
        Wh_SetIntValue(L"symUser32", g_user32Symbol != nullptr);
    }
    return TRUE;
}

void Wh_ModAfterInit() { Wh_SetIntValue(L"afterInitCount", Wh_GetIntValue(L"afterInitCount", 0) + 1); }

void Wh_ModSettingsChanged() {
    Wh_SetIntValue(L"settingsChangedCount", Wh_GetIntValue(L"settingsChangedCount", 0) + 1);
    RecordSettings();
}

void Wh_ModBeforeUninit() { Wh_SetIntValue(L"beforeUninitCount", Wh_GetIntValue(L"beforeUninitCount", 0) + 1); }

void Wh_ModUninit() { Wh_SetIntValue(L"uninitCount", Wh_GetIntValue(L"uninitCount", 0) + 1); }
