// Real Windows TSF document with an in-memory text store. Registration and
// activation are process-local. No global input or foreground desktop interaction.
#define RRP_TEST_CLIENT
#include "tip.cpp"
#include <cstdio>
#include <string>
#include <cstring>
#include <algorithm>
#include <vector>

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
    unsigned insertionReads = 0, notificationReads = 0;
    bool exposeScope = false, rejectRead = false, transitory = false, mixedScope = false;
    InputScope scope = IS_DEFAULT;
    bool readOnly = false, rejectInsert = false;
    void notifyText(TS_TEXTCHANGE change) {
        // Windows can query its text store before invoking our OnEndEdit.
        // End that accounting window at entry to the TIP, even for nested calls.
        testBeforeEditSink = true;
        HRESULT result = sink->OnTextChange(0, &change);
        testBeforeEditSink = false;
        VERIFY(result);
    }
    bool refusedHostReads() const {
        return rejectRead && !contextReadAttempts && reads == insertionReads + notificationReads;
    }
    void selectOwned(LONG a, LONG b) {
        select.acpStart = a;
        select.acpEnd = b;
        VERIFY(sink->OnSelectionChange());
    }
    void eraseOwned(LONG a, LONG b, bool reportText = true, bool reportSelection = true) {
        text.erase(a,b-a);
        select.acpStart = select.acpEnd = a;
        if (reportText) notifyText({a,b,a});
        if (reportSelection) VERIFY(sink->OnSelectionChange());
    }
    void echoInsertion(LONG a, LONG b) {
        notifyText({a,a,b});
        VERIFY(sink->OnSelectionChange());
    }
    // Simulate an application applying its clipboard. No test touches the
    // user's clipboard. A context-menu paste does not generate any Ctrl+V.
    void paste(const std::wstring& value) {
        LONG a = select.acpStart, b = select.acpEnd;
        text.replace(a, b - a, value);
        select.acpStart = select.acpEnd = a + (LONG)value.size();
        notifyText({a,b,select.acpEnd});
        VERIFY(sink->OnSelectionChange());
    }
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
        *count = mixedScope ? 2 : 1;
        *values = static_cast<InputScope*>(CoTaskMemAlloc(*count * sizeof(InputScope)));
        if (!*values) return E_OUTOFMEMORY;
        if (mixedScope) (*values)[0] = IS_TEXT;
        (*values)[*count - 1] = scope;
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
        insertionReads = notificationReads = 0;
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
            if (testInserting) ++insertionReads;
            else if (testBeforeEditSink) ++notificationReads;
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
        if (readOnly || rejectInsert || a < 0 || b < a || (size_t)b > text.size()) return TS_E_INVALIDPOS;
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

