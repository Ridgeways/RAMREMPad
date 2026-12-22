#pragma once
#include "protocol.h"
#include "wake.h"
#include <aclapi.h>

namespace rrp::search {
// SearchHost has an AppContainer token and cannot use the desktop registry
// endpoint. The separate session pipe carries composition only, never text
// around the caret. Neither endpoint attempts to start a host from a sandbox.
inline bool inContainer() {
    wake::Handle token;
    DWORD boxed = 0, bytes = 0;
    return OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token.value) &&
        GetTokenInformation(token.value, TokenIsAppContainer, &boxed, sizeof(boxed), &bytes) && boxed;
}

inline bool sameUserAndSession(HANDLE file, DWORD session) {
    ULONG server = 0, serverSession = 0;
    if (!GetNamedPipeServerProcessId(file, &server) || !server || server == GetCurrentProcessId() ||
        !GetNamedPipeServerSessionId(file, &serverSession) || serverSession != session) return false;
    wake::Handle token;
    alignas(TOKEN_USER) BYTE user[sizeof(TOKEN_USER) + SECURITY_MAX_SID_SIZE]{};
    DWORD size = 0;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token.value) ||
        !GetTokenInformation(token.value, TokenUser, user, sizeof(user), &size)) return false;
    PSID owner = nullptr;
    PSECURITY_DESCRIPTOR sd = nullptr;
    if (GetSecurityInfo(file, SE_KERNEL_OBJECT, OWNER_SECURITY_INFORMATION, &owner,
        nullptr, nullptr, nullptr, &sd) != ERROR_SUCCESS) return false;
    bool ok = owner && EqualSid(owner, reinterpret_cast<TOKEN_USER*>(user)->User.Sid);
    LocalFree(sd);
    return ok;
}

inline HANDLE connect(DWORD session) {
    wchar_t address[96]{};
    if (FAILED(StringCchPrintfW(address, ARRAYSIZE(address),
        L"\\\\.\\pipe\\RAMREMPad.Search.%lu", session))) return INVALID_HANDLE_VALUE;
    // GENERIC_WRITE includes FILE_CREATE_PIPE_INSTANCE. The package only
    // receives the individual data and verification rights below.
    constexpr DWORD access = FILE_READ_DATA | FILE_WRITE_DATA | FILE_READ_ATTRIBUTES | READ_CONTROL | SYNCHRONIZE;
    for (int attempt = 0; attempt < 2; ++attempt) {
        HANDLE file = CreateFileW(address, access, 0, nullptr, OPEN_EXISTING,
            FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr);
        if (file != INVALID_HANDLE_VALUE) {
            if (sameUserAndSession(file, session)) return file;
            CloseHandle(file);
            break;
        }
        if (GetLastError() != ERROR_PIPE_BUSY || !WaitNamedPipeW(address, 15)) break;
    }
    return INVALID_HANDLE_VALUE;
}
}
