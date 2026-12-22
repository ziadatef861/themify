#include "reg.h"
#include <shlwapi.h>

namespace themify::reg {

bool sandboxed() { return !env(L"THEMIFY_REG_ROOT").empty(); }

std::wstring mapPath(const std::wstring& path) {
    std::wstring root = env(L"THEMIFY_REG_ROOT");
    return root.empty() ? path : root + L"\\" + path;
}

State get(const std::wstring& path, const std::wstring& name) {
    State s;
    HKEY k;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, mapPath(path).c_str(), 0, KEY_QUERY_VALUE, &k) != ERROR_SUCCESS) return s;
    DWORD size = 0;
    if (RegQueryValueExW(k, name.c_str(), nullptr, &s.type, nullptr, &size) == ERROR_SUCCESS) {
        s.data.resize(size);
        s.exists = RegQueryValueExW(k, name.c_str(), nullptr, &s.type, s.data.data(), &size) == ERROR_SUCCESS;
        s.data.resize(size);
    }
    RegCloseKey(k);
    return s;
}

void put(const std::wstring& path, const std::wstring& name, const State& s) {
    if (!s.exists) return remove(path, name);
    HKEY k;
    LSTATUS st = RegCreateKeyExW(HKEY_CURRENT_USER, mapPath(path).c_str(), 0, nullptr, 0, KEY_SET_VALUE, nullptr, &k,
                                 nullptr);
    if (st != ERROR_SUCCESS) throwWin32("RegCreateKeyEx", st);
    st = RegSetValueExW(k, name.c_str(), 0, s.type, s.data.data(), (DWORD)s.data.size());
    RegCloseKey(k);
    if (st != ERROR_SUCCESS) throwWin32("RegSetValueEx", st);
}

void remove(const std::wstring& path, const std::wstring& name) {
    HKEY k;
    LSTATUS st = RegOpenKeyExW(HKEY_CURRENT_USER, mapPath(path).c_str(), 0, KEY_SET_VALUE, &k);
    if (st == ERROR_FILE_NOT_FOUND) return;
    if (st != ERROR_SUCCESS) throwWin32("RegOpenKeyEx", st);
    st = RegDeleteValueW(k, name.c_str());
    RegCloseKey(k);
    if (st != ERROR_SUCCESS && st != ERROR_FILE_NOT_FOUND) throwWin32("RegDeleteValue", st);
}

bool keyExists(const std::wstring& path) {
    HKEY k;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, mapPath(path).c_str(), 0, KEY_READ, &k) != ERROR_SUCCESS) return false;
    RegCloseKey(k);
    return true;
}

static std::vector<std::wstring> enumerate(const std::wstring& path, bool keys) {
    std::vector<std::wstring> out;
    HKEY k;
    if (RegOpenKeyExW(HKEY_CURRENT_USER, mapPath(path).c_str(), 0, KEY_READ, &k) != ERROR_SUCCESS) return out;
    wchar_t name[16384];
    for (DWORD i = 0;; ++i) {
        DWORD len = 16384;
        LSTATUS st = keys ? RegEnumKeyExW(k, i, name, &len, nullptr, nullptr, nullptr, nullptr)
                          : RegEnumValueW(k, i, name, &len, nullptr, nullptr, nullptr, nullptr);
        if (st != ERROR_SUCCESS) break;
        out.emplace_back(name, len);
    }
    RegCloseKey(k);
    return out;
}

std::vector<std::wstring> subkeys(const std::wstring& path) { return enumerate(path, true); }
std::vector<std::wstring> valueNames(const std::wstring& path) { return enumerate(path, false); }

std::optional<DWORD> getDword(const std::wstring& path, const std::wstring& name) {
    State s = get(path, name);
    if (!s.exists || s.type != REG_DWORD || s.data.size() != 4) return std::nullopt;
    return *(DWORD*)s.data.data();
}

void putDword(const std::wstring& path, const std::wstring& name, DWORD v) {
    put(path, name, State{true, REG_DWORD, std::vector<BYTE>((BYTE*)&v, (BYTE*)&v + 4)});
}

std::optional<std::wstring> getString(const std::wstring& path, const std::wstring& name) {
    State s = get(path, name);
    if (!s.exists || (s.type != REG_SZ && s.type != REG_EXPAND_SZ)) return std::nullopt;
    std::wstring v((const wchar_t*)s.data.data(), s.data.size() / sizeof(wchar_t));
    while (!v.empty() && v.back() == L'\0') v.pop_back();
    return v;
}

void putString(const std::wstring& path, const std::wstring& name, const std::wstring& v, DWORD type) {
    auto p = (const BYTE*)v.c_str();
    put(path, name, State{true, type, std::vector<BYTE>(p, p + (v.size() + 1) * sizeof(wchar_t))});
}

static std::string hex(const std::vector<BYTE>& d) {
    static const char* digits = "0123456789abcdef";
    std::string s;
    for (BYTE b : d) s += {digits[b >> 4], digits[b & 15]};
    return s;
}

static std::vector<BYTE> unhex(const std::string& s) {
    std::vector<BYTE> d;
    for (size_t i = 0; i + 1 < s.size(); i += 2) d.push_back((BYTE)std::stoi(s.substr(i, 2), nullptr, 16));
    return d;
}

json snapshot(const std::wstring& path, const std::wstring& name) {
    State s = get(path, name);
    json created = json::array();
    for (std::wstring p = path; !p.empty() && !keyExists(p);) {
        created.push_back(utf8(p));
        size_t cut = p.find_last_of(L'\\');
        p = cut == std::wstring::npos ? L"" : p.substr(0, cut);
    }
    return {{"path", utf8(path)}, {"name", utf8(name)}, {"exists", s.exists}, {"type", s.type},
            {"data", hex(s.data)}, {"createdKeys", created}};
}

bool matches(const json& snap) {
    return get(wide(snap.at("path")), wide(snap.at("name"))) ==
           (snap.at("exists") ? State{true, snap.at("type"), unhex(snap.at("data"))} : State{});
}

void restore(const json& snap) {
    std::wstring path = wide(snap.at("path")), name = wide(snap.at("name"));
    put(path, name, State{snap.at("exists"), snap.at("type"), unhex(snap.at("data"))});
    for (const auto& k : snap.at("createdKeys")) // deepest first; SHDeleteEmptyKey leaves non-empty keys alone
        SHDeleteEmptyKeyW(HKEY_CURRENT_USER, mapPath(wide(k)).c_str());
}

} // namespace themify::reg
