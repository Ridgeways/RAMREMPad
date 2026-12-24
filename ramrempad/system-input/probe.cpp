// Real Windows TSF document with an in-memory text store. Registration and
// activation are process-local. No global input or foreground desktop interaction.
#define RRP_TEST_CLIENT
#include "tip.cpp"
#include <cstdio>
#include <string>
#include <cstring>

using namespace rrp;
static void check(bool pass, const char* desc, HRESULT hr = S_OK) {
    if (pass) return;
    std::fprintf(stderr, "FAILED: %s (hr=0x%08lx, win32=%lu)\n", desc, (unsigned long)hr, GetLastError());
    std::fflush(stderr);
    ExitProcess(2);
}
#define VERIFY(e) do { HRESULT hr_ = (e); check(SUCCEEDED(hr_), #e, hr_); } while(0)

class Store final : public ITextStoreACP, public ITfInputScope {
    ULONG refs = 1;
    Ptr<ITextStoreACPSink> sink;
    TS_SELECTION_ACP select{0, 0, {TS_AE_END, FALSE}};
    bool requestScope = false;
public:
    HWND hwnd;
    RECT caret{240, 140, 241, 164};
    void moveCaret(RECT next) {
        caret = next;
        VERIFY(sink->OnLayoutChange(TS_LC_CHANGE, 1));
    }
    std::wstring text;
    unsigned locks = 0, inserts = 0, reads = 0;
    bool exposeScope = false, rejectRead = false, transitory = false;
    InputScope scope = IS_DEFAULT;
    bool readOnly = false;
    explicit Store(HWND w) : hwnd(w) {}
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs; }
    ULONG STDMETHODCALLTYPE Release() override { auto n = --refs; if (!n) delete this; return n; }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** out) override {
        *out = nullptr;
        if (iid == __uuidof(ITfInputScope)) *out = static_cast<ITfInputScope*>(this);
        else if (iid == IID_IUnknown || iid == __uuidof(ITextStoreACP)) *out = static_cast<ITextStoreACP*>(this);
        else return E_NOINTERFACE;
        AddRef(); return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetInputScopes(InputScope** values, UINT* count) override {
        *values = static_cast<InputScope*>(CoTaskMemAlloc(sizeof(InputScope)));
        if (!*values) return E_OUTOFMEMORY;
        *count = 1;
        **values = scope;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetPhrase(BSTR**,UINT*) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE GetRegularExpression(BSTR*) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE GetSRGS(BSTR*) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE GetXML(BSTR*) override { return E_NOTIMPL; }
    void setField(std::wstring left, std::wstring right, InputScope value = IS_DEFAULT, LONG selected = 0) {
        LONG old = (LONG)text.size();
        text = left + right;
        scope = value;
        select.acpStart = (LONG)left.size();
        select.acpEnd = select.acpStart + selected;
        TS_TEXTCHANGE change{0,old,(LONG)text.size()};
        sink->OnTextChange(0, &change);
        sink->OnAttrsChange(0, (LONG)text.size(), 1, &scopeId);
        sink->OnSelectionChange();
        reads = 0;
        contextReadAttempts = 0;
    }
    HRESULT STDMETHODCALLTYPE AdviseSink(REFIID iid, IUnknown *p, DWORD) override {
        return iid == __uuidof(ITextStoreACPSink) && sink.query(p) ? S_OK : E_NOINTERFACE;
    }
    HRESULT STDMETHODCALLTYPE UnadviseSink(IUnknown*) override { sink.reset(); return S_OK; }
    HRESULT STDMETHODCALLTYPE RequestLock(DWORD flags, HRESULT* session) override {
        if (!sink) return E_FAIL;
        ++locks;
        *session = sink->OnLockGranted(flags);
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetStatus(TS_STATUS* s) override {
        *s = {readOnly ? TS_SD_READONLY : 0ul, TS_SS_NOHIDDENTEXT | (transitory ? TS_SS_TRANSITORY : 0ul)};
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE QueryInsert(LONG start,LONG end,ULONG,LONG* a,LONG* b) override {
        *a = start; *b = end; return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetSelection(ULONG index, ULONG count, TS_SELECTION_ACP* s, ULONG* fetched) override {
        *fetched = 0;
        if (count && (index == 0 || index == TS_DEFAULT_SELECTION)) { s[0] = select; *fetched = 1; }
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE SetSelection(ULONG count,const TS_SELECTION_ACP* s) override {
        if (!count) return E_INVALIDARG;
        select = s[0]; return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetText(LONG start,LONG end,WCHAR* out,ULONG max,ULONG* got,TS_RUNINFO* runs,
                                      ULONG maxRuns,ULONG* returned,LONG* next) override {
        if (out && max) {
            ++reads;
            if (rejectRead) return E_FAIL;
        }
        if (end == -1) end = (LONG)text.size();
        if (start < 0 || end < start || (size_t)end > text.size()) return TS_E_INVALIDPOS;
        ULONG n = end-start;
        if (out && n > max) n = max;
        if (out) wmemcpy(out, text.data()+start, n);
        if (got) *got = out ? n : 0;
        if (runs && maxRuns) runs[0] = {n, TS_RT_PLAIN};
        if (returned) *returned = runs && maxRuns ? 1 : 0;
        if (next) *next = start + n;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE SetText(DWORD,LONG a,LONG b,const WCHAR* s,ULONG n,TS_TEXTCHANGE* change) override {
        if (readOnly || a < 0 || b < a || (size_t)b > text.size()) return TS_E_INVALIDPOS;
        text.replace(a, b-a, s, n);
        ++inserts;
        if (change) *change = {a,b,a+(LONG)n};
        select.acpStart = select.acpEnd = a+(LONG)n;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetFormattedText(LONG,LONG,IDataObject**) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE GetEmbedded(LONG,REFGUID,REFIID,IUnknown**) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE QueryInsertEmbedded(const GUID*,const FORMATETC*,BOOL* ok) override { *ok=FALSE; return S_OK; }
    HRESULT STDMETHODCALLTYPE InsertEmbedded(DWORD,LONG,LONG,IDataObject*,TS_TEXTCHANGE*) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE InsertTextAtSelection(DWORD flags,const WCHAR* value,ULONG size,LONG* a,LONG* b,TS_TEXTCHANGE* change) override {
        LONG l = select.acpStart, r = select.acpEnd;
        if (a) *a = l;
        if (b) *b = (flags & TS_IAS_QUERYONLY) ? r : l+(LONG)size;
        if (flags & TS_IAS_QUERYONLY) return S_OK;
        return SetText(0,l,r,value,size,change);
    }
    HRESULT STDMETHODCALLTYPE InsertEmbeddedAtSelection(DWORD,IDataObject*,LONG*,LONG*,TS_TEXTCHANGE*) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE RequestSupportedAttrs(DWORD,ULONG n,const TS_ATTRID* ids) override {
        requestScope = !n;
        for (ULONG i=0; i<n; ++i) if (ids[i] == scopeId) requestScope = true;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE RequestAttrsAtPosition(LONG,ULONG n,const TS_ATTRID* ids,DWORD flags) override {
        if (transitory) { requestScope = false; return S_OK; }
        return RequestSupportedAttrs(flags,n,ids);
    }
    HRESULT STDMETHODCALLTYPE RequestAttrsTransitioningAtPosition(LONG,ULONG,const TS_ATTRID*,DWORD) override { return S_OK; }
    HRESULT STDMETHODCALLTYPE FindNextAttrTransition(LONG,LONG end,ULONG,const TS_ATTRID*,DWORD,LONG* next,BOOL* found,LONG* offset) override {
        *next = end; *found = FALSE; *offset = 0; return S_OK;
    }
    HRESULT STDMETHODCALLTYPE RetrieveRequestedAttrs(ULONG n, TS_ATTRVAL* values,ULONG* fetched) override {
        *fetched = 0;
        if (exposeScope && requestScope && n) {
            *values = {};
            values->idAttr = scopeId;
            values->varValue.vt = VT_UNKNOWN;
            values->varValue.punkVal = static_cast<ITfInputScope*>(this);
            AddRef();
            *fetched = 1;
        }
        requestScope = false;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetEndACP(LONG* length) override { *length = (LONG)text.size(); return S_OK; }
    HRESULT STDMETHODCALLTYPE GetActiveView(TsViewCookie* view) override { *view = 1; return S_OK; }
    HRESULT STDMETHODCALLTYPE GetACPFromPoint(TsViewCookie,const POINT*,DWORD,LONG* pos) override { *pos=0; return S_OK; }
    HRESULT STDMETHODCALLTYPE GetTextExt(TsViewCookie,LONG,LONG,RECT* bounds,BOOL* clipped) override {
        *bounds = caret; *clipped=FALSE; return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetScreenExt(TsViewCookie,RECT* bounds) override { *bounds={100,100,800,500}; return S_OK; }
    HRESULT STDMETHODCALLTYPE GetWnd(TsViewCookie,HWND* out) override { *out = hwnd; return S_OK; }
};

static void verifyDll(const wchar_t* file) {
    auto library = LoadLibraryExW(file,nullptr,LOAD_LIBRARY_SEARCH_SYSTEM32 | LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR);
    check(library != nullptr, "loading production tip");
    auto factory = reinterpret_cast<decltype(&DllGetClassObject)>(GetProcAddress(library,"DllGetClassObject"));
    auto unload = reinterpret_cast<decltype(&DllCanUnloadNow)>(GetProcAddress(library,"DllCanUnloadNow"));
    check(factory && unload && unload()==S_OK, "COM exports");
    {
        Ptr<IClassFactory> entry;
        VERIFY(factory(service,IID_IClassFactory,reinterpret_cast<void**>(entry.put())));
        Ptr<ITfTextInputProcessor> tip;
        VERIFY(entry->CreateInstance(nullptr,__uuidof(ITfTextInputProcessor),reinterpret_cast<void**>(tip.put())));
        Ptr<ITfKeyEventSink> sink;
        check(sink.query(tip.get()) && unload()==S_FALSE, "production class factory");
        Ptr<LangBarButton> button;
        VERIFY(tip->QueryInterface(buttonId,reinterpret_cast<void**>(button.put())));
        TF_LANGBARITEMINFO info{};
        VERIFY(button->GetInfo(&info));
        check(info.guidItem==inputModeItem && info.clsidService==service &&
            (info.dwStyle & 0x10002)==0x10002, "production indicator identity and style");
    }
    check(unload()==S_OK, "COM reference leak");
    FreeLibrary(library);
}

static void run(bool withModel) {
    // TF_RP_LOCALPROCESS and TF_URP_LOCALPROCESS confine the test profile to
    // this child process. Do not touch any installed keyboard or default.
    constexpr DWORD processOnly = 0x00000004;
    Ptr<ITfInputProcessorProfileMgr> profiles;
    check(profiles.create(CLSID_TF_InputProcessorProfiles), "profiles");
    Ptr<IClassFactory> factory;
    VERIFY(DllGetClassObject(service,IID_IClassFactory,reinterpret_cast<void**>(factory.put())));
    // An installed but disabled profile wins over a process-local profile with
    // the same identifiers. Keep testing the real factory under fresh IDs.
    CLSID localService{};
    GUID localProfile{};
    VERIFY(CoCreateGuid(&localService));
    VERIFY(CoCreateGuid(&localProfile));
    probeService = localService;
    DWORD registration = 0;
    VERIFY(CoRegisterClassObject(localService, factory.get(), CLSCTX_INPROC_SERVER, REGCLS_MULTIPLEUSE, &registration));
    VERIFY(profiles->RegisterProfile(localService, language, localProfile, name, ARRAYSIZE(name)-1,
        L"", 0, 0, nullptr, 0, TRUE, processOnly));
    constexpr DWORD forProcessOnly = 0x10000000, anyLanguage = 4;
    Ptr<ITfThreadMgrEx> mgr;
    check(mgr.create(CLSID_TF_ThreadMgr), "thread manager");
    TfClientId app = 0;
    VERIFY(mgr->ActivateEx(&app, TF_TMAE_NOACTIVATEKEYBOARDLAYOUT));
    auto hwnd = CreateWindowExW(WS_EX_TOOLWINDOW,L"EDIT",L"",WS_POPUP | WS_VISIBLE,
        100,100,700,400,nullptr,nullptr,GetModuleHandleW(nullptr),nullptr);
    check(hwnd != nullptr, "create test field");
    SetFocus(hwnd);
    check(GetFocus() == hwnd, "focus on private desktop");
    BYTE clean[256]{};
    check(SetKeyboardState(clean), "initialize private test key states");
    Ptr<ITfDocumentMgr> document;
    VERIFY(mgr->CreateDocumentMgr(document.put()));
    Store* store = new Store(hwnd);
    Ptr<ITfContext> ctx;
    TfEditCookie owner;
    VERIFY(document->CreateContext(app,0,static_cast<ITextStoreACP*>(store),ctx.put(),&owner));
    VERIFY(document->Push(ctx.get()));
    VERIFY(mgr->SetFocus(document.get()));
    VERIFY(profiles->ActivateProfile(1,language,localService,localProfile,nullptr,forProcessOnly|anyLanguage));
    Ptr<ITfKeystrokeMgr> keyMgr;
    check(keyMgr.query(mgr.get()),"keystroke manager");
    CLSID current{};
    VERIFY(keyMgr->GetForeground(&current));
    check(current == localService,"active process-only text service");
    BOOL has = FALSE;
    mgr->IsThreadFocus(&has);
    Ptr<ITfDocumentMgr> focused;
    mgr->GetFocus(focused.put());
    check(focused.get()==document.get() && GetFocus()==hwnd && testKeys,"test focus");
    focused.reset();
    auto key = [&](WPARAM vk, bool expected=true) {
        BOOL take = FALSE;
        LPARAM flags = 1 | (MapVirtualKeyW((UINT)vk,MAPVK_VK_TO_VSC) << 16);
        if (has) {
            VERIFY(keyMgr->TestKeyDown(vk,flags,&take));
            if (take) VERIFY(keyMgr->KeyDown(vk,flags,&take));
        } else {
            // Inactive desktops cannot own the foreground keyboard. Deliver
            // the same test events to the sink that Windows just activated.
            VERIFY(testKeys->OnTestKeyDown(ctx.get(),vk,flags,&take));
            if (take) VERIFY(testKeys->OnKeyDown(ctx.get(),vk,flags,&take));
        }
        if (!!take != expected) std::fprintf(stderr, "VK %u take=%d expected=%d locks=%u scope=%d reads=%u\n",
            (unsigned)vk,take,expected,store->locks,(int)store->scope,store->reads);
        check(!!take == expected, "key handling");
    };
    auto type = [&](const char* raw) {
        for (const char* ch=raw; *ch; ++ch) {
            if (*ch >= 'a' && *ch <= 'z') key(*ch-'a'+'A');
            else if (*ch == ';') key(VK_OEM_1);
            else if (*ch == '/') key(VK_OEM_2);
            else if (*ch == '.') key(VK_OEM_PERIOD);
            else key((WPARAM)*ch);
        }
    };

    key(VK_TAB,false); key(VK_RETURN,false); key(VK_SPACE,false); key(VK_LEFT,false);
    // Compose all syllables before locking the first. A unique single
    // syllable commits immediately and would make this two compositions.
    type("wh9lowfti");
    key(VK_TAB);
    type("/qb;qb");
    key(VK_SPACE);  // The only matching position is pinned. No raw fallback.
    check(store->text.empty(), "preedit must not write into the document");
    key(VK_BACK); key(VK_BACK);
    key(VK_SPACE);
    check(store->text==L"网络问题", "mixed-shape commit");
    type("xkma9;qa.");
    check(store->text==L"网络问题形码。", "tone and punctuation");
    type("uij"); key(VK_BACK); key(VK_RETURN);
    check(store->text==L"网络问题形码。ui", "return raw");
    type("uijp"); key(VK_ESCAPE);
    key(VK_TAB,false);
    type("uijp");
    VERIFY(mgr->SetFocus(nullptr));
    if (!has) VERIFY(testKeys->OnSetFocus(FALSE));
    VERIFY(mgr->SetFocus(document.get()));
    if (!has) VERIFY(testKeys->OnSetFocus(TRUE));
    key(VK_SPACE,false);
    check(store->text==L"网络问题形码。ui", "no commits on focus loss or Escape");
    type("uijp ");
    check(store->text==L"网络问题形码。ui世界", "commit after focus loss");

    SendMessageW(hwnd, EM_SETPASSWORDCHAR, '*', 0);
    key('A',false);
    SendMessageW(hwnd, EM_SETPASSWORDCHAR, 0, 0);
    SendMessageW(hwnd, EM_SETREADONLY, TRUE, 0);
    key('A',false);
    SendMessageW(hwnd, EM_SETREADONLY, FALSE, 0);
    Ptr<ITfLangBarItemMgr> items;
    Ptr<ITfLangBarItem> item;
    Ptr<LangBarButton> button;
    check(items.query(mgr.get()), "Windows language bar manager");
    VERIFY(items->GetItem(probeMode,item.put()));
    check(!!item, "Windows registered the active keyboard's input-mode indicator");
    VERIFY(item->QueryInterface(buttonId,reinterpret_cast<void**>(button.put())));
    {
        Ptr<IUnknown> listed, active;
        check(listed.query(button.get()) && active.query(testKeys.get()) && listed.get()==active.get(),
            "input indicator belongs to activated test instance");
    }
    TF_LANGBARITEMINFO info{};
    VERIFY(button->GetInfo(&info));
    check(info.guidItem==probeMode && info.clsidService==localService &&
        (info.dwStyle & 0x10000)!=0, "input indicator identity and style");
    Ptr<ITfCompartmentMgr> compartments;
    Ptr<ITfCompartment> conversion;
    check(compartments.query(mgr.get()),"thread compartments");
    VERIFY(compartments->GetCompartment(conversionMode,conversion.put()));
    int modeCount = 0;
    auto mode = [&](bool english) {
        ++modeCount;
        BSTR text = nullptr;
        VERIFY(button->GetText(&text));
        if (!text || wcscmp(text, english ? L"英" : L"中"))
            std::fprintf(stderr, "indicator check %d expected english=%d, actual U+%04x\n",
                modeCount, english, text ? unsigned(*text) : 0u);
        check(text && !wcscmp(text, english ? L"英" : L"中"), "language bar state");
        SysFreeString(text);
        HICON icon = nullptr;
        VERIFY(button->GetIcon(&icon));
        ICONINFO image{};
        check(icon && GetIconInfo(icon,&image) && image.hbmMask && !image.hbmColor, "monochrome mode icon");
        DeleteObject(image.hbmMask);
        DestroyIcon(icon);
        VARIANT v{};
        VERIFY(conversion->GetValue(&v));
        check(v.vt==VT_I4 && (v.lVal & 1)==!english, "TSF conversion mode");
        VariantClear(&v);
    };
    mode(false);
    auto toggle = [&] {
        key(VK_SHIFT,false);
        BOOL take = FALSE;
        if (has) VERIFY(keyMgr->TestKeyUp(VK_SHIFT,0xc02a0001,&take));
        else VERIFY(testKeys->OnTestKeyUp(ctx.get(),VK_SHIFT,0xc02a0001,&take));
        check(take,"shift pending");
        if (has) VERIFY(keyMgr->KeyUp(VK_SHIFT,0xc02a0001,&take));
        else VERIFY(testKeys->OnKeyUp(ctx.get(),VK_SHIFT,0xc02a0001,&take));
        check(take,"shift toggle");
    };
    const auto idleLocks = store->locks;
    check(button->OnClick(1,{},nullptr)==S_OK, "right click input settings");
    // Shell and taskbar clicks can arrive with neither a TSF document nor
    // an active text field. They may still open settings, without a write.
    SetFocus(nullptr);
    VERIFY(mgr->SetFocus(nullptr));
    check(!GetFocus(), "private desktop has no focused text field");
    check(button->OnClick(1,{},nullptr)==S_OK, "settings without document or focus");
    SetFocus(hwnd);
    VERIFY(mgr->SetFocus(document.get()));
    check(store->locks==idleLocks, "settings acquired a text lock");
    mode(false);
    toggle(); mode(true); key('A',false); toggle(); mode(false);
    check(store->locks==idleLocks,"idle Shift requested a document write lock");
    // Some applications dispatch directly, without TestKeyDown/TestKeyUp.
    // A test that calls only the paired path misses the failure in those apps.
    auto direct = [&](bool up, WPARAM vk, LPARAM flags, bool expected) {
        BOOL take = FALSE;
        HRESULT hr = up ? testKeys->OnKeyUp(ctx.get(),vk,flags,&take)
                        : testKeys->OnKeyDown(ctx.get(),vk,flags,&take);
        check(hr == S_OK && !!take == expected, up ? "direct key up" : "direct key down", hr);
    };
    auto directShift = [&](WPARAM vk) {
        const LPARAM scan = vk == VK_RSHIFT ? 0x00360001 : 0x002a0001;
        direct(false, vk, scan, false);
        direct(true, vk, scan | 0xc0000000, true);
    };
    directShift(VK_LSHIFT);
    mode(true);
    direct(false,'A',1,false);
    directShift(VK_RSHIFT);
    mode(false);
    // Chords, delayed releases and autorepeat must never turn into a second tap.
    direct(false,VK_SHIFT,1,false);
    direct(false,VK_LEFT,1,false);
    direct(false,VK_SHIFT,0x40000001,false);
    direct(true,VK_SHIFT,0xc0000001,false);
    direct(false,VK_SHIFT,1,false);
    direct(false,VK_CONTROL,1,false);
    direct(true,VK_SHIFT,0xc0000001,false);
    key(VK_SHIFT,false);
    VERIFY(testKeys->OnSetFocus(FALSE));
    VERIFY(testKeys->OnSetFocus(TRUE));
    direct(true,VK_SHIFT,0xc0000001,false);
    mode(false);
    type("uijp");
    auto raw = store->text;
    directShift(VK_SHIFT);
    direct(true,VK_SHIFT,0xc0000001,false);
    check(store->text==raw+L"uijp", "Shift must commit exactly the pending raw spelling");
    mode(true);
    direct(false,'B',1,false);
    check(button->OnClick(2,{},nullptr)==S_OK, "click back to Chinese");
    mode(false);
    type("ui");
    check(button->OnClick(2,{},nullptr)==S_OK, "click to commit pending spelling");
    check(store->text==raw+L"uijpui", "click raw commit");
    mode(true);
    toggle(); mode(false);
    type("ui");
    toggle(); mode(true);
    check(store->text==raw+L"uijpuiui", "tested Shift raw commit");
    toggle(); mode(false);
    button.reset(); item.reset(); items.reset(); conversion.reset(); compartments.reset();
    type("vu8yi ");
    check(store->text.ends_with(L"逐一"), "shift return to Chinese");
    type("uijp");
    auto before = store->inserts;
    auto idle = store->locks;
    auto pump = [](DWORD time) {
        auto until = GetTickCount64()+time;
        do {
            MSG msg;
            while (PeekMessageW(&msg,nullptr,0,0,PM_REMOVE)) {
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
            MsgWaitForMultipleObjects(0,nullptr,FALSE,10,QS_ALLINPUT);
        } while (GetTickCount64()<until);
    };
    pump(280);
    check(store->locks == idle && store->inserts == before, "idle composition took a document lock");
    std::puts("@click-first"); std::fflush(stdout);
    for (int i=0; i<60 && store->inserts==before; ++i) pump(50);
    pump(170);
    check(store->inserts == before+1 && store->text.ends_with(L"逐一世界"), "pointer commit lost or repeated");
    check(GetFocus()==hwnd,"candidate click took focus");
    store->setField(L"请检查",L"里还剩多少汽油");
    type("yzxl");
    check(!contextReadAttempts && !store->reads, "missing input scope exposed text");
    key(VK_ESCAPE);
    store->exposeScope = true;
    for (auto scope : {IS_PASSWORD,IS_PRIVATE,IS_NUMERIC_PIN,IS_ALPHANUMERIC_PIN}) {
        store->setField(L"左",L"右",scope);
        key('Y',false);
        check(!contextReadAttempts && !store->reads, "protected scope exposed text");
        pump(80);
    }
    for (auto scope : {IS_URL,IS_EMAIL_SMTPEMAILADDRESS,IS_NUMBER}) {
        store->setField(L"左",L"右",scope);
        type("yzxl");
        check(!contextReadAttempts && !store->reads, "non-prose scope exposed text");
        key(VK_ESCAPE);
    }
    testSearch = true;
    constexpr UINT keepField = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE;
    check(SetWindowPos(hwnd, HWND_TOPMOST, 0,0,0,0,keepField), "make search field topmost");
    const RECT originalCaret = store->caret;
    MONITORINFO monitor{};
    monitor.cbSize = sizeof(monitor);
    check(GetMonitorInfoW(MonitorFromWindow(hwnd,MONITOR_DEFAULTTONEAREST), &monitor), "monitor");
    const int fieldDpi = GetDpiForWindow(hwnd);
    const RECT menuEdit = {monitor.rcWork.left+220,100+MulDiv(28,fieldDpi,96),
                           monitor.rcWork.left+221,100+MulDiv(46,fieldDpi,96)};
    const RECT lowerEdit = {monitor.rcWork.left+135,monitor.rcWork.bottom-32,
                            monitor.rcWork.left+136,monitor.rcWork.bottom-6};
    for (auto scope : {IS_SEARCH,IS_SEARCH_INCREMENTAL}) {
        store->setField(L"左",L"右",scope);
        store->caret = scope == IS_SEARCH ? lowerEdit : menuEdit;
        type("uijp");
        check(!contextReadAttempts && !store->reads && store->text==L"左右",
              "search exposed surrounding text or committed early");
        pump(150);
        HWND view = testView ? testView->testWindow() : nullptr;
        RECT bounds{};
        check(view && IsWindowVisible(view) && GetWindow(view, GW_OWNER) == hwnd && testView->revision() &&
            GetClientRect(view,&bounds) && bounds.right >= 90 && bounds.bottom >= 45 && GetFocus() == hwnd,
            "no visible owned search candidate");
        POINT center{bounds.right/2, bounds.bottom/2};
        check(ClientToScreen(view,&center) && WindowFromPoint(center)==view, "search field covered candidate");
        auto revision = testView->revision();
        pump(165);
        check(IsWindowVisible(view) && testView->revision() >= revision && WindowFromPoint(center)==view,
            "search candidate lost z-order or content while idle");
        // The same TSF view can reflow while composing, without a key or a
        // focus change. Check the real owned window, not just the wire frame.
        auto checkAnchor = [&]() {
            RECT actual{};
            check(GetWindowRect(view,&actual) && GetFocus()==hwnd, "search popup position");
            const auto& c=store->caret;
            bool upper = c.top == menuEdit.top;
            LONG gap = upper ? actual.top-c.bottom : c.top-actual.bottom;
            std::printf("Search caret (%ld,%ld) popup (%ld,%ld)-(%ld,%ld)\n",
                c.left,c.top,actual.left,actual.top,actual.right,actual.bottom);
            check(gap>=0 && gap<40 && actual.left<=c.left && c.left-actual.left<40 &&
                actual.bottom<=monitor.rcWork.bottom, "search candidate did not follow the active edit");
        };
        checkAnchor();
        store->moveCaret(scope == IS_SEARCH ? menuEdit : lowerEdit);
        pump(240);
        checkAnchor();
        store->moveCaret(scope == IS_SEARCH ? lowerEdit : menuEdit);
        pump(240);
        checkAnchor();
        // Reuse one focused HWND. Change only its bottom edge with no new
        // key and no TSF layout notification. The supplied caret stays stale.
        if (monitor.rcWork.bottom < monitor.rcMonitor.bottom) {
            RECT original{};
            check(GetWindowRect(hwnd,&original)!=FALSE, "search field bounds");
            const LONG width = original.right-original.left;
            const int dpi = GetDpiForWindow(hwnd);
            for (bool start : {true,false,true,false,true}) {
                const LONG edge = start ? monitor.rcWork.bottom : monitor.rcMonitor.bottom;
                check(SetWindowPos(hwnd,nullptr,0,0,width,edge-original.top,
                    SWP_NOZORDER | SWP_NOMOVE | SWP_NOACTIVATE), "resize focused search window");
                pump(235);
                RECT actual{};
                check(GetWindowRect(view,&actual) && IsWindowVisible(view) && GetFocus()==hwnd, "lost search view");
                std::printf("Search %s focus bottom %ld, stale caret %ld, candidate %ld..%ld\n",
                    start?"Start":"taskbar",edge,store->caret.top,actual.top,actual.bottom);
                check(start ?
                    actual.top >= original.top + MulDiv(48,dpi,96) && actual.top <= original.top + MulDiv(75,dpi,96) :
                    actual.bottom <= monitor.rcWork.bottom && actual.bottom >= monitor.rcWork.bottom-MulDiv(16,dpi,96),
                    "stale caret overrode active search window");
            }
            check(SetWindowPos(hwnd,nullptr,0,0,width,original.bottom-original.top,
                SWP_NOZORDER | SWP_NOMOVE | SWP_NOACTIVATE), "restore search window");
            pump(220);
            checkAnchor();
        }
        check(store->text==L"左右" && !contextReadAttempts && !store->reads, "search movement touched content");
        check(SendMessageW(view,WM_MOUSEACTIVATE,(WPARAM)hwnd,0)==MA_NOACTIVATE, "search popup took focus");
        if (scope == IS_SEARCH) key(VK_SPACE);
        else {
            int dpi = GetDpiForWindow(view);
            LPARAM xy = MAKELPARAM(MulDiv(37,dpi,96),MulDiv(52,dpi,96));
            SendMessageW(view,WM_LBUTTONDOWN,MK_LBUTTON,xy);
            SendMessageW(view,WM_LBUTTONUP,0,xy);
            pump(220);
        }
        check(store->text == L"左世界右", scope == IS_SEARCH ?
            "search keyboard commit" : "search pointer commit");
        check(!IsWindowVisible(view) && GetFocus()==hwnd, "search click left popup or lost focus");
    }
    type("uijp");
    check(testView && testView->revision(), "search popup missing before cancellation");
    VERIFY(testKeys->OnSetFocus(FALSE));
    check(!testView->testWindow() && store->text == L"左世界右", "search popup remained after focus loss");
    VERIFY(testKeys->OnSetFocus(TRUE));
    testSearch = false;
    store->caret = originalCaret;
    check(SetWindowPos(hwnd, HWND_NOTOPMOST, 0,0,0,0,keepField), "restore search field");
    std::puts("Search + incremental search: owned view, moving caret, keyboard/click commit, focus loss, no context reads");
    store->setField(L"左", L"选中右", IS_TEXT, 2);
    type("yzxl");
    check(store->text == L"左选中右", "selected text changed");
    // Windows itself may request runs inside GetSelection even with REM off.
    // The TIP must never ask for surrounding ranges for a selection.
    check(!contextReadAttempts, "selection triggered context access");
    key(VK_ESCAPE);
    store->setField(L"请检查",L"里还剩多少汽油",IS_TEXT);
    store->rejectRead = true;
    type("yzxl");
    check(contextReadAttempts == (withModel ? 1u : 0u), "context negotiation without matching model");
    if (!withModel) check(!store->reads, "read context without a local model");
    store->rejectRead = false;
    key(VK_RETURN);
    check(store->text == L"请检查yzxl里还剩多少汽油", "failed context read blocked ordinary typing");
    if (withModel) {
        auto predict = [&](const wchar_t* left, const wchar_t* right, const char* spelling,
                           const char* prompt, const wchar_t* expected) {
            store->setField(left, right, IS_DEFAULT);
            key(spelling[0]-'a'+'A');
            check(!contextReadAttempts && !store->reads, "first key read text before negotiation");
            pump(90); // exercise the idle Check between the two letters
            key(spelling[1]-'a'+'A');
            auto reads = store->reads;
            check(contextReadAttempts == 1 && reads, "missing TSF reads around caret");
            type(spelling + 2);
            check(contextReadAttempts == 1 && store->reads == reads, "read surroundings repeatedly");
            std::puts(prompt); std::fflush(stdout);
            char line[16]{};
            check(std::fgets(line,sizeof(line),stdin) && line[0]=='1',"unexpected surrounding-text prediction");
            check(store->text == std::wstring(left)+right,"context read disturbed document");
            if (expected) {
                key(VK_SPACE);
                check(store->text == std::wstring(left)+expected+right, "commit replaced or duplicated context");
            } else key(VK_ESCAPE);
        };
        predict(L"不相关的文字\n请检查", L"里还剩多少汽油\n另一段", "yzxl", "@oil", nullptr);
        store->transitory = true;
        predict(L"请检查", L"里有没有新邮件", "yzxl", "@mail", L"邮箱");
        predict(L"产品的外观", L"", "ueji", "@design", nullptr);
        predict(L"这个问题可能", L"", "ueji", "@involve", nullptr);
        store->setField(L"已有文字。", L"");
        std::wstring original = store->text;
        type("vegewftikengueji");
        std::puts("@model"); std::fflush(stdout);
        char expected[1024]{};
        check(std::fgets(expected,sizeof(expected),stdin)!=nullptr,"waiting for VimeML");
        expected[std::strcspn(expected,"\r\n")]='\0';
        key(VK_OEM_PERIOD);
        check(store->text.starts_with(original),"model overwrote earlier commits");
        auto suffix = store->text.substr(original.size());
        auto bytes = reinterpret_cast<const BYTE*>(suffix.data());
        std::string hex;
        constexpr char digits[]="0123456789ABCDEF";
        for (size_t i=0; i<suffix.size()*sizeof(wchar_t); ++i) {
            hex.push_back(digits[bytes[i]>>4]);
            hex.push_back(digits[bytes[i]&15]);
        }
        check(!suffix.empty() && hex==expected,"VimeML output differs from TSF commit");
    }
    std::printf("TSF %u-bit (%s): %u locks, %u inserts, shape/tone/pointer/focus/Shift/direct/shortcut/raw/langbar/private fields/context OK\n",
        unsigned(sizeof(void*)*8),has ? "foreground" : "isolated sink",store->locks,store->inserts);
    testKeys.reset();
    VERIFY(profiles->DeactivateProfile(1,language,localService,localProfile,nullptr,forProcessOnly));
    keyMgr.reset();
    factory.reset();
    VERIFY(mgr->SetFocus(nullptr));
    VERIFY(document->Pop(TF_POPF_ALL));
    ctx.reset(); document.reset(); store->Release();
    DestroyWindow(hwnd);
    VERIFY(mgr->Deactivate());
    VERIFY(profiles->UnregisterProfile(localService, language, localProfile, processOnly));
    VERIFY(CoRevokeClassObject(registration));
    check(DllCanUnloadNow() == S_OK, "TIP retained after deactivation");
}

int wmain(int argc,wchar_t** args) {
    wchar_t desktop[128]{};
    DWORD size = 0;
    check((argc == 2 || (argc == 3 && !wcscmp(args[2],L"--rem"))) &&
        GetUserObjectInformationW(GetThreadDesktop(GetCurrentThreadId()), UOI_NAME,
        desktop, sizeof(desktop), &size) && wcsncmp(desktop,L"RAMREMPad.Smoke.",16) == 0, "isolated desktop");
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    VERIFY(CoInitializeEx(nullptr,COINIT_APARTMENTTHREADED));
    verifyDll(args[1]);
    run(argc==3);
    CoUninitialize();
    return 0;
}
