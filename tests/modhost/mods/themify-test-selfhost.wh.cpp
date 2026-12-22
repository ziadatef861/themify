// ==WindhawkMod==
// @id              themify-test-selfhost
// @name            Themify self-hosted test mod
// @description     Runs in a ThemifyModHost.exe child process, like Dynamic Island
// @version         1.0
// @author          Themify
// @include         windhawk.exe
// @compilerOptions -lshell32
// ==/WindhawkMod==

#include <shellapi.h>

#include <string>

BOOL Wh_ModInit() {
    int argc;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    bool toolMod = false;
    for (int i = 1; i + 1 < argc; i++)
        if (!wcscmp(argv[i], L"-tool-mod") && !wcscmp(argv[i + 1], WH_MOD_ID)) toolMod = true;
    LocalFree(argv);
    Wh_SetIntValue(L"selfHostPid", GetCurrentProcessId());
    Wh_SetIntValue(L"toolModArg", toolMod);
    if (Wh_GetIntSetting(L"crash")) {  // restart-backoff test: record each start, then die like a crash
        int n = Wh_GetIntValue(L"crashStarts", 0) + 1;
        Wh_SetIntValue((L"crashStart" + std::to_wstring(n)).c_str(), (int)GetTickCount());
        Wh_SetIntValue(L"crashStarts", n);
        TerminateProcess(GetCurrentProcess(), 0xC0000005);
    }
    return TRUE;
}

BOOL Wh_ModSettingsChanged(BOOL* bReload) {
    *bReload = TRUE;  // exercises the reload form
    return TRUE;
}

void Wh_ModUninit() { Wh_SetIntValue(L"selfHostUninit", Wh_GetIntValue(L"selfHostUninit", 0) + 1); }
