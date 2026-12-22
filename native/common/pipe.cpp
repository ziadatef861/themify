#include "pipe.h"
#include <sddl.h>

namespace themify::pipe {
namespace {

std::wstring fullName(const std::wstring& name) { return L"\\\\.\\pipe\\" + name; }

std::wstring userSid() {
    HANDLE token;
    OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token);
    BYTE buf[256];
    DWORD len = 0;
    GetTokenInformation(token, TokenUser, buf, sizeof(buf), &len);
    CloseHandle(token);
    LPWSTR s = nullptr;
    ConvertSidToStringSidW(((TOKEN_USER*)buf)->User.Sid, &s);
    std::wstring sid = s ? s : L"";
    LocalFree(s);
    return sid;
}

bool exact(HANDLE h, bool write, void* buf, DWORD size) {
    for (DWORD done = 0; done < size;) {
        DWORD n = 0;
        BOOL ok = write ? WriteFile(h, (BYTE*)buf + done, size - done, &n, nullptr)
                        : ReadFile(h, (BYTE*)buf + done, size - done, &n, nullptr);
        if (!ok || n == 0) return false;
        done += n;
    }
    return true;
}

} // namespace

HANDLE createServer(const std::wstring& name, bool first) {
    std::wstring sddl = L"D:P(A;;GA;;;SY)(A;;GA;;;" + userSid() + L")";
    PSECURITY_DESCRIPTOR sd = nullptr;
    if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl.c_str(), SDDL_REVISION_1, &sd, nullptr))
        return INVALID_HANDLE_VALUE;
    SECURITY_ATTRIBUTES sa{sizeof(sa), sd, FALSE};
    HANDLE h = CreateNamedPipeW(fullName(name).c_str(),
                                PIPE_ACCESS_DUPLEX | (first ? FILE_FLAG_FIRST_PIPE_INSTANCE : 0),
                                PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS,
                                PIPE_UNLIMITED_INSTANCES, 64 * 1024, 64 * 1024, 0, &sa);
    LocalFree(sd);
    return h;
}

bool readFrame(HANDLE h, std::string& out) {
    uint32_t len = 0; // x86/x64 are little-endian, matching the wire format
    if (!exact(h, false, &len, 4) || len > kMaxFrame) return false;
    out.resize(len);
    return len == 0 || exact(h, false, out.data(), len);
}

bool writeFrame(HANDLE h, const std::string& body) {
    uint32_t len = (uint32_t)body.size();
    return exact(h, true, &len, 4) && exact(h, true, (void*)body.data(), len);
}

bool Client::connect(const std::wstring& name, DWORD timeoutMs) {
    ULONGLONG deadline = GetTickCount64() + timeoutMs;
    for (;;) {
        h_ = CreateFileW(fullName(name).c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
                         FILE_FLAG_OVERLAPPED, nullptr);
        if (h_ != INVALID_HANDLE_VALUE) return true;
        ULONGLONG now = GetTickCount64();
        if (GetLastError() != ERROR_PIPE_BUSY || now >= deadline) return false;
        WaitNamedPipeW(fullName(name).c_str(), (DWORD)(deadline - now));
    }
}

bool Client::io(bool write, void* buf, DWORD size, DWORD timeoutMs) {
    for (DWORD done = 0; done < size;) {
        OVERLAPPED ov{};
        ov.hEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        BOOL ok = write ? WriteFile(h_, (BYTE*)buf + done, size - done, nullptr, &ov)
                        : ReadFile(h_, (BYTE*)buf + done, size - done, nullptr, &ov);
        if (!ok && GetLastError() == ERROR_IO_PENDING && WaitForSingleObject(ov.hEvent, timeoutMs) != WAIT_OBJECT_0)
            CancelIoEx(h_, &ov);
        DWORD n = 0;
        ok = GetOverlappedResult(h_, &ov, &n, TRUE);
        CloseHandle(ov.hEvent);
        if (!ok || n == 0) return false;
        done += n;
    }
    return true;
}

std::optional<json> Client::call(const json& request, DWORD timeoutMs) {
    std::string body = request.dump();
    uint32_t len = (uint32_t)body.size();
    if (!io(true, &len, 4, timeoutMs) || !io(true, body.data(), len, timeoutMs)) return std::nullopt;
    if (!io(false, &len, 4, timeoutMs) || len > kMaxFrame) return std::nullopt;
    std::string reply(len, '\0');
    if (len && !io(false, reply.data(), len, timeoutMs)) return std::nullopt;
    json j = json::parse(reply, nullptr, false);
    return j.is_discarded() ? std::nullopt : std::optional<json>(j);
}

Client::~Client() {
    if (h_ != INVALID_HANDLE_VALUE) CloseHandle(h_);
}

bool ping(const std::wstring& name, DWORD timeoutMs) {
    ULONGLONG start = GetTickCount64();
    Client c;
    if (!c.connect(name, timeoutMs)) return false;
    DWORD left = (DWORD)(timeoutMs - std::min<ULONGLONG>(timeoutMs, GetTickCount64() - start));
    auto r = c.call({{"id", 0}, {"method", "engine.ping"}}, left ? left : 1);
    return r && r->value("ok", false);
}

} // namespace themify::pipe
