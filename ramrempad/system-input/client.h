#pragma once
#include "protocol.h"
#include "wake.h"
#include "search.h"

namespace rrp {
#ifdef RRP_TEST_CLIENT
static bool useLegacyPosition = false;
static unsigned extendedPositions = 0, inlinePositions = 0;
#endif
// Each TIP instance owns one short-lived connection. An inactive or blocked
// host must not keep the application waiting on its message thread.
class Client {
    HANDLE file = INVALID_HANDLE_VALUE;
    HANDLE event = nullptr;
    DWORD serial = 0;
    ULONGLONG retryAfter = 0;
    uint64_t permittedContext = 0;
    DWORD linkFlags = 0;
    bool used = false;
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
        linkFlags = 0;
        used = false;
        if (file != INVALID_HANDLE_VALUE) CloseHandle(file);
        file = INVALID_HANDLE_VALUE;
    }
    // TestKeyDown checks availability before TSF gives us a read cookie.
    // Repeated blocked keys should not exhaust listeners by reconnecting.
    // A connection carrying any packet must still be closed on cancellation.
    void discardSession(bool declined) {
        if (used || !declined) close();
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
    bool linked() const { return linkFlags != 0; }
    bool receipt(Command what, DWORD sequence, uint64_t window, uint64_t context, DocumentPosition edit = {}) {
        // Never reconnect or replay a receipt. The original pipe owns the reply.
        if (!linked() || file == INVALID_HANDLE_VALUE) return false;
        Packet p;
        p.sequence = ++serial;
        p.tick = GetTickCount();
        p.command = what;
        p.key = sequence;
        p.context = context;
        p.window = window;
        p.x = edit.offset;
        p.y = edit.length;
        if (transfer(true, &p, sizeof(p), GetTickCount64() + 15)) return true;
        close();
        return false;
    }
    bool send(Packet p, Response& reply, Surroundings* nearby = nullptr, DocumentPosition* position = nullptr) {
        if (!ready()) return false;
        used = true;
        if (p.command == Command::Settings) {
            if (DWORD server = verifiedHost()) AllowSetForegroundWindow(server);
        }
        // ready() can reconnect. Never carry text or a grant across a reconnect.
        if (nearby && permittedContext && permittedContext == p.context) p.modifiers |= withSurroundings;
        if (position && linked() && !nearby) {
            bool compact = (linkFlags & acceptsInlinePosition) != 0;
#ifdef RRP_TEST_CLIENT
            compact = compact && !useLegacyPosition;
#endif
            if (compact && p.key <= 0xffff && p.modifiers <= 0xff &&
                position->offset >= -1 && position->offset <= 8192 && (DWORD)position->length <= 8192) {
                p.key |= (DWORD)(position->offset + 1) << 16;
                p.modifiers |= inlinePosition | ((DWORD)position->length << 16);
            } else p.modifiers |= withDocument;
#ifdef RRP_TEST_CLIENT
            if (p.modifiers & inlinePosition) inlinePositions++;
            else extendedPositions++;
#endif
        }
        if (p.command != Command::Check && p.command != Command::Poll) permittedContext = 0;
        p.tick = GetTickCount();
        p.sequence = ++serial;
        auto deadline = GetTickCount64() + (p.command == Command::Cancel ? 45 :
            p.command == Command::Poll || p.command == Command::Check ? 180 : 550);
        // Positions use the existing packet stream. Keep a linked key at one
        // write, exactly like an ordinary key. Readers can still read 56 + 8.
        struct Located { Packet header; DocumentPosition where; };
        static_assert(sizeof(Located) == sizeof(Packet) + sizeof(DocumentPosition));
        bool sent;
        if (p.modifiers & withDocument) {
            Located full{p, *position};
            sent = transfer(true, &full, sizeof(full), deadline);
        } else sent = transfer(true, &p, sizeof(p), deadline);
        if (sent &&
            (!(p.modifiers & withSurroundings) || transfer(true, nearby, sizeof(*nearby), deadline)) &&
            transfer(false, &reply, offsetof(Response, text), deadline) &&
            reply.signature == magic && reply.sequence == p.sequence && reply.length <= ARRAYSIZE(reply.text) &&
            (!reply.length || transfer(false, reply.text, reply.length * sizeof(wchar_t), deadline))) {
            if (reply.flags & hasCandidatePage) {
                auto& page = reply.page;
                page.reset(new(std::nothrow) CandidatePage);
                if (!page || !(p.modifiers & withCandidatePage) || !reply.composing() || (reply.flags & 16) ||
                    !transfer(false, page.get(), offsetof(CandidatePage, labels), deadline) ||
                    page->length > ARRAYSIZE(page->labels) ||
                    (page->length && (!transfer(false, page->labels, page->length * sizeof(wchar_t), deadline) ||
                                      page->labels[page->length - 1] != 0))) {
                    close();
                    return false;
                }
            }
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
            if ((linkFlags || reply.linked()) && p.command != Command::Settings)
                linkFlags = reply.linked() && !boxed ? reply.flags & (32 | acceptsInlinePosition) : 0;
            return true;
        }
        // Never replay a submitted key.
        close();
        return false;
    }
};
}
