// ThemifyModHost.exe: injects themify_modrt.dll into processes targeted by
// enabled mods, supervises self-hosted mods in child processes, and writes
// <data>\mods\status.json.
//   ThemifyModHost.exe                 run (single instance per registry root)
//   ThemifyModHost.exe --exit          stop the running host and unload its mods
//   ThemifyModHost.exe --unload-all    emergency: also signal every runtime of this registry root directly
//   ThemifyModHost.exe --status        print status.json
//   ThemifyModHost.exe --self-host <id> -tool-mod <id>   (internal) child for a self-hosted mod
#include <windows.h>
#include <aclapi.h>
#include <sddl.h>
#include <tlhelp32.h>
#include <userenv.h>

#include <algorithm>
#include <cstdio>
#include <map>
#include <set>

#include "common.h"

namespace {

using namespace tmh;

std::wstring g_dir;  // folder of ThemifyModHost.exe
std::wstring g_modsDir;
std::vector<ModInfo> g_mods;
InjectPolicy g_policy;
DWORD g_session;
DWORD g_integrity;

void HostLog(const wchar_t* fmt, ...) {
    wchar_t buf[2048];
    va_list args;
    va_start(args, fmt);
    _vsnwprintf_s(buf, ARRAYSIZE(buf), _TRUNCATE, fmt, args);
    va_end(args);
    SYSTEMTIME st;
    GetLocalTime(&st);
    wchar_t line[2200];
    swprintf(line, ARRAYSIZE(line), L"%04d-%02d-%02d %02d:%02d:%02d.%03d %s\r\n", st.wYear, st.wMonth, st.wDay, st.wHour,
             st.wMinute, st.wSecond, st.wMilliseconds, buf);
    OutputDebugStringW(line);
    std::wstring dir = DataDir() + L"\\logs";
    EnsureDir(dir);
    HANDLE h = CreateFileW((dir + L"\\modhost.log").c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr,
                           OPEN_ALWAYS, 0, nullptr);
    if (h == INVALID_HANDLE_VALUE) return;
    std::string utf8 = WideToUtf8(line);
    DWORD w;
    WriteFile(h, utf8.data(), (DWORD)utf8.size(), &w, nullptr);
    CloseHandle(h);
}

// shortcut: module names are checked once when the process is first evaluated; a module
// loaded later is not detected. Upgrade: re-check before each injection.
const wchar_t* kAntiCheat[] = {L"easyanticheat", L"beclient", L"beservice", L"battleye", L"vgk", L"vgc.exe",
                               L"vanguard", L"faceit"};

// "antiCheat" | "incompatible" (MSYS2/Cygwin runtime loaded) | "".
std::wstring ModuleExclusion(DWORD pid, const std::wstring& exe) {
    auto antiCheat = [](const std::wstring& name) {
        std::wstring n = Lower(name);
        for (auto* t : kAntiCheat)
            if (n.find(t) != std::wstring::npos) return true;
        return false;
    };
    if (antiCheat(exe)) return L"antiCheat";
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE, pid);
    if (snap == INVALID_HANDLE_VALUE) return L"";
    MODULEENTRY32W me{sizeof(me)};
    std::wstring reason;
    for (BOOL ok = Module32FirstW(snap, &me); ok && reason.empty(); ok = Module32NextW(snap, &me)) {
        if (antiCheat(me.szModule)) reason = L"antiCheat";
        else if (!g_policy.incompatible && (!_wcsicmp(me.szModule, L"msys-2.0.dll") || !_wcsicmp(me.szModule, L"cygwin1.dll")))
            reason = L"incompatible";
    }
    CloseHandle(snap);
    return reason;
}

struct Proc {
    DWORD pid = 0;
    DWORD parent = 0;
    ULONGLONG created = 0;    // FILETIME: (pid, created) identifies the process instance
    ULONGLONG hookSince = 0;  // FILETIME from which its runtime's CreateProcess hook covers new children
    bool newSince = false;    // first seen after the initial full scan
    bool evaluated = false;   // the parent's hook decided at creation; later re-evaluations are the host's
    std::wstring exe, path;
    HANDLE handle = nullptr;  // held after injection, for the crash guard
    ULONGLONG injectedAt = 0;
    std::set<std::wstring> tried;   // mods this process was injected for
    std::set<std::wstring> loaded;  // mods the runtime reports as loaded
    std::set<std::wstring> matched;
    std::wstring skip;
    unsigned version = ~0u;
};

struct RtRecord {
    std::wstring state, error;
};

