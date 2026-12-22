#pragma once
#include "util.h"
#include <optional>
#include <vector>

// All HKCU access goes through here. THEMIFY_REG_ROOT (e.g. Software\ThemifyTest\<guid>) maps every
// path under that test key and puts the process in sandbox mode: no live broadcasts or API writes.
namespace themify::reg {

bool sandboxed();
std::wstring mapPath(const std::wstring& path);

struct State {
    bool exists = false;
    DWORD type = REG_NONE;
    std::vector<BYTE> data;
    bool operator==(const State&) const = default;
};

State get(const std::wstring& path, const std::wstring& name);
void put(const std::wstring& path, const std::wstring& name, const State& s); // !exists deletes the value
bool keyExists(const std::wstring& path);
std::vector<std::wstring> subkeys(const std::wstring& path);
std::vector<std::wstring> valueNames(const std::wstring& path);

std::optional<DWORD> getDword(const std::wstring& path, const std::wstring& name);
void putDword(const std::wstring& path, const std::wstring& name, DWORD v);
std::optional<std::wstring> getString(const std::wstring& path, const std::wstring& name);
void putString(const std::wstring& path, const std::wstring& name, const std::wstring& v, DWORD type = REG_SZ);
void remove(const std::wstring& path, const std::wstring& name);

// Exact previous state of one value, including which keys did not exist yet, as JSON.
json snapshot(const std::wstring& path, const std::wstring& name);
// True if the value currently is what the snapshot recorded (key existence ignored).
bool matches(const json& snap);
// Puts the value back (or deletes it) and removes keys that did not exist, if they are empty again.
void restore(const json& snap);

} // namespace themify::reg
