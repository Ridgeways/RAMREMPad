#include "client.h"
#include "keys.h"
#include "field.h"
#include "document.h"
#include "languagebar.h"
#include "searchview.h"
#include "candidateui.h"

namespace rrp {
#ifdef RRP_TEST_CLIENT
static Ptr<ITfKeyEventSink> testKeys;
static bool testSearch = false;
static bool testInserting = false;
static bool testBeforeEditSink = false;
static SearchView* testView = nullptr;
#endif
static constexpr GUID extended = {0x6e4e2102,0xf9cd,0x433d,{0xb4,0x96,0x30,0x3c,0xe0,0x3a,0x65,0x07}};
// ITfTextInputProcessorEx is missing from older MinGW headers.
struct ProcessorEx : ITfTextInputProcessor {
    virtual HRESULT STDMETHODCALLTYPE ActivateEx(ITfThreadMgr*, TfClientId, DWORD) = 0;
};
// ITfTextLayoutSink reports scroll/reflow without reading document contents.
static constexpr GUID layoutSinkId = {0x2af2d06a,0xdd5b,0x4927,{0xa0,0xb4,0x54,0xf1,0x9c,0x91,0xfa,0xde}};
struct LayoutSink : IUnknown {
    virtual HRESULT STDMETHODCALLTYPE OnLayoutChange(ITfContext*, int, ITfContextView*) = 0;
};

class Service final : public ProcessorEx, public LanguageBar, public ITfKeyEventSink, public ITfThreadMgrEventSink,
                      public ITfThreadFocusSink, public ITfTextEditSink, public LayoutSink, private Counted {
    class Edit final : public ITfEditSession, private Counted {
        Service* host;
        Ptr<ITfContext> target;
        Packet packet;
    public:
        BOOL eaten = FALSE;
        Edit(Service* service, ITfContext* ctx, const Packet& p) : host(service), packet(p) {
            host->AddRef();
            target.reset(ctx);
        }
        ~Edit() override { host->Release(); }
        ULONG STDMETHODCALLTYPE AddRef() override { return retain(); }
        ULONG STDMETHODCALLTYPE Release() override { return drop(); }
        HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
            if (!out) return E_POINTER;
            *out = nullptr;
            if (iid != IID_IUnknown && iid != __uuidof(ITfEditSession)) return E_NOINTERFACE;
            *out = static_cast<ITfEditSession*>(this);
            AddRef();
            return S_OK;
        }
        HRESULT STDMETHODCALLTYPE DoEditSession(TfEditCookie cookie) override {
            return host->apply(target.get(), cookie, packet, eaten);
        }
    };

    Ptr<ITfThreadMgr> manager;
    Ptr<ITfContext> active;
    Ptr<ITfRange> selection;
    TfClientId tid = 0;
    DWORD threadCookie = TF_INVALID_COOKIE, focusCookie = TF_INVALID_COOKIE, editCookie = TF_INVALID_COOKIE;
    DWORD layoutCookie = TF_INVALID_COOKIE;
    bool moved = false;
    POINT origin{};
    HWND timerWindow = nullptr, field = nullptr;
    uint64_t generation = 1;
    Client pipe;
    // No span, retained range or selection lookup until a link is negotiated.
    std::unique_ptr<DocumentSpan> document;
    SearchView searchView;
    Ptr<CandidateUI> candidates;
    bool uiOnly = false;
    bool advised = false, composing = false, busy = false;
    HWND shiftField = nullptr;
    Ptr<ITfContext> shiftContext;
    bool restricted = false, console = false;

    static LRESULT CALLBACK timerProc(HWND hwnd, UINT message, WPARAM w, LPARAM l) {
        if (message == WM_TIMER && w == 1) {
            auto self = reinterpret_cast<Service*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
            if (self) {
                self->AddRef();
                self->poll();
                self->Release();
            }
            return 0;
        }
        return DefWindowProcW(hwnd, message, w, l);
    }

    void watch(bool on) {
        if (!timerWindow && on) {
            timerWindow = CreateWindowExW(0, L"STATIC", nullptr, 0, 0, 0, 0, 0, HWND_MESSAGE, nullptr, nullptr, nullptr);
            if (timerWindow) {
                SetWindowLongPtrW(timerWindow, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(this));
                SetWindowLongPtrW(timerWindow, GWLP_WNDPROC, reinterpret_cast<LONG_PTR>(timerProc));
            }
        }
        if (timerWindow) {
            if (on) SetTimer(timerWindow, 1, 65, nullptr);
            else KillTimer(timerWindow, 1);
        }
    }