struct Child {
    HANDLE handle = nullptr;
    DWORD pid = 0;
    std::vector<ULONGLONG> exits;
    ULONGLONG nextStart = 0, stopDeadline = 0;
    bool stopping = false;
    std::wstring error;
};

std::map<DWORD, Proc> g_procs;
std::map<std::wstring, Child> g_children;
std::map<std::wstring, std::vector<ULONGLONG>> g_crashes;  // exe (lower) -> crash times
std::set<std::wstring> g_enabled;
std::vector<std::wstring> g_userExcluded;
std::map<std::pair<DWORD, ULONGLONG>, std::wstring> g_failed;  // injection failures, never retried
bool g_initialScanDone = false;
bool g_safeMode = false, g_gaming = false;
std::vector<std::pair<ULONGLONG, ULONGLONG>> g_gamingWindows;  // FILETIME spans with GamingMode on (end ~0 while on)
unsigned g_version = 0;
std::string g_lastStatus;

bool Built(const std::wstring& id) { return GetFileAttributesW((g_modsDir + L"\\" + id + L".dll").c_str()) != INVALID_FILE_ATTRIBUTES; }

ULONGLONG NowFileTime() {
    FILETIME ft;
    GetSystemTimeAsFileTime(&ft);
    return ((ULONGLONG)ft.dwHighDateTime << 32) | ft.dwLowDateTime;
}

void ReadConfig() {
    std::set<std::wstring> enabled;
    bool overridesChanged = false;
    for (auto& m : g_mods) {
        auto inc = m.userInclude, exc = m.userExclude;
        LoadOverrides(m);
        overridesChanged = overridesChanged || inc != m.userInclude || exc != m.userExclude;
        std::wstring key = RegRoot() + L"\\" + m.id;
        if (!ModEnabled(m.id)) continue;
        enabled.insert(m.id);
        if (!g_enabled.count(m.id) && !RegString(key, L"AutoDisabledReason").empty()) {
            RegDeleteKeyValueW(HKEY_CURRENT_USER, key.c_str(), L"AutoDisabledReason");  // user re-enabled
        }
    }
    std::vector<std::wstring> excluded = ReadUserExcluded();
    InjectPolicy policy = LoadPolicy();
    bool safe = SafeMode(), gaming = GamingMode();
    if (gaming != g_gaming) {
        if (gaming) g_gamingWindows.push_back({NowFileTime(), ~0ull});
        else if (!g_gamingWindows.empty()) g_gamingWindows.back().second = NowFileTime();
        HostLog(L"Gaming mode %s", gaming ? L"on: no injection into new processes" : L"off");
    }
    if (safe != g_safeMode) HostLog(L"Safe mode %s", safe ? L"on: all mods unloaded" : L"off");
    if (enabled != g_enabled || safe != g_safeMode || gaming != g_gaming || excluded != g_userExcluded || overridesChanged || !(policy == g_policy)) {
        g_policy = policy;
        g_safeMode = safe;
        g_gaming = gaming;
        for (auto& [pid, p] : g_procs)
            for (auto it = p.tried.begin(); it != p.tried.end();) it = enabled.count(*it) ? std::next(it) : p.tried.erase(it);
        for (auto it = g_children.begin(); it != g_children.end();) {
            // Re-enabling a self-hosted mod clears its restart history.
            it = (!enabled.count(it->first) && !it->second.handle) ? g_children.erase(it) : std::next(it);
        }
        g_enabled = std::move(enabled);
        g_userExcluded = std::move(excluded);
        g_version++;
    }
}

std::map<std::wstring, RtRecord> ReadRt(DWORD pid) {
    std::map<std::wstring, RtRecord> out;
    std::string text;
    if (!ReadFileBytes(RtStatusPath(pid), text)) return out;
    std::wstring all = Utf8ToWide(text);
    size_t pos = 0;
    while (pos < all.size()) {
        size_t eol = all.find(L'\n', pos);
        if (eol == std::wstring::npos) eol = all.size();
        std::wstring line = all.substr(pos, eol - pos);
        size_t t1 = line.find(L'\t'), t2 = line.find(L'\t', t1 + 1);
        if (t1 != std::wstring::npos && t2 != std::wstring::npos)
            out[line.substr(0, t1)] = {line.substr(t1 + 1, t2 - t1 - 1), line.substr(t2 + 1)};
        pos = eol + 1;
    }
    return out;
}

