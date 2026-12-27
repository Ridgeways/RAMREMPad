#include "protocol.h"
#include <shlobj.h>
#include <string>
#include <cstring>
#include <aclapi.h>
#include <sddl.h>
#include <array>

using namespace rrp;
namespace {
constexpr GUID trayCategory = {0x25504fb4,0x7bab,0x4bc1,{0x9c,0x69,0xcf,0x81,0x89,0x0f,0x0e,0xf5}};
// GUID_TFCAT_TIPCAP_IMMERSIVESUPPORT is missing from older MinGW SDKs.
// A desktop-only profile is filtered out by Windows Search and Settings.
constexpr GUID immersiveCategory = {0x13a016df,0x560b,0x46cd,{0x94,0x7a,0x4c,0x3a,0xf1,0xe0,0xe3,0x5d}};
// The shell can activate a different TSF thread while its task switcher
// owns focus. This DLL has a direct class factory, a conversion compartment
// and a candidate UI that an application can take over. Never opt in to
// secure mode or change the user's preferred keyboard.
constexpr GUID comlessCategory = {0x364215d9,0x75bc,0x11d7,{0xa6,0xef,0x00,0x06,0x5b,0x84,0x43,0x5c}};
constexpr GUID inputModeCategory = {0xccf05dd7,0x4a87,0x11d7,{0xa6,0xe2,0x00,0x06,0x5b,0x84,0x43,0x5c}};
constexpr GUID uiCategory = {0x49d2f9cf,0x1f5e,0x11d7,{0xa6,0xd3,0x00,0x06,0x5b,0x84,0x43,0x5c}};
const GUID categories[] = {GUID_TFCAT_TIP_KEYBOARD, trayCategory, immersiveCategory,
                           comlessCategory, inputModeCategory, uiCategory};
using Membership = std::array<bool, ARRAYSIZE(categories)>;

HRESULT membership(ITfCategoryMgr* manager, Membership& present) {
    Ptr<IEnumGUID> list;
    auto hr = manager->EnumCategoriesInItem(service, list.put());
    if (FAILED(hr) || !list) return hr;
    GUID id{};
    ULONG count = 0;
    while ((hr = list->Next(1, &id, &count)) == S_OK && count == 1)
        for (size_t i = 0; i < present.size(); ++i)
            if (id == categories[i]) present[i] = true;
    return FAILED(hr) ? hr : S_OK;
}

bool compatible(const TF_INPUTPROCESSORPROFILE& details) {
    // TF_IPP_CAPS_IMMERSIVESUPPORT, SYSTRAYSUPPORT, COMLESSSUPPORT
    // and UIELEMENTENABLED. Input mode has no documented dwCaps bit.
    constexpr DWORD required = 0x00010000 | 0x00020000 | 0x08 | 0x04;
    if (details.catid != GUID_TFCAT_TIP_KEYBOARD || (details.dwCaps & required) != required) return false;
    Ptr<ITfCategoryMgr> manager;
    Membership present{};
    if (!manager.create(CLSID_TF_CategoryMgr) || membership(manager.get(), present) != S_OK) return false;
    for (bool value : present) if (!value) return false;
    return true;
}

std::wstring guid(REFGUID g) {
    wchar_t s[40]{};
    StringFromGUID2(g, s, ARRAYSIZE(s));
    return s;
}
const std::wstring clsid = L"Software\\Classes\\CLSID\\" + guid(service);
const std::wstring server = clsid + L"\\InprocServer32";

struct File {
    HANDLE h;
    ~File() { if (h != INVALID_HANDLE_VALUE) CloseHandle(h); }
};
struct Key {
    HKEY h = nullptr;
    ~Key() { if (h) RegCloseKey(h); }
};
struct Module {
    WORD id;
    REGSAM view;
    WORD architecture;
    const wchar_t* prefix;
    const BYTE* image = nullptr;
    DWORD length = 0;
    std::wstring target, previous;
    Module(WORD id, REGSAM view, WORD machine, const wchar_t* prefix)
        : id(id), view(view), architecture(machine), prefix(prefix) {}

