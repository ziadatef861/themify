// themify_modrt.dll: the Windhawk-compatible mod API runtime. Injected into
// target processes by ThemifyModHost.exe (or loaded by its --self-host child),
// it loads the enabled mods that match the process, and keeps them in sync with
// HKCU\<root>\<id>\Enabled and \Settings.
#define THEMIFY_MODRT_BUILD
#include "../include/windhawk_api.h"

#include <dbghelp.h>
#include <tlhelp32.h>
#include <winhttp.h>

#include <algorithm>
#include <atomic>
#include <cstdio>
#include <functional>
#include <map>
#include <memory>
#include <mutex>
#include <unordered_map>

#include "../third_party/minhook/include/MinHook.h"
#include "common.h"

namespace {

HMODULE g_self;
std::wstring g_dir;      // folder of themify_modrt.dll
std::wstring g_exe;      // current process file name
std::wstring g_onlyMod;  // self-host mode: the one mod to run

struct Default {
    bool isInt = false;
    int i = 0;
    std::wstring s;
};

struct HookEntry;

struct Mod {
    std::wstring id;
    HMODULE dll = nullptr;
    std::unordered_map<std::wstring, Default> defaults;
    BOOL (*init)() = nullptr;
    void (*afterInit)() = nullptr;
    void (*beforeUninit)() = nullptr;
    void (*uninit)() = nullptr;
    void (*settingsChanged)() = nullptr;
    BOOL (*settingsChangedReload)(BOOL*) = nullptr;
    HANDLE settingsEvent = nullptr;
    std::wstring settingsHash;
    std::wstring state, error;  // Running | InitFalse | Failed
    std::vector<HookEntry*> hooks;
    std::mutex logLock;
    ULONGLONG logWindow = 0;
    int logCount = 0, logDropped = 0;
};

std::mutex g_modsLock;  // guards g_mods map shape; mod lifecycle runs on the worker thread only
std::map<std::wstring, std::unique_ptr<Mod>> g_mods;
std::map<std::wstring, std::pair<std::wstring, std::wstring>> g_records;  // id -> state, error (incl. unloaded failures)

Mod* FindMod(PCWSTR id) {
    std::lock_guard lock(g_modsLock);
    auto it = g_mods.find(id);
    return it == g_mods.end() ? nullptr : it->second.get();
}

std::wstring ModKey(const std::wstring& id) { return tmh::RegRoot() + L"\\" + id; }

// ---------------------------------------------------------------- logging

void WriteRtStatus();

void LogLine(const std::wstring& id, const std::wstring& msg) {
    SYSTEMTIME st;
    GetLocalTime(&st);
    wchar_t prefix[96];
    swprintf(prefix, ARRAYSIZE(prefix), L"%04d-%02d-%02d %02d:%02d:%02d.%03d %lu %s: ", st.wYear, st.wMonth, st.wDay,
             st.wHour, st.wMinute, st.wSecond, st.wMilliseconds, GetCurrentProcessId(), g_exe.c_str());
    std::wstring line = prefix + msg + L"\r\n";
    OutputDebugStringW((L"[" + id + L"] " + line).c_str());

    std::wstring dir = tmh::DataDir() + L"\\logs\\mods";
    std::wstring path = dir + L"\\" + id + L".log";
    WIN32_FILE_ATTRIBUTE_DATA fa;
    if (GetFileAttributesExW(path.c_str(), GetFileExInfoStandard, &fa) && fa.nFileSizeLow > 4 * 1024 * 1024) {
        MoveFileExW(path.c_str(), (dir + L"\\" + id + L".1.log").c_str(), MOVEFILE_REPLACE_EXISTING);
    }
    HANDLE h = CreateFileW(path.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                           OPEN_ALWAYS, 0, nullptr);
    if (h == INVALID_HANDLE_VALUE) {
        tmh::EnsureDir(dir);
        h = CreateFileW(path.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                        OPEN_ALWAYS, 0, nullptr);
        if (h == INVALID_HANDLE_VALUE) return;
    }
    std::string utf8 = tmh::WideToUtf8(line);
    DWORD written;
    WriteFile(h, utf8.data(), (DWORD)utf8.size(), &written, nullptr);
    CloseHandle(h);
}

void RtLog(const std::wstring& id, const wchar_t* fmt, ...) {
    wchar_t buf[2048];
    va_list args;
    va_start(args, fmt);
    _vsnwprintf_s(buf, ARRAYSIZE(buf), _TRUNCATE, fmt, args);
    va_end(args);
    LogLine(id, std::wstring(L"[runtime]: ") + buf);
}

// ---------------------------------------------------------------- settings

std::wstring FormatName(PCWSTR name, va_list args) {
    wchar_t buf[1024];
    _vsnwprintf_s(buf, ARRAYSIZE(buf), _TRUNCATE, name, args);
    return buf;
}

void LoadDefaults(Mod& mod) {
    tmh::Json root;
    if (!tmh::LoadJsonFile(g_dir + L"\\mods\\" + mod.id + L".defaults.json", root)) return;
    for (auto& [k, v] : root.obj) {
        Default d;
        d.isInt = v.type != tmh::Json::Str;
        d.i = (int)v.num;
        d.s = v.str;
        mod.defaults[k] = d;
    }
}

// Reads Settings\<name>; falls back to the YAML default when the value is absent.
bool ReadSetting(PCWSTR modId, const std::wstring& name, bool wantInt, int& i, std::wstring& s) {
    std::wstring key = ModKey(modId) + L"\\Settings";
    DWORD type = 0, size = 0;
    if (RegGetValueW(HKEY_CURRENT_USER, key.c_str(), name.c_str(), RRF_RT_REG_DWORD | RRF_RT_REG_SZ, &type, nullptr, &size) ==
        ERROR_SUCCESS) {
        std::vector<BYTE> data(size + 2);
        if (RegGetValueW(HKEY_CURRENT_USER, key.c_str(), name.c_str(), RRF_RT_REG_DWORD | RRF_RT_REG_SZ, &type, data.data(),
                         &size) == ERROR_SUCCESS) {
            if (type == REG_DWORD) {
                i = *(int*)data.data();
                s = std::to_wstring(i);
            } else {
                s = (const wchar_t*)data.data();
                i = (int)wcstol(s.c_str(), nullptr, 10);
            }
            return true;
        }
    }
    if (Mod* mod = FindMod(modId)) {
        auto it = mod->defaults.find(name);
        if (it != mod->defaults.end()) {
            i = it->second.isInt ? it->second.i : (int)wcstol(it->second.s.c_str(), nullptr, 10);
            s = it->second.isInt ? std::to_wstring(it->second.i) : it->second.s;
            return true;
        }
    }
    return false;
}

// Snapshot of the Settings key, to detect changes from a registry notification.
std::wstring SettingsHash(const std::wstring& id) {
    HKEY key;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, (ModKey(id) + L"\\Settings").c_str(), 0, KEY_READ, &key) != ERROR_SUCCESS) return L"";
    std::wstring all;
    for (DWORD i = 0;; i++) {
        wchar_t name[512];
        DWORD nameLen = ARRAYSIZE(name), type, size = 0;
        if (RegEnumValueW(key, i, name, &nameLen, nullptr, &type, nullptr, &size) != ERROR_SUCCESS) break;
        std::vector<BYTE> data(size + 2);
        nameLen = ARRAYSIZE(name);
        RegEnumValueW(key, i, name, &nameLen, nullptr, &type, data.data(), &size);
        all += name;
        all += L'=';
        all.append((const wchar_t*)data.data(), size / sizeof(wchar_t));
        all += L'\n';
    }
    RegCloseKey(key);
    return all;
}