    void clearShift() {
        shiftField = nullptr;
        shiftContext.reset();
    }

    void endUI() {
        if (!candidates) return;
        Ptr<CandidateUI> closing;
        closing.reset(candidates.get());
        candidates.reset();
        closing->end();
    }
    void updateUI(Response& response) {
        if (!composing) { endUI(); return; }
        if (!candidates || !response.page) return;
        Ptr<CandidateUI> updating;
        updating.reset(candidates.get()); // the sink may change focus synchronously
        updating->update(response.page);
    }
    bool delegated() const { return candidates && candidates->delegated(); }

    void cancel(bool declined = false) {
        ++generation;
        clearShift();
        composing = false;
        watch(false);
        searchView.destroy();
        field = nullptr;
        pipe.discardSession(declined); // host discards the uncommitted suffix on disconnect
        if (document) document->clear();
        selection.reset();
        DWORD cookie = editCookie, layout = layoutCookie;
        editCookie = layoutCookie = TF_INVALID_COOKIE;
        Ptr<ITfSource> source;
        if (source.query(active.get())) {
            if (cookie != TF_INVALID_COOKIE) source->UnadviseSink(cookie);
            if (layout != TF_INVALID_COOKIE) source->UnadviseSink(layout);
        }
        active.reset();
        endUI();
    }

    bool current(ITfContext* ctx, const Packet& packet) const {
        if (!manager || !field || field != GetFocus() || generation != packet.context ||
            ctx != active.get() || restricted) return false;
        Ptr<ITfDocumentMgr> doc;
        Ptr<ITfContext> top;
        if (FAILED(manager->GetFocus(doc.put())) || !doc || FAILED(doc->GetTop(top.put())) || !top) return false;
        Ptr<IUnknown> a, b;
        return a.query(ctx) && b.query(top.get()) && a.get() == b.get();
    }

