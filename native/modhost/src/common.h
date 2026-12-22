// Shared by ThemifyModHost.exe and themify_modrt.dll: paths, registry root,
// a tiny JSON reader (for files our own build writes), mod metadata, matching.
#pragma once

#include <windows.h>
#include <shlobj.h>

#include <cwctype>
#include <functional>
#include <string>
#include <string_view>
#include <vector>

namespace tmh {

inline std::wstring Env(const wchar_t* name) {
    wchar_t buf[1024];
    DWORD n = GetEnvironmentVariableW(name, buf, ARRAYSIZE(buf));
    return (n && n < ARRAYSIZE(buf)) ? std::wstring(buf, n) : std::wstring();
}

// HKCU subkey that holds <id>\{Enabled,Settings,Storage}. Tests point it elsewhere.
inline std::wstring RegRoot() {
    std::wstring r = Env(L"THEMIFY_MODS_REGROOT");
    return r.empty() ? L"Software\\Themify\\Mods" : r;
}

// %LOCALAPPDATA%\Themify, or THEMIFY_DATA_DIR for tests.
inline std::wstring DataDir() {
    std::wstring d = Env(L"THEMIFY_DATA_DIR");
    if (!d.empty()) return d;
    return Env(L"LOCALAPPDATA") + L"\\Themify";
}

inline void EnsureDir(const std::wstring& dir) { SHCreateDirectoryExW(nullptr, dir.c_str(), nullptr); }

inline std::wstring ModuleDir(HMODULE module) {
    wchar_t buf[MAX_PATH * 2];
    DWORD n = GetModuleFileNameW(module, buf, ARRAYSIZE(buf));
    std::wstring p(buf, n);
    return p.substr(0, p.find_last_of(L'\\'));
}

inline std::wstring Lower(std::wstring_view s) {
    std::wstring r(s);
    for (auto& c : r) c = (wchar_t)towlower(c);
    return r;
}

inline std::wstring FileName(std::wstring_view path) {
    size_t p = path.find_last_of(L"\\/");
    return std::wstring(p == std::wstring_view::npos ? path : path.substr(p + 1));
}

// Case-insensitive '*' / '?' wildcard match.
inline bool WildMatch(std::wstring_view pat, std::wstring_view s) {
    size_t p = 0, i = 0, star = std::wstring_view::npos, mark = 0;
    while (i < s.size()) {
        if (p < pat.size() && (pat[p] == L'?' || towlower(pat[p]) == towlower(s[i]))) {
            p++, i++;
        } else if (p < pat.size() && pat[p] == L'*') {
            star = p++, mark = i;
        } else if (star != std::wstring_view::npos) {
            p = star + 1, i = ++mark;
        } else {
            return false;
        }
    }
    while (p < pat.size() && pat[p] == L'*') p++;
    return p == pat.size();
}

inline std::wstring ExpandEnv(const std::wstring& s) {
    if (s.find(L'%') == std::wstring::npos) return s;
    wchar_t buf[2048];
    DWORD n = ExpandEnvironmentStringsW(s.c_str(), buf, ARRAYSIZE(buf));
    return (n && n <= ARRAYSIZE(buf)) ? std::wstring(buf) : s;
}

// Windhawk matching: env vars expanded, case-insensitive, '*' crosses backslashes; patterns with a
// backslash match the full image path, others the file name.
inline bool PatternMatches(const std::wstring& pattern, std::wstring_view exe, std::wstring_view path) {
    std::wstring pat = ExpandEnv(pattern);
    return WildMatch(pat, pat.find(L'\\') != std::wstring::npos ? path : exe);
}

inline bool AnyMatches(const std::vector<std::wstring>& pats, std::wstring_view exe, std::wstring_view path) {
    for (auto& p : pats)
        if (PatternMatches(p, exe, path)) return true;
    return false;
}

inline std::wstring Utf8ToWide(std::string_view s) {
    if (s.empty()) return {};
    int n = MultiByteToWideChar(CP_UTF8, 0, s.data(), (int)s.size(), nullptr, 0);
    std::wstring w(n, L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.data(), (int)s.size(), w.data(), n);
    return w;
}

inline std::string WideToUtf8(std::wstring_view w) {
    if (w.empty()) return {};
    int n = WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), nullptr, 0, nullptr, nullptr);
    std::string s(n, '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.data(), (int)w.size(), s.data(), n, nullptr, nullptr);
    return s;
}