// Prefix of the process's "Local\" named objects: an AppContainer's resolve under
// \Sessions\N\AppContainerNamedObjects\<sid>, which GetAppContainerNamedObjectPath names.
std::wstring ObjectPrefix(DWORD pid) {
    std::wstring prefix = L"Local\\";
    HANDLE h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid), token;
    if (h && OpenProcessToken(h, TOKEN_QUERY, &token)) {
        DWORD ac = 0, size;
        wchar_t path[MAX_PATH];
        ULONG len = 0;
        if (GetTokenInformation(token, TokenIsAppContainer, &ac, sizeof(ac), &size) && ac &&
            SUCCEEDED(GetAppContainerNamedObjectPath(token, nullptr, ARRAYSIZE(path), path, &len)))
            prefix = std::wstring(path) + L"\\";
        CloseHandle(token);
    }
    if (h) CloseHandle(h);
    return prefix;
}

bool RuntimePresent(DWORD pid) {
    HANDLE e = OpenEventW(SYNCHRONIZE, FALSE, (ObjectPrefix(pid) + PresenceEventName(pid)).c_str());
    if (e) CloseHandle(e);
    return e != nullptr;
}

// Waits up to `ms` for the runtimes in `pids` to leave.
void WaitRuntimesGone(const std::vector<DWORD>& pids, DWORD ms) {
    ULONGLONG deadline = GetTickCount64() + ms;
    for (DWORD pid : pids)
        while (RuntimePresent(pid) && GetTickCount64() < deadline) Sleep(100);
}

// Grants ALL APPLICATION PACKAGES and ALL RESTRICTED APPLICATION PACKAGES `mask` on one of
// Themify's own files, folders or keys (inherited by children). `writable` also gives it a low
// mandatory label: AppContainers run at low integrity and cannot write up to medium.
bool GrantAppContainers(const std::wstring& name, SE_OBJECT_TYPE type, DWORD mask, bool writable) {
    static std::set<std::wstring> done;
    if (done.count(name)) return true;
    PACL dacl = nullptr, newDacl = nullptr;
    PSECURITY_DESCRIPTOR sd = nullptr;
    DWORD err = GetNamedSecurityInfoW(name.c_str(), type, DACL_SECURITY_INFORMATION, nullptr, nullptr, &dacl, nullptr, &sd);
    PSID sids[2] = {};
    EXPLICIT_ACCESSW ea[2] = {};
    const wchar_t* sidText[2] = {L"S-1-15-2-1", L"S-1-15-2-2"};
    for (int i = 0; i < 2 && !err; i++) {
        if (!ConvertStringSidToSidW(sidText[i], &sids[i])) err = GetLastError();
        ea[i].grfAccessPermissions = mask;
        ea[i].grfAccessMode = GRANT_ACCESS;
        ea[i].grfInheritance = type == SE_REGISTRY_KEY || GetFileAttributesW(name.c_str()) & FILE_ATTRIBUTE_DIRECTORY
                                   ? SUB_CONTAINERS_AND_OBJECTS_INHERIT
                                   : NO_INHERITANCE;
        ea[i].Trustee.TrusteeForm = TRUSTEE_IS_SID;
        ea[i].Trustee.TrusteeType = TRUSTEE_IS_WELL_KNOWN_GROUP;
        ea[i].Trustee.ptstrName = (LPWSTR)sids[i];
    }
    if (!err) err = SetEntriesInAclW(2, ea, dacl, &newDacl);
    if (!err) err = SetNamedSecurityInfoW((LPWSTR)name.c_str(), type, DACL_SECURITY_INFORMATION, nullptr, nullptr, newDacl, nullptr);
    if (!err && writable) {
        PSECURITY_DESCRIPTOR label = nullptr;
        PACL sacl = nullptr;
        BOOL present, defaulted;
        if (ConvertStringSecurityDescriptorToSecurityDescriptorW(L"S:(ML;OICI;NW;;;LW)", SDDL_REVISION_1, &label, nullptr) &&
            GetSecurityDescriptorSacl(label, &present, &sacl, &defaulted))
            err = SetNamedSecurityInfoW((LPWSTR)name.c_str(), type, LABEL_SECURITY_INFORMATION, nullptr, nullptr, nullptr, sacl);
        else
            err = GetLastError();
        LocalFree(label);
    }
    for (PSID sid : sids) LocalFree(sid);
    LocalFree(newDacl);
    LocalFree(sd);
    if (err) HostLog(L"Granting AppContainer access to %s failed, error %lu", name.c_str(), err);
    else done.insert(name);
    return !err;
}

