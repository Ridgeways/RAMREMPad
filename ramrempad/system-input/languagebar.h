#pragma once
#include "protocol.h"
#include <ctfutb.h>
#include <olectl.h>

namespace rrp {
// The bundled MinGW provides ITfLangBarItem and its manager, but omits
// ITfLangBarItemButton and these Windows SDK identifiers.
inline constexpr GUID inputModeItem = {0x2c77a81e,0x41cc,0x4178,{0xa3,0xa7,0x5f,0x8a,0x98,0x75,0x68,0xe6}};
#ifdef RRP_TEST_CLIENT
inline GUID probeService = service, probeMode = inputModeItem;
#endif
inline constexpr GUID buttonId = {0x28c7f1d0,0xde25,0x11d2,{0xaf,0xdd,0x00,0x10,0x5a,0x27,0x99,0xb5}};
inline constexpr GUID conversionMode = {0xccf05dd8,0x4a87,0x11d7,{0xa6,0xe2,0x00,0x06,0x5b,0x84,0x43,0x5c}};
struct LangBarButton : ITfLangBarItem {
    virtual HRESULT STDMETHODCALLTYPE OnClick(DWORD, POINT, const RECT*) = 0;
    virtual HRESULT STDMETHODCALLTYPE InitMenu(IUnknown*) = 0;
    virtual HRESULT STDMETHODCALLTYPE OnMenuSelect(UINT) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetIcon(HICON*) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetText(BSTR*) = 0;
};

// Hosted by the text service. The shell owns the display, placement, theme
// and lifetime of the returned icons. No separate notification icon.
class LanguageBar : public LangBarButton, public ITfSource {
    static constexpr DWORD button = 0x10000, inTray = 2, textColorIcon = 0x20;
    static constexpr DWORD hidden = 1, changed = 1 | 2 | 4, statusChanged = 0x10000;
    static constexpr DWORD clickRight = 1, clickLeft = 2, native = 1;
    Ptr<ITfLangBarItemMgr> items;
    Ptr<ITfLangBarItemSink> observer;
    Ptr<ITfCompartment> conversion;
    DWORD status = 0, observerId = 0;
    TfClientId client = 0;
    virtual bool clickMode() = 0;
    virtual bool clickSettings() = 0;

    void notify(DWORD flags) {
        Ptr<ITfLangBarItemSink> sink;
        sink.reset(observer.get());
        if (sink) sink->OnUpdate(flags);
    }

    void publish() {
        if (!conversion) return;
        VARIANT previous{};
        conversion->GetValue(&previous);
        bool valid = previous.vt == VT_I4;
        LONG bits = valid ? previous.lVal : 0;
        VariantClear(&previous);
        VARIANT value{};
        value.vt = VT_I4;
        value.lVal = english ? (bits & ~native) : (bits | native);
        if (!valid || value.lVal != bits) conversion->SetValue(client, &value);
    }

protected:
    bool english = false;

    void startBar(ITfThreadMgr* manager, TfClientId id) {
        client = id;
        status = 0;
        Ptr<ITfCompartmentMgr> compartments;
        if (compartments.query(manager))
            compartments->GetCompartment(conversionMode, conversion.put());
        publish();
        if (items.query(manager)) {
#ifdef RRP_TEST_CLIENT
            Ptr<ITfLangBarItem> existing;
            if (items->GetItem(inputModeItem, existing.put())==S_OK && existing) {
                fprintf(stderr, "Pre-existing mode indicator\n");
                CoCreateGuid(&probeMode);
            }
#endif
            HRESULT result = items->AddItem(this);
#ifdef RRP_TEST_CLIENT
            if (FAILED(result)) fprintf(stderr, "AddItem failure %08lx\n",result);
#endif
            if (FAILED(result)) items.reset();
        }
    }

    void stopBar() {
        if (items) items->RemoveItem(this);
        items.reset();
        observer.reset();
        conversion.reset();
        client = 0;
        english = false;
    }