// ---------------------------------------------------------------- hooks
// Several mods may hook the same function (e.g. LoadLibraryExW in explorer).
// MinHook allows one detour per target, so the detour is a jump stub through a
// slot pointing at the newest mod's hook; each mod's "original" is another stub
// pointing at the next hook in the chain, the last one at MinHook's trampoline.

struct Stub {
    BYTE code[8];  // jmp [rip+2]; 2 bytes padding
    void* volatile target;
};

Stub* NewStub(void* target) {
    static BYTE* page = nullptr;
    static size_t used = 0;
    const size_t pageSize = 64 * 1024;
    if (!page || used + sizeof(Stub) > pageSize) {
        page = (BYTE*)VirtualAlloc(nullptr, pageSize, MEM_COMMIT | MEM_RESERVE, PAGE_EXECUTE_READWRITE);
        used = 0;
        if (!page) return nullptr;
    }
    // Never freed: a thread may still be running through a stub after unhooking.
    Stub* s = (Stub*)(page + used);
    used += sizeof(Stub);
    const BYTE code[8] = {0xFF, 0x25, 0x02, 0x00, 0x00, 0x00, 0xCC, 0xCC};
    memcpy(s->code, code, sizeof(code));
    s->target = target;
    return s;
}

struct HookTarget {
    void* trampoline = nullptr;
    Stub* detour = nullptr;
    bool enabled = false;
    std::vector<HookEntry*> chain;  // active, newest first
};

struct HookEntry {
    Mod* mod;
    void* target;
    void* hook;
    Stub* original;
    bool active = false, pendingAdd = true, pendingRemove = false;
};

std::recursive_mutex g_hookLock;
std::map<void*, HookTarget> g_targets;

void Relink(HookTarget& t) {
    for (size_t i = 0; i < t.chain.size(); i++)
        t.chain[i]->original->target = i + 1 < t.chain.size() ? t.chain[i + 1]->hook : t.trampoline;
    t.detour->target = t.chain.empty() ? t.trampoline : t.chain.front()->hook;
}

BOOL SetHook(Mod* mod, void* target, void* hook, void** original) {
    std::lock_guard lock(g_hookLock);
    for (auto* e : mod->hooks)
        if (e->target == target && !e->pendingRemove) return FALSE;
    auto it = g_targets.find(target);
    if (it == g_targets.end()) {
        HookTarget t;
        t.detour = NewStub(nullptr);
        if (!t.detour) return FALSE;
        MH_STATUS st = MH_CreateHook(target, t.detour, &t.trampoline);
        if (st != MH_OK) {
            RtLog(mod->id, L"MH_CreateHook(%p) failed: %S", target, MH_StatusToString(st));
            return FALSE;
        }
        t.detour->target = t.trampoline;
        it = g_targets.emplace(target, t).first;
    }
    HookTarget& t = it->second;
    auto* e = new HookEntry{mod, target, hook, NewStub(t.chain.empty() ? t.trampoline : t.chain.front()->hook)};
    if (!e->original) return delete e, FALSE;
    mod->hooks.push_back(e);
    if (original) *original = e->original;
    return TRUE;
}

void ApplyHooks(Mod* mod) {
    std::lock_guard lock(g_hookLock);
    bool queued = false;
    for (auto it = mod->hooks.begin(); it != mod->hooks.end();) {
        HookEntry* e = *it;
        void* target = e->target;
        HookTarget& t = g_targets[target];
        if (e->pendingRemove) {
            std::erase(t.chain, e);
            it = mod->hooks.erase(it);
            delete e;
        } else {
            if (e->pendingAdd) {
                t.chain.insert(t.chain.begin(), e);
                e->pendingAdd = false;
                e->active = true;
            }
            ++it;
        }
        Relink(t);
        if (!t.chain.empty() != t.enabled) {
            t.enabled = !t.chain.empty();
            (t.enabled ? MH_QueueEnableHook : MH_QueueDisableHook)(target);
            queued = true;
        }
    }
    if (queued) MH_ApplyQueued();
}

void RemoveAllHooks(Mod* mod) {
    {
        std::lock_guard lock(g_hookLock);
        for (auto* e : mod->hooks) e->pendingRemove = true;
    }
    ApplyHooks(mod);
}

// ---------------------------------------------------------------- HTTP

// GET url; body goes to `sink`. Returns HTTP status or 0 on failure.
int HttpGet(const std::wstring& url, const std::function<bool(const char*, DWORD)>& sink) {
    URL_COMPONENTS uc{sizeof(uc)};
    wchar_t host[256], path[4096];
    uc.lpszHostName = host;
    uc.dwHostNameLength = ARRAYSIZE(host);
    uc.lpszUrlPath = path;
    uc.dwUrlPathLength = ARRAYSIZE(path);
    wchar_t extra[2048];
    uc.lpszExtraInfo = extra;
    uc.dwExtraInfoLength = ARRAYSIZE(extra);
    if (!WinHttpCrackUrl(url.c_str(), 0, 0, &uc)) return 0;
    std::wstring object = std::wstring(path) + extra;
    int status = 0;
    HINTERNET session = WinHttpOpen(L"Themify/1.0", WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, WINHTTP_NO_PROXY_NAME,
                                    WINHTTP_NO_PROXY_BYPASS, 0);
    HINTERNET conn = session ? WinHttpConnect(session, host, uc.nPort, 0) : nullptr;
    HINTERNET req = conn ? WinHttpOpenRequest(conn, L"GET", object.c_str(), nullptr, WINHTTP_NO_REFERER,
                                              WINHTTP_DEFAULT_ACCEPT_TYPES,
                                              uc.nScheme == INTERNET_SCHEME_HTTPS ? WINHTTP_FLAG_SECURE : 0)
                         : nullptr;
    if (req && WinHttpSendRequest(req, WINHTTP_NO_ADDITIONAL_HEADERS, 0, WINHTTP_NO_REQUEST_DATA, 0, 0, 0) &&
        WinHttpReceiveResponse(req, nullptr)) {
        DWORD code = 0, size = sizeof(code);
        WinHttpQueryHeaders(req, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER, WINHTTP_HEADER_NAME_BY_INDEX, &code,
                            &size, WINHTTP_NO_HEADER_INDEX);
        status = (int)code;
        wchar_t lenText[32];
        DWORD lenSize = sizeof(lenText);
        ULONGLONG expected = WinHttpQueryHeaders(req, WINHTTP_QUERY_CONTENT_LENGTH, WINHTTP_HEADER_NAME_BY_INDEX, lenText,
                                                 &lenSize, WINHTTP_NO_HEADER_INDEX)
                                 ? _wcstoui64(lenText, nullptr, 10)
                                 : ~0ull;
        ULONGLONG total = 0;
        char buf[64 * 1024];
        for (;;) {
            DWORD read = 0;
            // A broken connection must not pass as a complete body (a truncated PDB was cached as "no symbols").
            if (!WinHttpReadData(req, buf, sizeof(buf), &read) || (read && !sink(buf, read))) {
                status = 0;
                break;
            }
            if (!read) break;
            total += read;
        }
        if (status && expected != ~0ull && total != expected) status = 0;
    }
    if (req) WinHttpCloseHandle(req);
    if (conn) WinHttpCloseHandle(conn);
    if (session) WinHttpCloseHandle(session);
    return status;
}

