#pragma once
#include <windows.h>
#include <objbase.h>
#include <shellapi.h>
#include <nlohmann/json.hpp>
#include <string>

namespace themify {

using json = nlohmann::json;

// A per-key or per-request failure carrying an ARCHITECTURE.md error code.
struct Fail {
    std::string code, message;
};

std::string utf8(const std::wstring& s);
std::wstring wide(const std::string& s);
std::string win32Message(DWORD err);
[[noreturn]] void throwWin32(const char* what, DWORD err, const char* code = "apply_failed");
[[noreturn]] void throwHr(const char* what, HRESULT hr);

struct OsVersion {
    DWORD build, ubr;
    bool atLeast(DWORD b, DWORD u = 0) const { return build > b || (build == b && ubr >= u); }
};
const OsVersion& osVersion(); // RtlGetVersion + UBR

std::wstring env(const wchar_t* name);
std::wstring dataDir();            // THEMIFY_DATA_DIR or %LOCALAPPDATA%\Themify
std::wstring exeDir();
long long nowUnix();
std::string isoUtc(long long unixSeconds);

// Pipe name from "--pipe <name>" or the production name; mutex names derive from it.
std::wstring pipeNameFromArgs();
constexpr const wchar_t* kDefaultPipe = L"Themify.Engine.v1";

// Holds a named mutex for the scope (used to serialize journal restores across processes).
class NamedLock {
public:
    explicit NamedLock(const std::wstring& name);
    ~NamedLock();
    NamedLock(const NamedLock&) = delete;
    NamedLock& operator=(const NamedLock&) = delete;
private:
    HANDLE h_;
};

} // namespace themify
