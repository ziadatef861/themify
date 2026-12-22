// ThemifyRecovery.exe: finishes interrupted previews from the journal; Ctrl+Alt+Shift+F12 = emergency restore.
#include "pipe.h"
#include "reg.h"
#include "store.h"
#include <shellapi.h>
#include <algorithm>
#include <memory>
#include <vector>

using namespace themify;

namespace {

constexpr UINT_PTR kWatchTimer = 1, kBalloonTimer = 2;
constexpr int kHotkey = 1;
const wchar_t* RUN_KEY = L"Software\\Microsoft\\Windows\\CurrentVersion\\Run";
std::wstring pipeName;
bool exitAfterBalloon = false;

std::vector<std::wstring> args() {
    int argc = 0;
    std::unique_ptr<LPWSTR, decltype(&LocalFree)> argv(CommandLineToArgvW(GetCommandLineW(), &argc), &LocalFree);
    return std::vector<std::wstring>(argv.get() + 1, argv.get() + argc);
}

std::vector<std::string> splitComponents(const std::wstring& list) {
    std::vector<std::string> out;
    std::string s = utf8(list);
    for (size_t pos = 0; pos <= s.size();) {
        size_t comma = s.find(',', pos);
        if (comma == std::string::npos) comma = s.size();
        if (comma > pos) out.push_back(s.substr(pos, comma - pos));
        pos = comma + 1;
    }
    return out;
}

void balloon(HWND hwnd, const std::wstring& title, const std::wstring& text) {
    NOTIFYICONDATAW nid{sizeof(nid)};
    nid.hWnd = hwnd;
    nid.uID = 1;
    nid.uFlags = NIF_ICON | NIF_TIP | NIF_INFO;
    nid.hIcon = LoadIconW(nullptr, IDI_INFORMATION);
    nid.dwInfoFlags = NIIF_INFO;
    wcsncpy_s(nid.szTip, L"Themify Recovery", _TRUNCATE);
    wcsncpy_s(nid.szInfoTitle, title.c_str(), _TRUNCATE);
    wcsncpy_s(nid.szInfo, text.c_str(), _TRUNCATE);
    Shell_NotifyIconW(NIM_DELETE, &nid);
    Shell_NotifyIconW(NIM_ADD, &nid);
    SetTimer(hwnd, kBalloonTimer, 10000, nullptr);
}

size_t count(const json& result, const char* field) { return result.is_object() ? result[field].size() : 0; }

void runModHostUnload() {
    std::wstring exe = exeDir() + L"\\ThemifyModHost.exe";
    if (GetFileAttributesW(exe.c_str()) == INVALID_FILE_ATTRIBUTES) return;
    std::wstring cmd = L"\"" + exe + L"\" --unload-all";
    STARTUPINFOW si{sizeof(si)};
    PROCESS_INFORMATION pi;
    if (!CreateProcessW(exe.c_str(), cmd.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr, nullptr, &si, &pi))
        return;
    WaitForSingleObject(pi.hProcess, 10000);
    CloseHandle(pi.hProcess);
    CloseHandle(pi.hThread);
}

void emergency(HWND hwnd) {
    size_t restored = 0, failed = 0;
    try {
        json j = store::finishJournal();
        restored += count(j, "restored");
        failed += count(j, "failed");
    } catch (...) {
        ++failed;
    }
    runModHostUnload();
    try {
        json b = store::restoreSnapshot(store::kBaselineId, {"colors", "taskbar", "explorer"});
        restored += count(b, "restored");
        failed += count(b, "failed");
    } catch (...) {
        ++failed;
    }
    balloon(hwnd, L"Themify emergency restore",
            std::to_wstring(restored) + L" settings restored" +
                (failed ? L", " + std::to_wstring(failed) + L" failed" : std::wstring()) +
                L". Mods unloaded; colors, taskbar and Explorer are back to the baseline.");
}

// Restores the journal when its preview deadline passed (or, at startup, at once) and the engine is silent.
void checkJournal(HWND hwnd, bool startup) {
    json j = store::loadJournal();
    if (j.is_null()) return;
    if (j.value("retry", false)) { // keys whose restore failed earlier: retried even while the engine runs
        try {
            store::retryJournal(false);
        } catch (...) {
        }
        return;
    }
    long long deadline = j.value("deadlineUnix", 0LL);
    bool due = startup || deadline == 0 || nowUnix() >= deadline + 2;
    if (!due || pipe::ping(pipeName, 2000)) return;
    try {
        json r = store::finishJournal();
        if (r.is_object())
            balloon(hwnd, L"Themify preview reverted",
                    L"The engine stopped during a preview; " + std::to_wstring(count(r, "restored")) +
                        L" settings were restored.");
    } catch (...) {
        // journal stays on disk; retried on the next tick
    }
}

LRESULT CALLBACK wndProc(HWND hwnd, UINT msg, WPARAM wp, LPARAM lp) {
    switch (msg) {
    case WM_TIMER:
        if (wp == kWatchTimer) checkJournal(hwnd, false);
        if (wp == kBalloonTimer) {
            KillTimer(hwnd, kBalloonTimer);
            NOTIFYICONDATAW nid{sizeof(nid)};
            nid.hWnd = hwnd;
            nid.uID = 1;
            Shell_NotifyIconW(NIM_DELETE, &nid);
            if (exitAfterBalloon) PostQuitMessage(0);
        }
        return 0;
    case WM_HOTKEY:
        if (wp == kHotkey) emergency(hwnd);
        return 0;
    }
    return DefWindowProcW(hwnd, msg, wp, lp);
}

HWND createWindow(HINSTANCE inst) {
    WNDCLASSW wc{};
    wc.lpfnWndProc = wndProc;
    wc.hInstance = inst;
    wc.lpszClassName = L"ThemifyRecovery";
    RegisterClassW(&wc);
    return CreateWindowExW(0, wc.lpszClassName, L"Themify Recovery", 0, 0, 0, 0, 0, nullptr, nullptr, inst, nullptr);
}

int messageLoop() {
    MSG m;
    while (GetMessageW(&m, nullptr, 0, 0) > 0) {
        TranslateMessage(&m);
        DispatchMessageW(&m);
    }
    return 0;
}

} // namespace