    bool prepare(const std::wstring& dir) {
        auto res = FindResourceW(nullptr, MAKEINTRESOURCEW(id), RT_RCDATA);
        if (!res) return false;
        length = SizeofResource(nullptr, res);
        image = static_cast<const BYTE*>(LockResource(LoadResource(nullptr, res)));
        if (!image || length < 1024 || length > 8*1024*1024) return false;
        auto dos = reinterpret_cast<const IMAGE_DOS_HEADER*>(image);
        if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew <= 0 ||
            (size_t)dos->e_lfanew > length - sizeof(IMAGE_NT_HEADERS)) return false;
        auto nt = reinterpret_cast<const IMAGE_NT_HEADERS*>(image + dos->e_lfanew);
        if (nt->Signature != IMAGE_NT_SIGNATURE || nt->FileHeader.Machine != architecture ||
            !(nt->FileHeader.Characteristics & IMAGE_FILE_DLL)) return false;
        // A distinct name allows upgrading while an old DLL is still in use.
        // Identity is always checked byte-for-byte before COM registration.
        uint64_t version = 14695981039346656037ull;
        for (DWORD i = 0; i < length; ++i) version = (version ^ image[i]) * 1099511628211ull;
        wchar_t label[32];
        StringCchPrintfW(label, ARRAYSIZE(label), L"%016llx.dll", (unsigned long long)version);
        target = dir + L"\\" + prefix + label;
        return true;
    }

    bool readRegistration(const std::wstring& dir) {
        wchar_t path[1024]{};
        DWORD bytes = sizeof(path);
        DWORD flags = RRF_RT_REG_SZ | (view == KEY_WOW64_64KEY ? RRF_SUBKEY_WOW6464KEY : RRF_SUBKEY_WOW6432KEY);
        auto code = RegGetValueW(HKEY_LOCAL_MACHINE, server.c_str(), nullptr, flags, nullptr, path, &bytes);
        if (code == ERROR_FILE_NOT_FOUND || code == ERROR_PATH_NOT_FOUND) return true;
        if (code != ERROR_SUCCESS || bytes <= sizeof(wchar_t)) return false;
        previous = path;
        std::wstring base = dir + L"\\" + prefix;
        // Never replace a foreign COM class or use a registry string as an
        // unrestricted path for deletion.
        return previous.size() == base.size()+20 && !_wcsnicmp(previous.c_str(),base.c_str(),base.size()) &&
            previous.find_first_not_of(L"0123456789abcdef", base.size()) == base.size()+16 &&
            previous.ends_with(L".dll");
    }

    bool matches() const {
        File file{CreateFileW(target.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
                             FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT, nullptr)};
        BY_HANDLE_FILE_INFORMATION info{};
        if (file.h == INVALID_HANDLE_VALUE || !GetFileInformationByHandle(file.h, &info) ||
            (info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) || info.nFileSizeHigh != 0 ||
            info.nFileSizeLow != length) return false;
        BYTE part[8192];
        for (DWORD offset = 0; offset < length;) {
            DWORD got = 0;
            if (!ReadFile(file.h, part, sizeof(part), &got, nullptr) || !got ||
                got > length - offset || memcmp(image+offset, part, got)) return false;
            offset += got;
        }
        return true;
    }

    bool write() const {
        {
            File file{CreateFileW(target.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW,
                                 FILE_ATTRIBUTE_NORMAL, nullptr)};
            if (file.h == INVALID_HANDLE_VALUE) return GetLastError() == ERROR_FILE_EXISTS && matches();
            DWORD count = 0;
            if (!WriteFile(file.h, image, length, &count, nullptr) || count != length ||
                !FlushFileBuffers(file.h)) return false;
        }
        return matches();
    }

    LONG set(const std::wstring& path) const {
        if (path.empty()) {
            auto result = RegDeleteKeyExW(HKEY_LOCAL_MACHINE, server.c_str(), view, 0);
            if (result != ERROR_SUCCESS && result != ERROR_FILE_NOT_FOUND && result != ERROR_PATH_NOT_FOUND) return result;
            result = RegDeleteKeyExW(HKEY_LOCAL_MACHINE, clsid.c_str(), view, 0);
            return result == ERROR_FILE_NOT_FOUND || result == ERROR_PATH_NOT_FOUND ? ERROR_SUCCESS : result;
        }
        Key key;
        LONG result = RegCreateKeyExW(HKEY_LOCAL_MACHINE, server.c_str(), 0, nullptr, 0,
                                  KEY_SET_VALUE | view, nullptr, &key.h, nullptr);
        if (result != ERROR_SUCCESS) return result;
        constexpr wchar_t apartment[] = L"Apartment";
        result = RegSetValueExW(key.h, L"ThreadingModel", 0, REG_SZ,
                               reinterpret_cast<const BYTE*>(apartment), sizeof(apartment));
        if (result != ERROR_SUCCESS) return result;
        return RegSetValueExW(key.h, nullptr, 0, REG_SZ, reinterpret_cast<const BYTE*>(path.c_str()),
                              (DWORD)((path.size()+1)*sizeof(wchar_t)));
    }

