// ThemifyEngine.exe: named-pipe server that probes, applies, journals and reverts customizations.
#include "catalog.h"
#include "pipe.h"
#include "store.h"
#include <algorithm>
#include <chrono>
#include <condition_variable>
#include <mutex>
#include <random>
#include <set>
#include <thread>

using namespace themify;
using Clock = std::chrono::steady_clock;

namespace {

constexpr const char* kVersion = "0.1.0";

struct Session {
    std::string id, mode, state;
    json entries = json::array(); // journal entries of keys this session changed
    Clock::time_point deadline;
    bool active = false;
};

std::mutex mu;
std::condition_variable cv;
Session session;                       // current (active) or last finished session
std::set<std::string> keptExperimental; // experimental keys kept from the last preview

std::string newId(const char* prefix) {
    static std::mt19937_64 rng{std::random_device{}()};
    char buf[48];
    sprintf_s(buf, "%s-%lld-%04x", prefix, nowUnix(), (unsigned)(rng() & 0xFFFF));
    return buf;
}

bool elevated() {
    HANDLE token;
    TOKEN_ELEVATION e{};
    DWORD len = 0;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token)) return false;
    GetTokenInformation(token, TokenElevation, &e, sizeof(e), &len);
    CloseHandle(token);
    return e.TokenIsElevated != 0;
}

json failure(const std::string& key, const Fail& f) { return {{"key", key}, {"code", f.code}, {"message", f.message}}; }

Session& activeSession(const json& params) {
    if (!session.active || params.at("sessionId").get<std::string>() != session.id)
        throw Fail{"no_session", "no active session with that id"};
    return session;
}

json revertActive() {
    json result =
        store::revertJournal({{"sessionId", session.id}, {"mode", session.mode}, {"entries", session.entries}});
    session.active = false;
    session.state = "Reverted";
    return {{"state", session.state}, {"failed", result["failed"]}};
}

json beginSession(const json& params) {
    if (session.active) throw Fail{"session_busy", "session " + session.id + " is still " + session.state};
    store::retryJournal(true); // a pending retry journal must be settled before it can be replaced
    if (json pending = store::loadJournal(); !pending.is_null())
        throw Fail{"session_busy", std::to_string(pending["entries"].size()) + " keys from an earlier session are "
                                   "still being restored"};
    std::string mode = params.at("mode");
    if (mode != "preview" && mode != "persist") throw Fail{"bad_params", "mode must be preview or persist"};
    int timeout = params.value("timeoutSeconds", 15);
    if (timeout < 1 || timeout > 3600) throw Fail{"bad_params", "timeoutSeconds must be 1..3600"};

    if (!params.at("changes").is_array()) throw Fail{"bad_params", "changes must be an array"};

    struct Item {
        std::string key;
        json value;
        Prop prop;
    };
    std::vector<Item> items;
    json failed = json::array(), applied = json::array(), entries = json::array();
    for (const auto& change : params.at("changes")) {
        for (auto& [key, value] : change.at("properties").items()) {
            auto p = lookup(key);
            if (!p) failed.push_back(failure(key, {"unsupported", "unknown property"}));
            else if (p->support != Support::Supported && p->support != Support::Experimental)
                failed.push_back(failure(key, {"unsupported", std::string(supportName(p->support)) + ": " + p->reason}));
            else if (p->support == Support::Experimental && mode == "persist" && !keptExperimental.count(key))
                failed.push_back(failure(key, {"unsupported", "experimental: preview and keep it before persisting"}));
            else {
                try {
                    entries.push_back({{"key", key}, {"snapshot", snapshot(*p, value)}});
                    items.push_back({key, value, *p});
                } catch (const Fail& f) {
                    failed.push_back(failure(key, f));
                }
            }
        }
    }

    // Journal every key before touching anything, so a crash mid-apply is recoverable.
    std::string id = newId("s");
    long long deadline = mode == "preview" ? nowUnix() + timeout : 0;
    auto journal = [&] { return json{{"sessionId", id}, {"mode", mode}, {"deadlineUnix", deadline}, {"entries", entries}}; };
    if (!items.empty()) store::saveJournal(journal());

    std::vector<std::string> appliedKeys;
    for (size_t i = 0, e = 0; i < items.size(); ++i, ++e) {
        try {
            writeValue(items[i].prop, items[i].value);
            applied.push_back(items[i].key);
            appliedKeys.push_back(items[i].key);
        } catch (const Fail& f) {
            failed.push_back(failure(items[i].key, f));
            try { // keep the entry only if the failed write still changed something
                if (matches(items[i].prop, entries[e]["snapshot"])) entries.erase(e--);
            } catch (const Fail&) {
            }
        }
    }
    notifyChanged(appliedKeys);

    session = Session{id, mode, "", entries, Clock::now() + std::chrono::seconds(timeout), false};
    if (applied.empty()) { // undo whatever failed writes changed; nothing stays open
        store::revertJournal(journal());
        session.state = "Failed";
    } else if (mode == "persist") { // never left open: applied keys stay, failures are reported
        store::clearJournal();
        session.state = "Kept";
    } else {
        store::saveJournal(journal());
        session.active = true;
        session.state = "PreviewActive";
        cv.notify_all();
    }
    return {{"sessionId", id}, {"state", session.state}, {"applied", applied}, {"failed", failed}};
}

