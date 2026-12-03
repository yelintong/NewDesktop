// Injector.cpp —— 把指定 DLL 注入目标进程（x64）
// 编译：cl /nologo /EHsc /O2 /utf-8 Injector.cpp /link ole32.lib
#include <windows.h>
#include <cstdio>
#include <cstdlib>

int wmain(int argc, wchar_t* argv[])
{
    if (argc < 3)
    {
        wprintf(L"用法: Injector.exe <pid> <dll路径>\n");
        return 1;
    }

    DWORD pid = (DWORD)wcstoul(argv[1], nullptr, 10);
    const wchar_t* dllPath = argv[2];

    if (GetFileAttributesW(dllPath) == INVALID_FILE_ATTRIBUTES)
    {
        wprintf(L"找不到 DLL: %s\n", dllPath);
        return 2;
    }

    HANDLE hProc = OpenProcess(PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION |
                               PROCESS_VM_OPERATION | PROCESS_VM_WRITE, FALSE, pid);
    if (!hProc)
    {
        wprintf(L"OpenProcess 失败, err=%lu（试试用管理员运行）\n", GetLastError());
        return 3;
    }

    size_t bytes = (wcslen(dllPath) + 1) * sizeof(wchar_t);
    void* remote = VirtualAllocEx(hProc, nullptr, bytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!remote)
    {
        wprintf(L"VirtualAllocEx 失败, err=%lu\n", GetLastError());
        CloseHandle(hProc);
        return 4;
    }

    if (!WriteProcessMemory(hProc, remote, dllPath, bytes, nullptr))
    {
        wprintf(L"WriteProcessMemory 失败, err=%lu\n", GetLastError());
        VirtualFreeEx(hProc, remote, 0, MEM_RELEASE);
        CloseHandle(hProc);
        return 5;
    }

    HMODULE k32 = GetModuleHandleW(L"kernel32.dll");
    auto loadLib = (LPTHREAD_START_ROUTINE)GetProcAddress(k32, "LoadLibraryW");

    HANDLE th = CreateRemoteThread(hProc, nullptr, 0, loadLib, remote, 0, nullptr);
    if (!th)
    {
        wprintf(L"CreateRemoteThread 失败, err=%lu\n", GetLastError());
        VirtualFreeEx(hProc, remote, 0, MEM_RELEASE);
        CloseHandle(hProc);
        return 6;
    }

    DWORD wait = WaitForSingleObject(th, 15000);
    DWORD exitCode = 0;
    GetExitCodeThread(th, &exitCode);
    wprintf(L"注入完成: wait=%lu, LoadLibrary 返回=0x%p\n", wait, (void*)(ULONG_PTR)exitCode);

    CloseHandle(th);
    VirtualFreeEx(hProc, remote, 0, MEM_RELEASE);
    CloseHandle(hProc);
    return 0;
}