    HRESULT apply(ITfContext* ctx, TfEditCookie cookie, Packet& packet, BOOL& eaten) {
        if (!current(ctx, packet) || !usable(ctx, field)) return S_FALSE;
        TF_SELECTION selected{};
        ULONG count = 0;
        if (FAILED(ctx->GetSelection(cookie, TF_DEFAULT_SELECTION, 1, &selected, &count)) ||
            count != 1 || !selected.range) return S_FALSE;
        Ptr<ITfRange> range;
        range.reset(selected.range);
        selected.range->Release();
        Ptr<ITfRange> caret;
        if (range->Clone(caret.put()) != S_OK || !caret ||
            caret->Collapse(cookie, selected.style.ase == TF_AE_START ? TF_ANCHOR_START : TF_ANCHOR_END) != S_OK)
            return S_FALSE;
        auto access = fieldAccess(ctx, cookie, caret.get());
        if (access == FieldAccess::Blocked) return S_FALSE;
        if (selection) {
            BOOL start = FALSE, end = FALSE;
            if (FAILED(selection->IsEqualStart(cookie, range.get(), TF_ANCHOR_START, &start)) ||
                FAILED(selection->IsEqualEnd(cookie, range.get(), TF_ANCHOR_END, &end)) || !start || !end) return S_FALSE;
        }
        Ptr<ITfInsertAtSelection> insert;
        if (!insert.query(ctx)) return S_FALSE;
        if (!candidates && packet.command == Command::Key) {
            Ptr<CandidateUI> opening;
            *opening.put() = new(std::nothrow) CandidateUI;
            if (opening && opening->begin(manager.get(), ctx)) {
                if (!current(ctx, packet)) { opening->end(); return S_FALSE; }
                candidates.reset(opening.get());
            } else if (uiOnly) return S_FALSE;
        }
        if (packet.command != Command::Pick) locate(ctx, cookie, caret.get(), field, packet);
        bool displayHere = pipe.inContainer();
#ifdef RRP_TEST_CLIENT
        displayHere = testSearch;
        testView = &searchView;
#endif
        packet.modifiers &= ~(withPopup | withCandidatePage);
        if (delegated()) {
            searchView.destroy();
            packet.modifiers |= withCandidatePage;
        } else if (displayHere && searchView.prepare(ctx, field)) packet.modifiers |= withPopup;
        origin = {};
        ClientToScreen(field, &origin);
        moved = false;
        if (!current(ctx, packet)) return S_FALSE;
        Response response{};
        Surroundings nearby;
        auto eligible = [&] {
            return !console && !displayHere && !selected.style.fInterimChar && linkedField(access);
        };
        DocumentPosition* position = nullptr;
        if (document && pipe.linked() && eligible()) {
            bool unchanged = selection && editCookie != TF_INVALID_COOKIE &&
                packet.command == Command::Key && packet.key >= 'a' && packet.key <= 'z' && !packet.modifiers;
            position = document->position(pipe, ctx, cookie, range.get(), unchanged);
        }
        BOOL collapsed = FALSE;
        bool include = composing && selection && !console && !selected.style.fInterimChar &&
            access == FieldAccess::Text && pipe.mayRead(packet) &&
            range->IsEqualStart(cookie, range.get(), TF_ANCHOR_END, &collapsed) == S_OK && collapsed &&
            readSurroundings(ctx, cookie, caret.get(), nearby);
        if (!current(ctx, packet) || !pipe.send(packet, response, include ? &nearby : nullptr, position) ||
            !current(ctx, packet)) return S_FALSE;
        if (pipe.linked() && eligible()) {
            if (!document) document.reset(new(std::nothrow) DocumentSpan);
            else if (!position || (response.flags & 64)) { document->clear(); position = nullptr; }
        } else if (document) {
            document.reset();
            position = nullptr;
        }
        if (response.length) {
            Ptr<ITfRange> inserted;
#ifdef RRP_TEST_CLIENT
            testInserting = true;
#endif
            HRESULT hr = insert->InsertTextAtSelection(cookie, 0, response.text, (LONG)response.length, inserted.put());
#ifdef RRP_TEST_CLIENT
            testInserting = false;
#endif
            if (FAILED(hr)) return hr;
            if (document) {
                if (hr == S_OK && response.eaten() && generation == packet.context)
                    document->inserted(pipe, ctx, cookie, inserted.get(), packet, response,
                        position ? *position : DocumentPosition{});
                else document->clear();
            }
            if (inserted && SUCCEEDED(inserted->Collapse(cookie, TF_ANCHOR_END))) {
                TF_SELECTION after{inserted.get(), {TF_AE_END, FALSE}};
                ctx->SetSelection(cookie, 1, &after);
            }
        }
        eaten = response.eaten();
        if (generation != packet.context) return S_OK;
        composing = response.composing();
        selection.reset(composing && !response.length ? range.get() : nullptr);
        if (searchView.available()) searchView.present(response);
        watch(composing);
        if (packet.command == Command::Toggle && eaten) setEnglish(response.english());
        updateUI(response);
        return S_OK;
    }

