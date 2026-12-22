#include "util.h"
#include <shellapi.h>
#include <shlobj.h>
#include <ctime>
#include <memory>

namespace themify {

std::string utf8(const std::wstring& s) {
    if (s.empty()) return {};
    int n = WideCharToMultiByte(CP_UTF8, 0, s.data(), (int)s.size(), nullptr, 0, nullptr, nullptr);
    std::string out(n, '\0');
    WideCharToMultiByte(CP_UTF8, 0, s.data(), (int)s.size(), out.data(), n, nullptr, nullptr);
    return out;
}

std::wstring wide(const std::string& s) {
    if (s.empty()) return {};
    int n = MultiByteToWideChar(CP_UTF8, 0, s.data(), (int)s.size(), nullptr, 0);
    std::wstring out(n, L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.data(), (int)s.size(), out.data(), n);
    return out;
}

std::string win32Message(DWORD err) {
    wchar_t* buf = nullptr;
    FormatMessageW(FORMAT_MESSAGE_ALLOCATE_BUFFER | FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS,
                   nullptr, err, 0, (LPWSTR)&buf, 0, nullptr);
    std::wstring msg = buf ? buf : L"";
    LocalFree(buf);
    while (!msg.empty() && (msg.back() == L'\n' || msg.back() == L'\r' || msg.back() == L' ')) msg.pop_back();
    char code[16];
    sprintf_s(code, "0x%08lX", err);
    return std::string(code) + (msg.empty() ? "" : " " + utf8(msg));
}

void throwWin32(const char* what, DWORD err, const char* code) {
    throw Fail{code, std::string(what) + ": " + win32Message(err)};
}

void throwHr(const char* what, HRESULT hr) { throwWin32(what, (DWORD)hr); }

const OsVersion& osVersion() {
    static const OsVersion v = [] {
        RTL_OSVERSIONINFOW vi{sizeof(vi)};
        using Fn = LONG(WINAPI*)(RTL_OSVERSIONINFOW*);
        auto fn = (Fn)(void*)GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "RtlGetVersion");
        if (fn) fn(&vi);
        DWORD ubr = 0, size = sizeof(ubr);
        RegGetValueW(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion", L"UBR",
                     RRF_RT_REG_DWORD, nullptr, &ubr, &size);
        return OsVersion{vi.dwBuildNumber, ubr};
    }();
    return v;
}

std::wstring env(const wchar_t* name) {
    wchar_t buf[1024];
    DWORD n = GetEnvironmentVariableW(name, buf, 1024);
    return n && n < 1024 ? std::wstring(buf, n) : std::wstring();
}

std::wstring dataDir() {
    std::wstring dir = env(L"THEMIFY_DATA_DIR");
    if (dir.empty()) {
        PWSTR local = nullptr;
        SHGetKnownFolderPath(FOLDERID_LocalAppData, 0, nullptr, &local);
        dir = std::wstring(local ? local : L".") + L"\\Themify";
        CoTaskMemFree(local);
    }
    return dir;
}

std::wstring exeDir() {
    wchar_t path[MAX_PATH];
    DWORD n = GetModuleFileNameW(nullptr, path, MAX_PATH);
    std::wstring p(path, n);
    return p.substr(0, p.find_last_of(L'\\'));
}

long long nowUnix() { return (long long)time(nullptr); }

std::string isoUtc(long long t) {
    tm tmv;
    time_t tt = (time_t)t;
    gmtime_s(&tmv, &tt);
    char buf[32];
    strftime(buf, sizeof(buf), "%Y-%m-%dT%H:%M:%SZ", &tmv);
    return buf;
}

std::wstring pipeNameFromArgs() {
    int argc = 0;
    std::unique_ptr<LPWSTR, decltype(&LocalFree)> argv(CommandLineToArgvW(GetCommandLineW(), &argc), &LocalFree);
    for (int i = 1; i + 1 < argc; ++i)
        if (std::wstring(argv.get()[i]) == L"--pipe") return argv.get()[i + 1];
    return kDefaultPipe;
}

NamedLock::NamedLock(const std::wstring& name) : h_(CreateMutexW(nullptr, FALSE, name.c_str())) {
    if (h_) WaitForSingleObject(h_, INFINITE);
}

NamedLock::~NamedLock() {
    if (h_) {
        ReleaseMutex(h_);
        CloseHandle(h_);
    }
}

} // namespace themify
