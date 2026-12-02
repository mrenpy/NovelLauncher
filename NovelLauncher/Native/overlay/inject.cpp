// inject.cpp — мини-инжектор: LoadLibrary нашей overlay.dll в чужой процесс.
// Отдельный exe, собранный под обе битности: для x86-игры адрес LoadLibraryW
// берём из своего же (x86) kernel32 — он совпадает с целевым процессом.
//
//   nl_inject_xNN.exe <pid> <abs_path_to_overlay_dll>
// Код выхода: 0 — успех.

#include <windows.h>
#include <stdio.h>

int wmain(int argc, wchar_t** argv)
{
    if (argc < 3) { wprintf(L"usage: inject <pid> <dll>\n"); return 2; }

    DWORD pid = (DWORD)_wtoi(argv[1]);
    const wchar_t* dll = argv[2];
    size_t bytes = (wcslen(dll) + 1) * sizeof(wchar_t);

    HANDLE h = OpenProcess(PROCESS_CREATE_THREAD | PROCESS_QUERY_INFORMATION |
                           PROCESS_VM_OPERATION | PROCESS_VM_WRITE | PROCESS_VM_READ,
                           FALSE, pid);
    if (!h) { wprintf(L"OpenProcess failed %u\n", GetLastError()); return 3; }

    void* remote = VirtualAllocEx(h, NULL, bytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!remote) { wprintf(L"VirtualAllocEx failed %u\n", GetLastError()); return 4; }

    if (!WriteProcessMemory(h, remote, dll, bytes, NULL))
    { wprintf(L"WriteProcessMemory failed %u\n", GetLastError()); return 5; }

    LPTHREAD_START_ROUTINE loadLib =
        (LPTHREAD_START_ROUTINE)GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "LoadLibraryW");
    if (!loadLib) { wprintf(L"LoadLibraryW addr failed\n"); return 6; }

    HANDLE th = CreateRemoteThread(h, NULL, 0, loadLib, remote, 0, NULL);
    if (!th) { wprintf(L"CreateRemoteThread failed %u\n", GetLastError()); return 7; }

    WaitForSingleObject(th, 15000);
    DWORD code = 0;
    GetExitCodeThread(th, &code);

    VirtualFreeEx(h, remote, 0, MEM_RELEASE);
    CloseHandle(th);
    CloseHandle(h);

    wprintf(code ? L"injected (module=0x%x)\n" : L"LoadLibrary returned NULL\n", code);
    return code ? 0 : 8;
}