    void setEnglish(bool value) {
        if (english == value) return;
        english = value;
        publish();
        notify(changed);
    }

public:
    HRESULT STDMETHODCALLTYPE GetInfo(TF_LANGBARITEMINFO* info) override {
        if (!info) return E_POINTER;
        *info = {};
#ifdef RRP_TEST_CLIENT
        info->clsidService = probeService;
        info->guidItem = probeMode;
#else
        info->clsidService = service;
        info->guidItem = inputModeItem;
#endif
        info->dwStyle = button | inTray | textColorIcon;
#ifdef RRP_TEST_CLIENT
        if (probeMode != inputModeItem) info->dwStyle = button;
#endif
        return StringCchCopyW(info->szDescription, ARRAYSIZE(info->szDescription), name);
    }
    HRESULT STDMETHODCALLTYPE GetStatus(DWORD* result) override {
        if (!result) return E_POINTER;
        *result = status;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE Show(BOOL show) override {
        DWORD next = show ? 0 : hidden;
        if (status != next) {
            status = next;
            notify(statusChanged);
        }
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetTooltipString(BSTR* text) override {
        if (!text) return E_POINTER;
        *text = SysAllocString(english ? L"RAMREM · 英文" : L"RAMREM · 中文");
        return *text ? S_OK : E_OUTOFMEMORY;
    }
    HRESULT STDMETHODCALLTYPE OnClick(DWORD click, POINT, const RECT*) override {
        if (click == clickRight) return clickSettings() ? S_OK : S_FALSE;
        return click == clickLeft && clickMode() ? S_OK : S_FALSE;
    }
    HRESULT STDMETHODCALLTYPE InitMenu(IUnknown*) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE OnMenuSelect(UINT) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE GetText(BSTR* text) override {
        if (!text) return E_POINTER;
        *text = SysAllocString(english ? L"英" : L"中");
        return *text ? S_OK : E_OUTOFMEMORY;
    }

    HRESULT STDMETHODCALLTYPE GetIcon(HICON* icon) override {
        if (!icon) return E_POINTER;
        *icon = nullptr;
        const int side = GetSystemMetrics(SM_CXSMICON);
        // Black text on a transparent monochrome AND/XOR mask lets Windows
        // apply the correct taskbar foreground color in both themes.
        HDC dc = CreateCompatibleDC(nullptr);
        HBITMAP mask = CreateBitmap(side, side * 2, 1, 1, nullptr);
        HFONT font = CreateFontW(-side, 0, 0, 0, FW_NORMAL, FALSE, FALSE, FALSE,
            DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, NONANTIALIASED_QUALITY,
            DEFAULT_PITCH, L"Microsoft YaHei UI");
        if (dc && mask && font) {
            HGDIOBJ oldBitmap = SelectObject(dc, mask);
            HGDIOBJ oldFont = SelectObject(dc, font);
            RECT box{0, 0, side, side};
            PatBlt(dc, 0, 0, side, side, WHITENESS);
            PatBlt(dc, 0, side, side, side, BLACKNESS);
            SetBkMode(dc, TRANSPARENT);
            DrawTextW(dc, english ? L"英" : L"中", 1, &box, DT_CENTER | DT_VCENTER | DT_SINGLELINE);
            SelectObject(dc, oldFont);
            SelectObject(dc, oldBitmap);
            ICONINFO info{TRUE, 0, 0, mask, nullptr};
            *icon = CreateIconIndirect(&info);
        }
        if (font) DeleteObject(font);
        if (mask) DeleteObject(mask);
        if (dc) DeleteDC(dc);
        return *icon ? S_OK : E_FAIL;
    }

    HRESULT STDMETHODCALLTYPE AdviseSink(REFIID iid, IUnknown* sink, DWORD* cookie) override {
        if (!sink || !cookie) return E_POINTER;
        *cookie = TF_INVALID_COOKIE;
        if (iid != __uuidof(ITfLangBarItemSink)) return CONNECT_E_CANNOTCONNECT;
        if (observer) return CONNECT_E_ADVISELIMIT;
        if (!observer.query(sink)) return CONNECT_E_CANNOTCONNECT;
        *cookie = ++observerId;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE UnadviseSink(DWORD cookie) override {
        if (!observer || cookie != observerId) return CONNECT_E_NOCONNECTION;
        observer.reset();
        return S_OK;
    }
};
}
