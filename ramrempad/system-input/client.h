#pragma once
#include "protocol.h"
#include "wake.h"
#include "search.h"

namespace rrp {
// Each TIP instance owns one short-lived connection. An inactive or blocked
// host must not keep the application waiting on its message thread.
class Client {
    HANDLE file = INVALID_HANDLE_VALUE;
    HANDLE event = nullptr;
    DWORD serial = 0;
    ULONGLONG retryAfter = 0;
    uint64_t permittedContext = 0;
    const bool boxed = search::inContainer();
    bool transfer(bool write, void* bytes, DWORD size, ULONGLONG deadline) {
        auto cursor = static_cast<BYTE*>(bytes);
        while (size) {
            OVERLAPPED operation{};
            operation.hEvent = event;
            ResetEvent(event);
            DWORD count = 0;
            BOOL ok = write ? WriteFile(file, cursor, size, &count, &operation)
                            : ReadFile(file, cursor, size, &count, &operation);
            if (!ok) {
                if (GetLastError() != ERROR_IO_PENDING) return false;
                auto now = GetTickCount64();
                if (now >= deadline || WaitForSingleObject(event, (DWORD)(deadline - now)) != WAIT_OBJECT_0) {
                    CancelIoEx(file, &operation);
                    GetOverlappedResult(file, &operation, &count, TRUE);
                    return false;
                }
                if (!GetOverlappedResult(file, &operation, &count, FALSE)) return false;
            }
            if (!count || count > size) return false;
            cursor += count;
            size -= count;
        }
        return true;
    }

    bool connect() {
        if (file != INVALID_HANDLE_VALUE) {
            if (PeekNamedPipe(file, nullptr, 0, nullptr, nullptr, nullptr)) return true;
            close();
        }
        if (GetTickCount64() < retryAfter) return false;
        retryAfter = GetTickCount64() + 60;
        wchar_t endpoint[128] = {};
        DWORD pid = 0;
#ifdef RRP_TEST_CLIENT
        if (!GetEnvironmentVariableW(L"RRP_TEST_ENDPOINT", endpoint, ARRAYSIZE(endpoint))) return false;
#else
        DWORD session;
        if (!ProcessIdToSessionId(GetCurrentProcessId(), &session)) return false;
        if (boxed) {
            if (!event) event = CreateEventW(nullptr, TRUE, FALSE, nullptr);
            if (!event) return false;
            file = search::connect(session);
            if (file == INVALID_HANDLE_VALUE) return false;
            retryAfter = 0;
            return true;
        }
        wchar_t slot[48];
        StringCchPrintfW(slot, ARRAYSIZE(slot), L"Active.%lu", session);
        DWORD bytes = sizeof(endpoint);
        if (RegGetValueW(HKEY_CURRENT_USER, settings, slot, RRF_RT_REG_SZ, nullptr, endpoint, &bytes) != ERROR_SUCCESS)
            return false;
#endif
        wchar_t* end = nullptr;
        pid = wcstoul(endpoint, &end, 10);
        if (!pid || !end || *end != L':' || pid == GetCurrentProcessId()) return false;
        ++end;
        constexpr wchar_t prefix[] = L"RAMREMPad.Input.";
        if (wcsncmp(end, prefix, ARRAYSIZE(prefix)-1) || wcslen(end) != ARRAYSIZE(prefix)-1 + 32 ||
            wcsspn(end + ARRAYSIZE(prefix)-1, L"abcdef0123456789") != 32) return false;
        wchar_t address[144];
        if (FAILED(StringCchPrintfW(address, ARRAYSIZE(address), L"\\\\.\\pipe\\%ls", end))) return false;
        if (!event) event = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (!event) return false;
        for (int i = 0; i < 2; ++i) {
            file = CreateFileW(address, GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
                 FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr);
            if (file != INVALID_HANDLE_VALUE) break;
            if (GetLastError() != ERROR_PIPE_BUSY || !WaitNamedPipeW(address, 15)) return false;
        }
        ULONG server = 0;
        if (file == INVALID_HANDLE_VALUE || !GetNamedPipeServerProcessId(file, &server) || server != pid) {
            close();
            return false;
        }
        retryAfter = 0;
        return true;
    }