// Makes the runtime, the mods and their settings/storage/status usable from an AppContainer
// process (ShellExperienceHost, SearchHost). Touches only Themify's own files and keys.
bool PrepareAppContainer(const std::set<std::wstring>& ids) {
    const DWORD rx = FILE_GENERIC_READ | FILE_GENERIC_EXECUTE, rw = rx | FILE_GENERIC_WRITE | DELETE;
    std::wstring data = DataDir();
    for (auto* d : {L"\\logs\\mods", L"\\mods\\rt", L"\\symbols"}) EnsureDir(data + d);
    bool ok = GrantAppContainers(g_dir + L"\\themify_modrt.dll", SE_FILE_OBJECT, rx, false) &&
              GrantAppContainers(g_modsDir, SE_FILE_OBJECT, rx, false) &&
              GrantAppContainers(data + L"\\symbols", SE_FILE_OBJECT, rx, false) &&  // read-only: no cache poisoning
              GrantAppContainers(data + L"\\logs\\mods", SE_FILE_OBJECT, rw, true) &&
              GrantAppContainers(data + L"\\mods\\rt", SE_FILE_OBJECT, rw, true) &&
              GrantAppContainers(L"CURRENT_USER\\" + RegRoot(), SE_REGISTRY_KEY, KEY_READ, false);
    for (auto& id : ids) {
        std::wstring storage = RegRoot() + L"\\" + id + L"\\Storage", dir = data + L"\\mods\\" + id + L"\\storage";
        HKEY key;
        if (RegCreateKeyExW(HKEY_CURRENT_USER, storage.c_str(), 0, nullptr, 0, KEY_READ, nullptr, &key, nullptr) == ERROR_SUCCESS)
            RegCloseKey(key);
        EnsureDir(dir);
        ok = ok && GrantAppContainers(L"CURRENT_USER\\" + storage, SE_REGISTRY_KEY, KEY_READ | KEY_WRITE, true) &&
             GrantAppContainers(dir, SE_FILE_OBJECT, rw, true);
    }
    return ok;
}

void SignalUnload(DWORD pid) {
    if (HANDLE e = OpenEventW(EVENT_MODIFY_STATE, FALSE, (ObjectPrefix(pid) + UnloadEventName(pid)).c_str())) {
        SetEvent(e);
        CloseHandle(e);
    }
}

// Returns "" if the process may be injected, else the skip reason. `byParent`: the process was
// created by a process whose runtime's CreateProcess hook already handled it (injected or declined).
std::wstring Eligibility(Proc& p, bool* byParent) {
    *byParent = false;
    if (AnyMatches(g_userExcluded, p.exe, p.path)) return L"userExcluded";
    DWORD session = 0;
    if (!ProcessIdToSessionId(p.pid, &session) || session != g_session) return L"otherSession";
    HANDLE h = OpenProcess(PROCESS_QUERY_INFORMATION, FALSE, p.pid);
    if (!h) return L"accessDenied";
    bool appContainer = false;
    std::wstring reason = ProcessHandleExclusion(h, g_integrity, &appContainer);
    CloseHandle(h);
    if (!reason.empty()) return reason;
    // The hook leaves AppContainer children to the host, which grants them access first.
    bool createdWhileGaming = std::any_of(g_gamingWindows.begin(), g_gamingWindows.end(),
                                          [&](auto& w) { return p.created >= w.first && p.created <= w.second; });
    if (!appContainer && p.newSince && !p.evaluated && !createdWhileGaming) {
        auto par = g_procs.find(p.parent);
        if (par != g_procs.end() && !par->second.tried.empty() && par->second.hookSince &&
            par->second.created <= p.created && p.created > par->second.hookSince) {
            *byParent = true;
            return L"";
        }
    }
    if (appContainer && !PrepareAppContainer(p.matched)) return L"appContainerAccess";
    return ModuleExclusion(p.pid, p.exe);
}

// The runtime installs its hook shortly after injection; children created in this window are left to the scan.
const ULONGLONG kHookMargin = 2 * 10000000ull;

bool Inject(Proc& p) {
    std::wstring dll = g_dir + L"\\themify_modrt.dll";
    HANDLE h = OpenProcess(PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION | PROCESS_VM_OPERATION | PROCESS_VM_WRITE |
                               PROCESS_VM_READ | SYNCHRONIZE,
                           FALSE, p.pid);
    if (!h) return false;
    size_t bytes = (dll.size() + 1) * sizeof(wchar_t);
    void* remote = VirtualAllocEx(h, nullptr, bytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    DWORD code = 0;
    if (remote && WriteProcessMemory(h, remote, dll.c_str(), bytes, nullptr)) {
        // kernel32 is mapped at the same address in every process of this boot session.
        auto loadLibrary = (LPTHREAD_START_ROUTINE)GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "LoadLibraryW");
        if (HANDLE t = CreateRemoteThread(h, nullptr, 0, loadLibrary, remote, 0, nullptr)) {
            if (WaitForSingleObject(t, 10000) == WAIT_OBJECT_0) GetExitCodeThread(t, &code);
            else code = 1;  // still loading; don't free the path under it
            CloseHandle(t);
        }
    }
    if (remote && code != 1) VirtualFreeEx(h, remote, 0, MEM_RELEASE);
    if (!code) {
        CloseHandle(h);
        return false;
    }
    if (p.handle) CloseHandle(p.handle);
    p.handle = h;
    p.injectedAt = GetTickCount64();
    p.hookSince = NowFileTime() + kHookMargin;
    return true;
}

