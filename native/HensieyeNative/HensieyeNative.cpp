// Hensieye native host (C++). P/Invoke from C#; parallels Gemini gemini_native.node boundary.
#include <windows.h>

#if defined(__GNUC__)
#define HY_EXPORT extern "C" __attribute__((dllexport))
#else
#define HY_EXPORT extern "C" __declspec(dllexport)
#endif

HY_EXPORT int WINAPI HensieyeNative_Ping(void)
{
    return 7;
}

BOOL APIENTRY DllMain(HMODULE, DWORD, LPVOID)
{
    return TRUE;
}