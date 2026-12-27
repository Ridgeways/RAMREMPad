#pragma once
#include "protocol.h"

namespace rrp {
static LONG live = 0;
class Counted {
    LONG refs = 1;
protected:
    Counted() { InterlockedIncrement(&live); }
    virtual ~Counted() { InterlockedDecrement(&live); }
    ULONG retain() { return InterlockedIncrement(&refs); }
    ULONG drop() { ULONG n = InterlockedDecrement(&refs); if (!n) delete this; return n; }
};

// ITfCandidateListUIElement is missing from older MinGW headers.
inline constexpr GUID candidateListId = {0xea1ea138,0x19df,0x11d7,{0xa6,0xd2,0x00,0x06,0x5b,0x84,0x43,0x5c}};
struct CandidateList : ITfUIElement {
    virtual HRESULT STDMETHODCALLTYPE GetUpdatedFlags(DWORD*) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetDocumentMgr(ITfDocumentMgr**) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetCount(UINT*) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetSelection(UINT*) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetString(UINT,BSTR*) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetPageIndex(UINT*,UINT,UINT*) = 0;
    virtual HRESULT STDMETHODCALLTYPE SetPageIndex(UINT*,UINT) = 0;
    virtual HRESULT STDMETHODCALLTYPE GetCurrentPage(UINT*) = 0;
};

// The host may retain this object after EndUIElement. Do not retain the
// service, the text field or any candidate string after a focus change.
class CandidateUI final : public CandidateList, private Counted {
    Ptr<ITfUIElementMgr> ui;
    Ptr<ITfDocumentMgr> document;
    DWORD id = TF_INVALID_COOKIE;
    BOOL visible = FALSE;
    std::unique_ptr<CandidatePage> page;
    UINT count = 0;

public:
    bool begin(ITfThreadMgr* manager, ITfContext* ctx) {
        if (!ui.query(manager) || FAILED(ctx->GetDocumentMgr(document.put())) || !document) return false;
        BOOL show = TRUE;
        if (FAILED(ui->BeginUIElement(this, &show, &id))) return false;
        visible = show;
        return true;
    }
    bool delegated() const { return !visible; }
    void update(std::unique_ptr<CandidatePage>& next) {
        if (!next || !ui || visible) return;
        if (page && page->length == next->length && page->selected == next->selected &&
            !memcmp(page->labels, next->labels, next->length * sizeof(wchar_t))) return;
        count = 0;
        for (UINT i = 0; i < next->length; ++i) if (!next->labels[i]) ++count;
        page = std::move(next);
        ui->UpdateUIElement(id);
    }
    void end() {
        visible = FALSE;
        page.reset();
        count = 0;
        document.reset();
        if (ui) ui->EndUIElement(id);
        ui.reset();
    }

    ULONG STDMETHODCALLTYPE AddRef() override { return retain(); }
    ULONG STDMETHODCALLTYPE Release() override { return drop(); }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (iid != IID_IUnknown && iid != __uuidof(ITfUIElement) && iid != candidateListId) return E_NOINTERFACE;
        *out = static_cast<CandidateList*>(this);
        AddRef();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetDescription(BSTR* value) override {
        if (!value) return E_POINTER;
        *value = SysAllocString(name);
        return *value ? S_OK : E_OUTOFMEMORY;
    }
    HRESULT STDMETHODCALLTYPE GetGUID(GUID* value) override {
        if (!value) return E_POINTER;
        *value = profile;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE Show(BOOL show) override {
        if (!document) return S_FALSE;
        visible = show;
        if (visible) { page.reset(); count = 0; }
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE IsShown(BOOL* show) override {
        if (!show) return E_POINTER;
        *show = visible;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetUpdatedFlags(DWORD* flags) override {
        if (!flags) return E_POINTER;
        *flags = 0x3f; // TF_CLUIE_*: a complete, single current page.
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetDocumentMgr(ITfDocumentMgr** value) override {
        if (!value) return E_POINTER;
        *value = document.get();
        if (!*value) return S_FALSE;
        (*value)->AddRef();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetCount(UINT* value) override {
        if (!value) return E_POINTER;
        *value = count;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetSelection(UINT* value) override {
        if (!value) return E_POINTER;
        *value = 0;
        if (!page || !page->selected || page->selected > count) return S_FALSE;
        *value = page->selected - 1;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetString(UINT index, BSTR* value) override {
        if (!value) return E_POINTER;
        *value = nullptr;
        if (index >= count) return E_INVALIDARG;
        const wchar_t* text = page->labels;
        for (UINT i = 0; i < index; ++i) text += wcslen(text) + 1;
        *value = SysAllocString(text);
        return *value ? S_OK : E_OUTOFMEMORY;
    }
    HRESULT STDMETHODCALLTYPE GetPageIndex(UINT* indexes, UINT size, UINT* pages) override {
        if (!pages || (size && !indexes)) return E_POINTER;
        *pages = count ? 1 : 0;
        if (size && count) indexes[0] = 0;
        return size < *pages ? S_FALSE : S_OK;
    }
    HRESULT STDMETHODCALLTYPE SetPageIndex(UINT* indexes, UINT pages) override {
        return pages == 1 && indexes && !indexes[0] ? S_OK : E_INVALIDARG;
    }
    HRESULT STDMETHODCALLTYPE GetCurrentPage(UINT* value) override {
        if (!value) return E_POINTER;
        *value = 0;
        return count ? S_OK : S_FALSE;
    }
};
}
