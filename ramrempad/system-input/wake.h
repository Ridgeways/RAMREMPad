#pragma once
#include "protocol.h"
#include <userenv.h>
#include <initializer_list>

namespace rrp {
// An IME DLL is loaded by other applications. Only a normal, interactive
// desktop application may request startup for the same Windows account.
// Never start a per-user program in an elevated, UIAccess or sandbox token.
namespace wake {
struct Handle {
    HANDLE value = nullptr;
    ~Handle() { if (value && value != INVALID_HANDLE_VALUE) CloseHandle(value); }
};

inline bool eligible(HANDLE token) {
    DWORD size = 0, flag = 0;
    for (auto property : {TokenElevation, TokenUIAccess, TokenIsAppContainer}) {
        if (!GetTokenInformation(token, property, &flag, sizeof(flag), &size) || flag) return false;
    }
    alignas(TOKEN_MANDATORY_LABEL) BYTE label[sizeof(TOKEN_MANDATORY_LABEL)+SECURITY_MAX_SID_SIZE]{};
    if (IsTokenRestricted(token) ||
        !GetTokenInformation(token, TokenIntegrityLevel, label, sizeof(label), &size)) return false;
    PSID sid = reinterpret_cast<TOKEN_MANDATORY_LABEL*>(label)->Label.Sid;
    return IsValidSid(sid) && *GetSidSubAuthorityCount(sid) == 1 &&
        *GetSidSubAuthority(sid, 0) == SECURITY_MANDATORY_MEDIUM_RID;
}

inline bool desktop() {
    wchar_t name[64]{};
    DWORD size = 0;
    return GetUserObjectInformationW(GetThreadDesktop(GetCurrentThreadId()), UOI_NAME, name, sizeof(name), &size) &&
        !_wcsicmp(name, L"Default") &&
        GetUserObjectInformationW(GetProcessWindowStation(), UOI_NAME, name, sizeof(name), &size) &&
        !_wcsicmp(name, L"WinSta0") && !GetSystemMetrics(SM_SHUTTINGDOWN);
}

inline bool program(wchar_t* file, size_t capacity) {
    // Old installations store the editor entry point. Only use its sibling
    // RAMREM.exe, never execute a command line supplied by the registry.
    if (!((file[0]>=L'a' && file[0]<=L'z') || (file[0]>=L'A' && file[0]<=L'Z')) ||
        file[1]!=L':' || file[2]!=L'\\' || wcspbrk(file+2, L"\"/:*?<>|") ||
        wcsstr(file,L"\\..\\") || wcsstr(file,L"\\.\\")) return false;
    wchar_t* leaf = wcsrchr(file, L'\\')+1;
    if (_wcsicmp(leaf, L"RAMREM.exe") && _wcsicmp(leaf, L"RAMREMPad.exe")) return false;
    return SUCCEEDED(StringCchCopyW(leaf, capacity-(leaf-file), L"RAMREM.exe"));
}

inline constexpr wchar_t running[] = L"Local\\RAMREM.Ready.9c81e928831d419687c532cda901a927";
inline bool ready() {
    Handle event{OpenEventW(SYNCHRONIZE, FALSE, running)};
    return event.value && WaitForSingleObject(event.value, 0)==WAIT_OBJECT_0;
}

#ifndef RRP_TEST_CLIENT
inline void CALLBACK launch(PTP_CALLBACK_INSTANCE callback, PVOID module) {
    FreeLibraryWhenCallbackReturns(callback, static_cast<HMODULE>(module));
    if (!desktop() || ready()) return;
    Handle token;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY | TOKEN_DUPLICATE, &token.value) ||
        !eligible(token.value)) return;

    Handle gate{CreateMutexW(nullptr, FALSE, L"Local\\RAMREM.Launch.9c81e928831d419687c532cda901a927")};
    if (!gate.value || GetLastError() == ERROR_ALREADY_EXISTS || ready()) return;
    wchar_t file[4096]{}, cmd[4200]{}, directory[4096]{};
    DWORD bytes = sizeof(file);
    if (RegGetValueW(HKEY_CURRENT_USER,settings,L"Host",RRF_RT_REG_SZ,nullptr,file,&bytes) != ERROR_SUCCESS ||
        bytes != (wcslen(file)+1)*sizeof(wchar_t) || !program(file,ARRAYSIZE(file))) return;
    wchar_t drive[] = {file[0],L':',L'\\',0};
    UINT type = GetDriveTypeW(drive);
    if (type!=DRIVE_FIXED && type!=DRIVE_REMOVABLE) return;
    DWORD attrs = GetFileAttributesW(file);
    if (attrs==INVALID_FILE_ATTRIBUTES || attrs & (FILE_ATTRIBUTE_DIRECTORY|FILE_ATTRIBUTE_REPARSE_POINT)) return;
    if (FAILED(StringCchCopyW(directory,ARRAYSIZE(directory),file)) ||
        FAILED(StringCchPrintfW(cmd,ARRAYSIZE(cmd),L"\"%ls\" --input-host",file))) return;
    wcsrchr(directory, L'\\')[1] = 0;
    // Do not inherit the focused application's handles, working directory,
    // command line or process-specific environment (including runtime hooks).
    LPVOID environment = nullptr;
    if (!CreateEnvironmentBlock(&environment,token.value,FALSE)) return;
    STARTUPINFOW si{};
    si.cb = sizeof(si);
    si.dwFlags = STARTF_USESHOWWINDOW;
    si.wShowWindow = SW_HIDE;
    PROCESS_INFORMATION pi{};
    BOOL started = !ready() && CreateProcessW(file,cmd,nullptr,nullptr,FALSE,
        CREATE_UNICODE_ENVIRONMENT|CREATE_NO_WINDOW,environment,directory,&si,&pi);
    DestroyEnvironmentBlock(environment);
    if (!started) return;
    CloseHandle(pi.hThread);
    Handle process{pi.hProcess};
    // This wait only coalesces concurrent activations on the thread pool.
    // The host's profile lease remains authoritative across all launch paths.
    for (int i=0; i<80 && !ready(); ++i)
        if (WaitForSingleObject(process.value,50)!=WAIT_TIMEOUT) break;
}
#endif

inline void request() {
#ifndef RRP_TEST_CLIENT
    static LONG last = 0;
    DWORD now = GetTickCount();
    LONG previous = InterlockedCompareExchange(&last,0,0);
    if ((previous && now-static_cast<DWORD>(previous) < 3000) ||
        InterlockedCompareExchange(&last,static_cast<LONG>(now),previous)!=previous || ready() || !desktop()) return;
    wchar_t current[4096]{};
    DWORD size = GetModuleFileNameW(nullptr,current,ARRAYSIZE(current));
    if (!size || size>=ARRAYSIZE(current)) return;
    const wchar_t* leaf = wcsrchr(current,L'\\');
    if (!leaf || !_wcsicmp(leaf+1,L"RAMREM.exe") || !_wcsicmp(leaf+1,L"RAMREMPad.exe")) return;
    HMODULE module = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,
        reinterpret_cast<LPCWSTR>(&launch), &module)) return;
    if (!TrySubmitThreadpoolCallback(launch,module,nullptr)) FreeLibrary(module);
#endif
}
} // namespace wake
} // namespace rrp