void AutoDisable(const std::set<std::wstring>& ids, const std::wstring& exe) {
    std::wstring reason = L"Auto-disabled after repeated crashes of " + exe;
    for (auto& id : ids) {
        std::wstring key = RegRoot() + L"\\" + id;
        DWORD zero = 0;
        RegSetKeyValueW(HKEY_CURRENT_USER, key.c_str(), L"AutoDisabledReason", REG_SZ, reason.c_str(),
                        (DWORD)((reason.size() + 1) * sizeof(wchar_t)));
        RegSetKeyValueW(HKEY_CURRENT_USER, key.c_str(), L"Enabled", REG_DWORD, &zero, sizeof(zero));
        HostLog(L"%s: %s", id.c_str(), reason.c_str());
    }
}

void OnProcessGone(Proc& p) {
    if (!p.handle) return;
    DWORD code = 0;
    GetExitCodeProcess(p.handle, &code);
    CloseHandle(p.handle);
    DeleteFileW(RtStatusPath(p.pid).c_str());
    ULONGLONG now = GetTickCount64();
    // NTSTATUS error; not Ctrl+C, and not 0xFFFFFFFF (TerminateProcess(-1): Task Manager, Stop-Process).
    bool abnormal = (code & 0xC0000000) == 0xC0000000 && code != 0xC000013A && code != 0xFFFFFFFF;
    if (!abnormal || now - p.injectedAt > 120000) return;
    HostLog(L"%s (pid %lu) crashed 0x%08lX within %llu ms of injection", p.exe.c_str(), p.pid, code, now - p.injectedAt);
    auto& times = g_crashes[Lower(p.exe)];
    std::erase_if(times, [&](ULONGLONG t) { return now - t > 300000; });
    times.push_back(now);
    if (times.size() >= 2) {
        std::set<std::wstring> ids = p.loaded;
        ids.insert(p.tried.begin(), p.tried.end());
        AutoDisable(ids, p.exe);
        times.clear();
    }
}

ULONGLONG CreationTime(HANDLE h) {
    FILETIME c, e, k, u;
    return GetProcessTimes(h, &c, &e, &k, &u) ? ((ULONGLONG)c.dwHighDateTime << 32) | c.dwLowDateTime : 0;
}