int WINAPI wWinMain(HINSTANCE inst, HINSTANCE, PWSTR, int) {
    CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    pipeName = pipeNameFromArgs();
    auto a = args();
    auto has = [&](const wchar_t* flag) { return std::find(a.begin(), a.end(), flag) != a.end(); };

    try {
        if (has(L"--register")) {
            wchar_t path[MAX_PATH];
            GetModuleFileNameW(nullptr, path, MAX_PATH);
            reg::putString(RUN_KEY, L"ThemifyRecovery", L"\"" + std::wstring(path) + L"\"");
            return 0;
        }
        if (has(L"--unregister")) {
            reg::remove(RUN_KEY, L"ThemifyRecovery");
            return 0;
        }
        if (has(L"--restore-baseline")) {
            std::vector<std::string> comps;
            auto it = std::find(a.begin(), a.end(), L"--components");
            if (it != a.end() && it + 1 != a.end()) comps = splitComponents(*(it + 1));
            store::finishJournal();
            json r = store::restoreSnapshot(store::kBaselineId, comps);
            return r["failed"].empty() ? 0 : 3;
        }
    } catch (...) {
        return 2;
    }

    if (has(L"--emergency")) {
        exitAfterBalloon = true;
        emergency(createWindow(inst));
        return messageLoop();
    }

    HANDLE instance = CreateMutexW(nullptr, TRUE, (L"Local\\Themify.Recovery.Instance." + pipeName).c_str());
    if (!instance || GetLastError() == ERROR_ALREADY_EXISTS) return 1;
    HWND hwnd = createWindow(inst);
    RegisterHotKey(hwnd, kHotkey, MOD_CONTROL | MOD_ALT | MOD_SHIFT | MOD_NOREPEAT, VK_F12); // may be taken: not fatal
    checkJournal(hwnd, true);
    SetTimer(hwnd, kWatchTimer, 1000, nullptr);
    return messageLoop();
}