    bool execute(ITfContext* ctx, Packet packet) {
        if (!ctx || !manager || restricted || busy) return false;
        HWND hwnd = GetFocus();
        if (active.get() != ctx || field != hwnd) {
            if (active) cancel();
            if (!hwnd || packet.command == Command::Poll) return false;
            active.reset(ctx);
            field = hwnd;
            Ptr<ITfSource> source;
            if (source.query(ctx)) {
                source->AdviseSink(__uuidof(ITfTextEditSink), static_cast<ITfTextEditSink*>(this), &editCookie);
                source->AdviseSink(layoutSinkId, static_cast<LayoutSink*>(this), &layoutCookie);
            }
        }
        packet.context = generation;
        packet.window = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(hwnd));
        auto edit = new(std::nothrow) Edit(this, ctx, packet);
        if (!edit) return false;
        HRESULT result = E_FAIL;
        busy = true;
        HRESULT hr = ctx->RequestEditSession(tid, edit, TF_ES_SYNC | TF_ES_READWRITE, &result);
        busy = false;
        bool ok = hr == S_OK && result == S_OK;
#ifdef RRP_TEST_CLIENT
        if (!ok) fprintf(stderr, "edit hr=%08lx result=%08lx\n",hr,result);
#endif
        bool eaten = ok && edit->eaten;
        edit->Release();
        if (!ok) cancel(hr == S_OK && result == S_FALSE);
        return eaten;
    }

    void poll() {
        if (!composing || busy || !active) return;
        if (GetFocus() != field) { cancel(); return; }
        Packet p;
        if (delegated()) searchView.destroy();
        else if (searchView.takePointer(p)) { execute(active.get(), p); return; }
        p.command = Command::Check;
        p.context = generation;
        p.window = static_cast<uint64_t>(reinterpret_cast<uintptr_t>(field));
        if (delegated()) p.modifiers |= withCandidatePage;
        else if (searchView.available()) {
            p.modifiers |= withPopup;
            p.key = searchView.revision();
        }
        Response state{};
        // A quiet popup does not need to take an edit lock on every tick.
        // A pointer commit stays queued until its original field is checked.
        if (!pipe.send(p, state) || (!state.eaten() && !state.composing())) { cancel(); return; }
        if (searchView.available()) searchView.present(state);
        updateUI(state);
        if (generation != p.context || !active) return;
        POINT now{};
        ClientToScreen(field, &now);
        if (!state.eaten() && !moved && now.x == origin.x && now.y == origin.y) return;
        p.command = Command::Poll;
        execute(active.get(), p);
    }

    static bool down(int key) { return (GetKeyState(key) & 0x8000) != 0; }
    static bool systemKey() { return down(VK_MENU) || down(VK_LWIN) || down(VK_RWIN); }
    static bool caps() { return (GetKeyState(VK_CAPITAL) & 1) != 0; }
    // A TSF client can deliver KeyDown directly, or test it first (even more
    // than once). Both routes must arm a tap AND disarm it on a chord.
    bool prepareKey(ITfContext* ctx, WPARAM vk, LPARAM flags, Packet& p) {
        if (restricted || busy || !manager) return false;
        HWND hwnd = GetFocus();
        if (active && (active.get() != ctx || field != hwnd)) cancel();
        if (document && document->active()) document->key(vk, composing, down(VK_CONTROL));
        if (shiftKey(vk)) {
            if (!(flags & (1u << 30))) {
                clearShift();
                if (ctx && hwnd && !systemKey() && !down(VK_CONTROL) && !caps() &&
                    !(down(VK_LSHIFT) && down(VK_RSHIFT))) {
                    shiftField = hwnd;
                    shiftContext.reset(ctx);
                }
            }
            return false; // preserve the application's normal modifier handling
        }
        clearShift();
        if (translate(vk, down(VK_SHIFT), down(VK_CONTROL), systemKey(), caps(), composing, english, p))
            return true;
        if (composing && !modifierKey(vk)) cancel();
        return false;
    }

    bool shiftTap(ITfContext* ctx) const {
        return shiftField && shiftField == GetFocus() && shiftContext.get() == ctx &&
               manager && !restricted && !busy && !systemKey() && !down(VK_CONTROL) &&
               !caps() && !down(VK_LBUTTON) && !down(VK_RBUTTON) && usable(ctx, shiftField);
    }

    bool toggle(ITfContext* ctx) {
        if (restricted || busy || !manager || !pipe.ready()) return false;
        if (!composing) {
            // Switching an idle keyboard does not require a document write lock.
            setEnglish(!english);
            return true;
        }
        if (!ctx || ctx != active.get() || field != GetFocus()) return false;
        Packet p;
        p.command = Command::Toggle;
        p.modifiers = english ? 8 : 0;
        return execute(ctx, p);
    }

    bool clickMode() override {
        clearShift();
        return toggle(active.get());
    }

    bool clickSettings() override {
        if (restricted || busy || !manager) return false;
        Packet p;
        p.command = Command::Settings;
        Response response{};
        return pipe.send(p, response) && response.eaten();
    }