bool DownloadToFile(const std::wstring& url, const std::wstring& path) {
    std::wstring tmp = path + L".part" + std::to_wstring(GetCurrentProcessId());
    HANDLE h = CreateFileW(tmp.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, 0, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    int status = HttpGet(url, [&](const char* d, DWORD n) {
        DWORD w;
        return WriteFile(h, d, n, &w, nullptr) && w == n;
    });
    CloseHandle(h);
    if (status == 200 && MoveFileExW(tmp.c_str(), path.c_str(), MOVEFILE_REPLACE_EXISTING)) return true;
    DeleteFileW(tmp.c_str());
    return false;
}

// ---------------------------------------------------------------- symbols

struct SymbolEntry {
    DWORD rva;
    std::wstring decorated, undecorated;
};

struct ModuleSymbols {
    std::vector<SymbolEntry> list;
    std::unordered_map<std::wstring, DWORD> byName;
};

std::mutex g_symLock;
std::map<HMODULE, std::shared_ptr<ModuleSymbols>> g_symbols;  // per loaded module (base)

struct CodeView {
    GUID guid;
    DWORD age;
    std::string pdb;
};

bool ReadCodeView(HMODULE module, CodeView& cv) {
    auto* base = (BYTE*)module;
    auto* nt = (IMAGE_NT_HEADERS*)(base + ((IMAGE_DOS_HEADER*)base)->e_lfanew);
    auto& dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_DEBUG];
    auto* dbg = (IMAGE_DEBUG_DIRECTORY*)(base + dir.VirtualAddress);
    for (DWORD i = 0; dir.VirtualAddress && i < dir.Size / sizeof(*dbg); i++) {
        if (dbg[i].Type != IMAGE_DEBUG_TYPE_CODEVIEW || !dbg[i].AddressOfRawData) continue;
        BYTE* rec = base + dbg[i].AddressOfRawData;
        if (memcmp(rec, "RSDS", 4) != 0) continue;
        memcpy(&cv.guid, rec + 4, sizeof(GUID));
        memcpy(&cv.age, rec + 20, sizeof(DWORD));
        cv.pdb = (const char*)(rec + 24);
        return true;
    }
    return false;
}

std::wstring FileVersion(HMODULE module) {
    HRSRC res = FindResourceW(module, MAKEINTRESOURCEW(VS_VERSION_INFO), (LPCWSTR)RT_VERSION);
    if (res) {
        auto* data = (const BYTE*)LockResource(LoadResource(module, res));
        DWORD size = SizeofResource(module, res);
        for (DWORD i = 0; data && i + sizeof(VS_FIXEDFILEINFO) <= size; i += 4) {
            auto* ffi = (const VS_FIXEDFILEINFO*)(data + i);
            if (ffi->dwSignature == 0xFEEF04BD) {
                wchar_t v[64];
                swprintf(v, ARRAYSIZE(v), L"%u.%u.%u.%u", HIWORD(ffi->dwFileVersionMS), LOWORD(ffi->dwFileVersionMS),
                         HIWORD(ffi->dwFileVersionLS), LOWORD(ffi->dwFileVersionLS));
                return v;
            }
        }
    }
    return L"0.0.0.0";
}

std::wstring GuidAge(const CodeView& cv) {
    wchar_t s[64];
    const GUID& g = cv.guid;
    swprintf(s, ARRAYSIZE(s), L"%08lX%04X%04X%02X%02X%02X%02X%02X%02X%02X%02X%lX", g.Data1, g.Data2, g.Data3, g.Data4[0],
             g.Data4[1], g.Data4[2], g.Data4[3], g.Data4[4], g.Data4[5], g.Data4[6], g.Data4[7], cv.age);
    return s;
}

