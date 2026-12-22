#include "catalog.h"
#include "reg.h"
#include <shlobj.h>
#include <shlwapi.h>
#include <shobjidl.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Storage.h>
#include <winrt/Windows.System.UserProfile.h>
#include <algorithm>
#include <map>
#include <regex>
#include <set>

namespace themify {
namespace {

const wchar_t* PERS = L"Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize";
const wchar_t* DWM = L"Software\\Microsoft\\Windows\\DWM";
const wchar_t* ADV = L"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Advanced";
const wchar_t* ACCENT = L"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Accent";
const wchar_t* DESK = L"Control Panel\\Desktop";
const wchar_t* NSP = L"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\HideDesktopIcons\\NewStartPanel";
const wchar_t* SEARCH = L"Software\\Microsoft\\Windows\\CurrentVersion\\Search";
const wchar_t* START = L"Software\\Microsoft\\Windows\\CurrentVersion\\Start";
const wchar_t* PUSH = L"Software\\Microsoft\\Windows\\CurrentVersion\\PushNotifications";
const wchar_t* CLASSIC_CLSID = L"Software\\Classes\\CLSID\\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}";
const wchar_t* CURSORS = L"Control Panel\\Cursors";
const wchar_t* SCHEMES = L"AppEvents\\Schemes";
const wchar_t* SOUND_APPS = L"AppEvents\\Schemes\\Apps\\.Default";

enum Notify : unsigned { NColor = 1, NTray = 2, NAssoc = 4, NCursors = 8, NShell = 16 };

using DwordMap = std::vector<std::pair<json, DWORD>>;
const DwordMap BOOL_MAP{{true, 1}, {false, 0}};
const DwordMap INV_BOOL_MAP{{true, 0}, {false, 1}};

Fail badValue(const std::string& expected) { return Fail{"bad_params", "expected " + expected}; }

void requireLive() {
    if (reg::sandboxed())
        throw Fail{"apply_failed", "live system API writes are disabled while THEMIFY_REG_ROOT is set"};
}

// Registry-backed DWORD property. An empty map means a plain integer; unmapped stored values read back raw.
Prop dwordProp(std::string key, std::string comp, const wchar_t* path, const wchar_t* name, DwordMap map,
               unsigned notify) {
    std::string type = "int";
    if (!map.empty() && map[0].first.is_boolean()) type = "bool";
    else if (!map.empty()) {
        type = "enum:";
        for (auto& [v, d] : map) type += v.get<std::string>() + (&v == &map.back().first ? "" : ",");
    }
    Prop p{std::move(key), std::move(comp), type};
    std::wstring wpath = path, wname = name;
    p.regs = [=](const json&) { return std::vector<RegRef>{{wpath, wname}}; };
    p.read = [=]() -> json {
        auto d = reg::getDword(wpath, wname);
        if (!d) return nullptr;
        for (auto& [v, raw] : map)
            if (raw == *d) return v;
        return *d;
    };
    p.write = [=](const json& v) {
        if (v.is_null()) return reg::remove(wpath, wname);
        if (map.empty()) {
            if (!v.is_number_integer()) throw badValue("an integer");
            return reg::putDword(wpath, wname, (DWORD)v.get<long long>());
        }
        for (auto& [m, raw] : map)
            if (m == v) return reg::putDword(wpath, wname, raw);
        throw badValue(type);
    };
    p.notify = notify;
    return p;
}

bool liveValueExists(const wchar_t* path, const wchar_t* name) {
    return RegGetValueW(HKEY_CURRENT_USER, path, name, RRF_RT_ANY, nullptr, nullptr, nullptr) == ERROR_SUCCESS;
}

void gate(Prop& p, DWORD build, DWORD ubr) {
    const auto& os = osVersion();
    if (os.atLeast(build, ubr)) return;
    p.support = Support::VersionGated;
    p.reason = "requires Windows build " + std::to_string(build) + "." + std::to_string(ubr) + " or later; this is " +
               std::to_string(os.build) + "." + std::to_string(os.ubr);
}

void requireExisting(Prop& p, const wchar_t* path, const wchar_t* name) {
    if (liveValueExists(path, name)) return;
    p.support = Support::VersionGated;
    p.reason = "HKCU\\" + utf8(path) + "\\" + utf8(name) + " is not present on this build";
}

// Rewrites the value's current data: the only reliable way to learn whether this build denies the write.
void probeWritable(Prop& p, const wchar_t* path, const wchar_t* name) {
    DWORD v = 0, size = 4;
    if (RegGetValueW(HKEY_CURRENT_USER, path, name, RRF_RT_REG_DWORD, nullptr, &v, &size) != ERROR_SUCCESS) {
        p.support = Support::Experimental;
        p.reason = "write access could not be probed without changing the value";
        return;
    }
    HKEY k;
    LSTATUS st = RegOpenKeyExW(HKEY_CURRENT_USER, path, 0, KEY_SET_VALUE, &k);
    if (st == ERROR_SUCCESS) {
        st = RegSetValueExW(k, name, 0, REG_DWORD, (BYTE*)&v, 4);
        RegCloseKey(k);
    }
    if (st == ERROR_SUCCESS) return;
    p.support = Support::Unavailable;
    p.reason = "writing HKCU\\" + utf8(path) + "\\" + utf8(name) + " is denied on this build: " + win32Message(st);
}

std::string colorString(BYTE r, BYTE g, BYTE b) {
    char buf[8];
    sprintf_s(buf, "#%02X%02X%02X", r, g, b);
    return buf;
}

COLORREF parseColor(const json& v) {
    static const std::regex re("#[0-9A-Fa-f]{6}");
    if (!v.is_string() || !std::regex_match(v.get<std::string>(), re)) throw badValue("a color \"#RRGGBB\"");
    unsigned rgb = std::stoul(v.get<std::string>().substr(1), nullptr, 16);
    return RGB(rgb >> 16, (rgb >> 8) & 0xFF, rgb & 0xFF);
}

std::wstring wstringValue(const json& v, const char* what) {
    if (!v.is_string()) throw badValue(what);
    return wide(v.get<std::string>());
}

Prop accentColor() {
    Prop p{"native.accentColor", "colors", "color", Support::Experimental,
           "no documented API: writes the DWM and Explorer accent values; the shell AccentPalette is not regenerated"};
    p.regs = [](const json&) {
        return std::vector<RegRef>{{DWM, L"AccentColor"}, {DWM, L"ColorizationColor"},
                                   {DWM, L"ColorizationAfterglow"}, {ACCENT, L"AccentColorMenu"}};
    };
    p.read = []() -> json {
        auto abgr = reg::getDword(DWM, L"AccentColor");
        if (!abgr) return nullptr;
        return colorString(GetRValue(*abgr), GetGValue(*abgr), GetBValue(*abgr));
    };
    p.write = [](const json& v) {
        COLORREF c = parseColor(v);
        DWORD abgr = 0xFF000000 | c, argb = 0xC4000000 | (GetRValue(c) << 16) | (GetGValue(c) << 8) | GetBValue(c);
        reg::putDword(DWM, L"AccentColor", abgr);
        reg::putDword(DWM, L"ColorizationColor", argb);
        reg::putDword(DWM, L"ColorizationAfterglow", argb);
        reg::putDword(ACCENT, L"AccentColorMenu", abgr);
    };
    p.notify = NColor;
    return p;
}

Prop classicContextMenu() {
    Prop p{"native.classicContextMenu", "contextMenu", "bool", Support::Experimental,
           "undocumented COM registration override; takes effect after Explorer restarts", true};
    std::wstring inproc = std::wstring(CLASSIC_CLSID) + L"\\InprocServer32";
    p.regs = [=](const json&) { return std::vector<RegRef>{{inproc, L""}}; };
    p.read = [=]() -> json { return reg::get(inproc, L"").exists; };
    p.write = [=](const json& v) {
        if (!v.is_boolean()) throw badValue("bool");
        if (v.get<bool>()) return reg::putString(inproc, L"", L"");
        reg::remove(inproc, L"");
        SHDeleteEmptyKeyW(HKEY_CURRENT_USER, reg::mapPath(inproc).c_str());
        SHDeleteEmptyKeyW(HKEY_CURRENT_USER, reg::mapPath(CLASSIC_CLSID).c_str());
    };
    return p;
}

const wchar_t* CURSOR_ROLES[] = {L"Arrow",  L"Help",   L"AppStarting", L"Wait",     L"Crosshair", L"IBeam",
                                 L"NWPen",  L"No",     L"SizeNS",      L"SizeWE",   L"SizeNWSE",  L"SizeNESW",
                                 L"SizeAll", L"UpArrow", L"Hand",      L"Pin",      L"Person"};

// {"name": scheme name, "files": {role: path}}; roles left out reset to the system cursor.
Prop cursorScheme() {
    Prop p{"native.cursorScheme", "cursors", "object"};
    p.regs = [](const json&) {
        std::vector<RegRef> r{{CURSORS, L""}};
        for (auto role : CURSOR_ROLES) r.push_back({CURSORS, role});
        return r;
    };
    p.read = []() -> json {
        json files = json::object();
        for (auto role : CURSOR_ROLES)
            if (auto f = reg::getString(CURSORS, role)) files[utf8(role)] = utf8(*f);
        return {{"name", utf8(reg::getString(CURSORS, L"").value_or(L""))}, {"files", files}};
    };
    p.write = [](const json& v) {
        if (!v.is_object()) throw badValue("{name, files}");
        json files = v.value("files", json::object());
        if (!files.is_object()) throw badValue("files to be an object");
        reg::putString(CURSORS, L"", wstringValue(v.value("name", json("")), "name to be a string"));
        for (auto role : CURSOR_ROLES) {
            auto it = files.find(utf8(role));
            reg::putString(CURSORS, role, it == files.end() ? L"" : wstringValue(*it, "file paths"), REG_EXPAND_SZ);
        }
    };
    p.notify = NCursors;
    return p;
}

// {event: wav path}; only the events given are written (and snapshotted).
Prop soundEvents() {
    Prop p{"native.soundEvents", "sounds", "object"};
    auto path = [](const std::string& ev) { return std::wstring(SOUND_APPS) + L"\\" + wide(ev) + L"\\.Current"; };
    p.regs = [=](const json& v) {
        std::vector<RegRef> r;
        if (v.is_object())
            for (auto& [ev, _] : v.items()) r.push_back({path(ev), L""});
        else
            for (auto& ev : reg::subkeys(SOUND_APPS)) r.push_back({path(utf8(ev)), L""});
        return r;
    };
    p.read = [=]() -> json {
        json out = json::object();
        for (auto& ev : reg::subkeys(SOUND_APPS))
            if (auto f = reg::getString(path(utf8(ev)), L"")) out[utf8(ev)] = utf8(*f);
        return out;
    };
    p.write = [=](const json& v) {
        if (!v.is_object()) throw badValue("an object {event: path}");
        for (auto& [ev, file] : v.items()) {
            if (ev.empty() || ev.find('\\') != std::string::npos) throw badValue("event names without '\\'");
            reg::putString(path(ev), L"", wstringValue(file, "file paths"), REG_EXPAND_SZ);
        }
    };
    return p;
}

Prop stringProp(std::string key, std::string comp, const wchar_t* path, const wchar_t* name) {
    Prop p{std::move(key), std::move(comp), "string"};
    std::wstring wpath = path, wname = name;
    p.regs = [=](const json&) { return std::vector<RegRef>{{wpath, wname}}; };
    p.read = [=]() -> json {
        auto s = reg::getString(wpath, wname);
        return s ? json(utf8(*s)) : json(nullptr);
    };
    p.write = [=](const json& v) {
        if (v.is_null()) return reg::remove(wpath, wname);
        reg::putString(wpath, wname, wstringValue(v, "a string"));
    };
    return p;
}

// ---- API-backed properties ----

winrt::com_ptr<IDesktopWallpaper> wallpaper() {
    return winrt::create_instance<IDesktopWallpaper>(CLSID_DesktopWallpaper, CLSCTX_ALL);
}

std::wstring takeString(LPWSTR s) {
    std::wstring out = s ? s : L"";
    CoTaskMemFree(s);
    return out;
}

const std::pair<const char*, DESKTOP_WALLPAPER_POSITION> POSITIONS[] = {
    {"center", DWPOS_CENTER}, {"tile", DWPOS_TILE}, {"stretch", DWPOS_STRETCH},
    {"fit", DWPOS_FIT},       {"fill", DWPOS_FILL}, {"span", DWPOS_SPAN}};

std::vector<Prop> wallpaperProps() {
    std::vector<Prop> v;
    Prop images{"native.wallpaperImages", "wallpaper", "object"};
    images.read = []() -> json {
        auto w = wallpaper();
        UINT n = 0;
        winrt::check_hresult(w->GetMonitorDevicePathCount(&n));
        json out = json::object();
        for (UINT i = 0; i < n; ++i) {
            LPWSTR id = nullptr, file = nullptr;
            if (FAILED(w->GetMonitorDevicePathAt(i, &id))) continue;
            std::wstring monitor = takeString(id);
            if (SUCCEEDED(w->GetWallpaper(monitor.c_str(), &file))) out[utf8(monitor)] = utf8(takeString(file));
        }
        return out;
    };
    images.write = [](const json& v) {
        if (!v.is_object()) throw badValue("an object {monitorDevicePath|\"*\": imagePath}");
        requireLive();
        auto w = wallpaper();
        for (auto& [monitor, file] : v.items()) {
            std::wstring m = wide(monitor), f = wstringValue(file, "image paths");
            winrt::check_hresult(w->SetWallpaper(monitor == "*" ? nullptr : m.c_str(), f.c_str()));
        }
    };
    v.push_back(images);

    Prop pos{"native.wallpaperPosition", "wallpaper", "enum:center,tile,stretch,fit,fill,span"};
    pos.read = []() -> json {
        DESKTOP_WALLPAPER_POSITION p;
        winrt::check_hresult(wallpaper()->GetPosition(&p));
        for (auto& [name, value] : POSITIONS)
            if (value == p) return name;
        return (int)p;
    };
    pos.write = [type = pos.type](const json& v) {
        for (auto& [name, value] : POSITIONS)
            if (v == name) {
                requireLive();
                return winrt::check_hresult(wallpaper()->SetPosition(value));
            }
        throw badValue(type);
    };
    v.push_back(pos);

    Prop bg{"native.backgroundColor", "wallpaper", "color"};
    bg.read = []() -> json {
        COLORREF c;
        winrt::check_hresult(wallpaper()->GetBackgroundColor(&c));
        return colorString(GetRValue(c), GetGValue(c), GetBValue(c));
    };
    bg.write = [](const json& v) {
        COLORREF c = parseColor(v);
        requireLive();
        winrt::check_hresult(wallpaper()->SetBackgroundColor(c));
    };
    v.push_back(bg);

    Prop folder{"native.slideshowFolder", "wallpaper", "string"};
    folder.read = []() -> json {
        auto w = wallpaper();
        DESKTOP_SLIDESHOW_STATE state;
        winrt::check_hresult(w->GetStatus(&state));
        if (!(state & DSS_SLIDESHOW)) return "";
        winrt::com_ptr<IShellItemArray> items;
        winrt::com_ptr<IShellItem> item;
        LPWSTR path = nullptr;
        winrt::check_hresult(w->GetSlideshow(items.put()));
        winrt::check_hresult(items->GetItemAt(0, item.put()));
        winrt::check_hresult(item->GetDisplayName(SIGDN_FILESYSPATH, &path));
        return utf8(takeString(path));
    };
    folder.write = [](const json& v) {
        std::wstring dir = wstringValue(v, "a folder path (\"\" turns the slideshow off)");
        requireLive();
        auto w = wallpaper();
        if (dir.empty()) { // re-setting each monitor's current image switches back to picture mode
            UINT n = 0;
            winrt::check_hresult(w->GetMonitorDevicePathCount(&n));
            for (UINT i = 0; i < n; ++i) {
                LPWSTR id = nullptr, file = nullptr;
                winrt::check_hresult(w->GetMonitorDevicePathAt(i, &id));
                std::wstring monitor = takeString(id);
                winrt::check_hresult(w->GetWallpaper(monitor.c_str(), &file));
                winrt::check_hresult(w->SetWallpaper(monitor.c_str(), takeString(file).c_str()));
            }
            return;
        }
        winrt::com_ptr<IShellItem> item;
        winrt::com_ptr<IShellItemArray> items;
        winrt::check_hresult(SHCreateItemFromParsingName(dir.c_str(), nullptr, IID_PPV_ARGS(item.put())));
        winrt::check_hresult(SHCreateShellItemArrayFromShellItem(item.get(), IID_PPV_ARGS(items.put())));
        winrt::check_hresult(w->SetSlideshow(items.get()));
    };
    v.push_back(folder);

    Prop interval{"native.slideshowIntervalMs", "wallpaper", "int"};
    interval.read = []() -> json {
        DESKTOP_SLIDESHOW_OPTIONS opt;
        UINT ms = 0;
        winrt::check_hresult(wallpaper()->GetSlideshowOptions(&opt, &ms));
        return ms;
    };
    interval.write = [](const json& v) {
        if (!v.is_number_unsigned()) throw badValue("a positive integer (milliseconds)");
        requireLive();
        auto w = wallpaper();
        DESKTOP_SLIDESHOW_OPTIONS opt;
        UINT ms = 0;
        winrt::check_hresult(w->GetSlideshowOptions(&opt, &ms));
        winrt::check_hresult(w->SetSlideshowOptions(opt, v.get<UINT>()));
    };
    v.push_back(interval);
    return v;
}

Prop taskbarAutoHide() {
    Prop p{"native.taskbarAutoHide", "taskbar", "bool"};
    p.read = []() -> json {
        APPBARDATA abd{sizeof(abd)};
        return (SHAppBarMessage(ABM_GETSTATE, &abd) & ABS_AUTOHIDE) != 0;
    };
    p.write = [](const json& v) {
        if (!v.is_boolean()) throw badValue("bool");
        requireLive();
        APPBARDATA abd{sizeof(abd)};
        abd.hWnd = FindWindowW(L"Shell_TrayWnd", nullptr);
        if (!abd.hWnd) throw Fail{"apply_failed", "taskbar window (Shell_TrayWnd) not found"};
        UINT state = (UINT)SHAppBarMessage(ABM_GETSTATE, &abd);
        abd.lParam = v.get<bool>() ? (state | ABS_AUTOHIDE) : (state & ~ABS_AUTOHIDE);
        SHAppBarMessage(ABM_SETSTATE, &abd);
    };
    return p;
}

Prop spiBool(std::string key, UINT get, UINT set) {
    Prop p{std::move(key), "animations", "bool"};
    p.read = [=]() -> json {
        BOOL b = FALSE;
        if (!SystemParametersInfoW(get, 0, &b, 0)) throwWin32("SystemParametersInfo", GetLastError());
        return b != FALSE;
    };
    p.write = [=](const json& v) {
        if (!v.is_boolean()) throw badValue("bool");
        requireLive();
        if (!SystemParametersInfoW(set, 0, (PVOID)(UINT_PTR)v.get<bool>(), SPIF_UPDATEINIFILE | SPIF_SENDCHANGE))
            throwWin32("SystemParametersInfo", GetLastError());
    };
    return p;
}

Prop minMaxAnimation() {
    Prop p{"native.minMaxAnimation", "animations", "bool"};
    p.read = []() -> json {
        ANIMATIONINFO ai{sizeof(ai)};
        if (!SystemParametersInfoW(SPI_GETANIMATION, sizeof(ai), &ai, 0))
            throwWin32("SystemParametersInfo", GetLastError());
        return ai.iMinAnimate != 0;
    };
    p.write = [](const json& v) {
        if (!v.is_boolean()) throw badValue("bool");
        requireLive();
        ANIMATIONINFO ai{sizeof(ai), v.get<bool>() ? 1 : 0};
        if (!SystemParametersInfoW(SPI_SETANIMATION, sizeof(ai), &ai, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE))
            throwWin32("SystemParametersInfo", GetLastError());
    };
    return p;
}

Prop lockScreenImage() {
    using namespace winrt::Windows::System::UserProfile;
    Prop p{"native.lockScreenImage", "lockScreen", "string", Support::Experimental,
           "set cannot be verified without changing the lock screen; a previous Spotlight/slideshow mode is not "
           "restorable through this API (revert sets the previous image file)"};
    p.read = []() -> json {
        auto uri = LockScreen::OriginalImageFile();
        if (!uri) return nullptr;
        std::wstring url(uri.AbsoluteUri());
        wchar_t path[MAX_PATH];
        DWORD n = MAX_PATH;
        return SUCCEEDED(PathCreateFromUrlW(url.c_str(), path, &n, 0)) ? utf8(path) : utf8(url);
    };
    p.write = [](const json& v) {
        std::wstring path = wstringValue(v, "an image file path");
        requireLive();
        auto file = winrt::Windows::Storage::StorageFile::GetFileFromPathAsync(path).get();
        LockScreen::SetImageFileAsync(file).get();
    };
    try {
        p.read();
    } catch (const winrt::hresult_error& e) {
        char hr[16];
        sprintf_s(hr, "0x%08X", (unsigned)e.code());
        p.support = Support::Unavailable;
        p.reason = std::string("LockScreen API probe failed: ") + hr + " " + utf8(std::wstring(e.message()));
    }
    return p;
}

Prop unavailable(std::string key, std::string comp, std::string type, std::string reason) {
    return Prop{std::move(key), std::move(comp), std::move(type), Support::Unavailable, std::move(reason)};
}

std::vector<Prop> buildCatalog() {
    std::vector<Prop> v;
    auto add = [&](Prop p) -> Prop& { return v.emplace_back(std::move(p)); };

    add(dwordProp("native.appsUseLightTheme", "colors", PERS, L"AppsUseLightTheme", BOOL_MAP, NColor));
    add(dwordProp("native.systemUsesLightTheme", "colors", PERS, L"SystemUsesLightTheme", BOOL_MAP, NColor));
    add(dwordProp("native.enableTransparency", "colors", PERS, L"EnableTransparency", BOOL_MAP, NColor));
    add(accentColor());
    add(dwordProp("native.colorPrevalenceTaskbar", "colors", PERS, L"ColorPrevalence", BOOL_MAP, NColor));
    add(dwordProp("native.colorPrevalenceTitleBars", "colors", DWM, L"ColorPrevalence", BOOL_MAP, NColor));
    add(dwordProp("native.autoAccent", "colors", DESK, L"AutoColorization", BOOL_MAP, NColor));

    for (auto& p : wallpaperProps()) add(p);

    add(dwordProp("native.hideDesktopIcons", "desktop", ADV, L"HideIcons", BOOL_MAP, NAssoc)).requiresRestart = true;
    add(dwordProp("native.showThisPC", "desktopIcons", NSP, L"{20D04FE0-3AEA-1069-A2D8-08002B30309D}",
                  INV_BOOL_MAP, NAssoc));
    add(dwordProp("native.showRecycleBin", "desktopIcons", NSP, L"{645FF040-5081-101B-9F08-00AA002F954E}",
                  INV_BOOL_MAP, NAssoc));

    gate(add(dwordProp("native.taskbarAlignment", "taskbar", ADV, L"TaskbarAl", {{"left", 0}, {"center", 1}}, NTray)),
         22000, 0);
    add(taskbarAutoHide());
    add(dwordProp("native.taskViewButton", "taskbar", ADV, L"ShowTaskViewButton", BOOL_MAP, NTray));
    add(dwordProp("native.searchMode", "taskbar", SEARCH, L"SearchboxTaskbarMode",
                  {{"hidden", 0}, {"icon", 1}, {"box", 2}, {"iconLabel", 3}}, NTray));
    probeWritable(add(dwordProp("native.widgetsButton", "taskbar", ADV, L"TaskbarDa", BOOL_MAP, NTray)), ADV,
                  L"TaskbarDa");
    gate(add(dwordProp("native.taskbarSmallIcons", "taskbar", ADV, L"TaskbarSmallIcons", BOOL_MAP, NTray)), 26100,
         3624);
    gate(add(dwordProp("native.taskbarCombine", "taskbar", ADV, L"TaskbarGlomLevel",
                       {{"always", 0}, {"whenFull", 1}, {"never", 2}}, NTray)),
         22621, 2361);

    requireExisting(add(dwordProp("native.startLayout", "startMenu", ADV, L"Start_Layout",
                                  {{"default", 0}, {"morePins", 1}, {"moreRecommendations", 2}}, NShell)),
                    ADV, L"Start_Layout");
    requireExisting(add(dwordProp("native.startShowRecentlyAdded", "startMenu", START, L"ShowRecentList", BOOL_MAP,
                                  NShell)),
                    START, L"ShowRecentList");
    requireExisting(add(dwordProp("native.startShowMostUsed", "startMenu", START, L"ShowFrequentList", BOOL_MAP,
                                  NShell)),
                    START, L"ShowFrequentList");
    requireExisting(add(dwordProp("native.startShowRecommendations", "startMenu", ADV, L"Start_IrisRecommendations",
                                  BOOL_MAP, NShell)),
                    ADV, L"Start_IrisRecommendations");

    add(dwordProp("native.launchTo", "explorer", ADV, L"LaunchTo", {{"thisPC", 1}, {"home", 2}, {"downloads", 3}},
                  NShell));
    add(dwordProp("native.hideFileExtensions", "explorer", ADV, L"HideFileExt", BOOL_MAP, NShell));
    add(dwordProp("native.showHiddenFiles", "explorer", ADV, L"Hidden", {{true, 1}, {false, 2}}, NShell));
    add(dwordProp("native.compactMode", "explorer", ADV, L"UseCompactMode", BOOL_MAP, NShell));

    add(classicContextMenu());

    add(cursorScheme());
    add(unavailable("native.cursorSize", "cursors", "int",
                    "no documented API: Settings changes the cursor size through an undocumented route"));

    add(stringProp("native.soundSchemeName", "sounds", SCHEMES, L""));
    add(soundEvents());

    add(lockScreenImage());

    add(spiBool("native.clientAreaAnimation", SPI_GETCLIENTAREAANIMATION, SPI_SETCLIENTAREAANIMATION));
    add(minMaxAnimation());
    add(spiBool("native.menuAnimation", SPI_GETMENUANIMATION, SPI_SETMENUANIMATION));
    add(spiBool("native.menuFade", SPI_GETMENUFADE, SPI_SETMENUFADE));
    add(spiBool("native.tooltipAnimation", SPI_GETTOOLTIPANIMATION, SPI_SETTOOLTIPANIMATION));
    add(spiBool("native.tooltipFade", SPI_GETTOOLTIPFADE, SPI_SETTOOLTIPFADE));
    add(spiBool("native.comboBoxAnimation", SPI_GETCOMBOBOXANIMATION, SPI_SETCOMBOBOXANIMATION));
    add(spiBool("native.listBoxSmoothScrolling", SPI_GETLISTBOXSMOOTHSCROLLING, SPI_SETLISTBOXSMOOTHSCROLLING));
    add(spiBool("native.selectionFade", SPI_GETSELECTIONFADE, SPI_SETSELECTIONFADE));

    add(dwordProp("native.toastsEnabled", "notificationCenter", PUSH, L"ToastEnabled", BOOL_MAP, 0));
    return v;
}

// mod.<modId>.<setting> → HKCU\Software\Themify\Mods\<modId>\Settings\<setting>
std::optional<Prop> modProp(const std::string& key) {
    static const std::regex re(R"(mod\.([A-Za-z0-9_-]+)\.(.+))");
    std::smatch m;
    if (!std::regex_match(key, m, re)) return std::nullopt;
    std::wstring path = L"Software\\Themify\\Mods\\" + wide(m[1].str()) + L"\\Settings", name = wide(m[2].str());
    Prop p{key, "mod", "modSetting"};
    p.regs = [=](const json&) { return std::vector<RegRef>{{path, name}}; };
    p.read = [=]() -> json {
        reg::State s = reg::get(path, name);
        if (!s.exists) return nullptr;
        if (auto d = reg::getDword(path, name)) return (int)*d;
        if (auto str = reg::getString(path, name)) return utf8(*str);
        return nullptr;
    };
    p.write = [=](const json& v) {
        if (v.is_null()) reg::remove(path, name);
        else if (v.is_boolean()) reg::putDword(path, name, v.get<bool>() ? 1 : 0);
        else if (v.is_number_integer()) reg::putDword(path, name, (DWORD)v.get<long long>());
        else if (v.is_string()) reg::putString(path, name, wide(v.get<std::string>()));
        else throw badValue("bool, integer, string or null");
    };
    return p;
}

void broadcastSetting(const wchar_t* area) {
    SendMessageTimeoutW(HWND_BROADCAST, WM_SETTINGCHANGE, 0, (LPARAM)area, SMTO_ABORTIFHUNG, 2000, nullptr);
}

// Converts WinRT/JSON exceptions from property code into Fail.
template <class F>
auto guarded(F f) {
    try {
        return f();
    } catch (const winrt::hresult_error& e) {
        char hr[16];
        sprintf_s(hr, "0x%08X", (unsigned)e.code());
        throw Fail{"apply_failed", std::string(hr) + " " + utf8(std::wstring(e.message()))};
    } catch (const json::exception& e) {
        throw Fail{"bad_params", e.what()};
    }
}

} // namespace

const char* supportName(Support s) {
    static const char* names[] = {"Supported", "VersionGated", "Experimental", "Unavailable", "Failed"};
    return names[(int)s];
}

const std::vector<Prop>& nativeProps() {
    static const std::vector<Prop> props = buildCatalog();
    return props;
}

std::optional<Prop> lookup(const std::string& key) {
    for (const auto& p : nativeProps())
        if (p.key == key) return p;
    return modProp(key);
}

json readValue(const Prop& p) { return guarded([&] { return p.read(); }); }

void writeValue(const Prop& p, const json& v) {
    guarded([&] { p.write(v); });
}

json snapshot(const Prop& p, const json& intended) {
    return guarded([&]() -> json {
        if (!p.regs) return {{"value", p.read()}};
        json regs = json::array();
        for (auto& r : p.regs(intended)) regs.push_back(reg::snapshot(r.path, r.name));
        return regs;
    });
}

void restore(const Prop& p, const json& snap) {
    guarded([&] {
        if (!p.regs) return p.write(snap.at("value"));
        for (auto& r : snap) reg::restore(r);
    });
}

bool matches(const Prop& p, const json& snap) {
    return guarded([&] {
        if (!p.regs) return p.read() == snap.at("value");
        return std::all_of(snap.begin(), snap.end(), [](const json& r) { return reg::matches(r); });
    });
}

void notifyChanged(const std::vector<std::string>& keys) {
    unsigned bits = 0;
    std::set<std::string> mods;
    for (auto& k : keys) {
        if (k.starts_with("mod.")) mods.insert(k.substr(4, k.find('.', 4) - 4));
        else if (auto p = lookup(k)) bits |= p->notify;
    }
    for (auto& id : mods) {
        HANDLE e = OpenEventW(EVENT_MODIFY_STATE, FALSE, (L"Local\\Themify.Mod." + wide(id) + L".SettingsChanged").c_str());
        if (e) {
            SetEvent(e);
            CloseHandle(e);
        }
    }
    if (reg::sandboxed()) return;
    if (bits & NColor) broadcastSetting(L"ImmersiveColorSet");
    if (bits & NTray) broadcastSetting(L"TraySettings");
    if (bits & NShell) broadcastSetting(nullptr);
    if (bits & NAssoc) SHChangeNotify(SHCNE_ASSOCCHANGED, SHCNF_IDLIST, nullptr, nullptr);
    if (bits & NCursors) SystemParametersInfoW(SPI_SETCURSORS, 0, nullptr, SPIF_SENDCHANGE);
}

json capabilities() {
    static const char* ids[] = {"taskbar",   "startMenu",    "explorer", "windows",    "notificationCenter",
                                "quickSettings", "contextMenu", "desktop", "wallpaper", "desktopIcons",
                                "cursors",   "sounds",       "lockScreen", "animations", "colors"};
    json comps = json::array();
    for (auto id : ids) {
        json props = json::array();
        for (const auto& p : nativeProps()) {
            if (p.component != id) continue;
            json j{{"key", p.key}, {"type", p.type}, {"support", supportName(p.support)},
                   {"requiresElevation", false}, {"requiresRestart", p.requiresRestart}};
            if (!p.reason.empty()) j["reason"] = p.reason;
            props.push_back(j);
        }
        comps.push_back({{"id", id}, {"properties", props}});
    }
    return {{"components", comps}};
}

} // namespace themify
