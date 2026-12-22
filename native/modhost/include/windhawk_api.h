// Themify's implementation of the public Windhawk mod API surface (names and
// signatures only, so mod sources compile unchanged). Backed by themify_modrt.dll.
// Force-included into every mod: -include windhawk_api.h
#pragma once

#include <windows.h>
#include <stdarg.h>

#ifdef THEMIFY_MODRT_BUILD
#define TMRT_API extern "C" __declspec(dllexport)
#else
#define TMRT_API extern "C" __declspec(dllimport)
#endif

typedef struct tagWH_FIND_SYMBOL_OPTIONS {
    size_t optionsSize;
    PCWSTR symbolServer;  // default: https://msdl.microsoft.com/download/symbols
    BOOL noUndecoratedSymbols;
} WH_FIND_SYMBOL_OPTIONS;

typedef struct tagWH_FIND_SYMBOL {
    void* address;
    PCWSTR symbol;           // undecorated (or decorated if noUndecoratedSymbols)
    PCWSTR symbolDecorated;  // as stored in the PDB
} WH_FIND_SYMBOL;

typedef struct tagWH_GET_URL_CONTENT_OPTIONS {
    size_t optionsSize;
    PCWSTR targetFilePath;  // if set, the body is written to this file
} WH_GET_URL_CONTENT_OPTIONS;

typedef struct tagWH_URL_CONTENT {
    const char* data;
    size_t length;
    int statusCode;
} WH_URL_CONTENT;

TMRT_API void Tmrt_Log(PCWSTR modId, PCWSTR format, ...);
TMRT_API int Tmrt_GetIntSettingV(PCWSTR modId, PCWSTR name, va_list args);
TMRT_API PCWSTR Tmrt_GetStringSettingV(PCWSTR modId, PCWSTR name, va_list args);
TMRT_API void Tmrt_FreeStringSetting(PCWSTR s);
TMRT_API int Tmrt_GetIntValue(PCWSTR modId, PCWSTR name, int defaultValue);
TMRT_API BOOL Tmrt_SetIntValue(PCWSTR modId, PCWSTR name, int value);
TMRT_API size_t Tmrt_GetStringValue(PCWSTR modId, PCWSTR name, PWSTR buffer, size_t bufferChars);
TMRT_API BOOL Tmrt_SetStringValue(PCWSTR modId, PCWSTR name, PCWSTR value);
TMRT_API size_t Tmrt_GetBinaryValue(PCWSTR modId, PCWSTR name, void* buffer, size_t bufferSize);
TMRT_API BOOL Tmrt_SetBinaryValue(PCWSTR modId, PCWSTR name, const void* buffer, size_t bufferSize);
TMRT_API BOOL Tmrt_DeleteValue(PCWSTR modId, PCWSTR name);
TMRT_API size_t Tmrt_GetModStoragePath(PCWSTR modId, PWSTR buffer, size_t bufferChars);
TMRT_API BOOL Tmrt_SetFunctionHook(PCWSTR modId, void* target, void* hook, void** original);
TMRT_API BOOL Tmrt_RemoveFunctionHook(PCWSTR modId, void* target);
TMRT_API void Tmrt_ApplyHookOperations(PCWSTR modId);
TMRT_API HANDLE Tmrt_FindFirstSymbol(PCWSTR modId, HMODULE module, const WH_FIND_SYMBOL_OPTIONS* options, WH_FIND_SYMBOL* findData);
TMRT_API BOOL Tmrt_FindNextSymbol(HANDLE search, WH_FIND_SYMBOL* findData);
TMRT_API void Tmrt_FindCloseSymbol(HANDLE search);
// Exact-name lookup (undecorated or decorated) through the per-build symbol cache.
TMRT_API void* Tmrt_FindSymbol(PCWSTR modId, HMODULE module, PCWSTR name);
TMRT_API const WH_URL_CONTENT* Tmrt_GetUrlContent(PCWSTR modId, PCWSTR url, const WH_GET_URL_CONTENT_OPTIONS* options);
TMRT_API void Tmrt_FreeUrlContent(const WH_URL_CONTENT* content);
// Marks the mod Failed in status.json (used by WindhawkUtils::HookSymbols).
TMRT_API void Tmrt_ReportError(PCWSTR modId, PCWSTR error);
// "<module file name> <file version>", thread-local buffer.
TMRT_API PCWSTR Tmrt_ModuleVersionString(HMODULE module);

#ifndef THEMIFY_MODRT_BUILD

#ifndef WH_MOD_ID
#error "WH_MOD_ID must be defined (the build force-includes the mod info header)"
#endif

