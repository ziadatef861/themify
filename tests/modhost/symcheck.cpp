// symcheck.exe <module path>...: maps each module without running it and fills
// the runtime's symbol cache for it (prints the cache-relevant identity), so the
// test script can check the real mods' symbol strings against this OS build.
// symcheck.exe --dump <module path>: prints every symbol the runtime resolves for the
// module, one per line: "<undecorated>\t<decorated>" (the undecorated form is what mods match).
#include <windows.h>
#include <cstdio>

struct WH_FIND_SYMBOL {
    void* address;
    PCWSTR symbol;
    PCWSTR symbolDecorated;
};
extern "C" __declspec(dllimport) void* Tmrt_FindSymbol(PCWSTR modId, HMODULE module, PCWSTR name);
extern "C" __declspec(dllimport) PCWSTR Tmrt_ModuleVersionString(HMODULE module);
extern "C" __declspec(dllimport) HANDLE Tmrt_FindFirstSymbol(PCWSTR modId, HMODULE module, const void* options, WH_FIND_SYMBOL* findData);
extern "C" __declspec(dllimport) BOOL Tmrt_FindNextSymbol(HANDLE search, WH_FIND_SYMBOL* findData);
extern "C" __declspec(dllimport) void Tmrt_FindCloseSymbol(HANDLE search);

int wmain(int argc, wchar_t** argv) {
    bool dump = argc > 2 && !wcscmp(argv[1], L"--dump");
    for (int i = dump ? 2 : 1; i < argc; i++) {
        HMODULE m = LoadLibraryExW(argv[i], nullptr, DONT_RESOLVE_DLL_REFERENCES);
        if (!m) {
            wprintf(L"%s\tload failed %lu\n", argv[i], GetLastError());
            continue;
        }
        if (!dump) {
            Tmrt_FindSymbol(L"symcheck", m, L"-");
            wprintf(L"%s\t%s\n", argv[i], Tmrt_ModuleVersionString(m));
            continue;
        }
        WH_FIND_SYMBOL fs;
        for (HANDLE s = Tmrt_FindFirstSymbol(L"symcheck", m, nullptr, &fs); s; s = Tmrt_FindNextSymbol(s, &fs) ? s : (Tmrt_FindCloseSymbol(s), nullptr))
            printf("%ls\t%ls\n", fs.symbol, fs.symbolDecorated);
    }
    return 0;
}