// DbgHelp, loaded from System32 only when a PDB actually has to be read.
bool EnumPdb(const std::wstring& modulePath, const std::wstring& pdbDir, DWORD imageSize, std::vector<SymbolEntry>& out) {
    static HMODULE dbghelp = LoadLibraryExW(L"dbghelp.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!dbghelp) return false;
    auto pSetOptions = (decltype(&SymSetOptions))GetProcAddress(dbghelp, "SymSetOptions");
    auto pInit = (decltype(&SymInitializeW))GetProcAddress(dbghelp, "SymInitializeW");
    auto pLoad = (decltype(&SymLoadModuleExW))GetProcAddress(dbghelp, "SymLoadModuleExW");
    auto pEnum = (decltype(&SymEnumSymbolsW))GetProcAddress(dbghelp, "SymEnumSymbolsW");
    auto pCleanup = (decltype(&SymCleanup))GetProcAddress(dbghelp, "SymCleanup");
    auto pUndname = (decltype(&UnDecorateSymbolNameW))GetProcAddress(dbghelp, "UnDecorateSymbolNameW");
    auto pInfo = (decltype(&SymGetModuleInfoW64))GetProcAddress(dbghelp, "SymGetModuleInfoW64");
    if (!pSetOptions || !pInit || !pLoad || !pEnum || !pCleanup || !pUndname || !pInfo) return false;

    HANDLE h = (HANDLE)(ULONG_PTR)0x7e3a0001;  // private pseudo handle, not the process
    // Publics carry the decorated names that Windhawk-style undecorated matching needs.
    pSetOptions(SYMOPT_FAIL_CRITICAL_ERRORS | SYMOPT_NO_PROMPTS | SYMOPT_PUBLICS_ONLY);
    if (!pInit(h, pdbDir.c_str(), FALSE)) return false;
    const DWORD64 base = 0x10000000;
    bool ok = pLoad(h, nullptr, modulePath.c_str(), nullptr, base, imageSize, nullptr, 0) != 0;
    // DbgHelp falls back to the export table when the PDB is missing or corrupt: that is not a result.
    IMAGEHLP_MODULEW64 mi{sizeof(mi)};
    ok = ok && pInfo(h, base, &mi) && mi.SymType == SymPdb;
    struct Ctx {
        std::vector<SymbolEntry>* out;
        decltype(&UnDecorateSymbolNameW) undname;
    } ctx{&out, pUndname};
    if (ok) {
        ok = pEnum(h, base, L"*",
                   [](PSYMBOL_INFOW info, ULONG, PVOID p) -> BOOL {
                       auto* c = (Ctx*)p;
                       std::wstring dec(info->Name, wcsnlen(info->Name, info->NameLen));
                       std::wstring und = dec;
                       wchar_t buf[4096];
                       if (!dec.empty() && dec[0] == L'?' && c->undname(dec.c_str(), buf, ARRAYSIZE(buf), UNDNAME_COMPLETE))
                           und = buf;
                       // Windhawk's undecorated form has no __ptr64 (UNDNAME_NO_PTR64 is ignored by system dbghelp).
                       for (size_t p; (p = und.find(L" __ptr64")) != std::wstring::npos;) und.erase(p, 8);
                       c->out->push_back({(DWORD)(info->Address - 0x10000000), std::move(dec), std::move(und)});
                       return TRUE;
                   },
                   &ctx);
    }
    pCleanup(h);
    return ok && !out.empty();
}

bool IsAppContainer() {
    DWORD ac = 0, size;
    return GetTokenInformation(GetCurrentProcessToken(), TokenIsAppContainer, &ac, sizeof(ac), &size) && ac;
}

std::shared_ptr<ModuleSymbols> GetSymbols(PCWSTR modId, HMODULE module, PCWSTR symbolServer) {
    std::lock_guard lock(g_symLock);
    if (!module) return std::make_shared<ModuleSymbols>();
    if (auto it = g_symbols.find(module); it != g_symbols.end()) return it->second;
    auto syms = std::make_shared<ModuleSymbols>();
    g_symbols[module] = syms;  // cached even when empty: no repeated downloads in this process

    std::wstring id = modId ? modId : L"themify";
    wchar_t pathBuf[MAX_PATH * 2];
    std::wstring modulePath(pathBuf, GetModuleFileNameW(module, pathBuf, ARRAYSIZE(pathBuf)));
    CodeView cv;
    if (!ReadCodeView(module, cv)) {
        RtLog(id, L"No CodeView record in %s", modulePath.c_str());
        return syms;
    }
    std::wstring pdbName = tmh::FileName(tmh::Utf8ToWide(cv.pdb));
    std::wstring version = FileVersion(module);
    std::wstring symRoot = tmh::DataDir() + L"\\symbols";
    // Keyed by path + file version + PDB identity: a Windows update yields a new key.
    std::wstring keyText = tmh::Lower(modulePath) + L"|" + version + L"|" + GuidAge(cv);
    // "_v2": caches written before truncated downloads were detected may hold exports only.
    std::wstring cacheName = L"\\cache\\" + pdbName + L"_" + version + L"_" + GuidAge(cv) + L"_" +
                             std::to_wstring(std::hash<std::wstring>{}(keyText)) + L"_v2.txt";

    std::string text;
    if (!tmh::ReadFileBytes(symRoot + cacheName, text) && IsAppContainer()) {
        // The shared cache is read-only to AppContainers: download into the package's own temp folder.
        // shortcut: such downloads are not shared with other processes; upgrade if first-run latency matters.
        wchar_t tmp[MAX_PATH];
        symRoot = std::wstring(tmp, GetTempPathW(MAX_PATH, tmp)) + L"ThemifySymbols";
        tmh::ReadFileBytes(symRoot + cacheName, text);
    }
    std::wstring cacheFile = symRoot + cacheName;
    // One process downloads and parses a PDB; the others wait for its cache file (every process
    // injected at once used to download the same PDB in parallel, and many of those downloads failed).
    HANDLE symMutex = nullptr;
    if (text.empty()) {
        symMutex = CreateMutexW(nullptr, FALSE, (L"Local\\Themify.Symbols." + pdbName + L"." + GuidAge(cv) + tmh::NameSuffix()).c_str());
        if (symMutex) WaitForSingleObject(symMutex, 10 * 60 * 1000);
        tmh::ReadFileBytes(cacheFile, text);
    }
    struct Release {
        HANDLE m;
        ~Release() {
            if (m) ReleaseMutex(m), CloseHandle(m);
        }
    } release{symMutex};
    if (text.empty()) {
        auto* nt = (IMAGE_NT_HEADERS*)((BYTE*)module + ((IMAGE_DOS_HEADER*)module)->e_lfanew);
        DWORD imageSize = nt->OptionalHeader.SizeOfImage;
        std::vector<SymbolEntry> list;
        std::wstring pdbPath = tmh::Utf8ToWide(cv.pdb);
        std::replace(pdbPath.begin(), pdbPath.end(), L'/', L'\\');
        // Locally built modules (tests) carry an absolute PDB path; system modules use the symbol server.
        std::wstring pdbDir;
        bool ok = false;
        if (pdbPath.find(L'\\') != std::wstring::npos && GetFileAttributesW(pdbPath.c_str()) != INVALID_FILE_ATTRIBUTES) {
            pdbDir = pdbPath.substr(0, pdbPath.find_last_of(L'\\'));
            ok = EnumPdb(modulePath, pdbDir, imageSize, list);
        } else {
            pdbDir = symRoot + L"\\" + pdbName + L"\\" + GuidAge(cv);
            std::wstring local = pdbDir + L"\\" + pdbName;
            // A PDB that DbgHelp cannot read (e.g. truncated by an earlier version) is downloaded again, once.
            for (int attempt = 0; attempt < 2 && !ok; attempt++) {
                if (GetFileAttributesW(local.c_str()) == INVALID_FILE_ATTRIBUTES) {
                    tmh::EnsureDir(pdbDir);
                    std::wstring server = symbolServer && *symbolServer ? symbolServer : L"https://msdl.microsoft.com/download/symbols";
                    std::wstring url = server + L"/" + pdbName + L"/" + GuidAge(cv) + L"/" + pdbName;
                    RtLog(id, L"Downloading %s", url.c_str());
                    if (!DownloadToFile(url, local)) {
                        RtLog(id, L"Symbol download failed for %s", pdbName.c_str());
                        return syms;
                    }
                }
                ok = EnumPdb(modulePath, pdbDir, imageSize, list);
                if (!ok) DeleteFileW(local.c_str());
            }
        }
        if (!ok) {
            RtLog(id, L"Reading symbols failed for %s", modulePath.c_str());
            return syms;
        }
        for (auto& e : list) {
            text += std::to_string(e.rva) + "\t" + tmh::WideToUtf8(e.decorated) + "\t" + tmh::WideToUtf8(e.undecorated) + "\n";
        }
        tmh::EnsureDir(symRoot + L"\\cache");
        tmh::WriteFileAtomic(cacheFile, text);
    }
    std::wstring all = tmh::Utf8ToWide(text);
    size_t pos = 0;
    while (pos < all.size()) {
        size_t eol = all.find(L'\n', pos);
        if (eol == std::wstring::npos) eol = all.size();
        std::wstring_view line(all.data() + pos, eol - pos);
        size_t t1 = line.find(L'\t'), t2 = line.find(L'\t', t1 + 1);
        if (t1 != std::wstring_view::npos && t2 != std::wstring_view::npos) {
            SymbolEntry e{(DWORD)wcstoul(std::wstring(line.substr(0, t1)).c_str(), nullptr, 10),
                          std::wstring(line.substr(t1 + 1, t2 - t1 - 1)), std::wstring(line.substr(t2 + 1))};
            syms->byName.emplace(e.undecorated, e.rva);
            syms->byName.emplace(e.decorated, e.rva);
            syms->list.push_back(std::move(e));
        }
        pos = eol + 1;
    }
    return syms;
}

struct SymbolSearch {
    std::shared_ptr<ModuleSymbols> syms;
    BYTE* base;
    size_t index;
    bool noUndecorated;
};

BOOL FillSymbol(SymbolSearch* s, WH_FIND_SYMBOL* out) {
    if (s->index >= s->syms->list.size()) return FALSE;
    auto& e = s->syms->list[s->index++];
    out->address = s->base + e.rva;
    out->symbol = s->noUndecorated ? e.decorated.c_str() : e.undecorated.c_str();
    out->symbolDecorated = e.decorated.c_str();
    return TRUE;
}

// ---------------------------------------------------------------- mod lifecycle

template <typename T>
T Export(HMODULE dll, const char* name) {
    return (T)(void*)GetProcAddress(dll, name);
}

void SetRecord(Mod& mod, const std::wstring& state, const std::wstring& error = L"") {
    mod.state = state;
    mod.error = error;
    g_records[mod.id] = {state, error};
}

void UnloadMod(const std::wstring& id) {
    Mod* mod = FindMod(id.c_str());
    if (!mod) return;
    RtLog(id, L"Unloading");
    if (mod->beforeUninit) mod->beforeUninit();
    RemoveAllHooks(mod);
    if (mod->uninit) mod->uninit();
    Sleep(50);  // let threads that were inside a hook leave the mod's code
    FreeLibrary(mod->dll);
    if (mod->settingsEvent) CloseHandle(mod->settingsEvent);
    std::lock_guard lock(g_modsLock);
    g_mods.erase(id);
}

bool LoadMod(const std::wstring& id) {
    auto owned = std::make_unique<Mod>();
    Mod* mod = owned.get();
    mod->id = id;
    LoadDefaults(*mod);
    {
        std::lock_guard lock(g_modsLock);
        g_mods[id] = std::move(owned);  // registered before LoadLibrary: static initializers may call the API
    }
    auto fail = [&](const std::wstring& state, const std::wstring& error) {
        RtLog(id, L"%s: %s", state.c_str(), error.c_str());
        g_records[id] = {state, error};
        RemoveAllHooks(mod);
        if (mod->dll) FreeLibrary(mod->dll);
        std::lock_guard lock(g_modsLock);
        g_mods.erase(id);
        return false;
    };
    std::wstring path = g_dir + L"\\mods\\" + id + L".dll";
    mod->dll = LoadLibraryExW(path.c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
    if (!mod->dll) return fail(L"Failed", L"LoadLibrary failed, error " + std::to_wstring(GetLastError()));
    mod->init = Export<BOOL (*)()>(mod->dll, "_Z10Wh_ModInitv");
    mod->afterInit = Export<void (*)()>(mod->dll, "_Z15Wh_ModAfterInitv");
    mod->beforeUninit = Export<void (*)()>(mod->dll, "_Z18Wh_ModBeforeUninitv");
    mod->uninit = Export<void (*)()>(mod->dll, "_Z12Wh_ModUninitv");
    mod->settingsChanged = Export<void (*)()>(mod->dll, "_Z21Wh_ModSettingsChangedv");
    mod->settingsChangedReload = Export<BOOL (*)(BOOL*)>(mod->dll, "_Z21Wh_ModSettingsChangedPi");
    mod->settingsHash = SettingsHash(id);
    SetRecord(*mod, L"Running");
    if (mod->init && !mod->init()) return fail(L"InitFalse", L"Wh_ModInit returned FALSE in " + g_exe);
    ApplyHooks(mod);
    if (mod->afterInit) mod->afterInit();
    mod->settingsEvent = CreateEventW(nullptr, FALSE, FALSE, (L"Local\\Themify.Mod." + id + L".SettingsChanged").c_str());
    RtLog(id, L"Loaded (%s)", mod->state.c_str());
    return true;
}

void OnSettingsChanged(const std::wstring& id) {
    Mod* mod = FindMod(id.c_str());
    if (!mod) return;
    mod->settingsHash = SettingsHash(id);
    RtLog(id, L"Settings changed");
    BOOL reload = FALSE;
    if (mod->settingsChangedReload) {
        if (!mod->settingsChangedReload(&reload)) {
            UnloadMod(id);
            g_records[id] = {L"Failed", L"Wh_ModSettingsChanged returned FALSE"};
            return;
        }
    } else if (mod->settingsChanged) {
        mod->settingsChanged();
    } else {
        reload = TRUE;
    }
    if (reload) {
        UnloadMod(id);
        LoadMod(id);
    }
}

std::mutex g_cfgLock;  // g_modInfos, g_policy: read by the CreateProcess hook on any thread
std::vector<tmh::ModInfo> g_modInfos;
tmh::InjectPolicy g_policy;

// Same decision as the host's: the mod is enabled, targets this process, and no built-in list excludes it.
bool WantMod(const tmh::ModInfo& m, const std::wstring& exe, const std::wstring& path, const tmh::InjectPolicy& pol) {
    if (!tmh::ModEnabled(m.id)) return false;
    if (!g_onlyMod.empty()) return m.id == g_onlyMod;
    return !m.selfHosted && !tmh::IsThemifyProcess(exe, path, g_dir) && tmh::ModTargetReason(m, exe, path, pol).empty() &&
           GetFileAttributesW((g_dir + L"\\mods\\" + m.id + L".dll").c_str()) != INVALID_FILE_ATTRIBUTES;
}

void Reconcile() {
    std::wstring path = tmh::ExePath();
    {
        std::lock_guard lock(g_cfgLock);
        for (auto& m : g_modInfos) tmh::LoadOverrides(m);
        g_policy = tmh::LoadPolicy();
    }
    for (auto& m : g_modInfos) {
        bool want = WantMod(m, g_exe, path, g_policy);
        bool loaded = FindMod(m.id.c_str()) != nullptr;
        if (!want) {
            if (loaded) UnloadMod(m.id);
            g_records.erase(m.id);  // a later re-enable retries
        } else if (!loaded && !g_records.count(m.id)) {
            LoadMod(m.id);
        }
    }
    WriteRtStatus();
}

void WriteRtStatus() {
    std::string text;
    for (auto& [id, rec] : g_records) {
        Mod* mod = FindMod(id.c_str());
        const auto& state = mod ? mod->state : rec.first;
        const auto& error = mod ? mod->error : rec.second;
        text += tmh::WideToUtf8(id + L"\t" + state + L"\t" + error) + "\n";
    }
    tmh::EnsureDir(tmh::DataDir() + L"\\mods\\rt");
    tmh::WriteFileAtomic(tmh::RtStatusPath(GetCurrentProcessId()), text);
}

// ---------------------------------------------------------------- new processes
// Like Windhawk: CreateProcessInternalW is hooked in every injected process. A child that an enabled
// mod targets and that passes the host's eligibility rules is created suspended, gets a user APC that
// loads this runtime on its initial thread (delivered by ntdll before the entry point runs), and is
// resumed unless the caller asked for CREATE_SUSPENDED. AppContainer children are left to the host,
// which first grants them access to Themify's files.

using CreateProcessInternalW_t = BOOL(WINAPI*)(HANDLE, LPCWSTR, LPWSTR, LPSECURITY_ATTRIBUTES, LPSECURITY_ATTRIBUTES, BOOL,
                                               DWORD, LPVOID, LPCWSTR, LPSTARTUPINFOW, LPPROCESS_INFORMATION, PHANDLE);
CreateProcessInternalW_t g_cpiOriginal;
Mod g_rtHooks;  // the runtime's own hook owner, so mods hooking the same function still chain
std::atomic<int> g_cpiInFlight;
DWORD g_integrity;

bool ChildWanted(HANDLE process) {
    wchar_t buf[MAX_PATH * 2];
    DWORD n = ARRAYSIZE(buf);
    if (!QueryFullProcessImageNameW(process, 0, buf, &n)) return false;
    std::wstring path(buf, n), exe = tmh::FileName(path);
    if (tmh::GamingMode() || tmh::IsThemifyProcess(exe, path, g_dir) || tmh::AnyMatches(tmh::ReadUserExcluded(), exe, path))
        return false;
    bool any = false;
    {
        std::lock_guard lock(g_cfgLock);
        for (auto& m : g_modInfos) any = any || WantMod(m, exe, path, g_policy);
        if (any && !g_policy.incompatible && tmh::ImportsMsysRuntime(path)) return false;
    }
    if (!any) return false;
    DWORD session = 0, own = 0;
    if (!ProcessIdToSessionId(GetProcessId(process), &session) || !ProcessIdToSessionId(GetCurrentProcessId(), &own) || session != own)
        return false;
    bool appContainer;
    return tmh::ProcessHandleExclusion(process, g_integrity, &appContainer).empty() && !appContainer;
}

void InjectChild(HANDLE process, HANDLE thread) {
    std::wstring dll = g_dir + L"\\themify_modrt.dll";
    size_t bytes = (dll.size() + 1) * sizeof(wchar_t);
    // shortcut: these few hundred bytes stay allocated in the child (the APC can't free its own argument).
    void* remote = VirtualAllocEx(process, nullptr, bytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!remote) return;
    // x64 only (checked): kernel32 is at the same address in every process of this boot session.
    auto loadLibrary = (PAPCFUNC)(void*)GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "LoadLibraryW");
    if (!WriteProcessMemory(process, remote, dll.c_str(), bytes, nullptr) || !QueueUserAPC(loadLibrary, thread, (ULONG_PTR)remote))
        VirtualFreeEx(process, remote, 0, MEM_RELEASE);
}

BOOL WINAPI CreateProcessInternalW_Hook(HANDLE token, LPCWSTR app, LPWSTR cmd, LPSECURITY_ATTRIBUTES pa, LPSECURITY_ATTRIBUTES ta,
                                        BOOL inherit, DWORD flags, LPVOID env, LPCWSTR dir, LPSTARTUPINFOW si,
                                        LPPROCESS_INFORMATION pi, PHANDLE newToken) {
    g_cpiInFlight++;
    BOOL ok = g_cpiOriginal(token, app, cmd, pa, ta, inherit, flags | CREATE_SUSPENDED, env, dir, si, pi, newToken);
    DWORD err = GetLastError();
    if (ok && pi && pi->hProcess && pi->hThread) {
        if (ChildWanted(pi->hProcess)) InjectChild(pi->hProcess, pi->hThread);
        if (!(flags & CREATE_SUSPENDED)) ResumeThread(pi->hThread);
    }
    SetLastError(err);
    g_cpiInFlight--;
    return ok;
}

void HookCreateProcess() {
    bool ac;
    g_integrity = tmh::TokenIntegrity(GetCurrentProcess(), &ac);
    g_rtHooks.id = L"themify-runtime";
    void* target = nullptr;
    for (auto* m : {L"kernelbase.dll", L"kernel32.dll"})
        if (HMODULE h = GetModuleHandleW(m); h && (target = (void*)GetProcAddress(h, "CreateProcessInternalW"))) break;
    if (target && SetHook(&g_rtHooks, target, (void*)CreateProcessInternalW_Hook, (void**)&g_cpiOriginal)) ApplyHooks(&g_rtHooks);
}

// Returns false if a thread may still be inside the hook (the DLL must then stay loaded).
bool UnhookCreateProcess() {
    RemoveAllHooks(&g_rtHooks);
    for (int i = 0; i < 1000 && g_cpiInFlight; i++) Sleep(10);
    return g_cpiInFlight == 0;
}

// ---------------------------------------------------------------- runtime main

struct Runtime {
    HANDLE presence = nullptr, unload = nullptr, regEvent = nullptr;
    HKEY root = nullptr;
} g_rt;

void ArmRegistry() {
    RegNotifyChangeKeyValue(g_rt.root, TRUE, REG_NOTIFY_CHANGE_NAME | REG_NOTIFY_CHANGE_LAST_SET, g_rt.regEvent, TRUE);
}

void RuntimeInit() {
    DWORD pid = GetCurrentProcessId();
    if (!g_rt.presence) g_rt.presence = CreateEventW(nullptr, TRUE, TRUE, (L"Local\\" + tmh::PresenceEventName(pid)).c_str());
    g_rt.unload = CreateEventW(nullptr, TRUE, FALSE, (L"Local\\" + tmh::UnloadEventName(pid)).c_str());
    g_rt.regEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    RegCreateKeyExW(HKEY_CURRENT_USER, tmh::RegRoot().c_str(), 0, nullptr, 0, KEY_NOTIFY | KEY_READ, nullptr, &g_rt.root, nullptr);
    ArmRegistry();
    MH_Initialize();
    {
        std::lock_guard lock(g_cfgLock);
        g_modInfos = tmh::LoadMods(g_dir + L"\\mods");
    }
    Reconcile();
    if (g_onlyMod.empty() && !g_mods.empty()) HookCreateProcess();
}

// Returns false if the DLL must stay loaded.
bool RuntimeLoop() {
    DWORD pid = GetCurrentProcessId();
    // Zero footprint: leave as soon as nothing is loaded.
    while (!g_mods.empty() && WaitForSingleObject(g_rt.unload, 0) != WAIT_OBJECT_0) {
        std::vector<HANDLE> handles{g_rt.unload, g_rt.regEvent};
        std::vector<std::wstring> ids;
        for (auto& [id, m] : g_mods)
            if (m->settingsEvent) handles.push_back(m->settingsEvent), ids.push_back(id);
        DWORD r = WaitForMultipleObjects((DWORD)handles.size(), handles.data(), FALSE, INFINITE);
        if (r == WAIT_OBJECT_0) break;
        if (r == WAIT_OBJECT_0 + 1) {
            Sleep(200);  // writers set many values in a row
            ArmRegistry();
            Reconcile();
            // Every process running a mod notices its Settings change here; the
            // auto-reset SettingsChanged event alone would wake only one process.
            std::vector<std::wstring> changed;
            for (auto& [id, m] : g_mods)
                if (SettingsHash(id) != m->settingsHash) changed.push_back(id);
            for (auto& id : changed) OnSettingsChanged(id);
        } else if (r >= WAIT_OBJECT_0 + 2 && r < WAIT_OBJECT_0 + handles.size()) {
            OnSettingsChanged(ids[r - WAIT_OBJECT_0 - 2]);
        } else {
            Sleep(1000);
        }
        WriteRtStatus();
    }

    bool unhooked = UnhookCreateProcess();
    std::vector<std::wstring> ids;
    for (auto& [id, m] : g_mods) ids.push_back(id);
    for (auto it = ids.rbegin(); it != ids.rend(); ++it) UnloadMod(*it);
    MH_Uninitialize();
    // Keep only load failures for the host to report; nothing runs here any more.
    std::erase_if(g_records, [](auto& r) { return r.second.first == L"Running"; });
    if (g_records.empty()) DeleteFileW(tmh::RtStatusPath(pid).c_str());
    else WriteRtStatus();
    if (g_rt.root) RegCloseKey(g_rt.root);
    CloseHandle(g_rt.regEvent);
    CloseHandle(g_rt.unload);
    CloseHandle(g_rt.presence);
    if (!unhooked) RtLog(L"themify-runtime", L"A thread is still inside CreateProcess; the runtime stays loaded");
    return unhooked;
}

DWORD RuntimeMain() {
    RuntimeInit();
    RuntimeLoop();
    return 0;
}

DWORD WINAPI LoopThread(LPVOID) {
    if (RuntimeLoop()) FreeLibraryAndExitThread(g_self, 0);
    return 0;
}

DWORD WINAPI InjectedThread(LPVOID) {
    RuntimeInit();
    return LoopThread(nullptr);
}

// Loaded early by a parent's APC: init (mods' Wh_ModInit) runs right here on the initial thread,
// before the process's entry point, as under Windhawk; the loop then moves to its own thread.
VOID CALLBACK EarlyInitApc(ULONG_PTR) {
    RuntimeInit();
    if (HANDLE t = CreateThread(nullptr, 0, LoopThread, nullptr, 0, nullptr)) CloseHandle(t);
}

// True on the process's initial thread, i.e. when a parent's APC loaded us (the host's remote thread
// is always newer than some other live thread of the target).
bool OnInitialThread() {
    DWORD self = GetCurrentThreadId(), pid = GetCurrentProcessId();
    FILETIME c, e, k, u;
    if (!GetThreadTimes(GetCurrentThread(), &c, &e, &k, &u)) return false;
    ULONGLONG mine = ((ULONGLONG)c.dwHighDateTime << 32) | c.dwLowDateTime;
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
    if (snap == INVALID_HANDLE_VALUE) return false;
    bool oldest = true;
    THREADENTRY32 te{sizeof(te)};
    for (BOOL ok = Thread32First(snap, &te); ok && oldest; ok = Thread32Next(snap, &te)) {
        if (te.th32OwnerProcessID != pid || te.th32ThreadID == self) continue;
        if (HANDLE t = OpenThread(THREAD_QUERY_LIMITED_INFORMATION, FALSE, te.th32ThreadID)) {
            if (GetThreadTimes(t, &c, &e, &k, &u)) oldest = mine <= (((ULONGLONG)c.dwHighDateTime << 32) | c.dwLowDateTime);
            CloseHandle(t);
        }
    }
    CloseHandle(snap);
    return oldest;
}

}  // namespace