    static bool erase(const std::wstring& path) {
        if (path.empty() || DeleteFileW(path.c_str())) return true;
        auto error = GetLastError();
        if (error == ERROR_FILE_NOT_FOUND || error == ERROR_PATH_NOT_FOUND) return true;
        // Windows may keep the previous module mapped in already open apps.
        return (error == ERROR_SHARING_VIOLATION || error == ERROR_ACCESS_DENIED) &&
               MoveFileExW(path.c_str(), nullptr, MOVEFILE_DELAY_UNTIL_REBOOT);
    }
};

bool trustedDirectory(const std::wstring& dir, bool create) {
    if (create) {
        PSECURITY_DESCRIPTOR sd = nullptr;
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(L"O:BA",SDDL_REVISION_1,&sd,nullptr)) return false;
        SECURITY_ATTRIBUTES attributes{sizeof(SECURITY_ATTRIBUTES), sd, FALSE};
        bool created = CreateDirectoryW(dir.c_str(), &attributes) || GetLastError() == ERROR_ALREADY_EXISTS;
        LocalFree(sd);
        if (!created) return false;
    }
    DWORD attrs = GetFileAttributesW(dir.c_str());
    if (attrs == INVALID_FILE_ATTRIBUTES) return !create && GetLastError() == ERROR_FILE_NOT_FOUND;
    if (!(attrs & FILE_ATTRIBUTE_DIRECTORY) || (attrs & FILE_ATTRIBUTE_REPARSE_POINT)) return false;
    PSID owner = nullptr;
    PSECURITY_DESCRIPTOR security = nullptr;
    if (GetNamedSecurityInfoW(dir.c_str(), SE_FILE_OBJECT, OWNER_SECURITY_INFORMATION,
        &owner,nullptr,nullptr,nullptr,&security) != ERROR_SUCCESS) return false;
    bool trusted = IsWellKnownSid(owner,WinBuiltinAdministratorsSid) || IsWellKnownSid(owner, WinLocalSystemSid);
    LocalFree(security);
    return trusted;
}

// Exit codes shared with SystemInputHost. Machine registration and the current
// user's enabled state are independent. GetProfile().dwFlags can lag behind
// IsEnabledLanguageProfile even in a new process after installing a TIP.
constexpr int userDisabled = 13, profilePending = 20, layoutPending = 21,
              layoutRejected = 22, changePending = 23, stateUnavailable = 24;

int userState(const TF_INPUTPROCESSORPROFILE& details) {
    Ptr<ITfInputProcessorProfiles> users;
    if (!users.create(CLSID_TF_InputProcessorProfiles)) return E_NOINTERFACE;
    BOOL enabled = FALSE;
    if (users->IsEnabledLanguageProfile(service,language,profile,&enabled) != S_OK)
        return stateUnavailable;
    // TF_IPP_FLAG_ENABLED is absent from the MinGW headers. Until this flag
    // agrees with the account setting, a new client can still fail to activate.
    constexpr DWORD enabledFlag = 0x00000002;
    if (((details.dwFlags & enabledFlag) != 0) != (enabled != FALSE)) return changePending;
    return enabled ? 0 : userDisabled;
}

int userControl(bool enable) {
    // InstallLayoutOrTip updates both the user's language list and TSF.
    // Do not pre-toggle the TSF flag, change the default, or replace the list.
    HMODULE library = LoadLibraryExW(L"input.dll",nullptr,LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!library) return HRESULT_FROM_WIN32(GetLastError());
    using Install = BOOL(CALLBACK*)(LPCWSTR,DWORD);
    using Query = HRESULT(CALLBACK*)(LPCWSTR,DWORD);
    auto apply = reinterpret_cast<Install>(GetProcAddress(library,"InstallLayoutOrTip"));
    auto query = reinterpret_cast<Query>(GetProcAddress(library,"QueryLayoutOrTipString"));
    std::wstring layout = L"0x0804:" + guid(service) + guid(profile);
    constexpr DWORD uninstall = 1;
    int result = E_NOINTERFACE;
    if (apply && query) {
        if (enable && query(layout.c_str(),0) != S_OK) result = layoutPending;
        else result = apply(layout.c_str(),enable ? 0 : uninstall) ? 0 : layoutRejected;
    }
    FreeLibrary(library);
    return result;
}