public:
    ULONG STDMETHODCALLTYPE AddRef() override { return retain(); }
    ULONG STDMETHODCALLTYPE Release() override { return drop(); }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (iid == IID_IUnknown || iid == __uuidof(ITfTextInputProcessor) || iid == extended)
            *out = static_cast<ProcessorEx*>(this);
        else if (iid == __uuidof(ITfLangBarItem) || iid == buttonId) *out = static_cast<LangBarButton*>(this);
        else if (iid == __uuidof(ITfSource)) *out = static_cast<ITfSource*>(this);
        else if (iid == __uuidof(ITfKeyEventSink)) *out = static_cast<ITfKeyEventSink*>(this);
        else if (iid == __uuidof(ITfThreadMgrEventSink)) *out = static_cast<ITfThreadMgrEventSink*>(this);
        else if (iid == __uuidof(ITfThreadFocusSink)) *out = static_cast<ITfThreadFocusSink*>(this);
        else if (iid == __uuidof(ITfTextEditSink)) *out = static_cast<ITfTextEditSink*>(this);
        else if (iid == layoutSinkId) *out = static_cast<LayoutSink*>(this);
        else return E_NOINTERFACE;
        AddRef();
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE Activate(ITfThreadMgr* mgr, TfClientId client) override {
        DWORD flags = 0;
        Ptr<ITfThreadMgrEx> ex;
        if (ex.query(mgr)) ex->GetActiveFlags(&flags);
        return ActivateEx(mgr, client, flags);
    }

    HRESULT STDMETHODCALLTYPE ActivateEx(ITfThreadMgr* mgr, TfClientId client, DWORD flags) override {
        if (!mgr) return E_INVALIDARG;
        if (manager) Deactivate();
        restricted = (flags & TF_TMAE_SECUREMODE) != 0;
        uiOnly = (flags & TF_TMAE_UIELEMENTENABLEDONLY) != 0;
        console = (flags & TF_TMAE_CONSOLE) != 0;
        if (restricted) return S_OK;
        manager.reset(mgr);
        tid = client;
        Ptr<ITfSource> source;
        Ptr<ITfKeystrokeMgr> keys;
        HRESULT hr = E_NOINTERFACE;
        if (!source.query(mgr) || !keys.query(mgr) ||
            FAILED(hr = source->AdviseSink(__uuidof(ITfThreadMgrEventSink), static_cast<ITfThreadMgrEventSink*>(this), &threadCookie)) ||
            FAILED(hr = keys->AdviseKeyEventSink(client, static_cast<ITfKeyEventSink*>(this), TRUE))) {
#ifdef RRP_TEST_CLIENT
            fprintf(stderr, "Activation failure: thread sink %08lx, client %08lx\n",threadCookie,client);
#endif
            Deactivate();
            return hr;
        }
        advised = true;
#ifdef RRP_TEST_CLIENT
        testKeys.reset(this);
#endif
        source->AdviseSink(__uuidof(ITfThreadFocusSink), static_cast<ITfThreadFocusSink*>(this), &focusCookie);
        startBar(mgr, client);
        wake::request();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE Deactivate() override {
        cancel();
        stopBar();
        if (timerWindow) {
            SetWindowLongPtrW(timerWindow, GWLP_USERDATA, 0);
            DestroyWindow(timerWindow);
            timerWindow = nullptr;
        }
        Ptr<ITfKeystrokeMgr> keys;
        if (advised && keys.query(manager.get())) keys->UnadviseKeyEventSink(tid);
        advised = false;
        Ptr<ITfSource> source;
        if (source.query(manager.get())) {
            if (threadCookie != TF_INVALID_COOKIE) source->UnadviseSink(threadCookie);
            if (focusCookie != TF_INVALID_COOKIE) source->UnadviseSink(focusCookie);
        }
        focusCookie = threadCookie = TF_INVALID_COOKIE;
        manager.reset();
        tid = 0;
        return S_OK;
    }

    HRESULT STDMETHODCALLTYPE OnSetFocus(BOOL foreground) override { if (!foreground) cancel(); return S_OK; }
    HRESULT STDMETHODCALLTYPE OnSetFocus(ITfDocumentMgr* next, ITfDocumentMgr* prev) override {
        if (next != prev) cancel();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnInitDocumentMgr(ITfDocumentMgr*) override { return S_OK; }
    HRESULT STDMETHODCALLTYPE OnUninitDocumentMgr(ITfDocumentMgr*) override { return S_OK; }
    HRESULT STDMETHODCALLTYPE OnPushContext(ITfContext* ctx) override {
        if (active && ctx != active.get()) cancel();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnPopContext(ITfContext* ctx) override {
        if (ctx == active.get()) cancel();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnSetThreadFocus() override {
        if (manager && !restricted) wake::request();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnKillThreadFocus() override { cancel(); return S_OK; }
    HRESULT STDMETHODCALLTYPE OnLayoutChange(ITfContext* ctx, int, ITfContextView*) override {
        if (active.get() == ctx) moved = true;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnEndEdit(ITfContext* ctx, TfEditCookie cookie, ITfEditRecord* record) override {
#ifdef RRP_TEST_CLIENT
        testBeforeEditSink = false;
#endif
        BOOL changed = FALSE;
        // A browser can switch fields without replacing its window or TSF
        // context. Drop the prior session if it has become a protected field.
        if (!busy && ctx == active.get() && (composing || (document && document->active())) &&
            (field != GetFocus() || !usable(ctx, field) ||
             (selection && fieldAccess(ctx, cookie, selection.get()) == FieldAccess::Blocked))) {
            cancel();
            return S_OK;
        }
        if (document && document->active() && !busy && ctx == active.get() && record && field == GetFocus())
            document->changed(pipe, ctx, cookie, record);
        if (!busy && composing && ctx == active.get() && record &&
            SUCCEEDED(record->GetSelectionStatus(&changed)) && changed) cancel();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnTestKeyDown(ITfContext* ctx, WPARAM vk, LPARAM flags, BOOL* eaten) override {
        if (!eaten) return E_POINTER;
        *eaten = FALSE;
        Packet p;
        if (!prepareKey(ctx, vk, flags, p)) return S_OK;
        if (usable(ctx, GetFocus()) && pipe.ready()) *eaten = TRUE;
        else if (composing) cancel();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnKeyDown(ITfContext* ctx, WPARAM vk, LPARAM flags, BOOL* eaten) override {
        if (!eaten) return E_POINTER;
        Packet p;
        *eaten = prepareKey(ctx, vk, flags, p) && execute(ctx, p);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnTestKeyUp(ITfContext* ctx, WPARAM vk, LPARAM, BOOL* eaten) override {
        if (!eaten) return E_POINTER;
        *eaten = shiftKey(vk) && shiftTap(ctx) && pipe.ready();
        if (shiftKey(vk) && !*eaten) clearShift();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnKeyUp(ITfContext* ctx, WPARAM vk, LPARAM, BOOL* eaten) override {
        if (!eaten) return E_POINTER;
        *eaten = FALSE;
        if (shiftKey(vk)) {
            const bool tap = shiftTap(ctx);
            clearShift();
            if (tap) *eaten = toggle(ctx);
        }
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE OnPreservedKey(ITfContext*, REFGUID, BOOL* eaten) override {
        if (!eaten) return E_POINTER;
        *eaten = FALSE;
        return S_OK;
    }
};

class Factory final : public IClassFactory, private Counted {
public:
    ULONG STDMETHODCALLTYPE AddRef() override { return retain(); }
    ULONG STDMETHODCALLTYPE Release() override { return drop(); }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (iid != IID_IUnknown && iid != IID_IClassFactory) return E_NOINTERFACE;
        *out = static_cast<IClassFactory*>(this);
        AddRef();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* outer, REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (outer) return CLASS_E_NOAGGREGATION;
        auto item = new(std::nothrow) Service();
        if (!item) return E_OUTOFMEMORY;
        HRESULT hr = item->QueryInterface(iid, out);
        item->Release();
        return hr;
    }
    HRESULT STDMETHODCALLTYPE LockServer(BOOL lock) override {
        if (lock) InterlockedIncrement(&live); else InterlockedDecrement(&live);
        return S_OK;
    }
};
}

STDAPI DllGetClassObject(REFCLSID clsid, REFIID iid, void** out) {
    if (!out) return E_POINTER;
    *out = nullptr;
    if (clsid != rrp::service) return CLASS_E_CLASSNOTAVAILABLE;
    auto factory = new(std::nothrow) rrp::Factory();
    if (!factory) return E_OUTOFMEMORY;
    HRESULT result = factory->QueryInterface(iid, out);
    factory->Release();
    return result;
}

STDAPI DllCanUnloadNow() {
    return InterlockedCompareExchange(&rrp::live, 0, 0) ? S_FALSE : S_OK;
}