// ---------------------------------------------------------------- exports

extern "C" __declspec(dllexport) DWORD Tmrt_RunSelfHosted(PCWSTR modId) {
    g_onlyMod = modId;
    return RuntimeMain();
}

TMRT_API void Tmrt_Log(PCWSTR modId, PCWSTR format, ...) {
    Mod* mod = FindMod(modId);
    if (mod) {
        std::lock_guard lock(mod->logLock);
        ULONGLONG now = GetTickCount64();
        if (now - mod->logWindow >= 1000) {
            if (mod->logDropped) LogLine(modId, L"[runtime]: " + std::to_wstring(mod->logDropped) + L" log lines dropped (rate limit)");
            mod->logWindow = now;
            mod->logCount = mod->logDropped = 0;
        }
        if (++mod->logCount > 100) {
            mod->logDropped++;
            return;
        }
    }
    wchar_t buf[4096];
    va_list args;
    va_start(args, format);
    _vsnwprintf_s(buf, ARRAYSIZE(buf), _TRUNCATE, format, args);
    va_end(args);
    LogLine(modId, buf);
}

TMRT_API int Tmrt_GetIntSettingV(PCWSTR modId, PCWSTR name, va_list args) {
    int i = 0;
    std::wstring s;
    ReadSetting(modId, FormatName(name, args), true, i, s);
    return i;
}

