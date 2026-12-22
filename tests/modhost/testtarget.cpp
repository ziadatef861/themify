// Test target for the mod host tests:
//   ThemifyTestTarget.exe <stateFile> <testLib.dll> [--crash-when-injected] [--deny-inject] [--signed-only]
//                         [--spawn <exe> <childStateFile>]...
// Writes its observable state every 100 ms; the test mod hooks TestTarget_Add.
//   --deny-inject   the process DACL allows only query/synchronize/terminate, so injection fails
//   --signed-only   enables the "Microsoft-signed binaries only" mitigation (after loading the test lib)
//   --spawn         once the runtime is loaded here, starts <exe> <childStateFile> <testLib.dll> with CreateProcessW
// "rt0"/"add0" are taken first thing in wmain: true/105 there means the runtime and the mod's hook
// were in place before the process's own code ran.
#include <windows.h>
#include <aclapi.h>
#include <sddl.h>

#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

extern "C" __declspec(dllexport) __declspec(noinline) int TestTarget_Add(int a, int b) {
    volatile int r = a + b;
    return r;
}

int wmain(int argc, wchar_t** argv) {
    bool rt0 = GetModuleHandleW(L"themify_modrt.dll") != nullptr;
    int add0 = TestTarget_Add(2, 3);
    if (argc < 3) return 2;
    bool crash = false, deny = false, signedOnly = false;
    std::vector<std::pair<std::wstring, std::wstring>> spawn;
    for (int i = 3; i < argc; i++) {
        if (!wcscmp(argv[i], L"--crash-when-injected")) crash = true;
        else if (!wcscmp(argv[i], L"--deny-inject")) deny = true;
        else if (!wcscmp(argv[i], L"--signed-only")) signedOnly = true;
        else if (!wcscmp(argv[i], L"--spawn") && i + 2 < argc) spawn.push_back({argv[i + 1], argv[i + 2]}), i += 2;
    }
    if (deny) {
        PSECURITY_DESCRIPTOR sd = nullptr;
        // Everyone: query (full + limited) + synchronize + terminate (0x101401); no VM/thread-creation rights.
        if (ConvertStringSecurityDescriptorToSecurityDescriptorW(L"D:(A;;0x101401;;;WD)", SDDL_REVISION_1, &sd, nullptr)) {
            BOOL present, defaulted;
            PACL dacl = nullptr;
            GetSecurityDescriptorDacl(sd, &present, &dacl, &defaulted);
            SetSecurityInfo(GetCurrentProcess(), SE_KERNEL_OBJECT, DACL_SECURITY_INFORMATION, nullptr, nullptr, dacl, nullptr);
            LocalFree(sd);
        }
    }
    HMODULE lib = LoadLibraryW(argv[2]);
    auto libCall = lib ? (int (*)(int))GetProcAddress(lib, "TestLib_Call") : nullptr;
    if (signedOnly) {
        PROCESS_MITIGATION_BINARY_SIGNATURE_POLICY p{};
        p.MicrosoftSignedOnly = 1;
        SetProcessMitigationPolicy(ProcessSignaturePolicy, &p, sizeof(p));
    }
    DWORD ac = 0, size;
    GetTokenInformation(GetCurrentProcessToken(), TokenIsAppContainer, &ac, sizeof(ac), &size);
    std::vector<DWORD> children;
    for (;;) {
        bool rt = GetModuleHandleW(L"themify_modrt.dll") != nullptr;
        if (crash && rt) {
            Sleep(500);
            *(volatile int*)nullptr = 1;
        }
        if (rt && !spawn.empty()) {
            Sleep(2500);  // let the runtime install its hook (and pass the host's 2 s margin)
            for (auto& [exe, state] : spawn) {
                std::wstring cmd = L"\"" + exe + L"\" \"" + state + L"\" \"" + argv[2] + L"\"";
                STARTUPINFOW si{sizeof(si)};
                PROCESS_INFORMATION pi;
                if (CreateProcessW(exe.c_str(), cmd.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr, nullptr, &si, &pi)) {
                    children.push_back(pi.dwProcessId);
                    CloseHandle(pi.hThread);
                    CloseHandle(pi.hProcess);
                }
            }
            spawn.clear();
        }
        wchar_t tmp[MAX_PATH];
        swprintf(tmp, MAX_PATH, L"%s.tmp", argv[1]);
        if (FILE* f = _wfopen(tmp, L"w")) {
            fprintf(f, "{\"pid\": %lu, \"add\": %d, \"lib\": %d, \"rt\": %s, \"ac\": %s, \"rt0\": %s, \"add0\": %d, \"children\": [",
                    GetCurrentProcessId(), TestTarget_Add(2, 3), libCall ? libCall(1) : -1, rt ? "true" : "false",
                    ac ? "true" : "false", rt0 ? "true" : "false", add0);
            for (size_t i = 0; i < children.size(); i++) fprintf(f, "%s%lu", i ? ", " : "", children[i]);
            fprintf(f, "]}\n");
            fclose(f);
            MoveFileExW(tmp, argv[1], MOVEFILE_REPLACE_EXISTING);
        }
        Sleep(100);
    }
}
