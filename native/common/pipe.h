#pragma once
#include "util.h"
#include <optional>

// Engine IPC: \\.\pipe\<name>, frames = 4-byte little-endian length + UTF-8 JSON.
namespace themify::pipe {

constexpr DWORD kMaxFrame = 16 * 1024 * 1024;

// New server instance; DACL = current user + SYSTEM. `first` refuses to open if another server owns the name.
HANDLE createServer(const std::wstring& name, bool first);
bool readFrame(HANDLE h, std::string& out); // blocking, server side
bool writeFrame(HANDLE h, const std::string& body);

// Client connection with a per-call timeout.
class Client {
public:
    bool connect(const std::wstring& name, DWORD timeoutMs);
    std::optional<json> call(const json& request, DWORD timeoutMs);
    ~Client();

private:
    bool io(bool write, void* buf, DWORD size, DWORD timeoutMs);
    HANDLE h_ = INVALID_HANDLE_VALUE;
};

// True if the engine on `name` answers engine.ping within timeoutMs.
bool ping(const std::wstring& name, DWORD timeoutMs);

} // namespace themify::pipe