// Mod entry points. dllexport on the declaration exports whichever ones the mod
// defines; the runtime finds them by their (Itanium-mangled) names.
__declspec(dllexport) BOOL Wh_ModInit();
__declspec(dllexport) void Wh_ModAfterInit();
__declspec(dllexport) void Wh_ModBeforeUninit();
__declspec(dllexport) void Wh_ModUninit();
__declspec(dllexport) void Wh_ModSettingsChanged();
__declspec(dllexport) BOOL Wh_ModSettingsChanged(BOOL* bReload);

#define Wh_Log(message, ...) \
    Tmrt_Log(WH_MOD_ID, L"[%d:%S]: " message, __LINE__, __FUNCTION__ __VA_OPT__(, ) __VA_ARGS__)

static inline int Wh_GetIntSetting(PCWSTR valueName, ...) {
    va_list args;
    va_start(args, valueName);
    int result = Tmrt_GetIntSettingV(WH_MOD_ID, valueName, args);
    va_end(args);
    return result;
}

static inline PCWSTR Wh_GetStringSetting(PCWSTR valueName, ...) {
    va_list args;
    va_start(args, valueName);
    PCWSTR result = Tmrt_GetStringSettingV(WH_MOD_ID, valueName, args);
    va_end(args);
    return result;
}

static inline void Wh_FreeStringSetting(PCWSTR string) { Tmrt_FreeStringSetting(string); }

static inline int Wh_GetIntValue(PCWSTR valueName, int defaultValue) { return Tmrt_GetIntValue(WH_MOD_ID, valueName, defaultValue); }
static inline BOOL Wh_SetIntValue(PCWSTR valueName, int value) { return Tmrt_SetIntValue(WH_MOD_ID, valueName, value); }
static inline size_t Wh_GetStringValue(PCWSTR valueName, PWSTR stringBuffer, size_t bufferChars) { return Tmrt_GetStringValue(WH_MOD_ID, valueName, stringBuffer, bufferChars); }
static inline BOOL Wh_SetStringValue(PCWSTR valueName, PCWSTR value) { return Tmrt_SetStringValue(WH_MOD_ID, valueName, value); }
static inline size_t Wh_GetBinaryValue(PCWSTR valueName, void* buffer, size_t bufferSize) { return Tmrt_GetBinaryValue(WH_MOD_ID, valueName, buffer, bufferSize); }
static inline BOOL Wh_SetBinaryValue(PCWSTR valueName, const void* buffer, size_t bufferSize) { return Tmrt_SetBinaryValue(WH_MOD_ID, valueName, buffer, bufferSize); }
static inline BOOL Wh_DeleteValue(PCWSTR valueName) { return Tmrt_DeleteValue(WH_MOD_ID, valueName); }
static inline size_t Wh_GetModStoragePath(PWSTR pathBuffer, size_t bufferChars) { return Tmrt_GetModStoragePath(WH_MOD_ID, pathBuffer, bufferChars); }

// Hooks set during Wh_ModInit are applied after it returns TRUE; later ones need Wh_ApplyHookOperations.
static inline BOOL Wh_SetFunctionHook(void* targetFunction, void* hookFunction, void** originalFunction) { return Tmrt_SetFunctionHook(WH_MOD_ID, targetFunction, hookFunction, originalFunction); }
static inline BOOL Wh_RemoveFunctionHook(void* targetFunction) { return Tmrt_RemoveFunctionHook(WH_MOD_ID, targetFunction); }
static inline void Wh_ApplyHookOperations() { Tmrt_ApplyHookOperations(WH_MOD_ID); }

static inline HANDLE Wh_FindFirstSymbol(HMODULE hModule, const WH_FIND_SYMBOL_OPTIONS* options, WH_FIND_SYMBOL* findData) { return Tmrt_FindFirstSymbol(WH_MOD_ID, hModule, options, findData); }
static inline BOOL Wh_FindNextSymbol(HANDLE symSearch, WH_FIND_SYMBOL* findData) { return Tmrt_FindNextSymbol(symSearch, findData); }
static inline void Wh_FindCloseSymbol(HANDLE symSearch) { Tmrt_FindCloseSymbol(symSearch); }

static inline const WH_URL_CONTENT* Wh_GetUrlContent(PCWSTR url, const WH_GET_URL_CONTENT_OPTIONS* options) { return Tmrt_GetUrlContent(WH_MOD_ID, url, options); }
static inline void Wh_FreeUrlContent(const WH_URL_CONTENT* content) { Tmrt_FreeUrlContent(content); }

#endif  // THEMIFY_MODRT_BUILD