void ScanProcesses() {
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snap == INVALID_HANDLE_VALUE) return;
    std::map<DWORD, std::pair<std::wstring, DWORD>> live;  // pid -> exe, parent pid
    PROCESSENTRY32W pe{sizeof(pe)};
    for (BOOL ok = Process32FirstW(snap, &pe); ok; ok = Process32NextW(snap, &pe))
        live[pe.th32ProcessID] = {pe.szExeFile, pe.th32ParentProcessID};
    CloseHandle(snap);

    for (auto it = g_procs.begin(); it != g_procs.end();) {
        bool gone = !live.count(it->first) || (it->second.handle && WaitForSingleObject(it->second.handle, 0) == WAIT_OBJECT_0);
        if (!gone && !it->second.handle) {  // pid reused by a new process
            HANDLE h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, it->first);
            gone = h && CreationTime(h) != it->second.created;
            if (h) CloseHandle(h);
        }
        if (gone) {
            OnProcessGone(it->second);
            g_failed.erase({it->first, it->second.created});
            it = g_procs.erase(it);
        } else {
            ++it;
        }
    }

    DWORD self = GetCurrentProcessId();
    for (auto& [pid, info] : live) {
        if (pid <= 4 || pid == self || g_procs.count(pid)) continue;
        Proc p;
        p.pid = pid;
        p.exe = info.first;
        p.parent = info.second;
        p.newSince = g_initialScanDone;
        if (HANDLE h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid)) {
            wchar_t path[MAX_PATH * 2];
            DWORD n = ARRAYSIZE(path);
            if (QueryFullProcessImageNameW(h, 0, path, &n)) p.path.assign(path, n);
            p.created = CreationTime(h);
            CloseHandle(h);
        }
        g_procs[pid] = std::move(p);
    }
    g_initialScanDone = true;

    for (auto& [pid, p] : g_procs) {
        if (p.version == g_version) continue;
        p.version = g_version;
        p.matched.clear();
        p.skip.clear();
        if (IsThemifyProcess(p.exe, p.path, g_dir)) continue;
        std::set<std::wstring> excluded;
        std::wstring excludedBy;
        for (auto& m : g_mods) {
            if (!g_enabled.count(m.id) || m.selfHosted || !Built(m.id)) continue;
            std::wstring why = ModTargetReason(m, p.exe, p.path, g_policy);
            if (why.empty()) p.matched.insert(m.id);
            else if (why != L"noMatch") excluded.insert(m.id), excludedBy = why;
        }
        // A mod that no longer targets the process (e.g. a new Exclude override) is unloaded by the
        // runtime; forget it so a later match injects again.
        std::erase_if(p.tried, [&](const std::wstring& id) { return !p.matched.count(id); });
        if (p.matched.empty() && !excluded.empty()) {  // reported in status.json "skipped"
            p.matched = std::move(excluded);
            p.skip = excludedBy;
            continue;
        }
        // Zero footprint: nothing is injected unless an enabled mod targets the process.
        if (p.matched.empty() || std::includes(p.tried.begin(), p.tried.end(), p.matched.begin(), p.matched.end())) continue;
        if (RuntimePresent(pid)) {  // the runtime loads newly enabled mods by itself
            if (p.tried.empty() && !p.hookSince) p.hookSince = p.created + kHookMargin;  // injected at creation by its parent
            p.tried.insert(p.matched.begin(), p.matched.end());
            continue;
        }
        if (auto f = g_failed.find({pid, p.created}); f != g_failed.end()) {
            p.skip = f->second;  // this process instance already failed: never retried
            continue;
        }
        if (g_gaming) {
            p.skip = L"gamingMode";
            continue;
        }
        bool byParent = false;
        p.skip = Eligibility(p, &byParent);
        p.evaluated = true;
        if (!p.skip.empty()) continue;
        if (byParent) {
            p.tried.insert(p.matched.begin(), p.matched.end());
            continue;
        }
        if (Inject(p)) {
            p.tried.insert(p.matched.begin(), p.matched.end());
            HostLog(L"Injected into %s (pid %lu)", p.exe.c_str(), pid);
        } else {
            p.skip = Lower(p.path).find(L"\\windowsapps\\") != std::wstring::npos ? L"windowsApps" : L"injectFailed";
            g_failed[{pid, p.created}] = p.skip;
            HostLog(L"Injection into %s (pid %lu) failed: %s (not retried for this process)", p.exe.c_str(), pid, p.skip.c_str());
        }
    }
}

void SuperviseChildren() {
    ULONGLONG now = GetTickCount64();
    for (auto& m : g_mods) {
        if (!m.selfHosted) continue;
        bool want = g_enabled.count(m.id) && Built(m.id);
        Child& c = g_children[m.id];
        if (c.handle && WaitForSingleObject(c.handle, 0) == WAIT_OBJECT_0) {
            DWORD code = 0;
            GetExitCodeProcess(c.handle, &code);
            CloseHandle(c.handle);
            c.handle = nullptr;
            DeleteFileW(RtStatusPath(c.pid).c_str());
            if (!c.stopping) {
                std::erase_if(c.exits, [&](ULONGLONG t) { return now - t > 300000; });
                c.exits.push_back(now);
                HostLog(L"%s: self-host process exited with 0x%08lX", m.id.c_str(), code);
                if (c.exits.size() > 3) {
                    wchar_t err[160];
                    swprintf(err, ARRAYSIZE(err), L"Self-hosted process exited %zu times in 5 minutes (last exit code 0x%08lX)",
                             c.exits.size(), code);
                    c.error = err;
                } else {
                    c.nextStart = now + (1000ull << c.exits.size());  // 2 s, 4 s, 8 s
                }
            }
            c.stopping = false;
        }
        if (want && !c.handle && c.error.empty() && now >= c.nextStart) {
            std::wstring cmd = L"\"" + ExePath() + L"\" --self-host " + m.id + L" -tool-mod " + m.id;
            STARTUPINFOW si{sizeof(si)};
            PROCESS_INFORMATION pi;
            if (CreateProcessW(nullptr, cmd.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &si, &pi)) {
                CloseHandle(pi.hThread);
                c.handle = pi.hProcess;
                c.pid = pi.dwProcessId;
                HostLog(L"%s: started self-host process %lu", m.id.c_str(), c.pid);
            } else {
                c.error = L"CreateProcess failed, error " + std::to_wstring(GetLastError());
            }
        } else if (!want && c.handle) {
            if (!c.stopping) {
                c.stopping = true;
                c.stopDeadline = now + 5000;
                SignalUnload(c.pid);
            } else if (now > c.stopDeadline) {
                TerminateProcess(c.handle, 1);
            }
        }
    }
}