    DWORD verifiedHost() const {
        if (boxed) return 0;
        ULONG server = 0;
        if (!GetNamedPipeServerProcessId(file, &server) || !server || server == ASFW_ANY) return 0;
#ifndef RRP_TEST_CLIENT
        wake::Handle process{OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, server)};
        if (!process.value) return 0;
        wchar_t actual[4096]{}, expected[4096]{};
        DWORD n = ARRAYSIZE(actual), bytes = sizeof(expected);
        if (RegGetValueW(HKEY_CURRENT_USER,settings,L"Host",RRF_RT_REG_SZ,nullptr,expected,&bytes) != ERROR_SUCCESS ||
            bytes != (wcslen(expected)+1)*sizeof(wchar_t) || !wake::program(expected,ARRAYSIZE(expected)) ||
            !QueryFullProcessImageNameW(process.value,0,actual,&n) || _wcsicmp(actual,expected)) return 0;
#endif
        return server;
    }
public:
    Client() = default;
    bool inContainer() const { return boxed; }
    Client(const Client&) = delete;
    ~Client() { close(); if (event) CloseHandle(event); }
    void close() {
        permittedContext = 0;
        if (file != INVALID_HANDLE_VALUE) CloseHandle(file);
        file = INVALID_HANDLE_VALUE;
    }
    bool ready() {
        if (connect()) return true;
        if (!boxed) wake::request();
        return false;
    }
    bool mayRead(const Packet& p) const {
        return permittedContext && p.context == permittedContext && p.command == Command::Key &&
            !p.modifiers && p.key >= 'a' && p.key <= 'z' &&
            PeekNamedPipe(file, nullptr, 0, nullptr, nullptr, nullptr) && verifiedHost();
    }
    bool send(Packet p, Response& reply, Surroundings* nearby = nullptr) {
        if (!ready()) return false;
        if (p.command == Command::Settings) {
            if (DWORD server = verifiedHost()) AllowSetForegroundWindow(server);
        }
        // ready() can reconnect. Never carry text or a grant across a reconnect.
        if (nearby && permittedContext && permittedContext == p.context) p.modifiers |= withSurroundings;
        if (p.command != Command::Check && p.command != Command::Poll) permittedContext = 0;
        p.tick = GetTickCount();
        p.sequence = ++serial;
        auto deadline = GetTickCount64() + (p.command == Command::Cancel ? 45 :
            p.command == Command::Poll || p.command == Command::Check ? 180 : 550);
        if (transfer(true, &p, sizeof(p), deadline) &&
            (!(p.modifiers & withSurroundings) || transfer(true, nearby, sizeof(*nearby), deadline)) &&
            transfer(false, &reply, offsetof(Response, text), deadline) &&
            reply.signature == magic && reply.sequence == p.sequence && reply.length <= ARRAYSIZE(reply.text) &&
            (!reply.length || transfer(false, reply.text, reply.length * sizeof(wchar_t), deadline))) {
            if (reply.flags & 16) {
                auto& view = reply.view;
                if (!(p.modifiers & withPopup) || !reply.composing() ||
                    !transfer(false, &view.header, sizeof(view.header), deadline) || !view.header.bytes()) {
                    close();
                    return false;
                }
                view.pixels.reset(new(std::nothrow) BYTE[view.header.bytes()]);
                if (!view.pixels || !transfer(false, view.pixels.get(), view.header.bytes(), deadline)) {
                    close();
                    return false;
                }
            }
            // Idle checks can revoke an outstanding grant if the editor
            // closes between the first and second letter.
            if (!reply.composing() || reply.length || !reply.wantsSurroundings()) permittedContext = 0;
            else if (p.command == Command::Key) permittedContext = p.context;
            return true;
        }
        // Never replay a submitted key.
        close();
        return false;
    }
};
}
