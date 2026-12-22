#pragma once
#include "protocol.h"
#include <inputscope.h>
#include <richedit.h>

namespace rrp {
inline bool flag(ITfContext* ctx, REFGUID id) {
    Ptr<ITfCompartmentMgr> mgr;
    Ptr<ITfCompartment> item;
    if (!mgr.query(ctx) || FAILED(mgr->GetCompartment(id, item.put())) || !item) return false;
    VARIANT state{};
    bool set = SUCCEEDED(item->GetValue(&state)) && state.vt == VT_I4 && state.lVal;
    VariantClear(&state);
    return set;
}

inline bool usable(ITfContext* ctx, HWND hwnd) {
    if (!ctx || !hwnd || flag(ctx, GUID_COMPARTMENT_KEYBOARD_DISABLED) ||
        flag(ctx, GUID_COMPARTMENT_EMPTYCONTEXT)) return false;
    TF_STATUS status{};
    if (SUCCEEDED(ctx->GetStatus(&status)) && (status.dwDynamicFlags & (TF_SD_READONLY | TF_SD_LOADING))) return false;
    wchar_t klass[128] = {};
    if (!GetClassNameW(hwnd, klass, ARRAYSIZE(klass))) return false;
    if (!_wcsicmp(klass, L"Edit") || !_wcsnicmp(klass, L"RichEdit", 8) ||
        !_wcsnicmp(klass, L"WindowsForms10.EDIT.", 20)) {
        if (GetWindowLongPtrW(hwnd, GWL_STYLE) & (ES_PASSWORD | ES_READONLY)) return false;
        if (SendMessageW(hwnd, EM_GETPASSWORDCHAR, 0, 0)) return false;
    }
    return true;
}

// Unknown input scopes can still use ordinary typing. Reading even a single
// character requires an explicit text scope, including for every mixed scope.
enum class FieldAccess { Blocked, TypeOnly, Text };
inline constexpr GUID scopeId = {0x1713dd5a,0x68e7,0x4a5b,{0x9a,0xf6,0x59,0x2a,0x59,0x5c,0x77,0x8d}};
inline FieldAccess fieldAccess(ITfContext* ctx, TfEditCookie cookie, ITfRange* range) {
    Ptr<ITfReadOnlyProperty> property;
    if (FAILED(ctx->GetAppProperty(scopeId, property.put())) || !property) return FieldAccess::TypeOnly;
    VARIANT value{};
    HRESULT hr = property->GetValue(cookie, range, &value);
    Ptr<ITfInputScope> info;
    bool exists = SUCCEEDED(hr) && value.vt == VT_UNKNOWN && value.punkVal;
    if (exists) info.query(value.punkVal);
    VariantClear(&value);
    if (!exists) return FieldAccess::TypeOnly;
    if (!info) return FieldAccess::Blocked;
    InputScope* list = nullptr;
    UINT count = 0;
    HRESULT scopes = info->GetInputScopes(&list, &count);
    FieldAccess result = FAILED(scopes) ? FieldAccess::Blocked :
        (hr == S_OK && scopes == S_OK && list && count ? FieldAccess::Text : FieldAccess::TypeOnly);
    for (UINT i = 0; list && i < count; ++i) {
        switch (list[i]) {
        case IS_PASSWORD: case IS_PRIVATE: case IS_NUMERIC_PASSWORD: case IS_NUMERIC_PIN:
        case IS_ALPHANUMERIC_PIN: case IS_ALPHANUMERIC_PIN_SET:
            result = FieldAccess::Blocked;
            break;
        case IS_DEFAULT: case IS_TEXT: case IS_CHAT: case IS_CHAT_WITHOUT_EMOJI:
        case IS_NATIVE_SCRIPT: case IS_CHINESE_HALFWIDTH: case IS_CHINESE_FULLWIDTH:
            break;
        default:
            if (result != FieldAccess::Blocked) result = FieldAccess::TypeOnly;
            break;
        }
    }
    CoTaskMemFree(list);
    return result;
}

#ifdef RRP_TEST_CLIENT
inline unsigned contextReadAttempts = 0;
#endif
inline bool readSurroundings(ITfContext* ctx, TfEditCookie cookie, ITfRange* selection, Surroundings& text) {
#ifdef RRP_TEST_CLIENT
    ++contextReadAttempts;
#endif
    BOOL empty = FALSE;
    TF_STATUS status{};
    // Chromium marks its normal editable text store TRANSITORY too. Scope,
    // read-only state and the actual selection determine eligibility.
    if (ctx->GetStatus(&status) != S_OK || (status.dwDynamicFlags & (TF_SD_READONLY | TF_SD_LOADING)) ||
        selection->IsEmpty(cookie, &empty) != S_OK || !empty) return false;
    auto readSide = [&](bool before, wchar_t* buffer, LONG limit, uint16_t& size) {
        Ptr<ITfRange> copy;
        if (selection->Clone(copy.put()) != S_OK || !copy) return false;
        LONG moved = 0;
        TF_HALTCOND halt{nullptr, TF_ANCHOR_START, TF_HF_OBJECT};
        HRESULT hr = before ? copy->ShiftStart(cookie, -limit, &moved, &halt)
                            : copy->ShiftEnd(cookie, limit, &moved, &halt);
        if (FAILED(hr) || (before ? moved > 0 || moved < -limit : moved < 0 || moved > limit)) return false;
        if (!moved) return true;
        if (fieldAccess(ctx, cookie, copy.get()) != FieldAccess::Text) return false;
        ULONG got = 0, expected = (ULONG)(before ? -moved : moved);
        if (copy->GetText(cookie, 0, buffer, expected, &got) != S_OK || got != expected) return false;
        // Trim at paragraph, hidden object, and broken UTF-16 boundaries before IPC.
        ULONG start = 0, end = got;
        for (ULONG i = 0; i < got; ++i) {
            wchar_t c = buffer[i];
            if (c < 32 || c == 0x2028 || c == 0x2029 || c == 0xfffc ||
                (IS_LOW_SURROGATE(c) && (!i || !IS_HIGH_SURROGATE(buffer[i-1]))) ||
                (IS_HIGH_SURROGATE(c) && (i+1 == got || !IS_LOW_SURROGATE(buffer[i+1])))) {
                if (before) start = i + 1;
                else { end = i; break; }
            }
        }
        size = (uint16_t)(end - start);
        if (start && size) memmove(buffer, buffer + start, size * sizeof(wchar_t));
        SecureZeroMemory(buffer + size, (got - size) * sizeof(wchar_t));
        return true;
    };
    return readSide(true, text.before, ARRAYSIZE(text.before), text.beforeCount) &&
           readSide(false, text.after, ARRAYSIZE(text.after), text.afterCount) &&
           (text.beforeCount || text.afterCount);
}

inline void locate(ITfContext* ctx, TfEditCookie cookie, ITfRange* range, HWND hwnd, Packet& p) {
    Ptr<ITfContextView> view;
    RECT rect{};
    BOOL clipped = FALSE;
    bool located = SUCCEEDED(ctx->GetActiveView(view.put())) && view &&
        SUCCEEDED(view->GetTextExt(cookie, range, &rect, &clipped)) && rect.bottom > rect.top;
    if (!located) {
        GUITHREADINFO gui{};
        gui.cbSize = sizeof(gui);
        if (GetGUIThreadInfo(GetCurrentThreadId(), &gui) && gui.hwndCaret && gui.rcCaret.bottom > gui.rcCaret.top) {
            rect = gui.rcCaret;
            MapWindowPoints(gui.hwndCaret, nullptr, reinterpret_cast<POINT*>(&rect), 2);
        } else {
            POINT origin{10, 10};
            ClientToScreen(hwnd, &origin);
            rect = {origin.x, origin.y, origin.x + 1, origin.y + 18};
        }
    }
    POINT a{rect.left, rect.top}, b{rect.right, rect.bottom};
    LogicalToPhysicalPointForPerMonitorDPI(hwnd, &a);
    LogicalToPhysicalPointForPerMonitorDPI(hwnd, &b);
    p.x = a.x; p.y = a.y;
    p.width = 1;
    p.height = b.y > a.y && b.y - a.y < 1024 ? b.y - a.y : 18;
}
}
