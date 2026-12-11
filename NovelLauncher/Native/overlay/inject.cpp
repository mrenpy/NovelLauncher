// inject.cpp — мини-инжектор: LoadLibrary нашей overlay.dll в чужой процесс.
// Отдельный exe, собранный под обе битности: для x86-игры адрес LoadLibraryW
// берём из своего же (x86) kernel32 — он совпадает с целевым процессом.
//
//   nl_inject_xNN.exe <pid> <abs_path_to_overlay_dll>
// Код выхода: 0 — успех.

#include <windows.h>
#include <tlhelp32.h>
#include <stdio.h>
#include <stdlib.h>
#include <wchar.h>

namespace {

class UniqueHandle
{
    HANDLE h_ = NULL;
public:
    explicit UniqueHandle(HANDLE h = NULL) : h_(h) {}
    ~UniqueHandle() { reset(); }
    UniqueHandle(const UniqueHandle&) = delete;
    UniqueHandle& operator=(const UniqueHandle&) = delete;

    HANDLE get() const { return h_; }
    bool valid() const { return h_ != NULL && h_ != INVALID_HANDLE_VALUE; }
    void reset(HANDLE h = NULL)
    {
        if (valid()) CloseHandle(h_);
        h_ = h;
    }
};

class RemoteMem
{
    HANDLE proc_ = NULL;
    void*  ptr_  = nullptr;
public:
    RemoteMem(HANDLE proc, void* ptr) : proc_(proc), ptr_(ptr) {}
    ~RemoteMem() { free(); }
    RemoteMem(const RemoteMem&) = delete;
    RemoteMem& operator=(const RemoteMem&) = delete;

    void* get() const { return ptr_; }
    bool valid() const { return ptr_ != nullptr; }

    // Отдать владение без освобождения (при таймауте LoadLibraryW может ещё читать буфер).
    void release() { ptr_ = nullptr; }

    void free()
    {
        if (proc_ && ptr_)
        {
            VirtualFreeEx(proc_, ptr_, 0, MEM_RELEASE);
            ptr_ = nullptr;
        }
    }
};

static bool BitnessMatches(HANDLE targetProc)
{
    typedef BOOL (WINAPI* PFN_IsWow64Process2)(HANDLE, USHORT*, USHORT*);
    HMODULE k32 = GetModuleHandleW(L"kernel32.dll");
    PFN_IsWow64Process2 pIsWow64_2 =
        k32 ? (PFN_IsWow64Process2)GetProcAddress(k32, "IsWow64Process2") : nullptr;

    if (pIsWow64_2)
    {
        USHORT procMachine = IMAGE_FILE_MACHINE_UNKNOWN;
        USHORT nativeMachine = IMAGE_FILE_MACHINE_UNKNOWN;
        if (pIsWow64_2(targetProc, &procMachine, &nativeMachine))
        {
            USHORT targetMachine =
                (procMachine != IMAGE_FILE_MACHINE_UNKNOWN) ? procMachine : nativeMachine;
#ifdef _WIN64
            return targetMachine == IMAGE_FILE_MACHINE_AMD64;
#else
            return targetMachine == IMAGE_FILE_MACHINE_I386;
#endif
        }
    }

    BOOL selfWow = FALSE, targetWow = FALSE;
    if (!IsWow64Process(GetCurrentProcess(), &selfWow) || !IsWow64Process(targetProc, &targetWow))
        return true; // не смогли проверить — не блокируем зря
    return selfWow == targetWow;
}

static const wchar_t* BaseName(const wchar_t* path)
{
    const wchar_t* last = path;
    for (const wchar_t* p = path; *p; ++p)
        if (*p == L'\\' || *p == L'/') last = p + 1;
    return last;
}

/// Проверяет реальную загрузку DLL в целевом процессе (без усечения 64-битного HMODULE).
static bool IsModuleLoaded(DWORD pid, const wchar_t* fullPath)
{
    const wchar_t* base = BaseName(fullPath);
    for (int attempt = 0; attempt < 5; ++attempt)
    {
        UniqueHandle snap(CreateToolhelp32Snapshot(TH32CS_SNAPMODULE, pid));
        if (!snap.valid())
        {
            if (GetLastError() == ERROR_BAD_LENGTH)
            {
                Sleep(20);
                continue;
            }
            return false;
        }

        MODULEENTRY32W me = {};
        me.dwSize = sizeof(me);
        if (Module32FirstW(snap.get(), &me))
        {
            do
            {
                if (_wcsicmp(me.szExePath, fullPath) == 0 || _wcsicmp(me.szModule, base) == 0)
                    return true;
            }
            while (Module32NextW(snap.get(), &me));
        }
        return false;
    }
    return false;
}

} // namespace

