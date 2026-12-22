#include "store.h"
#include "catalog.h"
#include "reg.h"
#include <shlobj.h>
#include <algorithm>
#include <fstream>

namespace themify::store {
namespace {

const wchar_t* MODS = L"Software\\Themify\\Mods";

std::wstring journalPath() { return dataDir() + L"\\recovery\\journal.json"; }
std::wstring backupDir() { return dataDir() + L"\\backups"; }

// temp file + FlushFileBuffers + MoveFileEx(REPLACE_EXISTING | WRITE_THROUGH)
void writeAtomic(const std::wstring& path, const json& j) {
    SHCreateDirectoryExW(nullptr, path.substr(0, path.find_last_of(L'\\')).c_str(), nullptr);
    std::wstring tmp = path + L".tmp";
    std::string body = j.dump(2);
    HANDLE f = CreateFileW(tmp.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (f == INVALID_HANDLE_VALUE) throwWin32("CreateFile", GetLastError(), "internal");
    DWORD written = 0;
    BOOL ok = WriteFile(f, body.data(), (DWORD)body.size(), &written, nullptr) && FlushFileBuffers(f);
    DWORD err = GetLastError();
    CloseHandle(f);
    if (!ok) throwWin32("WriteFile", err, "internal");
    if (!MoveFileExW(tmp.c_str(), path.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
        throwWin32("MoveFileEx", GetLastError(), "internal");
}

json readJson(const std::wstring& path) {
    std::ifstream in(path, std::ios::binary);
    if (!in) return nullptr;
    return json::parse(in, nullptr, false); // discarded (unreadable) → treated like a missing file by callers
}

constexpr const wchar_t* kJournalLock = L"Local\\Themify.Journal"; // Win32 mutexes are re-entrant
constexpr int kMaxRetries = 3;

void logGiveUp(const json& failed) {
    std::wstring dir = dataDir() + L"\\logs";
    SHCreateDirectoryExW(nullptr, dir.c_str(), nullptr);
    std::ofstream log(dir + L"\\recovery.log", std::ios::app | std::ios::binary);
    for (const auto& f : failed)
        log << isoUtc(nowUnix()) << " gave up restoring " << f.value("key", "") << " after " << kMaxRetries
            << " retries: " << f.value("code", "") << " " << f.value("message", "") << "\n";
}

std::wstring snapshotPath(const std::string& id) { return backupDir() + L"\\" + wide(id) + L".json"; }

void checkId(const std::string& id) {
    if (id.empty() || id.find_first_not_of("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-_") !=
                          std::string::npos)
        throw Fail{"bad_params", "invalid snapshot id"};
}

std::string modKey(const std::wstring& mod, const std::wstring& name) {
    return "mod." + utf8(mod) + "." + utf8(name);
}

std::wstring modSettings(const std::wstring& mod) { return std::wstring(MODS) + L"\\" + mod + L"\\Settings"; }

} // namespace

json loadJournal() {
    json j = readJson(journalPath());
    return j.is_object() ? j : json(nullptr);
}

void saveJournal(const json& journal) { writeAtomic(journalPath(), journal); }

void clearJournal() { DeleteFileW(journalPath().c_str()); }

json restoreEntries(const json& entries) {
    json restored = json::array(), failed = json::array(), remaining = json::array();
    std::vector<std::string> keys;
    for (auto it = entries.rbegin(); it != entries.rend(); ++it) {
        std::string key = (*it).at("key");
        try {
            auto p = lookup(key);
            if (!p) throw Fail{"unsupported", "unknown property"};
            const json& snap = (*it).at("snapshot");
            if (matches(*p, snap)) continue;
            restore(*p, snap);
            restored.push_back(key);
            keys.push_back(key);
        } catch (const Fail& f) {
            failed.push_back({{"key", key}, {"code", f.code}, {"message", f.message}});
            remaining.insert(remaining.begin(), *it);
        }
    }
    notifyChanged(keys);
    return {{"restored", restored}, {"failed", failed}, {"remaining", remaining}};
}

json revertJournal(const json& journal) {
    NamedLock lock(kJournalLock);
    json result = restoreEntries(journal.value("entries", json::array()));
    const json& remaining = result["remaining"];
    int attempts = journal.value("retry", false) ? journal.value("attempts", 0) + 1 : 0;
    if (remaining.empty()) {
        clearJournal();
    } else if (attempts >= kMaxRetries) {
        logGiveUp(result["failed"]);
        clearJournal();
    } else { // retry pass n is due 5·2^n s later (first one at once)
        saveJournal({{"sessionId", journal.value("sessionId", "")}, {"mode", journal.value("mode", "")},
                     {"retry", true}, {"attempts", attempts},
                     {"deadlineUnix", nowUnix() + (attempts ? 5LL << attempts : 0)}, {"entries", remaining}});
    }
    return result;
}

json finishJournal() {
    NamedLock lock(kJournalLock);
    json j = loadJournal();
    return j.is_null() ? j : revertJournal(j);
}

json retryJournal(bool force) {
    NamedLock lock(kJournalLock);
    json j = loadJournal();
    if (!j.is_object() || !j.value("retry", false) || (!force && nowUnix() < j.value("deadlineUnix", 0LL)))
        return nullptr;
    return revertJournal(j);
}

std::string createSnapshot(const std::string& id, const std::string& label) {
    json props = json::object(), comps = json::array(), mods = json::object();
    for (const auto& p : nativeProps()) {
        if (p.support == Support::Unavailable) continue;
        try {
            props[p.key] = {{"component", p.component}, {"snapshot", snapshot(p, nullptr)}};
            if (std::find(comps.begin(), comps.end(), p.component) == comps.end()) comps.push_back(p.component);
        } catch (const Fail&) {
            // unreadable on this machine right now: nothing to restore later
        }
    }
    for (auto& mod : reg::subkeys(MODS)) {
        json values = json::object();
        for (auto& name : reg::valueNames(modSettings(mod)))
            values[utf8(name)] = reg::snapshot(modSettings(mod), name);
        mods[utf8(mod)] = values;
    }
    comps.push_back("mods");
    writeAtomic(snapshotPath(id), {{"id", id}, {"label", label}, {"createdUtc", isoUtc(nowUnix())},
                                   {"components", comps}, {"properties", props}, {"mods", mods}});
    return id;
}

void ensureBaseline() {
    if (GetFileAttributesW(snapshotPath(kBaselineId).c_str()) == INVALID_FILE_ATTRIBUTES)
        createSnapshot(kBaselineId, "Baseline (before Themify)");
}

json listSnapshots() {
    json list = json::array();
    WIN32_FIND_DATAW fd;
    HANDLE h = FindFirstFileW((backupDir() + L"\\*.json").c_str(), &fd);
    if (h == INVALID_HANDLE_VALUE) return list;
    do {
        json s = readJson(backupDir() + L"\\" + fd.cFileName);
        if (s.is_object())
            list.push_back({{"id", s.value("id", "")}, {"label", s.value("label", "")},
                            {"createdUtc", s.value("createdUtc", "")}, {"components", s.value("components", json::array())}});
    } while (FindNextFileW(h, &fd));
    FindClose(h);
    return list;
}

json restoreSnapshot(const std::string& id, const std::vector<std::string>& components) {
    checkId(id);
    json s = readJson(snapshotPath(id));
    if (!s.is_object()) throw Fail{"bad_params", "snapshot not found: " + id};
    auto wanted = [&](const std::string& c) {
        return components.empty() || std::find(components.begin(), components.end(), c) != components.end();
    };
    json entries = json::array(), props = s.value("properties", json::object());
    for (auto& [key, e] : props.items())
        if (wanted(e.at("component"))) entries.push_back({{"key", key}, {"snapshot", e.at("snapshot")}});
    json result = restoreEntries(entries);
    result.erase("remaining");
    if (!wanted("mods")) return result;

    // Mod settings return exactly to the snapshot: values added since are removed.
    json saved = s.value("mods", json::object());
    std::vector<std::string> keys;
    std::vector<std::wstring> mods = reg::subkeys(MODS);
    for (auto& [mod, _] : saved.items()) mods.push_back(wide(mod));
    std::sort(mods.begin(), mods.end());
    mods.erase(std::unique(mods.begin(), mods.end()), mods.end());
    for (auto& mod : mods) {
        json values = saved.value(utf8(mod), json::object());
        for (auto& name : reg::valueNames(modSettings(mod)))
            if (!values.contains(utf8(name))) values[utf8(name)] = {{"path", utf8(modSettings(mod))}, {"name", utf8(name)},
                                                                     {"exists", false}, {"type", 0}, {"data", ""},
                                                                     {"createdKeys", json::array()}};
        for (auto& [name, snap] : values.items()) {
            try {
                reg::restore(snap);
                result["restored"].push_back(modKey(mod, wide(name)));
                keys.push_back(modKey(mod, wide(name)));
            } catch (const Fail& f) {
                result["failed"].push_back({{"key", modKey(mod, wide(name))}, {"code", f.code}, {"message", f.message}});
            }
        }
    }
    notifyChanged(keys);
    return result;
}

} // namespace themify::store
