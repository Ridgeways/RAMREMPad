#pragma once
#include <windows.h>
#include <msctf.h>
#include <cstdint>
#include <new>
#include <memory>
#include <strsafe.h>

namespace rrp {
inline constexpr GUID service = {0x9c81e928,0x831d,0x4196,{0x87,0xc5,0x32,0xcd,0xa9,0x01,0xa9,0x27}};
inline constexpr GUID profile = {0xd40d2b29,0xba9b,0x482c,{0x80,0xdc,0x6d,0x43,0x4f,0xaf,0x04,0xa5}};
inline constexpr LANGID language = 0x0804;
inline constexpr wchar_t name[] = L"RAMREM";
inline constexpr wchar_t settings[] = L"Software\\RAMREMPad\\SystemInput";
inline constexpr DWORD magic = 0x31505252;

enum class Command : DWORD { Key = 1, Poll, Cancel, Toggle, Finish, Check, Settings, Pick, Applied, Deleted };
struct Packet {
    DWORD signature = magic, sequence = 0;
    Command command = Command::Key;
    DWORD key = 0, modifiers = 0, tick = 0;
    LONG x = 0, y = 0, width = 1, height = 18;
    uint64_t window = 0, context = 0;
};
// One optional extension to a Key, negotiated on the same pipe. Older hosts
// never set the response bit, and older clients ignore it.
inline constexpr DWORD withSurroundings = 0x100;
struct Surroundings {
    uint16_t beforeCount = 0, afterCount = 0;
    wchar_t before[64]{}, after[16]{};
    ~Surroundings() { SecureZeroMemory(this, sizeof(*this)); }
};
static_assert(sizeof(Surroundings) == 164);
inline constexpr DWORD withPopup = 0x200;
// Negotiated independently of surrounding text. All offsets are relative to
// the current run of RAMREM's own output. No document text crosses this path.
inline constexpr DWORD withDocument = 0x400;
// If both endpoints support it, reuse the unused upper 16 bits of the key
// and modifier words. Older endpoints continue using the separate range.
inline constexpr DWORD inlinePosition = 0x800, acceptsInlinePosition = 128;
// Only a thread whose application took over the TSF candidate UI requests
// this bounded current page. It is separate from the insertion payload.
inline constexpr DWORD withCandidatePage = 0x1000, hasCandidatePage = 0x100;
struct CandidatePage {
    uint16_t length = 0, selected = 0; // UTF-16 units, one-based selection or 0
    wchar_t labels[4096]{}; // null-terminated strings
    ~CandidatePage() { SecureZeroMemory(this, sizeof(*this)); }
};
static_assert(offsetof(CandidatePage, labels) == 4);
struct DocumentPosition { LONG offset = -1, length = 0; };
static_assert(sizeof(DocumentPosition) == 8);
struct ViewHeader {
    LONG x, y, width, height, radius;
    DWORD revision;
    DWORD bytes() const {
        if (!revision || width < 1 || width > 4096 || height < 1 || height > 4096 ||
            width * height > 4096 * 1024 || radius < 0 || radius > 256 ||
            x < -1000000 || x > 1000000 || y < -1000000 || y > 1000000) return 0;
        return (DWORD)(width * height * 4);
    }
};
static_assert(sizeof(ViewHeader) == 24);
struct CandidateView {
    ViewHeader header{};
    std::unique_ptr<BYTE[]> pixels;
};
struct Response {
    DWORD signature, sequence, flags, length;
    wchar_t text[4096];
    CandidateView view;
    std::unique_ptr<CandidatePage> page;
    bool eaten() const { return (flags & 1) != 0; }
    bool composing() const { return (flags & 2) != 0; }
    bool english() const { return (flags & 4) != 0; }
    bool wantsSurroundings() const { return (flags & 8) != 0; }
    bool linked() const { return (flags & 32) != 0; }
};
static_assert(sizeof(Packet) == 56 && offsetof(Response, text) == 16 && sizeof(wchar_t) == 2);

template<class T> class Ptr {
    T *value = nullptr;
public:
    Ptr() = default;
    Ptr(const Ptr&) = delete;
    Ptr& operator=(const Ptr&) = delete;
    ~Ptr() { reset(); }
    void reset(T *v = nullptr) {
        if (v) v->AddRef();
        auto old = value;
        value = v;
        if (old) old->Release();
    }
    T* get() const { return value; }
    T* operator->() const { return value; }
    explicit operator bool() const { return value != nullptr; }
    T** put() { reset(); return &value; }
    bool query(IUnknown* obj) {
        return obj && SUCCEEDED(obj->QueryInterface(__uuidof(T), reinterpret_cast<void**>(put()))) && value;
    }
    bool create(REFCLSID clsid) {
        return SUCCEEDED(CoCreateInstance(clsid, nullptr, CLSCTX_INPROC_SERVER, __uuidof(T),
                        reinterpret_cast<void**>(put()))) && value;
    }
};
}