TMRT_API PCWSTR Tmrt_GetStringSettingV(PCWSTR modId, PCWSTR name, va_list args) {
    int i = 0;
    std::wstring s;
    ReadSetting(modId, FormatName(name, args), false, i, s);
    auto* out = new wchar_t[s.size() + 1];
    memcpy(out, s.c_str(), (s.size() + 1) * sizeof(wchar_t));
    return out;
}

TMRT_API void Tmrt_FreeStringSetting(PCWSTR s) { delete[] s; }

static std::wstring StorageKey(PCWSTR modId) { return ModKey(modId) + L"\\Storage"; }

TMRT_API int Tmrt_GetIntValue(PCWSTR modId, PCWSTR name, int defaultValue) {
    return (int)tmh::RegDword(StorageKey(modId), name, (DWORD)defaultValue);
}

TMRT_API BOOL Tmrt_SetIntValue(PCWSTR modId, PCWSTR name, int value) {
    return RegSetKeyValueW(HKEY_CURRENT_USER, StorageKey(modId).c_str(), name, REG_DWORD, &value, sizeof(value)) == ERROR_SUCCESS;
}

TMRT_API size_t Tmrt_GetStringValue(PCWSTR modId, PCWSTR name, PWSTR buffer, size_t bufferChars) {
    DWORD size = (DWORD)(bufferChars * sizeof(wchar_t));
    if (!buffer || !bufferChars) return 0;
    if (RegGetValueW(HKEY_CURRENT_USER, StorageKey(modId).c_str(), name, RRF_RT_REG_SZ, nullptr, buffer, &size) != ERROR_SUCCESS) {
        buffer[0] = 0;
        return 0;
    }
    return wcslen(buffer);
}

