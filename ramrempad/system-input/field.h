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

inline bool sensitive(ITfContext* ctx, TfEditCookie cookie, ITfRange* range) {
    constexpr GUID scopeId = {0x1713dd5a,0x68e7,0x4a5b,{0x9a,0xf6,0x59,0x2a,0x59,0x5c,0x77,0x8d}};
    Ptr<ITfReadOnlyProperty> property;
    if (FAILED(ctx->GetAppProperty(scopeId, property.put())) || !property) return false;
    VARIANT value{};
    HRESULT hr = property->GetValue(cookie, range, &value);
    Ptr<ITfInputScope> info;
    bool exists = SUCCEEDED(hr) && value.vt == VT_UNKNOWN && value.punkVal;
    if (exists) info.query(value.punkVal);
    VariantClear(&value);
    if (!exists) return false;
    if (!info) return true;
    InputScope* list = nullptr;
    UINT count = 0;
    bool result = FAILED(info->GetInputScopes(&list, &count));
    for (UINT i = 0; list && i < count; ++i) {
        switch (list[i]) {
        case IS_PASSWORD: case IS_PRIVATE: case IS_NUMERIC_PASSWORD: case IS_NUMERIC_PIN:
        case IS_ALPHANUMERIC_PIN: case IS_ALPHANUMERIC_PIN_SET:
            result = true;
            break;
        default: break;
        }
    }
    CoTaskMemFree(list);
    return result;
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