void WriteStatus() {
    std::string json = "{";
    bool first = true;
    for (auto& m : g_mods) {
        std::wstring status, error;
        std::vector<DWORD> pids;
        std::map<std::wstring, int> skipped;
        std::wstring reason = RegString(RegRoot() + L"\\" + m.id, L"AutoDisabledReason");
        if (!Built(m.id)) {
            status = L"NotBuilt";
        } else if (g_safeMode) {
            status = L"SafeMode";
        } else if (!g_enabled.count(m.id)) {
            status = reason.empty() ? L"Disabled" : L"Failed";
            error = reason;
        } else if (m.selfHosted) {
            Child& c = g_children[m.id];
            auto rt = c.handle ? ReadRt(c.pid) : std::map<std::wstring, RtRecord>{};
            if (!c.error.empty()) status = L"Failed", error = c.error;
            else if (rt.count(m.id) && rt[m.id].state != L"InitFalse") {
                status = rt[m.id].state, error = rt[m.id].error, pids.push_back(c.pid);
            } else status = L"Enabled";
        } else {
            std::wstring failError, initError;
            for (auto& [pid, p] : g_procs) {
                if (!p.skip.empty() && p.matched.count(m.id)) skipped[p.skip]++;
                if (!p.tried.count(m.id)) continue;
                auto rt = ReadRt(pid);
                p.loaded.clear();
                for (auto& [id, r] : rt)
                    if (r.state == L"Running" || r.state == L"Failed") p.loaded.insert(id);
                auto it = rt.find(m.id);
                if (it == rt.end()) continue;
                if (it->second.state == L"Running") pids.push_back(pid);
                else if (it->second.state == L"Failed") {
                    if (failError.empty()) failError = it->second.error;
                    if (p.loaded.count(m.id)) pids.push_back(pid);
                } else if (initError.empty()) initError = it->second.error;
            }
            if (!failError.empty()) status = L"Failed", error = failError;
            else if (!pids.empty()) status = L"Running";
            else status = L"Enabled", error = initError;
        }
        json += first ? "\n  " : ",\n  ";
        first = false;
        json += JsonEscape(m.id) + ": {\"status\": " + JsonEscape(status) +
                ", \"error\": " + (error.empty() ? std::string("null") : JsonEscape(error)) + ", \"processes\": [";
        for (size_t i = 0; i < pids.size(); i++) json += (i ? ", " : "") + std::to_string(pids[i]);
        json += "], \"skipped\": {";
        bool f2 = true;
        for (auto& [r, n] : skipped) json += (f2 ? "" : ", ") + JsonEscape(r) + ": " + std::to_string(n), f2 = false;
        json += "}}";
    }
    json += "\n}\n";
    if (json == g_lastStatus) return;
    std::wstring dir = DataDir() + L"\\mods";
    EnsureDir(dir);
    if (WriteFileAtomic(dir + L"\\status.json", json)) g_lastStatus = json;
}