TMRT_API BOOL Tmrt_SetStringValue(PCWSTR modId, PCWSTR name, PCWSTR value) {
    return RegSetKeyValueW(HKEY_CURRENT_USER, StorageKey(modId).c_str(), name, REG_SZ, value,
                           (DWORD)((wcslen(value) + 1) * sizeof(wchar_t))) == ERROR_SUCCESS;
}

TMRT_API size_t Tmrt_GetBinaryValue(PCWSTR modId, PCWSTR name, void* buffer, size_t bufferSize) {
    DWORD size = (DWORD)bufferSize;
    return RegGetValueW(HKEY_CURRENT_USER, StorageKey(modId).c_str(), name, RRF_RT_REG_BINARY, nullptr, buffer, &size) ==
                   ERROR_SUCCESS
               ? size
               : 0;
}

TMRT_API BOOL Tmrt_SetBinaryValue(PCWSTR modId, PCWSTR name, const void* buffer, size_t bufferSize) {
    return RegSetKeyValueW(HKEY_CURRENT_USER, StorageKey(modId).c_str(), name, REG_BINARY, buffer, (DWORD)bufferSize) ==
           ERROR_SUCCESS;
}

TMRT_API BOOL Tmrt_DeleteValue(PCWSTR modId, PCWSTR name) {
    return RegDeleteKeyValueW(HKEY_CURRENT_USER, StorageKey(modId).c_str(), name) == ERROR_SUCCESS;
}

