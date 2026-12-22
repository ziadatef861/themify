// Themify's implementation of the public WindhawkUtils helpers used by mods.
#pragma once

#include <windows.h>
#include <commctrl.h>

#include <memory>
#include <string>
#include <string_view>
#include <type_traits>
#include <utility>
#include <vector>

namespace WindhawkUtils {

template <typename Prototype>
inline BOOL SetFunctionHook(Prototype* targetFunction, Prototype* hookFunction, Prototype** originalFunction) {
    return Wh_SetFunctionHook((void*)targetFunction, (void*)hookFunction, (void**)originalFunction);
}

class StringSetting {
   public:
    StringSetting() = default;
    explicit StringSetting(PCWSTR value) : m_value(value) {}
    StringSetting(StringSetting&& other) noexcept : m_value(std::exchange(other.m_value, nullptr)) {}
    StringSetting& operator=(StringSetting&& other) noexcept {
        if (this != &other) {
            reset();
            m_value = std::exchange(other.m_value, nullptr);
        }
        return *this;
    }
    StringSetting(const StringSetting&) = delete;
    StringSetting& operator=(const StringSetting&) = delete;
    ~StringSetting() { reset(); }

    template <typename... Args>
    static StringSetting make(PCWSTR valueName, Args... args) {
        return StringSetting(Wh_GetStringSetting(valueName, args...));
    }

    PCWSTR get() const { return m_value; }
    operator PCWSTR() const { return m_value; }

   private:
    void reset() {
        if (m_value) Wh_FreeStringSetting(std::exchange(m_value, nullptr));
    }
    PCWSTR m_value = nullptr;
};

struct SYMBOL_HOOK {
    std::vector<std::wstring_view> symbols;
    void** pOriginalFunction = nullptr;
    void* hookFunction = nullptr;
    bool optional = false;

    SYMBOL_HOOK() = default;

