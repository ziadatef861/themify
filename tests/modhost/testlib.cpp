// ThemifyTestLib.dll: a module with a non-exported function that the test mod
// resolves through its PDB (local, built with -gcodeview). V2 renames it, to
// simulate a Windows update that removes a symbol.
#include <windows.h>

#ifndef TESTLIB_V2
extern "C" __attribute__((noinline, used)) int TestLib_Internal(int x) {
    volatile int r = x * 10;
    return r;
}
#define INTERNAL TestLib_Internal
#else
extern "C" __attribute__((noinline, used)) int TestLib_Internal2(int x) {
    volatile int r = x * 10;
    return r;
}
#define INTERNAL TestLib_Internal2
#endif

extern "C" __declspec(dllexport) int TestLib_Call(int x) { return INTERNAL(x); }