TMRT_API size_t Tmrt_GetModStoragePath(PCWSTR modId, PWSTR buffer, size_t bufferChars) {
    std::wstring path = tmh::DataDir() + L"\\mods\\" + modId + L"\\storage";
    tmh::EnsureDir(path);
    if (path.size() + 1 > bufferChars) return 0;
    memcpy(buffer, path.c_str(), (path.size() + 1) * sizeof(wchar_t));
    return path.size();
}

TMRT_API BOOL Tmrt_SetFunctionHook(PCWSTR modId, void* target, void* hook, void** original) {
    Mod* mod = FindMod(modId);
    return mod && target && hook ? SetHook(mod, target, hook, original) : FALSE;
}

TMRT_API BOOL Tmrt_RemoveFunctionHook(PCWSTR modId, void* target) {
    Mod* mod = FindMod(modId);
    if (!mod) return FALSE;
    std::lock_guard lock(g_hookLock);
    for (auto* e : mod->hooks)
        if (e->target == target && !e->pendingRemove) return e->pendingRemove = true, TRUE;
    return FALSE;
}

TMRT_API void Tmrt_ApplyHookOperations(PCWSTR modId) {
    if (Mod* mod = FindMod(modId)) ApplyHooks(mod);
}

TMRT_API HANDLE Tmrt_FindFirstSymbol(PCWSTR modId, HMODULE module, const WH_FIND_SYMBOL_OPTIONS* options, WH_FIND_SYMBOL* findData) {
    auto syms = GetSymbols(modId, module, options ? options->symbolServer : nullptr);
    auto* s = new SymbolSearch{syms, (BYTE*)module, 0, options && options->noUndecoratedSymbols};
    if (!FillSymbol(s, findData)) return delete s, nullptr;
    return s;
}

TMRT_API BOOL Tmrt_FindNextSymbol(HANDLE search, WH_FIND_SYMBOL* findData) { return FillSymbol((SymbolSearch*)search, findData); }

TMRT_API void Tmrt_FindCloseSymbol(HANDLE search) { delete (SymbolSearch*)search; }

TMRT_API void* Tmrt_FindSymbol(PCWSTR modId, HMODULE module, PCWSTR name) {
    auto syms = GetSymbols(modId, module, nullptr);
    auto it = syms->byName.find(name);
    return it == syms->byName.end() ? nullptr : (BYTE*)module + it->second;
}

struct UrlContent {
    WH_URL_CONTENT c{};  // first member: the mod gets &c
    std::string body;
};

TMRT_API const WH_URL_CONTENT* Tmrt_GetUrlContent(PCWSTR modId, PCWSTR url, const WH_GET_URL_CONTENT_OPTIONS* options) {
    auto* u = new UrlContent;
    if (options && options->targetFilePath) {
        HANDLE h = CreateFileW(options->targetFilePath, GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, 0, nullptr);
        if (h == INVALID_HANDLE_VALUE) return delete u, nullptr;
        u->c.statusCode = HttpGet(url, [&](const char* d, DWORD n) {
            DWORD w;
            u->c.length += n;
            return WriteFile(h, d, n, &w, nullptr) && w == n;
        });
        CloseHandle(h);
    } else {
        u->c.statusCode = HttpGet(url, [&](const char* d, DWORD n) { return u->body.append(d, n), true; });
        u->c.data = u->body.c_str();
        u->c.length = u->body.size();
    }
    if (!u->c.statusCode) return delete u, nullptr;
    return &u->c;
}

TMRT_API void Tmrt_FreeUrlContent(const WH_URL_CONTENT* content) { delete reinterpret_cast<const UrlContent*>(content); }

TMRT_API void Tmrt_ReportError(PCWSTR modId, PCWSTR error) {
    if (Mod* mod = FindMod(modId)) {
        SetRecord(*mod, L"Failed", error);
        RtLog(modId, L"%s", error);
        WriteRtStatus();
    }
}

TMRT_API PCWSTR Tmrt_ModuleVersionString(HMODULE module) {
    static thread_local std::wstring s;
    wchar_t path[MAX_PATH * 2];
    GetModuleFileNameW(module, path, ARRAYSIZE(path));
    s = tmh::FileName(path) + L" " + FileVersion(module);
    return s.c_str();
}

BOOL WINAPI DllMain(HINSTANCE inst, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) {
        g_self = inst;
        DisableThreadLibraryCalls(inst);
        g_dir = tmh::ModuleDir(inst);
        g_exe = tmh::FileName(tmh::ExePath());
        // In ThemifyModHost.exe --self-host, the host calls Tmrt_RunSelfHosted itself.
        if (_wcsicmp(g_exe.c_str(), L"ThemifyModHost.exe") != 0) {
            // Created here so the host sees the runtime at once and never injects a second copy.
            g_rt.presence = CreateEventW(nullptr, TRUE, TRUE, (L"Local\\" + tmh::PresenceEventName(GetCurrentProcessId())).c_str());
            // Early (parent's APC): queue the init behind the loading APC; ntdll delivers it next, outside the loader lock.
            if (OnInitialThread() && QueueUserAPC(EarlyInitApc, GetCurrentThread(), 0)) return TRUE;
            HANDLE t = CreateThread(nullptr, 0, InjectedThread, nullptr, 0, nullptr);
            if (!t) return FALSE;
            CloseHandle(t);
        }
    }
    return TRUE;
}