int RunHost() {
    std::wstring suffix = NameSuffix();
    HANDLE mutex = CreateMutexW(nullptr, TRUE, (L"Local\\Themify.ModHost" + suffix).c_str());
    if (!mutex || GetLastError() == ERROR_ALREADY_EXISTS) return 2;
    HANDLE exitEvent = CreateEventW(nullptr, TRUE, FALSE, (L"Local\\Themify.ModHost.Exit" + suffix).c_str());
    HANDLE regEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    HKEY root = nullptr;
    RegCreateKeyExW(HKEY_CURRENT_USER, RegRoot().c_str(), 0, nullptr, 0, KEY_NOTIFY | KEY_READ, nullptr, &root, nullptr);
    ProcessIdToSessionId(GetCurrentProcessId(), &g_session);
    bool ac;
    g_integrity = TokenIntegrity(GetCurrentProcess(), &ac);
    g_mods = LoadMods(g_modsDir);
    HostLog(L"Host started (%zu mods, root %s)", g_mods.size(), RegRoot().c_str());

    // shortcut: polls the process list every second instead of a kernel/WMI
    // process-creation notification; upgrade if 1 s injection latency matters.
    for (;;) {
        RegNotifyChangeKeyValue(root, TRUE, REG_NOTIFY_CHANGE_NAME | REG_NOTIFY_CHANGE_LAST_SET, regEvent, TRUE);
        ReadConfig();
        ScanProcesses();
        SuperviseChildren();
        WriteStatus();
        HANDLE handles[] = {exitEvent, regEvent};
        if (WaitForMultipleObjects(2, handles, FALSE, 1000) == WAIT_OBJECT_0) break;
    }

    HostLog(L"Host exiting: unloading mods");
    std::vector<DWORD> signaled;
    for (auto& [id, c] : g_children)
        if (c.handle) SignalUnload(c.pid);
    for (auto& [pid, p] : g_procs)
        if (!p.tried.empty()) SignalUnload(pid), signaled.push_back(pid);
    for (auto& [id, c] : g_children)
        if (c.handle && WaitForSingleObject(c.handle, 5000) != WAIT_OBJECT_0) TerminateProcess(c.handle, 1);
    WaitRuntimesGone(signaled, 5000);
    // Final status: nothing runs any more.
    for (auto& [pid, p] : g_procs)
        if (p.handle) CloseHandle(p.handle);
    g_procs.clear();
    g_children.clear();
    WriteStatus();
    ReleaseMutex(mutex);
    return 0;
}

void PrintOut(const std::string& text) {
    HANDLE out = GetStdHandle(STD_OUTPUT_HANDLE);
    if (!out || out == INVALID_HANDLE_VALUE) {
        AttachConsole(ATTACH_PARENT_PROCESS);
        out = CreateFileW(L"CONOUT$", GENERIC_WRITE, FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, 0, nullptr);
    }
    DWORD w;
    WriteFile(out, text.data(), (DWORD)text.size(), &w, nullptr);
}

int StopHost(bool unloadAll) {
    std::wstring suffix = NameSuffix();
    if (HANDLE e = OpenEventW(EVENT_MODIFY_STATE, FALSE, (L"Local\\Themify.ModHost.Exit" + suffix).c_str())) {
        SetEvent(e);
        CloseHandle(e);
    }
    if (HANDLE m = OpenMutexW(SYNCHRONIZE, FALSE, (L"Local\\Themify.ModHost" + suffix).c_str())) {
        if (WaitForSingleObject(m, 10000) != WAIT_TIMEOUT) ReleaseMutex(m);
        CloseHandle(m);
    }
    if (!unloadAll) return 0;
    // Runtimes the host no longer tracked (e.g. after a host crash), of this registry root only.
    std::vector<DWORD> signaled;
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    PROCESSENTRY32W pe{sizeof(pe)};
    for (BOOL ok = Process32FirstW(snap, &pe); ok; ok = Process32NextW(snap, &pe))
        if (RuntimePresent(pe.th32ProcessID)) SignalUnload(pe.th32ProcessID), signaled.push_back(pe.th32ProcessID);
    CloseHandle(snap);
    if (signaled.empty()) return 0;
    WaitRuntimesGone(signaled, 5000);
    g_mods = LoadMods(g_modsDir);
    ReadConfig();
    WriteStatus();
    return 0;
}

}  // namespace

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int) {
    int argc;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    g_dir = ModuleDir(nullptr);
    g_modsDir = g_dir + L"\\mods";
    std::wstring cmd = argc > 1 ? argv[1] : L"";
    if (cmd == L"--self-host" && argc > 2) {
        HMODULE rt = LoadLibraryW((g_dir + L"\\themify_modrt.dll").c_str());
        auto run = rt ? (DWORD(*)(PCWSTR))(void*)GetProcAddress(rt, "Tmrt_RunSelfHosted") : nullptr;
        return run ? (int)run(argv[2]) : 3;
    }
    if (cmd == L"--check" && argc > 2) {  // built-in exclusion for an image path, as a mod with "@include *" sees it
        std::wstring path = argv[2], exe = FileName(path);
        g_policy = LoadPolicy();
        std::wstring why = IsThemifyProcess(exe, path, g_dir) ? L"themify" : BuiltinExclusion(exe, path, g_policy);
        PrintOut(WideToUtf8((why.empty() ? L"inject" : why) + L"\n"));
        return 0;
    }
    if (cmd == L"--exit") return StopHost(false);
    if (cmd == L"--unload-all") return StopHost(true);
    if (cmd == L"--status") {
        std::string text;
        if (!ReadFileBytes(DataDir() + L"\\mods\\status.json", text)) text = "{}\n";
        PrintOut(text);
        return 0;
    }
    return RunHost();
}