json dispatch(const std::string& method, const json& params) {
    if (method == "engine.capabilities") return capabilities();
    if (method == "component.read") {
        std::string comp = params.at("component");
        const json comps = capabilities()["components"];
        if (std::none_of(comps.begin(), comps.end(), [&](const json& c) { return c["id"] == comp; }))
            throw Fail{"bad_params", "unknown component: " + comp};
        json out = json::object();
        for (const auto& p : nativeProps()) {
            if (p.component != comp || p.support == Support::Unavailable) continue;
            try {
                out[p.key] = readValue(p);
            } catch (const Fail&) {
                out[p.key] = nullptr;
            }
        }
        for (const auto& key : params.value("keys", json::array())) {
            auto p = lookup(key.get<std::string>());
            if (!p || p->support == Support::Unavailable) throw Fail{"unsupported", "cannot read " + key.dump()};
            out[key.get<std::string>()] = readValue(*p);
        }
        return {{"properties", out}};
    }
    if (method == "session.begin") return beginSession(params);
    if (method == "session.status") {
        if (params.at("sessionId").get<std::string>() != session.id) throw Fail{"no_session", "unknown session"};
        long long left = session.active && session.mode == "preview"
                             ? std::chrono::ceil<std::chrono::seconds>(session.deadline - Clock::now()).count()
                             : 0;
        return {{"state", session.state}, {"secondsRemaining", std::max(0LL, left)}};
    }
    if (method == "session.keep") {
        Session& s = activeSession(params);
        if (s.mode == "preview") {
            keptExperimental.clear();
            for (auto& e : s.entries)
                if (auto p = lookup(e["key"].get<std::string>()); p && p->support == Support::Experimental)
                    keptExperimental.insert(p->key);
        }
        store::clearJournal();
        s.active = false;
        s.state = "Kept";
        return {{"state", "Kept"}};
    }
    if (method == "session.revert") {
        activeSession(params);
        return revertActive();
    }
    if (method == "backup.createBaseline") {
        std::string id = newId("snap");
        return {{"snapshotId", store::createSnapshot(id, params.value("label", "Snapshot " + isoUtc(nowUnix())))}};
    }
    if (method == "backup.list") return {{"snapshots", store::listSnapshots()}};
    if (method == "backup.restore") {
        if (session.active) throw Fail{"session_busy", "finish session " + session.id + " first"};
        return store::restoreSnapshot(params.at("snapshotId"),
                                      params.value("components", std::vector<std::string>{}));
    }
    throw Fail{"unknown_method", "unknown method: " + method};
}

std::string handle(const std::string& body) {
    json req = json::parse(body, nullptr, false);
    json id = req.is_object() ? req.value("id", json(nullptr)) : json(nullptr);
    auto error = [&](const std::string& code, const std::string& msg) {
        return json{{"id", id}, {"ok", false}, {"error", {{"code", code}, {"message", msg}}}}.dump();
    };
    if (!req.is_object() || !req.contains("method") || !req["method"].is_string())
        return error("bad_params", "request must be {id, method, params}");
    std::string method = req["method"];
    json params = req.value("params", json::object());
    try {
        json result;
        if (method == "engine.ping") // lock-free so the watchdog gets an answer while a request runs
            result = {{"version", kVersion}, {"elevated", elevated()}, {"osBuild", osVersion().build}};
        else {
            std::lock_guard lock(mu);
            result = dispatch(method, params);
        }
        return json{{"id", id}, {"ok", true}, {"result", result}}.dump();
    } catch (const Fail& f) {
        return error(f.code, f.message);
    } catch (const json::exception& e) {
        return error("bad_params", e.what());
    } catch (const std::exception& e) {
        return error("internal", e.what());
    }
}

void serveClient(HANDLE h) {
    CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    std::string body;
    while (pipe::readFrame(h, body))
        if (!pipe::writeFrame(h, handle(body))) break;
    DisconnectNamedPipe(h);
    CloseHandle(h);
    CoUninitialize();
}

void previewTimer() {
    CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    std::unique_lock lock(mu);
    for (;;) {
        cv.wait(lock, [] { return session.active && session.mode == "preview"; });
        if (cv.wait_until(lock, session.deadline) == std::cv_status::timeout && session.active &&
            session.mode == "preview" && Clock::now() >= session.deadline)
            revertActive();
    }
}

} // namespace

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int) {
    CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    std::wstring name = pipeNameFromArgs();
    HANDLE instance = CreateMutexW(nullptr, TRUE, (L"Local\\Themify.Engine.Instance." + name).c_str());
    if (!instance || GetLastError() == ERROR_ALREADY_EXISTS) return 1;

    try {
        store::finishJournal(); // a previous engine died with a session open: nobody can keep it now
        store::ensureBaseline();
    } catch (const Fail&) {
        // reported through backup.list / the journal staying on disk for the watchdog
    }
    std::thread(previewTimer).detach();

    for (bool first = true;; first = false) {
        HANDLE h = pipe::createServer(name, first);
        if (h == INVALID_HANDLE_VALUE) return 2;
        if (ConnectNamedPipe(h, nullptr) || GetLastError() == ERROR_PIPE_CONNECTED)
            std::thread(serveClient, h).detach();
        else
            CloseHandle(h);
    }
}
