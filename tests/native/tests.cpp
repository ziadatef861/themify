// Native engine/recovery tests. Every test runs against a throwaway HKCU root (THEMIFY_REG_ROOT) and data dir
// (THEMIFY_DATA_DIR), with a private pipe name, so the live Windows session is never changed.
#include "pipe.h"
#include "reg.h"
#include "store.h"
#include <objbase.h>
#include <sddl.h>
#include <cstdio>
#include <filesystem>
#include <functional>
#include <map>
#include <stdexcept>
#include <thread>

using namespace themify;
using namespace std::chrono_literals;

#define CHECK(cond)                                                                                                    \
    do {                                                                                                               \
        if (!(cond)) throw std::runtime_error(std::string("line ") + std::to_string(__LINE__) + ": CHECK(" #cond ")"); \
    } while (0)

namespace {

const wchar_t* PERS = L"Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize";
const wchar_t* ADV = L"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Advanced";
const wchar_t* NSP = L"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\HideDesktopIcons\\NewStartPanel";
const wchar_t* THIS_PC = L"{20D04FE0-3AEA-1069-A2D8-08002B30309D}";

std::wstring guid() {
    GUID g;
    CoCreateGuid(&g);
    wchar_t buf[64];
    StringFromGUID2(g, buf, 64);
    std::wstring s(buf + 1, 36);
    return s;
}

struct Process {
    PROCESS_INFORMATION pi{};
    Process(const wchar_t* exe, const std::wstring& args) {
        std::wstring cmd = L"\"" + std::wstring(exe) + L"\" " + args;
        STARTUPINFOW si{sizeof(si)};
        if (!CreateProcessW(nullptr, cmd.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &si, &pi))
            throw std::runtime_error("cannot start " + utf8(exe));
    }
    void kill() {
        if (!pi.hProcess) return;
        TerminateProcess(pi.hProcess, 9);
        WaitForSingleObject(pi.hProcess, 5000);
        CloseHandle(pi.hProcess);
        CloseHandle(pi.hThread);
        pi.hProcess = nullptr;
    }
    ~Process() { kill(); }
};

// Sandbox: test registry root, data dir and pipe name; removed afterwards.
struct Sandbox {
    std::wstring id = guid(), root = L"Software\\ThemifyTest\\" + id, pipe = L"Themify.Test." + id;
    std::filesystem::path data = std::filesystem::temp_directory_path() / (L"ThemifyTest-" + id);
    Sandbox() {
        SetEnvironmentVariableW(L"THEMIFY_REG_ROOT", root.c_str());
        SetEnvironmentVariableW(L"THEMIFY_DATA_DIR", data.c_str());
        CHECK(reg::sandboxed() && reg::mapPath(L"x").starts_with(L"Software\\ThemifyTest\\"));
    }
    ~Sandbox() {
        RegDeleteTreeW(HKEY_CURRENT_USER, root.c_str());
        RegDeleteKeyW(HKEY_CURRENT_USER, L"Software\\ThemifyTest"); // only succeeds once no other test root is left
        std::error_code ec;
        std::filesystem::remove_all(data, ec);
    }
    std::filesystem::path journal() const { return data / L"recovery" / L"journal.json"; }
};

struct Engine {
    Process proc;
    std::wstring pipe;
    explicit Engine(const std::wstring& name) : proc(ENGINE_EXE, L"--pipe " + name), pipe(name) {
        for (int i = 0; i < 100 && !pipe::ping(pipe, 500); ++i) std::this_thread::sleep_for(100ms);
        CHECK(pipe::ping(pipe, 2000));
    }
    json call(const std::string& method, json params = json::object()) {
        pipe::Client c;
        CHECK(c.connect(pipe, 5000));
        auto r = c.call({{"id", 7}, {"method", method}, {"params", params}}, 30000);
        CHECK(r.has_value());
        CHECK((*r)["id"] == 7);
        return *r;
    }
    json ok(const std::string& method, json params = json::object()) {
        json r = call(method, params);
        if (!r["ok"].get<bool>()) throw std::runtime_error(method + " failed: " + r.dump());
        return r["result"];
    }
};

json change(const std::string& component, json props) { return {{"component", component}, {"properties", props}}; }

json begin(Engine& e, std::vector<json> changes, const std::string& mode, int timeout = 60) {
    return e.ok("session.begin", {{"changes", changes}, {"mode", mode}, {"timeoutSeconds", timeout}});
}

template <class Pred>
bool waitFor(Pred pred, std::chrono::milliseconds limit) {
    for (auto end = std::chrono::steady_clock::now() + limit; std::chrono::steady_clock::now() < end;
         std::this_thread::sleep_for(100ms))
        if (pred()) return true;
    return pred();
}

// ---- tests ----

void protocol() {
    Sandbox sb;
    Engine e(sb.pipe);
    json ping = e.ok("engine.ping");
    CHECK(ping["version"].is_string() && ping["osBuild"].get<int>() > 0 && ping["elevated"].is_boolean());
    CHECK(e.call("no.such")["error"]["code"] == "unknown_method");
    CHECK(e.call("session.begin", {{"mode", "sideways"}, {"changes", json::array()}})["error"]["code"] == "bad_params");
    CHECK(e.call("session.status", {{"sessionId", "nope"}})["error"]["code"] == "no_session");
    CHECK(e.call("component.read", {{"component", "noSuchComponent"}})["error"]["code"] == "bad_params");

    // Several requests on one connection, in order; a second client concurrently; raw malformed frame.
    pipe::Client a, b;
    CHECK(a.connect(sb.pipe, 2000) && b.connect(sb.pipe, 2000));
    for (int i = 1; i <= 3; ++i) CHECK((*a.call({{"id", i}, {"method", "engine.ping"}}, 5000))["id"] == i);
    CHECK((*b.call({{"id", "x"}, {"method", "engine.ping"}}, 5000))["ok"] == true);

    std::wstring full = L"\\\\.\\pipe\\" + sb.pipe;
    WaitNamedPipeW(full.c_str(), 5000); // the server may be between two listening instances
    HANDLE raw = CreateFileW(full.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, 0, nullptr);
    CHECK(raw != INVALID_HANDLE_VALUE);
    std::string reply;
    CHECK(pipe::writeFrame(raw, "{not json") && pipe::readFrame(raw, reply));
    CHECK(json::parse(reply)["error"]["code"] == "bad_params");
    CloseHandle(raw);
    CHECK(e.ok("engine.ping")["version"] == ping["version"]); // reconnect after a client went away
}

void capabilitiesShape() {
    Sandbox sb;
    Engine e(sb.pipe);
    json caps = e.ok("engine.capabilities");
    CHECK(caps["components"].size() == 15);
    for (auto& c : caps["components"]) {
        CHECK(c["id"].is_string() && c["properties"].is_array());
        for (auto& p : c["properties"]) {
            std::string s = p["support"];
            CHECK(p["key"].get<std::string>().starts_with("native.") && p["type"].is_string());
            CHECK(s == "Supported" || s == "VersionGated" || s == "Experimental" || s == "Unavailable");
            CHECK(p["requiresElevation"].is_boolean() && p["requiresRestart"].is_boolean());
            CHECK(s == "Supported" || p.contains("reason"));
            printf("%-20s %-34s %-13s %s\n", c["id"].get<std::string>().c_str(), p["key"].get<std::string>().c_str(),
                   s.c_str(), p.value("reason", "").c_str());
        }
    }
}

void applyRevert() {
    Sandbox sb;
    reg::putDword(PERS, L"AppsUseLightTheme", 1);
    reg::putDword(PERS, L"EnableTransparency", 1); // unrelated: must stay untouched
    Engine e(sb.pipe);
    json r = begin(e, {change("colors", {{"native.appsUseLightTheme", false}}),
                       change("taskbar", {{"native.taskViewButton", true}})},
                   "preview");
    CHECK(r["state"] == "PreviewActive" && r["applied"].size() == 2 && r["failed"].empty());
    CHECK(reg::getDword(PERS, L"AppsUseLightTheme") == 0u && reg::getDword(ADV, L"ShowTaskViewButton") == 1u);
    json journal = store::loadJournal();
    CHECK(journal["sessionId"] == r["sessionId"] && journal["entries"].size() == 2);
    CHECK(e.ok("component.read", {{"component", "colors"}})["properties"]["native.appsUseLightTheme"] == false);

    reg::putDword(PERS, L"EnableTransparency", 0); // changed by someone else meanwhile
    json rv = e.ok("session.revert", {{"sessionId", r["sessionId"]}});
    CHECK(rv["state"] == "Reverted" && rv["failed"].empty());
    reg::State light = reg::get(PERS, L"AppsUseLightTheme");
    CHECK(light.exists && light.type == REG_DWORD && reg::getDword(PERS, L"AppsUseLightTheme") == 1u);
    CHECK(!reg::get(ADV, L"ShowTaskViewButton").exists);
    CHECK(!reg::keyExists(ADV)); // keys the session created are removed again
    CHECK(reg::getDword(PERS, L"EnableTransparency") == 0u);
    CHECK(!std::filesystem::exists(sb.journal()));
}

void timeoutRevert() {
    Sandbox sb;
    Engine e(sb.pipe);
    json r = begin(e, {change("explorer", {{"native.hideFileExtensions", false}})}, "preview", 2);
    CHECK(reg::getDword(ADV, L"HideFileExt") == 0u);
    CHECK(e.ok("session.status", {{"sessionId", r["sessionId"]}})["secondsRemaining"].get<int>() <= 2);
    CHECK(waitFor([] { return !reg::get(ADV, L"HideFileExt").exists; }, 5s));
    CHECK(e.ok("session.status", {{"sessionId", r["sessionId"]}})["state"] == "Reverted");
    CHECK(!std::filesystem::exists(sb.journal()));
}

void keep() {
    Sandbox sb;
    Engine e(sb.pipe);
    json r = begin(e, {change("explorer", {{"native.compactMode", true}})}, "preview", 3);
    CHECK(e.ok("session.keep", {{"sessionId", r["sessionId"]}})["state"] == "Kept");
    CHECK(!std::filesystem::exists(sb.journal()));
    std::this_thread::sleep_for(4s); // past the deadline: kept values stay
    CHECK(reg::getDword(ADV, L"UseCompactMode") == 1u);

    // Experimental keys persist only after being kept from a preview.
    std::vector<json> classic = {change("contextMenu", {{"native.classicContextMenu", true}})};
    json p = begin(e, classic, "persist");
    CHECK(p["applied"].empty() && p["failed"][0]["code"] == "unsupported");
    json pv = begin(e, classic, "preview");
    e.ok("session.keep", {{"sessionId", pv["sessionId"]}});
    json p2 = begin(e, classic, "persist");
    CHECK(p2["state"] == "Kept" && p2["applied"].size() == 1);
}

void busy() {
    Sandbox sb;
    Engine e(sb.pipe);
    json r = begin(e, {change("explorer", {{"native.launchTo", "downloads"}})}, "preview");
    CHECK(reg::getDword(ADV, L"LaunchTo") == 3u);
    json second = e.call("session.begin", {{"changes", json::array({change("explorer", {{"native.compactMode", true}})})},
                                           {"mode", "preview"}});
    CHECK(second["error"]["code"] == "session_busy");
    CHECK(e.call("backup.restore", {{"snapshotId", "baseline"}})["error"]["code"] == "session_busy");
    CHECK(!reg::get(ADV, L"UseCompactMode").exists);
    e.ok("session.revert", {{"sessionId", r["sessionId"]}});
    CHECK(begin(e, {change("explorer", {{"native.compactMode", true}})}, "persist")["state"] == "Kept");
}

void partial() {
    Sandbox sb;
    Engine e(sb.pipe);
    std::vector<json> changes{
        change("taskbar", {{"native.taskViewButton", true}, {"native.taskbarAlignment", "diagonal"}}),
        change("animations", {{"native.clientAreaAnimation", false}}), change("colors", {{"native.noSuchThing", 1}})};
    json r = begin(e, changes, "preview");
    CHECK(r["state"] == "PreviewActive" && r["applied"] == json::array({"native.taskViewButton"}));
    std::map<std::string, std::string> codes;
    for (auto& f : r["failed"]) codes[f["key"]] = f["code"];
    CHECK(codes["native.taskbarAlignment"] == "bad_params");
    CHECK(codes["native.clientAreaAnimation"] == "apply_failed"); // live API writes are refused in the sandbox
    CHECK(codes["native.noSuchThing"] == "unsupported");
    json journal = store::loadJournal();
    CHECK(journal["entries"].size() == 1 && journal["entries"][0]["key"] == "native.taskViewButton");
    CHECK(reg::getDword(ADV, L"ShowTaskViewButton") == 1u);
    CHECK(e.ok("session.revert", {{"sessionId", r["sessionId"]}})["failed"].empty());
    CHECK(!reg::get(ADV, L"ShowTaskViewButton").exists && !std::filesystem::exists(sb.journal()));

    // Persist never stays open: applied keys are kept, failures reported, the next session can start.
    json p = begin(e, changes, "persist");
    CHECK(p["state"] == "Kept" && p["applied"].size() == 1 && p["failed"].size() == 3);
    CHECK(reg::getDword(ADV, L"ShowTaskViewButton") == 1u && !std::filesystem::exists(sb.journal()));
    CHECK(begin(e, {change("explorer", {{"native.compactMode", true}})}, "persist")["state"] == "Kept");
    json none = begin(e, {change("colors", {{"native.noSuchThing", 1}})}, "persist");
    CHECK(none["state"] == "Failed" && none["applied"].empty());
    CHECK(e.call("session.status", {{"sessionId", none["sessionId"]}})["result"]["state"] == "Failed");
}

// Sets (deny) or clears a DACL that blocks writes to a test-root key, to make a restore fail.
void lockKey(const std::wstring& path, bool locked) {
    HKEY k;
    CHECK(RegOpenKeyExW(HKEY_CURRENT_USER, reg::mapPath(path).c_str(), 0, WRITE_DAC, &k) == ERROR_SUCCESS);
    PSECURITY_DESCRIPTOR sd = nullptr;
    CHECK(ConvertStringSecurityDescriptorToSecurityDescriptorW(locked ? L"D:(D;;KW;;;WD)(A;;KA;;;WD)" : L"D:(A;;KA;;;WD)",
                                                               SDDL_REVISION_1, &sd, nullptr));
    CHECK(RegSetKeySecurity(k, DACL_SECURITY_INFORMATION, sd) == ERROR_SUCCESS);
    LocalFree(sd);
    RegCloseKey(k);
}

void retry() {
    Sandbox sb;
    reg::putDword(PERS, L"AppsUseLightTheme", 1);
    Engine e(sb.pipe);
    json r = begin(e, {change("colors", {{"native.appsUseLightTheme", false}}),
                       change("taskbar", {{"native.taskViewButton", true}})},
                   "preview");
    lockKey(ADV, true);
    json rv = e.ok("session.revert", {{"sessionId", r["sessionId"]}});
    CHECK(rv["failed"].size() == 1 && rv["failed"][0]["key"] == "native.taskViewButton");
    CHECK(reg::getDword(PERS, L"AppsUseLightTheme") == 1u);
    json j = store::loadJournal(); // only the key that failed to restore stays, marked for retry
    CHECK(j["retry"] == true && j["entries"].size() == 1 && j["entries"][0]["key"] == "native.taskViewButton");
    CHECK(e.call("session.begin", {{"changes", json::array({change("explorer", {{"native.compactMode", true}})})},
                                   {"mode", "persist"}})["error"]["code"] == "session_busy");
    CHECK(store::loadJournal()["attempts"] == 1);

    lockKey(ADV, false);
    Process rec(RECOVERY_EXE, L"--pipe " + sb.pipe); // the watchdog retries while the engine is alive
    CHECK(waitFor([&] { return !std::filesystem::exists(sb.journal()); }, 30s));
    CHECK(!reg::get(ADV, L"ShowTaskViewButton").exists);

    // A key that never restores is given up after 3 retries and logged.
    begin(e, {change("taskbar", {{"native.taskViewButton", true}})}, "preview");
    lockKey(ADV, true);
    store::revertJournal(store::loadJournal()); // pass 0: writes the retry journal
    for (int i = 0; i < 3; ++i) store::retryJournal(true);
    lockKey(ADV, false);
    CHECK(!std::filesystem::exists(sb.journal()));
    CHECK(std::filesystem::file_size(sb.data / L"logs" / L"recovery.log") > 0);
}

void recovery() {
    Sandbox sb;
    reg::putDword(PERS, L"SystemUsesLightTheme", 1);
    {
        Engine e(sb.pipe);
        begin(e, {change("colors", {{"native.systemUsesLightTheme", false}})}, "preview", 3600);
        CHECK(std::filesystem::exists(sb.journal()));
        e.proc.kill(); // TerminateProcess: the engine never gets to revert
    }
    CHECK(reg::getDword(PERS, L"SystemUsesLightTheme") == 0u);
    Process rec(RECOVERY_EXE, L"--pipe " + sb.pipe);
    CHECK(waitFor([&] { return !std::filesystem::exists(sb.journal()); }, 10s));
    CHECK(reg::getDword(PERS, L"SystemUsesLightTheme") == 1u);
}

void baseline() {
    Sandbox sb;
    std::wstring modKey = L"Software\\Themify\\Mods\\test-mod\\Settings";
    reg::putDword(ADV, L"HideFileExt", 1);
    reg::putDword(NSP, THIS_PC, 1);
    reg::putString(modKey, L"theme", L"Original");
    Engine e(sb.pipe);
    std::string id = e.ok("backup.createBaseline", {{"label", "test"}})["snapshotId"];
    json list = e.ok("backup.list")["snapshots"];
    bool hasAuto = false, hasNew = false;
    for (auto& s : list) {
        hasAuto |= s["id"] == "baseline" && s["label"] == "Baseline (before Themify)";
        hasNew |= s["id"] == id && s["label"] == "test";
    }
    CHECK(hasAuto && hasNew);

    begin(e, {change("explorer", {{"native.hideFileExtensions", false}}), change("desktopIcons", {{"native.showThisPC", true}}),
              change("taskbar", {{"mod.test-mod.theme", "Changed"}, {"mod.test-mod.extra", 5}})},
          "persist");
    CHECK(reg::getDword(ADV, L"HideFileExt") == 0u && reg::getDword(NSP, THIS_PC) == 0u);

    json r = e.ok("backup.restore", {{"snapshotId", id}, {"components", {"explorer"}}});
    CHECK(r["failed"].empty() && r["restored"] == json::array({"native.hideFileExtensions"}));
    CHECK(reg::getDword(ADV, L"HideFileExt") == 1u && reg::getDword(NSP, THIS_PC) == 0u);
    CHECK(reg::getString(modKey, L"theme") == L"Changed");

    e.ok("backup.restore", {{"snapshotId", id}, {"components", {"desktopIcons", "mods"}}});
    CHECK(reg::getDword(NSP, THIS_PC) == 1u && reg::getString(modKey, L"theme") == L"Original");
    CHECK(!reg::get(modKey, L"extra").exists);
    CHECK(e.call("backup.restore", {{"snapshotId", "..\\evil"}})["error"]["code"] == "bad_params");
}

void mods() {
    Sandbox sb;
    std::string mod = "themify-test-" + utf8(sb.id.substr(0, 8));
    std::wstring key = L"Software\\Themify\\Mods\\" + wide(mod) + L"\\Settings";
    HANDLE ev = CreateEventW(nullptr, TRUE, FALSE, (L"Local\\Themify.Mod." + wide(mod) + L".SettingsChanged").c_str());
    Engine e(sb.pipe);
    std::string m = "mod." + mod + ".";
    json r = begin(e, {change("taskbar", {{m + "theme", "Glass"}, {m + "controlStyles[0].target", "Taskbar"},
                                          {m + "enabled", true}, {m + "size", 42}, {m + "bad", 1.5}})},
                   "persist");
    CHECK(r["applied"].size() == 4 && r["failed"].size() == 1 && r["failed"][0]["code"] == "bad_params");
    CHECK(WaitForSingleObject(ev, 2000) == WAIT_OBJECT_0);
    CloseHandle(ev);
    CHECK(reg::get(key, L"theme").type == REG_SZ && reg::getString(key, L"theme") == L"Glass");
    CHECK(reg::getString(key, L"controlStyles[0].target") == L"Taskbar");
    CHECK(reg::getDword(key, L"enabled") == 1u && reg::getDword(key, L"size") == 42u);
    json read = e.ok("component.read", {{"component", "taskbar"}, {"keys", {m + "size", m + "theme", m + "missing"}}});
    CHECK(read["properties"][m + "size"] == 42 && read["properties"][m + "theme"] == "Glass");
    CHECK(read["properties"][m + "missing"].is_null());
    CHECK(e.call("component.read", {{"component", "taskbar"}, {"keys", {"mod.../x"}}})["error"]["code"] == "unsupported");
    CHECK(r["state"] == "Kept" && !std::filesystem::exists(sb.journal()));
}

} // namespace

int wmain(int argc, wchar_t** argv) {
    CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    std::map<std::wstring, std::function<void()>> tests{
        {L"protocol", protocol}, {L"capabilities", capabilitiesShape}, {L"apply_revert", applyRevert},
        {L"timeout", timeoutRevert}, {L"keep", keep}, {L"busy", busy}, {L"partial", partial}, {L"retry", retry},
        {L"recovery", recovery}, {L"baseline", baseline}, {L"mods", mods}};
    int failures = 0;
    for (auto& [name, fn] : tests) {
        if (argc > 1 && name != argv[1]) continue;
        try {
            fn();
            printf("PASS %ls\n", name.c_str());
        } catch (const std::exception& ex) {
            printf("FAIL %ls: %s\n", name.c_str(), ex.what());
            ++failures;
        } catch (const Fail& f) {
            printf("FAIL %ls: %s %s\n", name.c_str(), f.code.c_str(), f.message.c_str());
            ++failures;
        }
    }
    return failures;
}