int perform(const std::wstring& action) {
    const bool install = action == L"--install", remove = action == L"--uninstall";
    if (!install && !remove && action != L"--status" && action != L"--verify" &&
        action != L"--enable" && action != L"--disable" && action != L"--user-status")
        return ERROR_INVALID_PARAMETER;
    if ((install || remove) && !IsUserAnAdmin()) return HRESULT_FROM_WIN32(ERROR_ELEVATION_REQUIRED);

    PWSTR folder = nullptr;
    HRESULT hr = SHGetKnownFolderPath(FOLDERID_ProgramFiles, KF_FLAG_DEFAULT_PATH, nullptr, &folder);
    if (FAILED(hr)) return hr;
    std::wstring dir = std::wstring(folder) + L"\\RAMREMPad Input";
    CoTaskMemFree(folder);
    std::array<Module,2> versions = {
        Module(101,KEY_WOW64_64KEY,IMAGE_FILE_MACHINE_AMD64,L"RamremTip64-"),
        Module(102,KEY_WOW64_32KEY,IMAGE_FILE_MACHINE_I386,L"RamremTip32-")
    };
    for (auto& module : versions)
        if (!module.prepare(dir)) return HRESULT_FROM_WIN32(ERROR_BAD_EXE_FORMAT);
    if (action == L"--verify") return 0;
    for (auto& module : versions)
        if (!module.readRegistration(dir)) return HRESULT_FROM_WIN32(ERROR_INVALID_NAME);
    Ptr<ITfInputProcessorProfileMgr> profiles;
    if (!profiles.create(CLSID_TF_InputProcessorProfiles)) return E_NOINTERFACE;
    TF_INPUTPROCESSORPROFILE details{};
    const bool exists = profiles->GetProfile(TF_PROFILETYPE_INPUTPROCESSOR,language,service,profile,
                                             nullptr,&details) == S_OK;
    if (action == L"--user-status") return exists ? userState(details) : userDisabled;
    bool wasEmpty = versions[0].previous.empty() && versions[1].previous.empty();
    if (action == L"--status") {
        if (!exists && wasEmpty) return 10;
        if (!exists || versions[0].previous.empty() || versions[1].previous.empty()) return 12;
        for (auto& module : versions)
            if (module.target != module.previous || !module.matches()) return 11;
        if (!compatible(details)) return 11;
        return userState(details);
    }
    if (action == L"--disable") return exists ? userControl(false) : 0;
    if (action == L"--enable") {
        if (!exists || !compatible(details) ||
            versions[0].previous.empty() || versions[1].previous.empty()) return profilePending;
        return userControl(true);
    }
    if (!trustedDirectory(dir,install)) return E_ACCESSDENIED;
    Ptr<ITfCategoryMgr> categoriesManager;
    if (!categoriesManager.create(CLSID_TF_CategoryMgr)) return E_NOINTERFACE;
    if (remove) {
        if (exists) {
            hr = profiles->UnregisterProfile(service,language,profile,0);
            if (FAILED(hr)) return hr;
        }
        for (auto& id : categories) categoriesManager->UnregisterCategory(service,id,service);
        for (auto& module : versions) {
            LONG result = module.set(L"");
            if (result) return HRESULT_FROM_WIN32(result);
            if (!Module::erase(module.previous)) return HRESULT_FROM_WIN32(ERROR_SHARING_VIOLATION);
        }
        RemoveDirectoryW(dir.c_str()); // empty directories only
        return 0;
    }

    Membership present{}, added{};
    if (FAILED(hr = membership(categoriesManager.get(), present))) return hr;
    auto restore = [&](HRESULT error) {
        if (!exists) profiles->UnregisterProfile(service, language, profile, 0);
        for (size_t i = 0; i < added.size(); ++i)
            if (added[i]) categoriesManager->UnregisterCategory(service,categories[i],service);
        for (auto& module : versions) {
            module.set(module.previous);
            if (module.previous != module.target) Module::erase(module.target);
        }
        if (wasEmpty) RemoveDirectoryW(dir.c_str());
        return (int)error;
    };
    for (auto& module : versions) {
        if (!module.write()) return restore(HRESULT_FROM_WIN32(ERROR_WRITE_FAULT));
        LONG result = module.set(module.target);
        if (result) return restore(HRESULT_FROM_WIN32(result));
    }
    for (size_t i = 0; i < added.size(); ++i) {
        if (present[i]) continue;
        hr = categoriesManager->RegisterCategory(service,categories[i],service);
        if (FAILED(hr)) return restore(hr);
        added[i] = true;
    }
    const auto& icon = versions[0].target;
    hr = profiles->RegisterProfile(service, language, profile, name, ARRAYSIZE(name)-1,
        icon.c_str(), (ULONG)icon.size(), 0, nullptr, 0, FALSE, 0);
    if (FAILED(hr)) return restore(hr);
    for (auto& module : versions)
        if (!module.previous.empty() && module.previous != module.target) Module::erase(module.previous);
    return 0;
}
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int) {
    int argc = 0;
    auto args = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (!args || argc != 2) { if (args) LocalFree(args); return ERROR_INVALID_PARAMETER; }
    std::wstring action = args[1];
    LocalFree(args);
    HRESULT hr = CoInitializeEx(nullptr,COINIT_APARTMENTTHREADED);
    if (FAILED(hr)) return hr;
    int result = perform(action);
    CoUninitialize();
    return result;
}