inline bool ReadFileBytes(const std::wstring& path, std::string& out) {
    HANDLE h = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                           OPEN_EXISTING, 0, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    LARGE_INTEGER size{};
    GetFileSizeEx(h, &size);
    out.resize((size_t)size.QuadPart);
    DWORD read = 0;
    bool ok = ReadFile(h, out.data(), (DWORD)out.size(), &read, nullptr) && read == out.size();
    CloseHandle(h);
    return ok;
}

// Write to a temp file, then replace: readers never see a partial file.
inline bool WriteFileAtomic(const std::wstring& path, std::string_view data) {
    std::wstring tmp = path + L".tmp" + std::to_wstring(GetCurrentProcessId());
    HANDLE h = CreateFileW(tmp.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, 0, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    DWORD written = 0;
    bool ok = WriteFile(h, data.data(), (DWORD)data.size(), &written, nullptr) && written == data.size();
    FlushFileBuffers(h);
    CloseHandle(h);
    if (ok) ok = MoveFileExW(tmp.c_str(), path.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH);
    if (!ok) DeleteFileW(tmp.c_str());
    return ok;
}

inline std::string JsonEscape(std::wstring_view w) {
    std::string out = "\"";
    for (char c : WideToUtf8(w)) {
        switch (c) {
            case '"': out += "\\\""; break;
            case '\\': out += "\\\\"; break;
            case '\n': out += "\\n"; break;
            case '\r': out += "\\r"; break;
            case '\t': out += "\\t"; break;
            default:
                if ((unsigned char)c < 0x20) {
                    char b[8];
                    wsprintfA(b, "\\u%04x", c);
                    out += b;
                } else {
                    out += c;
                }
        }
    }
    return out + "\"";
}

struct Json {
    enum Type { Null, Bool, Num, Str, Arr, Obj } type = Null;
    long long num = 0;
    std::wstring str;
    std::vector<Json> arr;
    std::vector<std::pair<std::wstring, Json>> obj;

    const Json* get(std::wstring_view key) const {
        for (auto& [k, v] : obj)
            if (k == key) return &v;
        return nullptr;
    }
};

class JsonReader {
   public:
    explicit JsonReader(std::string_view s) : s_(s) {
        if (s_.substr(0, 3) == "\xEF\xBB\xBF") i_ = 3;
    }
    bool parse(Json& out) { return value(out) && (ws(), i_ == s_.size()); }

   private:
    void ws() {
        while (i_ < s_.size() && (s_[i_] == ' ' || s_[i_] == '\t' || s_[i_] == '\r' || s_[i_] == '\n')) i_++;
    }
    bool lit(std::string_view l) {
        if (s_.substr(i_, l.size()) != l) return false;
        i_ += l.size();
        return true;
    }
    bool string(std::wstring& out) {
        if (i_ >= s_.size() || s_[i_] != '"') return false;
        std::string buf;
        for (i_++; i_ < s_.size() && s_[i_] != '"'; i_++) {
            char c = s_[i_];
            if (c != '\\') {
                buf += c;
                continue;
            }
            if (++i_ >= s_.size()) return false;
            switch (s_[i_]) {
                case 'n': buf += '\n'; break;
                case 'r': buf += '\r'; break;
                case 't': buf += '\t'; break;
                case 'b': buf += '\b'; break;
                case 'f': buf += '\f'; break;
                case 'u': {
                    if (i_ + 4 >= s_.size()) return false;
                    unsigned cp = strtoul(std::string(s_.substr(i_ + 1, 4)).c_str(), nullptr, 16);
                    i_ += 4;
                    out += Utf8ToWide(buf);
                    buf.clear();
                    out += (wchar_t)cp;  // surrogate pairs arrive as two \u escapes
                    break;
                }
                default: buf += s_[i_];
            }
        }
        if (i_ >= s_.size()) return false;
        i_++;
        out += Utf8ToWide(buf);
        return true;
    }
    bool value(Json& v) {
        ws();
        if (i_ >= s_.size()) return false;
        char c = s_[i_];
        if (c == '"') return v.type = Json::Str, string(v.str);
        if (c == '{') {
            v.type = Json::Obj;
            i_++;
            ws();
            if (lit("}")) return true;
            do {
                ws();
                std::wstring k;
                Json child;
                if (!string(k)) return false;
                ws();
                if (!lit(":") || !value(child)) return false;
                v.obj.emplace_back(std::move(k), std::move(child));
                ws();
            } while (lit(","));
            return lit("}");
        }
        if (c == '[') {
            v.type = Json::Arr;
            i_++;
            ws();
            if (lit("]")) return true;
            do {
                Json child;
                if (!value(child)) return false;
                v.arr.push_back(std::move(child));
                ws();
            } while (lit(","));
            return lit("]");
        }
        if (lit("true")) return v.type = Json::Bool, v.num = 1, true;
        if (lit("false")) return v.type = Json::Bool, v.num = 0, true;
        if (lit("null")) return v.type = Json::Null, true;
        size_t start = i_;
        if (s_[i_] == '-') i_++;
        while (i_ < s_.size() && (isdigit((unsigned char)s_[i_]) || s_[i_] == '.' || s_[i_] == 'e' || s_[i_] == 'E' || s_[i_] == '+' || s_[i_] == '-')) i_++;
        if (i_ == start) return false;
        v.type = Json::Num;
        v.num = strtoll(std::string(s_.substr(start, i_ - start)).c_str(), nullptr, 10);
        return true;
    }
    std::string_view s_;
    size_t i_ = 0;
};

inline bool LoadJsonFile(const std::wstring& path, Json& out) {
    std::string bytes;
    return ReadFileBytes(path, bytes) && JsonReader(bytes).parse(out);
}

struct ModInfo {
    std::wstring id;
    std::vector<std::wstring> include, exclude;
    std::vector<std::wstring> userInclude, userExclude;  // HKCU\<root>\<id>\Include / Exclude
    bool selfHosted = false;
};

// mods.json is generated by build.ps1 from the mods' headers.
inline std::vector<ModInfo> LoadMods(const std::wstring& modsDir) {
    std::vector<ModInfo> mods;
    Json root;
    if (!LoadJsonFile(modsDir + L"\\mods.json", root) || root.type != Json::Obj) return mods;
    for (auto& [id, m] : root.obj) {
        ModInfo info{id};
        auto strings = [&](const wchar_t* key, std::vector<std::wstring>& out) {
            if (auto* a = m.get(key))
                for (auto& s : a->arr) out.push_back(s.str);
        };
        strings(L"include", info.include);
        strings(L"exclude", info.exclude);
        if (auto* sh = m.get(L"selfHosted")) info.selfHosted = sh->num != 0;
        mods.push_back(std::move(info));
    }
    return mods;
}

inline DWORD RegDword(const std::wstring& subkey, const wchar_t* value, DWORD def) {
    DWORD v = 0, size = sizeof(v);
    return RegGetValueW(HKEY_CURRENT_USER, subkey.c_str(), value, RRF_RT_REG_DWORD, nullptr, &v, &size) == ERROR_SUCCESS ? v : def;
}

inline std::wstring RegString(const std::wstring& key, const wchar_t* value) {
    wchar_t buf[4096];
    DWORD size = sizeof(buf);
    return RegGetValueW(HKEY_CURRENT_USER, key.c_str(), value, RRF_RT_REG_SZ, nullptr, buf, &size) == ERROR_SUCCESS ? buf : L"";
}

inline std::vector<std::wstring> SplitPipe(const std::wstring& s) {
    std::vector<std::wstring> out;
    size_t pos = 0;
    while (pos <= s.size()) {
        size_t end = s.find(L'|', pos);
        if (end == std::wstring::npos) end = s.size();
        std::wstring item = s.substr(pos, end - pos);
        item.erase(0, item.find_first_not_of(L" \t"));
        item.erase(item.find_last_not_of(L" \t") + 1);
        if (!item.empty()) out.push_back(item);
        pos = end + 1;
    }
    return out;
}

// Per-mod user overrides: a non-empty Include replaces the header's @include; Exclude adds to @exclude.
inline void LoadOverrides(ModInfo& m) {
    std::wstring key = RegRoot() + L"\\" + m.id;
    m.userInclude = SplitPipe(RegString(key, L"Include"));
    m.userExclude = SplitPipe(RegString(key, L"Exclude"));
}

inline const std::vector<std::wstring>& Includes(const ModInfo& m) { return m.userInclude.empty() ? m.include : m.userInclude; }

inline bool ModMatches(const ModInfo& m, std::wstring_view exe, std::wstring_view path) {
    return AnyMatches(Includes(m), exe, path) && !AnyMatches(m.exclude, exe, path) && !AnyMatches(m.userExclude, exe, path);
}

// ---------------------------------------------------------------- built-in exclusions
// Windhawk's default lists (process_lists.h), plus Themify's own processes and MSYS/Cygwin.

inline const std::vector<std::wstring>& CriticalPatterns() {
    static const std::vector<std::wstring> list = [] {
        std::vector<std::wstring> l;
        for (auto* n : {L"audiodg", L"autochk", L"chkdsk", L"consent", L"csrss", L"doskey", L"dwm", L"fontdrvhost", L"logonui",
                        L"lsaiso", L"lsass", L"searchindexer", L"searchprotocolhost", L"services", L"setupcl", L"smss",
                        L"spoolsv", L"werfaultsecure", L"wermgr", L"wininit", L"winrshost", L"wsmprovhost"})
            l.push_back(std::wstring(L"%systemroot%\\system32\\") + n + L".exe");
        l.push_back(L"%systemroot%\\system32\\wbem\\wmiprvse.exe");
        for (auto* n : {L"autochk", L"chkdsk", L"doskey", L"searchindexer", L"searchprotocolhost", L"werfaultsecure", L"wermgr",
                        L"winrshost", L"wsmprovhost"})
            l.push_back(std::wstring(L"%systemroot%\\syswow64\\") + n + L".exe");
        l.push_back(L"%systemroot%\\syswow64\\wbem\\wmiprvse.exe");
        return l;
    }();
    return list;
}

// MSYS2 / Cygwin are Themify additions: their fork() emulation needs the child's address space to match
// the parent's, and an injected DLL broke it (bash.exe from Git for Windows exited 0xC0000142).
inline const std::vector<std::wstring>& IncompatiblePatterns() {
    static const std::vector<std::wstring> list = {L"%ProgramFiles%\\Oracle\\VirtualBox\\*",
                                                   L"%ProgramFiles(x86)%\\Oracle\\VirtualBox\\*", L"*\\Git\\usr\\bin\\*",
                                                   L"*\\msys64\\*"};
    return list;
}

inline const std::vector<std::wstring>& GamePatterns() {
    static const std::vector<std::wstring> list = [] {
        std::vector<std::wstring> l;
        for (auto* n : {L"2K Games", L"Activision", L"Battle.net", L"Bethesda Softworks", L"Bethesda.net Launcher",
                        L"Blizzard Entertainment", L"Diablo IV", L"EA Games", L"EA", L"EasyAntiCheat_EOS", L"Electronic Arts",
                        L"Epic Games", L"GOG Galaxy", L"Google\\Play Games", L"Google\\Play Games Services",
                        L"Grinding Gear Games", L"Microsoft Games", L"Origin Games", L"Paradox Interactive", L"Riot Games",
                        L"Riot Vanguard", L"Rockstar Games", L"Square Enix", L"Steam", L"Ubisoft", L"Valve", L"Wargaming.net",
                        L"WeGame", L"World of Warcraft"}) {
            l.push_back(std::wstring(L"?:\\Program Files\\") + n + L"\\*");
            l.push_back(std::wstring(L"?:\\Program Files (x86)\\") + n + L"\\*");
        }
        for (auto* p : {L"?:\\Epic Games\\*", L"?:\\Games\\*", L"?:\\Riot Games\\*", L"?:\\WeGameApps\\*",
                        L"?:\\WindowsApps\\Microsoft.MinecraftUWP_*\\*", L"?:\\WindowsApps\\Microsoft.SunriseBaseGame_*\\*",
                        L"?:\\XboxGames\\*", L"*\\steamapps\\common\\*"})
            l.push_back(p);
        return l;
    }();
    return list;
}

struct InjectPolicy {
    bool critical = false, incompatible = false, games = false;
    bool operator==(const InjectPolicy&) const = default;
};

inline InjectPolicy LoadPolicy() {
    return {RegDword(RegRoot(), L"InjectIntoCriticalProcesses", 0) != 0, RegDword(RegRoot(), L"InjectIntoIncompatiblePrograms", 0) != 0,
            RegDword(RegRoot(), L"InjectIntoGames", 0) != 0};
}

// Themify's own processes are never injected: the app, desktop, engine, recovery, the host, and
// anything in the host's folder (`selfDir`).
inline bool IsThemifyProcess(std::wstring_view exe, std::wstring_view path, const std::wstring& selfDir) {
    for (auto* n : {L"Themify.exe", L"Themify.Desktop.exe", L"ThemifyEngine.exe", L"ThemifyRecovery.exe", L"ThemifyModHost.exe"})
        if (WildMatch(n, exe)) return true;
    size_t slash = path.find_last_of(L'\\');  // the folder itself, not its subfolders
    return !selfDir.empty() && slash != std::wstring_view::npos && Lower(path.substr(0, slash)) == Lower(selfDir);
}

// "" if the built-in lists allow the process, else "critical" | "incompatible" | "gameSafe".
inline std::wstring BuiltinExclusion(std::wstring_view exe, std::wstring_view path, const InjectPolicy& pol) {
    if (!pol.critical && AnyMatches(CriticalPatterns(), exe, path)) return L"critical";
    if (!pol.incompatible && AnyMatches(IncompatiblePatterns(), exe, path)) return L"incompatible";
    if (!pol.games && AnyMatches(GamePatterns(), exe, path)) return L"gameSafe";
    return L"";
}

// "" if mod `m` should run in the process, else why not ("noMatch" or a built-in exclusion).
inline std::wstring ModTargetReason(const ModInfo& m, std::wstring_view exe, std::wstring_view path, const InjectPolicy& pol) {
    if (path.empty() || !ModMatches(m, exe, path)) return L"noMatch";  // no image path: the lists can't be checked
    std::wstring builtin = BuiltinExclusion(exe, path, pol);
    return builtin;  // only the root's InjectInto* settings lift the built-in lists
}

// Does the image import msys-2.0.dll or cygwin1.dll? Maps it as an image resource; no code runs.
inline bool ImportsMsysRuntime(const std::wstring& path) {
    HMODULE h = LoadLibraryExW(path.c_str(), nullptr, LOAD_LIBRARY_AS_IMAGE_RESOURCE | LOAD_LIBRARY_AS_DATAFILE);
    if (!h) return false;
    auto* base = (BYTE*)((ULONG_PTR)h & ~(ULONG_PTR)3);
    bool found = false;
    auto* dos = (IMAGE_DOS_HEADER*)base;
    auto* nt = (IMAGE_NT_HEADERS*)(base + dos->e_lfanew);
    if (dos->e_magic == IMAGE_DOS_SIGNATURE && nt->Signature == IMAGE_NT_SIGNATURE &&
        nt->OptionalHeader.Magic == IMAGE_NT_OPTIONAL_HDR64_MAGIC) {
        auto& dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
        for (auto* d = (IMAGE_IMPORT_DESCRIPTOR*)(base + dir.VirtualAddress); dir.VirtualAddress && d->Name && !found; d++) {
            const char* n = (const char*)(base + d->Name);
            found = !_stricmp(n, "msys-2.0.dll") || !_stricmp(n, "cygwin1.dll");
        }
    }
    FreeLibrary(h);
    return found;
}

inline DWORD TokenIntegrity(HANDLE process, bool* appContainer) {
    HANDLE token;
    DWORD rid = 0;
    *appContainer = false;
    if (!OpenProcessToken(process, TOKEN_QUERY, &token)) return 0;
    BYTE buf[256];
    DWORD size;
    if (GetTokenInformation(token, TokenIntegrityLevel, buf, sizeof(buf), &size)) {
        PSID sid = ((TOKEN_MANDATORY_LABEL*)buf)->Label.Sid;
        rid = *GetSidSubAuthority(sid, *GetSidSubAuthorityCount(sid) - 1);
    }
    DWORD isAc = 0;
    if (GetTokenInformation(token, TokenIsAppContainer, &isAc, sizeof(isAc), &size)) *appContainer = isAc != 0;
    CloseHandle(token);
    return rid;
}

// Checks that need a process handle (PROCESS_QUERY_INFORMATION). "" if injectable.
inline std::wstring ProcessHandleExclusion(HANDLE h, DWORD ownIntegrity, bool* appContainer) {
    *appContainer = false;
    PROCESS_PROTECTION_LEVEL_INFORMATION prot{};
    USHORT machine = 0, native = 0;
    if (GetProcessInformation(h, ProcessProtectionLevelInfo, &prot, sizeof(prot)) && prot.ProtectionLevel != PROTECTION_LEVEL_NONE)
        return L"protected";
    if (!IsWow64Process2(h, &machine, &native) || machine != IMAGE_FILE_MACHINE_UNKNOWN) return L"notX64";
    PROCESS_MITIGATION_BINARY_SIGNATURE_POLICY sig{};
    if (!GetProcessMitigationPolicy(h, ProcessSignaturePolicy, &sig, sizeof(sig))) return L"accessDenied";
    if (sig.MicrosoftSignedOnly) return L"signedOnly";
    DWORD il = TokenIntegrity(h, appContainer);
    if (il > ownIntegrity) return L"elevated";
    if (il < ownIntegrity && !*appContainer) return L"lowIntegrity";  // AppContainers always run at low integrity
    return L"";
}

inline std::vector<std::wstring> ReadUserExcluded() {
    std::vector<std::wstring> excluded;
    wchar_t buf[8192];
    DWORD size = sizeof(buf);
    if (RegGetValueW(HKEY_CURRENT_USER, RegRoot().c_str(), L"ExcludedProcesses", RRF_RT_REG_MULTI_SZ, nullptr, buf, &size) ==
        ERROR_SUCCESS)
        for (wchar_t* p = buf; *p; p += wcslen(p) + 1) excluded.push_back(p);
    return excluded;
}

// <root>\SafeMode=1: every mod counts as disabled (unloaded everywhere, nothing injected).
inline bool SafeMode() { return RegDword(RegRoot(), L"SafeMode", 0) == 1; }
// <root>\GamingMode=1: no injection into new processes; runtimes already loaded stay.
inline bool GamingMode() { return RegDword(RegRoot(), L"GamingMode", 0) == 1; }

inline bool ModEnabled(const std::wstring& id) { return !SafeMode() && RegDword(RegRoot() + L"\\" + id, L"Enabled", 0) == 1; }

inline std::wstring ExePath() {
    wchar_t buf[MAX_PATH * 2];
    DWORD n = GetModuleFileNameW(nullptr, buf, ARRAYSIZE(buf));
    return std::wstring(buf, n);
}

// Per-process runtime report: <data>\mods\rt\<pid>.txt, lines "id\tstate\terror".
inline std::wstring RtStatusPath(DWORD pid) { return DataDir() + L"\\mods\\rt\\" + std::to_wstring(pid) + L".txt"; }

// "" for the real root; a test root gets its own named objects, so tests never touch a live host's runtimes.
inline std::wstring NameSuffix() {
    std::wstring root = RegRoot();
    return root == L"Software\\Themify\\Mods" ? L"" : L"." + std::to_wstring(std::hash<std::wstring>{}(Lower(root)));
}

// Runtime events. The runtime creates them under "Local\" (inside an AppContainer that is the
// package's own namespace); the host opens them in the target's namespace.
inline std::wstring UnloadEventName(DWORD pid) { return L"Themify.ModHost.Unload." + std::to_wstring(pid) + NameSuffix(); }
inline std::wstring PresenceEventName(DWORD pid) { return L"Themify.ModRt." + std::to_wstring(pid) + NameSuffix(); }

}  // namespace tmh
