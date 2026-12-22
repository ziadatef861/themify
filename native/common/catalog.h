#pragma once
#include "util.h"
#include <functional>
#include <optional>
#include <vector>

namespace themify {

enum class Support { Supported, VersionGated, Experimental, Unavailable, Failed };
const char* supportName(Support s);

struct RegRef {
    std::wstring path, name;
};

// One applyable property (native.* or mod.<id>.*). Registry-backed properties list the values they
// touch (`regs`) and are snapshotted/restored byte-exactly; API-backed ones snapshot their read() value.
struct Prop {
    std::string key, component, type;
    Support support = Support::Supported;
    std::string reason;
    bool requiresRestart = false;
    std::function<std::vector<RegRef>(const json& value)> regs; // value is null for "everything"
    std::function<json()> read;
    std::function<void(const json&)> write; // throws Fail
    unsigned notify = 0;                    // Notify bits fired once after a batch
};

const std::vector<Prop>& nativeProps(); // probed once per process against this OS build
std::optional<Prop> lookup(const std::string& key);

// These wrap property code so WinRT/JSON errors surface as Fail.
json readValue(const Prop& p);
void writeValue(const Prop& p, const json& v);
json snapshot(const Prop& p, const json& intended);
void restore(const Prop& p, const json& snap);
bool matches(const Prop& p, const json& snap); // current state equals the snapshot
// Broadcasts the changes for these keys once (skipped in sandbox) and signals touched mods.
void notifyChanged(const std::vector<std::string>& keys);

json capabilities();

} // namespace themify