    template <typename Prototype>
    SYMBOL_HOOK(std::vector<std::wstring_view> symbols,
                Prototype** originalFunction,
                std::type_identity_t<Prototype*> hookFunction = nullptr,
                bool optional = false)
        : symbols(std::move(symbols)),
          pOriginalFunction((void**)originalFunction),
          hookFunction((void*)hookFunction),
          optional(optional) {}
};

// Resolves every hook first; if a required symbol is missing nothing is hooked,
// the mod is reported Failed ("Symbols unavailable for <module> <version>") and false is returned.
inline bool HookSymbols(HMODULE module, const SYMBOL_HOOK* symbolHooks, size_t symbolHooksCount) {
    if (!module) {
        Wh_Log(L"HookSymbols: null module");
        return false;
    }
    std::vector<void*> addresses(symbolHooksCount);
    bool missing = false;
    for (size_t i = 0; i < symbolHooksCount; i++) {
        for (auto symbol : symbolHooks[i].symbols) {
            std::wstring name(symbol);
            if ((addresses[i] = Tmrt_FindSymbol(WH_MOD_ID, module, name.c_str()))) break;
        }
        if (!addresses[i] && !symbolHooks[i].optional) {
            missing = true;
            Wh_Log(L"Symbol not found: %.*s", (int)(symbolHooks[i].symbols.empty() ? 0 : symbolHooks[i].symbols[0].size()),
                   symbolHooks[i].symbols.empty() ? L"" : symbolHooks[i].symbols[0].data());
        }
    }
    if (missing) {
        std::wstring error = L"Symbols unavailable for ";
        error += Tmrt_ModuleVersionString(module);
        Tmrt_ReportError(WH_MOD_ID, error.c_str());
        return false;
    }
    for (size_t i = 0; i < symbolHooksCount; i++) {
        if (!addresses[i]) continue;
        if (symbolHooks[i].hookFunction) {
            Wh_SetFunctionHook(addresses[i], symbolHooks[i].hookFunction, symbolHooks[i].pOriginalFunction);
        } else if (symbolHooks[i].pOriginalFunction) {
            *symbolHooks[i].pOriginalFunction = addresses[i];
        }
    }
    return true;
}

template <size_t N>
inline bool HookSymbols(HMODULE module, const SYMBOL_HOOK (&symbolHooks)[N]) {
    return HookSymbols(module, symbolHooks, N);
}

typedef LRESULT(CALLBACK* WH_SUBCLASSPROC)(HWND hWnd, UINT uMsg, WPARAM wParam, LPARAM lParam, DWORD_PTR dwRefData);

namespace detail {
inline LRESULT CALLBACK SubclassProcWrapper(HWND hWnd, UINT uMsg, WPARAM wParam, LPARAM lParam, UINT_PTR uIdSubclass, DWORD_PTR dwRefData) {
    return ((WH_SUBCLASSPROC)uIdSubclass)(hWnd, uMsg, wParam, lParam, dwRefData);
}

struct RunOnWindowThreadParam {
    void (*proc)(void*);
    void* param;
};

inline UINT RunOnWindowThreadMessage() {
    static const UINT msg = RegisterWindowMessageW(L"Themify_RunOnWindowThread_" WH_MOD_ID);
    return msg;
}

inline LRESULT CALLBACK RunOnWindowThreadHook(int nCode, WPARAM wParam, LPARAM lParam) {
    if (nCode == HC_ACTION) {
        auto* cwp = (const CWPSTRUCT*)lParam;
        if (cwp->message == RunOnWindowThreadMessage() && cwp->wParam == 0x7e3a1d) {
            auto* p = (RunOnWindowThreadParam*)cwp->lParam;
            p->proc(p->param);
        }
    }
    return CallNextHookEx(nullptr, nCode, wParam, lParam);
}

// Runs proc(param) synchronously on the thread that owns hWnd.
inline bool RunOnWindowThread(HWND hWnd, void (*proc)(void*), void* param) {
    DWORD threadId = GetWindowThreadProcessId(hWnd, nullptr);
    if (!threadId) return false;
    if (threadId == GetCurrentThreadId()) {
        proc(param);
        return true;
    }
    HHOOK hook = SetWindowsHookExW(WH_CALLWNDPROC, RunOnWindowThreadHook, nullptr, threadId);
    if (!hook) return false;
    RunOnWindowThreadParam p{proc, param};
    SendMessageW(hWnd, RunOnWindowThreadMessage(), 0x7e3a1d, (LPARAM)&p);
    UnhookWindowsHookEx(hook);
    return true;
}
}  // namespace detail

inline bool SetWindowSubclassFromAnyThread(HWND hWnd, WH_SUBCLASSPROC pfnSubclass, DWORD_PTR dwRefData) {
    struct Args {
        HWND hWnd;
        WH_SUBCLASSPROC proc;
        DWORD_PTR ref;
        BOOL result;
    } a{hWnd, pfnSubclass, dwRefData, FALSE};
    detail::RunOnWindowThread(hWnd, [](void* p) {
        auto* a = (Args*)p;
        a->result = SetWindowSubclass(a->hWnd, detail::SubclassProcWrapper, (UINT_PTR)a->proc, a->ref);
    }, &a);
    return a.result;
}

inline bool RemoveWindowSubclassFromAnyThread(HWND hWnd, WH_SUBCLASSPROC pfnSubclass) {
    struct Args {
        HWND hWnd;
        WH_SUBCLASSPROC proc;
        BOOL result;
    } a{hWnd, pfnSubclass, FALSE};
    detail::RunOnWindowThread(hWnd, [](void* p) {
        auto* a = (Args*)p;
        a->result = RemoveWindowSubclass(a->hWnd, detail::SubclassProcWrapper, (UINT_PTR)a->proc);
    }, &a);
    return a.result;
}

}  // namespace WindhawkUtils