// Ask Windows to hand the candidate list to the application instead of
// displaying the IME window. Keep the last object to check focus cleanup.
class UiHost final : public ITfUIElementSink {
    ULONG refs = 1;
    Ptr<ITfUIElementMgr> ui;
public:
    Ptr<CandidateList> list;
    unsigned begins = 0, changes = 0, ends = 0;
    explicit UiHost(ITfThreadMgr* mgr) { check(ui.query(mgr), "UI manager"); }
    ULONG STDMETHODCALLTYPE AddRef() override { return ++refs; }
    ULONG STDMETHODCALLTYPE Release() override { return --refs; }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid,void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (iid!=IID_IUnknown && iid!=__uuidof(ITfUIElementSink)) return E_NOINTERFACE;
        *out = static_cast<ITfUIElementSink*>(this);
        AddRef();
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE BeginUIElement(DWORD id,BOOL* show) override {
        Ptr<ITfUIElement> element;
        VERIFY(ui->GetUIElement(id,element.put()));
        check(!!element,"missing UI element");
        VERIFY(element->QueryInterface(candidateListId,reinterpret_cast<void**>(list.put())));
        *show = FALSE;
        ++begins;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE UpdateUIElement(DWORD) override {
        ++changes;
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE EndUIElement(DWORD) override { ++ends; return S_OK; }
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
        Ptr<ProcessorEx> extendedTip;
        VERIFY(tip->QueryInterface(extended,reinterpret_cast<void**>(extendedTip.put())));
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
        if (!!take != expected) std::fprintf(stderr,
            "VK %u take=%d expected=%d locks=%u scope=%d exposed=%d browser=%d transient=%d reads=%u\n",
            (unsigned)vk,take,expected,store->locks,(int)store->scope,store->exposeScope,probeProgram!=nullptr,
            store->transitory,store->reads);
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
    {
        // The host can withhold the original key as soon as TestKeyDown
        // claims it. Checking only the eventual KeyDown result misses this.
        const auto locks = store->locks, inserts = store->inserts;
        for (UINT i = 0; i < 10; ++i) {
            for (UINT vk : {'0'+i, VK_NUMPAD0+i}) {
                LPARAM flags = 1 | (MapVirtualKeyW(vk,MAPVK_VK_TO_VSC) << 16);
                BOOL take = TRUE;
                VERIFY(testKeys->OnTestKeyDown(ctx.get(),vk,flags,&take));
                check(!take, "idle digit claimed by TestKeyDown");
                VERIFY(testKeys->OnKeyDown(ctx.get(),vk,flags,&take));
                check(!take, "idle digit claimed by direct KeyDown");
            }
            Packet symbol, shortcut;
            check(translate('0'+i,true,false,false,false,false,false,symbol) &&
                symbol.key == (DWORD)")!@#$%^&*("[i], "Shift+digit lost punctuation");
            check(translate('0'+i,true,true,false,false,false,false,shortcut) &&
                shortcut.key == '0'+i && shortcut.modifiers == 5, "Ctrl+Shift+digit shortcut lost");
        }
        check(store->locks == locks && store->inserts == inserts, "idle digits accessed the document");
    }
    {
        UiHost host(mgr.get());
        Ptr<ITfSource> source;
        check(source.query(mgr.get()), "UI event source");
        DWORD cookie = TF_INVALID_COOKIE;
        VERIFY(source->AdviseSink(__uuidof(ITfUIElementSink),&host,&cookie));
        for (unsigned turn = 1; turn <= 2; ++turn) {
            unsigned previous = host.changes;
            type("uijp");
            check(host.begins==turn && host.changes>previous && host.list, "TSF candidate negotiation");
            BOOL showing = TRUE;
            UINT count = 0, selected = 0;
            VERIFY(host.list->IsShown(&showing));
            VERIFY(host.list->GetCount(&count));
            check(!showing && count && host.list->GetSelection(&selected)==S_OK && selected<count,
                "delegated candidate state");
            BSTR text = nullptr;
            VERIFY(host.list->GetString(selected,&text));
            check(text && !wcscmp(text,L"世界"), "delegated highlighted text");
            SysFreeString(text);
            DWORD changed = 0;
            UINT pages = 0, start = count, currentPage = 1;
            VERIFY(host.list->GetUpdatedFlags(&changed));
            VERIFY(host.list->GetPageIndex(&start,1,&pages));
            VERIFY(host.list->GetCurrentPage(&currentPage));
            Ptr<ITfDocumentMgr> owner;
            VERIFY(host.list->GetDocumentMgr(owner.put()));
            check(changed==0x3f && pages==1 && !start && !currentPage && owner.get()==document.get(),
                "delegated candidate page or document");
            owner.reset();
            if (turn==2) {
                VERIFY(host.list->Show(TRUE));
                VERIFY(host.list->IsShown(&showing));
                VERIFY(host.list->GetCount(&count));
                check(showing && !count,"resumed popup retained delegated labels");
                VERIFY(host.list->Show(FALSE));
                previous = host.changes;
                key(VK_DOWN);
                VERIFY(host.list->GetCount(&count));
                check(count && host.changes>previous, "delegated page not restored");
            }
            BYTE alt[256]{};
            alt[VK_MENU] = alt[VK_LMENU] = 0x80;
            check(SetKeyboardState(alt),"hold Alt in isolated test");
            key(VK_MENU,false); key(VK_TAB,false);
            check(SetKeyboardState(clean),"release isolated Alt");
            VERIFY(testKeys->OnSetFocus(FALSE));
            VERIFY(keyMgr->GetForeground(&current));
            VERIFY(host.list->GetCount(&count));
            check(!count && host.list->GetDocumentMgr(owner.put())==S_FALSE && !owner &&
                host.ends==turn && current==localService && store->text.empty(),
                "Alt+Tab changed active service, leaked candidates or committed raw text");
            VERIFY(testKeys->OnSetFocus(TRUE));
        }
        VERIFY(source->UnadviseSink(cookie));
    }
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
    store->setField(L"",L"");
    type("ni"); key(VK_OEM_7); type("open api ");
    check(store->text.empty(), "one space must stay inside explicit English");
    key(VK_SPACE);
    check(store->text==L"你open api", "second space must confirm without trailing whitespace");
    store->setField(L"",L"");
    type("uijp1");
    check(store->text==L"世界", "number row did not select a candidate");
    store->setField(L"左",L"右");
    before = store->inserts;
    type("whlowfti"); key(VK_TAB); key(VK_RETURN);
    check(store->text==L"左whlowfti右" && store->inserts==before+1, "mid-composition raw Enter");
    key('0',false); key('9',false);
    std::puts("Idle digits: row/keypad 0-9 test and direct pass-through, selection and mid-composition Enter OK");
    for (const char* pick : {"/qc", "/ "}) {
        store->setField(L"",L"");
        type("yivewhlo"); key(VK_TAB); key(VK_TAB); type(pick);
        check(store->text.empty(), "middle pin committed before sentence confirmation");
        key(VK_TAB); type("/qb ");
        check(store->text.size()==4 && store->text[2]==L'网' && (pick[1]==' ' || store->text[1]==L'这'),
            "Tab restarted after middle pin");
        store->setField(L"",L"");
        type("yivevewh"); key(VK_TAB); key(VK_TAB); type(pick); type("/qb ");
        check(store->text.size()==4 && store->text[3]==L'网' && (pick[1]==' ' || store->text[1]==L'这'),
            "shape trigger ignored visible end caret after pin");
    }
    store->setField(L"",L"");
    type("yivewhlo"); key(VK_OEM_7); type("api"); key(VK_OEM_7); type("hc");
    key(VK_TAB); key(VK_TAB); type("/qc"); key(VK_TAB); type("/qb");
    check(store->text.empty(), "adjacent pins committed a mixed sentence early");
    key(VK_SPACE);
    check(store->text.size()==8 && store->text.substr(1,2)==L"这网" && store->text.ends_with(L"api好"),
        "Tab left the current pinyin segment after a pin");
    store->setField(L"请检查",L"里还剩多少汽油");
    type("yzxl");
    check(!contextReadAttempts && !store->reads, "missing input scope exposed text");
    key(VK_ESCAPE);
    store->exposeScope = true;
    for (auto scope : {IS_PASSWORD,IS_PRIVATE,IS_NUMERIC_PASSWORD,IS_NUMERIC_PIN,IS_ALPHANUMERIC_PIN,IS_ALPHANUMERIC_PIN_SET}) {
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
    auto sync = [&](const char* stage) {
        std::puts(stage); std::fflush(stdout);
        char line[16]{};
        check(std::fgets(line,sizeof(line),stdin) && line[0]=='1',stage);
    };
    sync("@app-link");
    // Keep one Windows context across ordinary, masked and private fields.
    // Use Chromium's transient document and input-scope reporting pattern.
    probeProgram = L"Chrome.EXE";
    store->transitory = true;
    store->setField(L"",L"",IS_DEFAULT);
    type("uijp");
    store->setField(L"",L"",IS_PRIVATE);
    key(VK_SPACE,false);
    key('U',false);
    check(store->text.empty() && !contextReadAttempts && !store->reads, "private field inherited preedit");
    store->mixedScope = true;
    for (auto scope : {IS_PASSWORD,IS_PRIVATE,IS_NUMERIC_PASSWORD,IS_NUMERIC_PIN,IS_ALPHANUMERIC_PIN,IS_ALPHANUMERIC_PIN_SET}) {
        store->setField(L"", L"", scope);
        unsigned before = store->locks;
        key('U',false);
        check(store->locks > before, "protected key did not reach the TSF scope check");
        check(store->text.empty() && !contextReadAttempts && !store->reads, "protected mixed browser scope");
    }
    store->mixedScope = false;
    store->setField(L"",L"",IS_TEXT);
    SendMessageW(hwnd,EM_SETPASSWORDCHAR,'*',0);
    key('U',false);
    SendMessageW(hwnd,EM_SETPASSWORDCHAR,0,0);
    sync("@app-empty");
    store->exposeScope = false;
    for (auto browser : {L"msedge.exe",L"firefox.exe",L"chrome.exe"}) {
        probeProgram = browser;
        store->setField(L"", L"");
        type("uijp"); key(VK_SPACE);
        check(store->text == L"世界" && !contextReadAttempts, "unmarked browser input blocked or inspected");
        sync("@app-empty");
    }
    store->exposeScope = true;
    store->setField(L"",L"",IS_DEFAULT);
    type("uijp"); key(VK_SPACE);
    check(store->text==L"世界", "text input did not resume after protected field");
    sync("@app-once");
    sync("@app-clear");
    store->transitory = false;
    probeProgram = nullptr;
    std::puts("Browser fields: private/password/PIN/mixed/native masked and missing scope omitted, ordinary input resumed");
    // Keep the field unreadable. Reordering the release, text and selection
    // notifications must not change the history or cause a second insertion.
    auto backspace = [&]() {
        key(VK_BACK, false);
        BOOL swallowed = FALSE;
        VERIFY(testKeys->OnTestKeyUp(ctx.get(), VK_BACK, 0, &swallowed));
        check(!swallowed, "idle Backspace release swallowed");
    };
    store->rejectRead = true;
    for (int mode=0; mode<4; ++mode) {
        key(VK_RETURN,false);
        sync("@app-clear");
        store->setField(L"前",L"后",IS_CHAT);
        type("uijp"); key(VK_SPACE);
        if (!mode) { store->echoInsertion(1,3); pump(20); }
        type("uijp"); key(VK_SPACE);
        if (!mode) { store->echoInsertion(3,5); pump(20); }
        sync("@app-two");
        backspace();
        if (mode < 2) {
            pump(mode ? 510 : 20);
            store->eraseOwned(4,5);
            pump(20);
            backspace();
            store->eraseOwned(3,4);
        } else {
            backspace();
            store->eraseOwned(3,5,mode==2,mode==2);
        }
        pump(25);
        type("uijp");
        sync("@app-once");
        key(VK_SPACE);
        check(store->text==L"前世界世界后" && store->refusedHostReads(),"delayed backspace or unexpected host read");
        sync("@app-two");
    }
    store->selectOwned(3,3);
    pump(25);
    sync("@app-two");
    backspace();
    store->eraseOwned(2,3,false);
    pump(25);
    sync("@app-middle");
    type("uijp"); key(VK_SPACE);
    check(store->text==L"前世世界世界后" && store->refusedHostReads(), "middle caret edit lost its suffix");
    sync("@app-middle-insert");
    // No-op followed by the host clearing the field must preserve a sent message.
    store->selectOwned(6,6);
    pump(20);
    backspace();
    store->eraseOwned(1,6);
    pump(20);
    sync("@app-middle-insert");
    key(VK_RETURN,false);
    sync("@app-clear");
    std::puts("Document caret: echo, late key-up, batched Backspace, selection-only, silent contraction, move, retype and unrelated clear passed");
    useLegacyPosition = true;
    store->setField(L"左", L"右", IS_CHAT);
    store->rejectRead = true;
    type("uijp"); key(VK_ESCAPE);
    sync("@app-empty");
    type("uijp"); key(VK_SPACE);
    check(store->text == L"左世界右", "own commit in unreadable field");
    check(extendedPositions > 0, "legacy document protocol not exercised");
    useLegacyPosition = false;
    unsigned legacy = extendedPositions;
    type("uijp"); key(VK_SPACE);
    check(store->text == L"左世界世界右", "second commit in unreadable field");
    sync("@app-two");
    type("uij"); key(VK_BACK); key(VK_ESCAPE);
    sync("@app-two");
    key(VK_BACK, false);
    store->eraseOwned(4,5);
    pump(60);
    sync("@app-back");
    store->selectOwned(2,4);
    type("uijp"); key(VK_SPACE);
    check(store->text == L"左世世界右", "owned selection replacement");
    sync("@app-replaced");
    store->selectOwned(2,3);
    key(VK_DELETE, false);
    store->eraseOwned(2,3);
    pump(60);
    sync("@app-delete");
    check(!contextReadAttempts, "linked input read surrounding text");
    key(VK_RETURN, false);
    store->setField(L"", L"", IS_CHAT);
    sync("@app-delete");
    type("uijp");
    store->rejectInsert = true;
    key(VK_SPACE,false);
    store->rejectInsert = false;
    check(store->text.empty(), "rejected insert affected text");
    sync("@app-delete");
    pump(90);
    store->setField(L"", L"", IS_PRIVATE);
    key('U',false);
    store->setField(L"", L"", IS_URL);
    type("uijp"); key(VK_SPACE);
    sync("@app-delete");
    sync("@app-clear");
    store->exposeScope = false;
    store->setField(L"前",L"后");
    type("uijp"); key(VK_SPACE);
    check(store->text == L"前世界后" && !contextReadAttempts, "unscoped own commit");
    sync("@app-once");
    store->exposeScope = true;
    key(VK_RETURN, false);
    store->setField(L"", L"", IS_CHAT);
    type("uijp"); key(VK_SPACE);
    sync("@app-continuation");
    // A no-op Delete at the end must not turn a subsequent mouse send
    // (the application clears its field) into an edit of the saved message.
    key(VK_DELETE, false);
    BOOL released = FALSE;
    VERIFY(testKeys->OnTestKeyUp(ctx.get(), VK_DELETE, 0, &released));
    check(!released, "idle Delete release swallowed");
    store->eraseOwned(0,2);
    pump(65);
    sync("@app-continuation");
    sync("@app-clear");
    type("uijp"); key(VK_SPACE);
    sync("@app-once");
    BYTE ctrl[256]{};
    ctrl[VK_CONTROL] = 0x80;
    check(SetKeyboardState(ctrl), "private test Ctrl state");
    key('C',false);
    key('V',false);
    check(SetKeyboardState(clean), "restore private key state");
    store->paste(std::wstring(100000, L'例'));
    pump(55);
    sync("@app-once");
    key(VK_BACK, false);
    store->eraseOwned(100001,100002);
    pump(55);
    sync("@app-once");
    type("uijp"); key(VK_SPACE);
    sync("@app-continuation");
    store->selectOwned(100001,100003);
    store->paste(L"替换");
    pump(55);
    key(VK_BACK, false);
    store->eraseOwned(100002,100003);
    pump(55);
    sync("@app-continuation");
    check(!contextReadAttempts, "external paste exposed application text");
    check(inlinePositions > 0 && extendedPositions == legacy, "extra per-key position transfer");
    std::puts("Positions: legacy compatible, new keys use the original 56-byte packet");
    std::puts("Paste: Ctrl+C/V, 100000 characters, context-menu replace, Backspace and next commit isolated");
    if (withModel) {
        sync("@app-clear");
        store->setField(L"产品的外观", L"", IS_CHAT);
        type("vegewftikeng"); key(VK_SPACE);
        check(store->text == L"产品的外观这个问题可能", "context seed");
        type("uijp"); key(VK_SPACE);
        LONG end=(LONG)store->text.size();
        backspace(); store->eraseOwned(end-1,end); pump(25);
        backspace(); store->eraseOwned(end-2,end-1); pump(25);
        check(store->text == L"产品的外观这个问题可能", "linked context after correction");
        type("ueji");
        sync("@app-predict-after-delete");
        key(VK_ESCAPE);
        store->paste(L"产品的外观");
        pump(50);
        type("ueji");
        sync("@app-predict");
        key(VK_ESCAPE);
        check(store->refusedHostReads(), "linked REM requested host text");
        std::printf("Linked REM: 0 surroundings requests, denied TSF reads during insertion %u, before TIP callback %u\n",
            store->insertionReads,store->notificationReads);
        key(VK_RETURN, false);
        VERIFY(mgr->SetFocus(nullptr));
        if (!has) VERIFY(testKeys->OnSetFocus(FALSE));
        store->setField(L"", L"", IS_CHAT);
        VERIFY(mgr->SetFocus(document.get()));
        if (!has) VERIFY(testKeys->OnSetFocus(TRUE));
        type("ueji");
        sync("@app-predict-after-send");
        check(store->text.empty() && !contextReadAttempts, "read or modified the new blank field");
        key(VK_ESCAPE);
    }
    sync("@app-pause");
    {
        auto packets = inlinePositions + extendedPositions;
        store->setField(L"前文", L"", IS_CHAT);
        type("uijp"); key(VK_SPACE);
        auto drained = inlinePositions + extendedPositions;
        type("uijp"); key(VK_SPACE);
        check(drained <= packets + 1 && drained == inlinePositions + extendedPositions &&
            !contextReadAttempts && store->text == L"前文世界世界", "paused input kept positions or read host text");
    }
    sync("@app-resume");
    store->setField(L"", L"", IS_CHAT);
    type("uijp"); key(VK_SPACE);
    sync("@app-resumed");
    sync("@app-unlink");
    if (!withModel) {
        auto packets = inlinePositions + extendedPositions;
        store->setField(L"", L"", IS_CHAT);
        type("uijp"); key(VK_SPACE);
        auto drained = inlinePositions + extendedPositions;
        type("uijp"); key(VK_SPACE);
        check(drained <= packets + 1 && drained == inlinePositions + extendedPositions &&
            store->text == L"世界世界", "position still active after unlink");
        sync("@app-off");
    }
    wchar_t measure[8]{};
    if (!withModel && GetEnvironmentVariableW(L"RAMREMPAD_TEST_LINK_COST", measure, 8) == 1 && measure[0] == L'1') {
        LARGE_INTEGER freq{};
        QueryPerformanceFrequency(&freq);
        std::vector<double> samples[2], commits[2];
        for (int round = 0; round < 12; ++round) {
            // ABBA ordering with the same field, decoder and keystrokes.
            int on = ((round % 4) == 1 || (round % 4) == 2);
            if (on) sync("@app-cost-on");
            store->setField(L"", L"", IS_CHAT);
            for (int n=0; n<53; ++n) {
                LARGE_INTEGER start{}, stop{};
                for (const auto vk : { 'U', 'I', 'J', 'P', ' ' }) {
                    QueryPerformanceCounter(&start);
                    key(vk);
                    QueryPerformanceCounter(&stop);
                    double us = 1e6 * (stop.QuadPart-start.QuadPart) / freq.QuadPart;
                    if (n >= 3) {
                        samples[on].push_back(us);
                        if (vk == ' ') commits[on].push_back(us);
                    }
                }
            }
            check(store->text.length() == 106, "benchmark commit count");
            if (on) sync("@app-unlink");
        }
        for (int i=0; i<2; ++i) {
            auto& s=samples[i]; auto& c=commits[i];
            std::sort(s.begin(),s.end()); std::sort(c.begin(),c.end());
            std::printf("ABBA %u bit link=%d %u keys us p50=%.1f p95=%.1f commit p50=%.1f p95=%.1f\n",
                (unsigned)(sizeof(void*)*8),i,(unsigned)s.size(),s[s.size()/2],s[s.size()*95/100],
                c[c.size()/2],c[c.size()*95/100]);
        }
    }
    store->rejectRead = false;
    std::puts("Linked document: own commits, failed insertion, preedit cancellation, replacement, Backspace/Delete, send, private fields and no host reads OK");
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
    std::printf("TSF %u-bit (%s): %u locks, %u inserts, UIElement/Alt+Tab/shape/tone/pointer/focus/Shift/direct/shortcut/raw/langbar/private fields/context OK\n",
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
    // Exercise the loader contract before this thread initializes COM.
    verifyDll(args[1]);
    VERIFY(CoInitializeEx(nullptr,COINIT_APARTMENTTHREADED));
    run(argc==3);
    CoUninitialize();
    return 0;
}