int wmain(int argc, wchar_t** argv)
{
    if (argc < 3) { wprintf(L"usage: overlay_helper <pid> <module>\n"); return 2; }

    wchar_t* endPtr = nullptr;
    unsigned long rawPid = wcstoul(argv[1], &endPtr, 10);
    if (!endPtr || *endPtr != L'\0' || rawPid == 0)
    {
        wprintf(L"invalid pid\n");
        return 2;
    }
    DWORD pid = (DWORD)rawPid;

    const wchar_t* dllArg = argv[2];
    if (!dllArg[0]) { wprintf(L"invalid module path\n"); return 2; }

    wchar_t fullDll[MAX_PATH];
    DWORD fullLen = GetFullPathNameW(dllArg, MAX_PATH, fullDll, nullptr);
    const wchar_t* dll = (fullLen > 0 && fullLen < MAX_PATH) ? fullDll : dllArg;
    size_t bytes = (wcslen(dll) + 1) * sizeof(wchar_t);

    UniqueHandle h(OpenProcess(
        PROCESS_CREATE_THREAD | PROCESS_VM_OPERATION | PROCESS_VM_WRITE | PROCESS_QUERY_LIMITED_INFORMATION,
        FALSE, pid));
    if (!h.valid()) { wprintf(L"open target failed (%u)\n", GetLastError()); return 3; }

    if (!BitnessMatches(h.get()))
    {
        wprintf(L"architecture mismatch\n");
        return 10;
    }

    RemoteMem remote(h.get(), VirtualAllocEx(h.get(), NULL, bytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    if (!remote.valid()) { wprintf(L"remote buffer alloc failed (%u)\n", GetLastError()); return 4; }

    if (!WriteProcessMemory(h.get(), remote.get(), dll, bytes, NULL))
    {
        wprintf(L"remote buffer write failed (%u)\n", GetLastError());
        return 5;
    }

    HMODULE k32 = GetModuleHandleW(L"kernel32.dll");
    LPTHREAD_START_ROUTINE loadLib =
        k32 ? (LPTHREAD_START_ROUTINE)GetProcAddress(k32, "LoadLibraryW") : nullptr;
    if (!loadLib) { wprintf(L"loader symbol lookup failed\n"); return 6; }

    UniqueHandle th(CreateRemoteThread(h.get(), NULL, 0, loadLib, remote.get(), 0, NULL));
    if (!th.valid()) { wprintf(L"overlay attach worker failed (%u)\n", GetLastError()); return 7; }

    DWORD waitRc = WaitForSingleObject(th.get(), 15000);
    if (waitRc != WAIT_OBJECT_0)
    {
        // При таймауте или ошибке ожидания освобождать remote нельзя — LoadLibraryW может ещё её читать.
        remote.release();
        wprintf(L"overlay attach wait failed (0x%x, err=%u)\n", waitRc, GetLastError());
        return 9;
    }

    // Поток завершился — теперь безопасно освободить удалённый буфер пути.
    remote.free();

    bool loaded = IsModuleLoaded(pid, dll);
    wprintf(loaded ? L"overlay attached\n" : L"overlay module load failed\n");
    return loaded ? 0 : 8;
}
