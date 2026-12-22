// Test helper: runs a program inside a real AppContainer.
//   aclaunch.exe <profile> [rx:<dir>|rw:<dir>]... -- <exe> [args...]   prints the child's pid
//   aclaunch.exe --delete <profile>
// The profile is created with CreateAppContainerProfile; the dirs get an ACE for its SID
// (rw: also a low mandatory label, so the low-integrity child can write).
#include <windows.h>
#include <aclapi.h>
#include <sddl.h>
#include <userenv.h>

#include <cstdio>
#include <string>

static bool Grant(PSID sid, const wchar_t* path, bool write) {
    PACL dacl = nullptr, newDacl = nullptr;
    PSECURITY_DESCRIPTOR sd = nullptr;
    if (GetNamedSecurityInfoW(path, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, nullptr, nullptr, &dacl, nullptr, &sd)) return false;
    EXPLICIT_ACCESSW ea{};
    ea.grfAccessPermissions = FILE_GENERIC_READ | FILE_GENERIC_EXECUTE | (write ? FILE_GENERIC_WRITE | DELETE : 0);
    ea.grfAccessMode = GRANT_ACCESS;
    ea.grfInheritance = SUB_CONTAINERS_AND_OBJECTS_INHERIT;
    ea.Trustee.TrusteeForm = TRUSTEE_IS_SID;
    ea.Trustee.ptstrName = (LPWSTR)sid;
    bool ok = !SetEntriesInAclW(1, &ea, dacl, &newDacl) &&
              !SetNamedSecurityInfoW((LPWSTR)path, SE_FILE_OBJECT, DACL_SECURITY_INFORMATION, nullptr, nullptr, newDacl, nullptr);
    if (ok && write) {
        PSECURITY_DESCRIPTOR label = nullptr;
        PACL sacl = nullptr;
        BOOL present, defaulted;
        ok = ConvertStringSecurityDescriptorToSecurityDescriptorW(L"S:(ML;OICI;NW;;;LW)", SDDL_REVISION_1, &label, nullptr) &&
             GetSecurityDescriptorSacl(label, &present, &sacl, &defaulted) &&
             !SetNamedSecurityInfoW((LPWSTR)path, SE_FILE_OBJECT, LABEL_SECURITY_INFORMATION, nullptr, nullptr, nullptr, sacl);
        LocalFree(label);
    }
    LocalFree(newDacl);
    LocalFree(sd);
    return ok;
}

int wmain(int argc, wchar_t** argv) {
    if (argc == 3 && !wcscmp(argv[1], L"--delete")) {
        HRESULT hr = DeleteAppContainerProfile(argv[2]);
        return SUCCEEDED(hr) || hr == HRESULT_FROM_WIN32(ERROR_NOT_FOUND) ? 0 : 1;
    }
    if (argc < 4) return 2;
    PSID sid = nullptr;
    HRESULT hr = CreateAppContainerProfile(argv[1], argv[1], argv[1], nullptr, 0, &sid);
    if (hr == HRESULT_FROM_WIN32(ERROR_ALREADY_EXISTS)) hr = DeriveAppContainerSidFromAppContainerName(argv[1], &sid);
    if (FAILED(hr)) return fwprintf(stderr, L"AppContainer profile failed 0x%08lX\n", hr), 1;
    int i = 2;
    for (; i < argc && wcscmp(argv[i], L"--"); i++) {
        bool write = !wcsncmp(argv[i], L"rw:", 3);
        if (!Grant(sid, argv[i] + 3, write)) return fwprintf(stderr, L"grant failed: %s\n", argv[i]), 1;
    }
    std::wstring cmd;
    for (int j = i + 1; j < argc; j++) cmd += (j > i + 1 ? L" \"" : L"\"") + std::wstring(argv[j]) + L"\"";
    if (cmd.empty()) return 2;

    SECURITY_CAPABILITIES caps{sid};
    SIZE_T size = 0;
    InitializeProcThreadAttributeList(nullptr, 1, 0, &size);
    auto* list = (LPPROC_THREAD_ATTRIBUTE_LIST)HeapAlloc(GetProcessHeap(), 0, size);
    STARTUPINFOEXW si{};
    si.StartupInfo.cb = sizeof(si);
    si.lpAttributeList = list;
    PROCESS_INFORMATION pi;
    if (!InitializeProcThreadAttributeList(list, 1, 0, &size) ||
        !UpdateProcThreadAttribute(list, 0, PROC_THREAD_ATTRIBUTE_SECURITY_CAPABILITIES, &caps, sizeof(caps), nullptr, nullptr) ||
        !CreateProcessW(nullptr, cmd.data(), nullptr, nullptr, FALSE, EXTENDED_STARTUPINFO_PRESENT | CREATE_NO_WINDOW, nullptr,
                        nullptr, &si.StartupInfo, &pi))
        return fwprintf(stderr, L"CreateProcess failed, error %lu\n", GetLastError()), 1;
    wprintf(L"%lu\n", pi.dwProcessId);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    FreeSid(sid);
    return 0;
}
