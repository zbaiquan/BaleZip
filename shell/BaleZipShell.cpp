// BaleZip shell extension (A stage: Windows 11 classic "Show more options" menu).
//
// Implements IExplorerCommand + EnumSubCommands so Explorer shows a BaleZip
// entry with six context-aware quick commands: compression/checksum for ordinary
// files and folders, extraction/checksum for selected archives (like 同类压缩软件).
// Registration is done by
// Inno Setup (Software\Classes\*\shell\BaleZip -> ExplorerCommandHandler), or
// later by an MSIX sparse package (windows.fileExplorerContextMenus).
//
// Build (MSVC x64):
//   cl /nologo /c /EHsc /std:c++17 /utf-8 /DUNICODE /D_UNICODE /O2 /W3 /Fo:shell\BaleZipShell.obj shell\BaleZipShell.cpp
//   link /nologo /DLL /DEF:shell\BaleZipShell.def /MACHINE:X64 /OUT:publish\BaleZipShell.dll shell\BaleZipShell.obj ole32.lib shell32.lib uuid.lib

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shobjidl_core.h>
#include <shlobj_core.h>
#include <objbase.h>
#include <string>
#include <vector>
#include <new>
#include <cstring>

// {D72168A8-2870-49C3-B201-1A0679FD53D6}
static const CLSID CLSID_BaleZipShell =
    { 0xD72168A8, 0x2870, 0x49C3, { 0xB2, 0x01, 0x1A, 0x06, 0x79, 0xFD, 0x53, 0xD6 } };

// {D72168A8-2870-49C3-B201-1A0679FD53D7}
// ExplorerCommandHandler for the top-level "Open with BaleZip" verb. Explorer
// calls IExplorerCommand::Invoke directly (CreateProcessW in this DLL) instead
// of going through ShellExecuteEx. Files downloaded from the network carry a
// Mark-of-the-Web (Zone.Identifier, ZoneId=3); ShellExecuteEx asks the
// Attachment Manager first and shows the modal "Open File - Security Warning"
// dialog on Explorer's UI thread, which blocks until the user clicks. Direct
// COM invocation is how 同类压缩软件's own shell extension (外壳扩展) launches its
// app, and it does not trigger that dialog.
static const CLSID CLSID_BaleZipOpenVerb =
    { 0xD72168A8, 0x2870, 0x49C3, { 0xB2, 0x01, 0x1A, 0x06, 0x79, 0xFD, 0x53, 0xD7 } };

// Stable canonical names: 0 = parent, 1..6 = subcommands.
static const GUID kCommandGuids[7] = {
    { 0xD72168A8, 0x2870, 0x49C3, { 0xB2, 0x01, 0x1A, 0x06, 0x79, 0xFD, 0x53, 0xD6 } },
    { 0xD72168A8, 0x2870, 0x49C3, { 0xB2, 0x01, 0x1A, 0x06, 0x79, 0xFD, 0x53, 0xD0 } },
    { 0xD72168A8, 0x2870, 0x49C3, { 0xB2, 0x01, 0x1A, 0x06, 0x79, 0xFD, 0x53, 0xD1 } },
    { 0xD72168A8, 0x2870, 0x49C3, { 0xB2, 0x01, 0x1A, 0x06, 0x79, 0xFD, 0x53, 0xD2 } },
    { 0xD72168A8, 0x2870, 0x49C3, { 0xB2, 0x01, 0x1A, 0x06, 0x79, 0xFD, 0x53, 0xD3 } },
    { 0xD72168A8, 0x2870, 0x49C3, { 0xB2, 0x01, 0x1A, 0x06, 0x79, 0xFD, 0x53, 0xD4 } },
    { 0xD72168A8, 0x2870, 0x49C3, { 0xB2, 0x01, 0x1A, 0x06, 0x79, 0xFD, 0x53, 0xD5 } }
};

// Archive extensions we can actually open (kept in sync with FileAssociations.SupportedExtensions).
// Plain ASCII comparison avoids locale-dependent _wcsicmp behaviour inside explorer.exe.
static bool EqualsAsciiNoCase(const std::wstring& a, const wchar_t* b)
{
    size_t i = 0;
    for (; i < a.size() && b[i]; ++i)
    {
        wchar_t c = a[i], d = b[i];
        if (c >= L'A' && c <= L'Z') c = (wchar_t)(c - L'A' + L'a');
        if (d >= L'A' && d <= L'Z') d = (wchar_t)(d - L'A' + L'a');
        if (c != d) return false;
    }
    return i == a.size() && b[i] == L'\0';
}

static bool IsArchivePath(const std::wstring& path)
{
    static const wchar_t* exts[] =
        { L".zip", L".7z", L".tar", L".gz", L".xz", L".bz2", L".wim", L".001" };
    const size_t dot = path.find_last_of(L'.');
    if (dot == std::wstring::npos) return false;
    const std::wstring ext = path.substr(dot);
    for (const auto* e : exts) if (EqualsAsciiNoCase(ext, e)) return true;
    return false;
}

// First selected item that is one of our archive types; "Open with BaleZip"
// only ever needs one path, and must stay hidden for ordinary files/folders.
static std::wstring FirstArchivePath(IShellItemArray* items)
{
    if (!items) return L"";
    DWORD count = 0;
    if (FAILED(items->GetCount(&count)) || count == 0) return L"";
    IShellItem* item = nullptr;
    if (FAILED(items->GetItemAt(0, &item)) || !item) return L"";
    std::wstring out;
    LPWSTR path = nullptr;
    if (SUCCEEDED(item->GetDisplayName(SIGDN_FILESYSPATH, &path)) && path)
    {
        if (IsArchivePath(path)) out = path;
        CoTaskMemFree(path);
    }
    item->Release();
    return out;
}

// Every selected item must be a supported archive to switch the BaleZip
// submenu into extraction mode. Mixed selections (archive + ordinary file)
// keep the compression menu so no selected item is silently ignored.
static bool IsAllArchives(IShellItemArray* items)
{
    if (!items) return false;
    DWORD count = 0;
    if (FAILED(items->GetCount(&count)) || count == 0) return false;
    for (DWORD i = 0; i < count; ++i)
    {
        IShellItem* item = nullptr;
        if (FAILED(items->GetItemAt(i, &item)) || !item) return false;
        LPWSTR path = nullptr;
        const bool ok = SUCCEEDED(item->GetDisplayName(SIGDN_FILESYSPATH, &path))
                     && path && IsArchivePath(path);
        if (path) CoTaskMemFree(path);
        item->Release();
        if (!ok) return false;
    }
    return true;
}

static std::wstring ArchiveStem(IShellItemArray* items);

// Display stem for "解压到「stem」\": for a single archive drop compound
// suffixes such as .tar.gz / .tar.xz / .tar.bz2 as a whole (matching
// MainWindow.GetArchiveBaseName); fall back to ArchiveStem otherwise.
static std::wstring ExtractFolderStem(IShellItemArray* items)
{
    static const wchar_t* compounds[] = { L".tar.gz", L".tar.xz", L".tar.bz2" };
    if (items)
    {
        DWORD count = 0;
        if (SUCCEEDED(items->GetCount(&count)) && count == 1)
        {
            IShellItem* item = nullptr;
            if (SUCCEEDED(items->GetItemAt(0, &item)) && item)
            {
                LPWSTR path = nullptr;
                if (SUCCEEDED(item->GetDisplayName(SIGDN_FILESYSPATH, &path)) && path)
                {
                    std::wstring p(path);
                    CoTaskMemFree(path);
                    while (!p.empty() && (p.back() == L'\\' || p.back() == L'/')) p.pop_back();
                    const size_t slash = p.find_last_of(L"\\/");
                    std::wstring name = slash == std::wstring::npos ? p : p.substr(slash + 1);
                    for (const auto* c : compounds)
                    {
                        const size_t len = wcslen(c);
                        if (name.size() > len &&
                            EqualsAsciiNoCase(name.substr(name.size() - len), c))
                        {
                            item->Release();
                            return name.substr(0, name.size() - len);
                        }
                    }
                }
                item->Release();
            }
        }
    }
    return ArchiveStem(items);
}

static HINSTANCE g_hInst = nullptr;
static volatile LONG g_dllRef = 0;

static HRESULT DupString(const std::wstring& s, LPWSTR* out)
{
    if (!out) return E_POINTER;
    *out = nullptr;
    const size_t bytes = (s.size() + 1) * sizeof(wchar_t);
    wchar_t* p = static_cast<wchar_t*>(CoTaskMemAlloc(bytes));
    if (!p) return E_OUTOFMEMORY;
    memcpy(p, s.c_str(), bytes);
    *out = p;
    return S_OK;
}

static std::wstring ModuleDir()
{
    wchar_t buf[MAX_PATH] = { 0 };
    GetModuleFileNameW(g_hInst, buf, MAX_PATH);
    std::wstring p(buf);
    const size_t slash = p.find_last_of(L"\\/");
    return slash == std::wstring::npos ? p : p.substr(0, slash);
}

static std::wstring ExePath() { return ModuleDir() + L"\\BaleZip.exe"; }
static std::wstring IconLocation() { return ExePath() + L",0"; }

// "idea-2025.3.3-win" in 压缩为"idea-2025.3.3-win.zip":
// single selection -> the item's own name (folders keep dots, files drop the last extension);
// multiple selection -> display name of the parent folder.
static std::wstring ArchiveStem(IShellItemArray* items)
{
    const std::wstring fallback = L"\x538b\x7f29\x6587\x4ef6"; // 压缩文件
    if (!items) return fallback;
    DWORD count = 0;
    if (FAILED(items->GetCount(&count)) || count == 0) return fallback;

    IShellItem* item = nullptr;
    if (FAILED(items->GetItemAt(0, &item)) || !item) return fallback;

    std::wstring out = fallback;
    if (count == 1)
    {
        LPWSTR path = nullptr;
        if (SUCCEEDED(item->GetDisplayName(SIGDN_FILESYSPATH, &path)) && path)
        {
            std::wstring p(path);
            CoTaskMemFree(path);
            while (!p.empty() && (p.back() == L'\\' || p.back() == L'/')) p.pop_back();
            const size_t slash = p.find_last_of(L"\\/");
            std::wstring name = slash == std::wstring::npos ? p : p.substr(slash + 1);
            // Use filesystem attributes instead of shell SFGAO_FOLDER: .zip files are
            // exposed as compressed folders and report SFGAO_FOLDER, which used to
            // keep the extension and produce "压缩为\"mysql.zip.zip\"".
            // Folders keep dots in their names (e.g. idea-2025.3.3-win).
            const DWORD fa = GetFileAttributesW(p.c_str());
            const bool isFolder = fa != INVALID_FILE_ATTRIBUTES && (fa & FILE_ATTRIBUTE_DIRECTORY) != 0;
            if (!isFolder)
            {
                // Drop compound archive suffixes as a whole (foo.tar.gz -> foo).
                static const wchar_t* compounds[] = { L".tar.gz", L".tar.xz", L".tar.bz2" };
                bool stripped = false;
                for (const auto* c : compounds)
                {
                    const size_t len = wcslen(c);
                    if (name.size() > len && EqualsAsciiNoCase(name.substr(name.size() - len), c))
                    {
                        name = name.substr(0, name.size() - len);
                        stripped = true;
                        break;
                    }
                }
                if (!stripped)
                {
                    const size_t dot = name.find_last_of(L'.');
                    if (dot != std::wstring::npos && dot > 0) name = name.substr(0, dot);
                }
            }
            if (!name.empty()) out = name;
        }
        else
        {
            LPWSTR disp = nullptr;
            if (SUCCEEDED(item->GetDisplayName(SIGDN_NORMALDISPLAY, &disp)) && disp)
            {
                out = disp;
                CoTaskMemFree(disp);
            }
        }
    }
    else
    {
        IShellItem* parent = nullptr;
        if (SUCCEEDED(item->GetParent(&parent)) && parent)
        {
            LPWSTR name = nullptr;
            if (SUCCEEDED(parent->GetDisplayName(SIGDN_NORMALDISPLAY, &name)) && name)
            {
                out = name;
                CoTaskMemFree(name);
            }
            parent->Release();
        }
    }
    item->Release();
    return out;
}

// The same six canonical command IDs serve two menus so the registry / GUIDs
// stay unchanged: extract verbs when all selected items are our archives,
// compress verbs otherwise.
static const wchar_t* VerbFor(UINT id, bool archiveMode)
{
    if (archiveMode)
    {
        switch (id)
        {
            case 1: return L"--extract-here";
            case 2: return L"--extract-smart";
            case 3: return L"--extract-named";
            case 4: return L"--extract-browse";
            case 5: return L"--checksum";
            case 6: return L"--open";
            default: return nullptr;
        }
    }
    switch (id)
    {
        case 1: return L"--compress-zip";
        case 2: return L"--compress-7z";
        case 3: return L"--compress-each";
        case 4: return L"--new-archive";
        case 5: return L"--checksum";
        case 6: return L"--open";
        default: return nullptr;
    }
}

static HRESULT LaunchBaleZip(UINT id, IShellItemArray* items)
{
    const wchar_t* verb = VerbFor(id, IsAllArchives(items));
    if (!verb) return S_OK;

    std::vector<std::wstring> paths;
    if (id == 6)
    {
        // "Open with BaleZip" forwards exactly one archive; never launch with a
        // long list of unrelated files appended to the command line.
        const std::wstring only = FirstArchivePath(items);
        if (!only.empty()) paths.push_back(only);
    }
    else if (items)
    {
        IEnumShellItems* penum = nullptr;
        if (SUCCEEDED(items->EnumItems(&penum)) && penum)
        {
            IShellItem* item = nullptr;
            ULONG fetched = 0;
            while (penum->Next(1, &item, &fetched) == S_OK && fetched == 1)
            {
                LPWSTR path = nullptr;
                if (SUCCEEDED(item->GetDisplayName(SIGDN_FILESYSPATH, &path)) && path)
                {
                    paths.emplace_back(path);
                    CoTaskMemFree(path);
                }
                item->Release();
                item = nullptr;
            }
            penum->Release();
        }
    }

    const std::wstring exe = ExePath();
    std::wstring cmd = L"\"" + exe + L"\" " + verb;
    for (const auto& p : paths) cmd += L" \"" + p + L"\"";
    if (cmd.size() >= 32000) return HRESULT_FROM_WIN32(ERROR_FILENAME_EXCED_RANGE);

    STARTUPINFOW si = { 0 };
    si.cb = sizeof(si);
    PROCESS_INFORMATION pi = { 0 };
    const std::wstring dir = ModuleDir();
    BOOL ok = CreateProcessW(nullptr, &cmd[0], nullptr, nullptr, FALSE,
                             0, nullptr, dir.c_str(), &si, &pi);
    if (!ok) return HRESULT_FROM_WIN32(GetLastError());
    if (pi.hThread) CloseHandle(pi.hThread);
    if (pi.hProcess) CloseHandle(pi.hProcess);
    return S_OK;
}

class CCommand : public IExplorerCommand
{
public:
    explicit CCommand(UINT id) : _id(id), _ref(1) { InterlockedIncrement(&g_dllRef); }
    ~CCommand() { InterlockedDecrement(&g_dllRef); }

    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (IsEqualIID(riid, IID_IUnknown) || IsEqualIID(riid, IID_IExplorerCommand))
            *ppv = static_cast<IExplorerCommand*>(this);
        else return E_NOINTERFACE;
        AddRef();
        return S_OK;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_ref); }
    STDMETHODIMP_(ULONG) Release() override
    {
        const ULONG r = InterlockedDecrement(&_ref);
        if (r == 0) delete this;
        return r;
    }

    STDMETHODIMP GetTitle(IShellItemArray* items, LPWSTR* ppszName) override
    {
        std::wstring title;
        if (_id == 0) title = L"BaleZip";
        else if (IsAllArchives(items))
        {
            // 压缩包模式：与 同类压缩软件 一致，优先给出解压入口。
            const std::wstring stem = ExtractFolderStem(items);
            switch (_id)
            {
                case 1: title = L"\x89e3\x538b\x5230\x6b64\x5904"; break;                    // 解压到此处
                case 2: title = L"\x667a\x80fd\x89e3\x538b\xff08\x63a8\x8350\xff09"; break;  // 智能解压（推荐）
                case 3: title = L"\x89e3\x538b\x5230\x300c" + stem + L"\x300d\x5c"; break;  // 解压到「stem」目录
                case 4: title = L"\x89e3\x538b\x5230\x5176\x4ed6\x6587\x4ef6\x5939..."; break; // 解压到其他文件夹...
                case 5: title = L"\x6821\x9a8c\x548c\x4fe1\x606f..."; break;                // 校验和信息...
                case 6: title = L"\x4f7f\x7528 BaleZip \x6253\x5f00"; break;                // 使用 BaleZip 打开
                default: title = L"BaleZip"; break;
            }
        }
        else
        {
            const std::wstring stem = ArchiveStem(items);
            switch (_id)
            {
                case 1: title = L"\x538b\x7f29\x4e3a\"" + stem + L".zip\""; break;          // 压缩为
                case 2: title = L"\x538b\x7f29\x4e3a\"" + stem + L".7z\""; break;           // 压缩为
                case 3: title = L"\x538b\x7f29\x4e3a\x72ec\x7acb\x7684\"\x538b\x7f29\x6587\x4ef6/\x6587\x4ef6\x5939\x540d.zip\""; break; // 压缩为独立的"压缩文件/文件夹名.zip"
                case 4: title = L"\x65b0\x5efa\x538b\x7f29\x5305 (BaleZip)..."; break;       // 新建压缩包
                case 5: title = L"\x6821\x9a8c\x548c\x4fe1\x606f..."; break;               // 校验和信息
                case 6: title = L"\x4f7f\x7528 BaleZip \x6253\x5f00"; break;               // 使用 BaleZip 打开
                default: title = L"BaleZip"; break;
            }
        }
        return DupString(title, ppszName);
    }
    STDMETHODIMP GetIcon(IShellItemArray*, LPWSTR* ppszIcon) override
    {
        return DupString(IconLocation(), ppszIcon);
    }
    STDMETHODIMP GetToolTip(IShellItemArray*, LPWSTR* ppszInfotip) override
    {
        return DupString(L"BaleZip", ppszInfotip);
    }
    STDMETHODIMP GetCanonicalName(GUID* pguidCommandName) override
    {
        if (!pguidCommandName) return E_POINTER;
        *pguidCommandName = kCommandGuids[_id < 7 ? _id : 0];
        return S_OK;
    }
    STDMETHODIMP GetState(IShellItemArray* items, BOOL, EXPCMDSTATE* pCmdState) override
    {
        if (!pCmdState) return E_POINTER;
        // Only surface the open command when the selection consists entirely of
        // supported archives; ordinary files keep the five compress/checksum
        // commands and never see a dead "open" entry. A verb registered under
        // SystemFileAssociations\.<ext> is already filtered by Explorer to that
        // extension, so a NULL selection (some ExplorerCommandHandler call
        // sites) must not hide the entry.
        *pCmdState = _id == 6
            ? (!items || IsAllArchives(items) ? ECS_ENABLED : ECS_HIDDEN)
            : ECS_ENABLED;
        return S_OK;
    }
    STDMETHODIMP Invoke(IShellItemArray* items, IBindCtx*) override
    {
        return LaunchBaleZip(_id, items);
    }
    STDMETHODIMP GetFlags(EXPCMDFLAGS* pFlags) override
    {
        if (!pFlags) return E_POINTER;
        *pFlags = _id == 0 ? ECF_HASSUBCOMMANDS : ECF_DEFAULT;
        return S_OK;
    }
    STDMETHODIMP EnumSubCommands(IEnumExplorerCommand** ppEnum) override;

private:
    UINT _id;
    volatile LONG _ref;
};

class CEnumCommands : public IEnumExplorerCommand
{
public:
    CEnumCommands() : _index(0), _ref(1) { InterlockedIncrement(&g_dllRef); }
    ~CEnumCommands() { InterlockedDecrement(&g_dllRef); }

    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (IsEqualIID(riid, IID_IUnknown) || IsEqualIID(riid, IID_IEnumExplorerCommand))
            *ppv = static_cast<IEnumExplorerCommand*>(this);
        else return E_NOINTERFACE;
        AddRef();
        return S_OK;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_ref); }
    STDMETHODIMP_(ULONG) Release() override
    {
        const ULONG r = InterlockedDecrement(&_ref);
        if (r == 0) delete this;
        return r;
    }

    STDMETHODIMP Next(ULONG celt, IExplorerCommand** pUICommand, ULONG* pceltFetched) override
    {
        if (!pUICommand) return E_POINTER;
        ULONG fetched = 0;
        while (fetched < celt && _index < 6)
        {
            CCommand* c = new (std::nothrow) CCommand(_index + 1);
            if (!c) { if (pceltFetched) *pceltFetched = fetched; return E_OUTOFMEMORY; }
            pUICommand[fetched] = static_cast<IExplorerCommand*>(c);
            ++_index;
            ++fetched;
        }
        if (pceltFetched) *pceltFetched = fetched;
        return fetched == celt ? S_OK : S_FALSE;
    }
    STDMETHODIMP Skip(ULONG celt) override
    {
        _index = (_index + celt > 6) ? 6 : _index + celt;
        return _index >= 6 ? S_FALSE : S_OK;
    }
    STDMETHODIMP Reset() override { _index = 0; return S_OK; }
    STDMETHODIMP Clone(IEnumExplorerCommand** ppEnum) override
    {
        if (!ppEnum) return E_POINTER;
        CEnumCommands* c = new (std::nothrow) CEnumCommands();
        if (!c) return E_OUTOFMEMORY;
        c->_index = _index;
        *ppEnum = static_cast<IEnumExplorerCommand*>(c);
        return S_OK;
    }

private:
    ULONG _index;
    volatile LONG _ref;
};

STDMETHODIMP CCommand::EnumSubCommands(IEnumExplorerCommand** ppEnum)
{
    if (!ppEnum) return E_POINTER;
    if (_id != 0) { *ppEnum = nullptr; return E_NOTIMPL; }
    CEnumCommands* e = new (std::nothrow) CEnumCommands();
    if (!e) return E_OUTOFMEMORY;
    *ppEnum = static_cast<IEnumExplorerCommand*>(e);
    return S_OK;
}

class CClassFactory : public IClassFactory
{
public:
    explicit CClassFactory(REFCLSID clsid) : _clsid(clsid), _ref(1) { InterlockedIncrement(&g_dllRef); }
    ~CClassFactory() { InterlockedDecrement(&g_dllRef); }

    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (IsEqualIID(riid, IID_IUnknown) || IsEqualIID(riid, IID_IClassFactory))
            *ppv = static_cast<IClassFactory*>(this);
        else return E_NOINTERFACE;
        AddRef();
        return S_OK;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_ref); }
    STDMETHODIMP_(ULONG) Release() override
    {
        const ULONG r = InterlockedDecrement(&_ref);
        if (r == 0) delete this;
        return r;
    }
    STDMETHODIMP CreateInstance(IUnknown* pUnkOuter, REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (pUnkOuter) return CLASS_E_NOAGGREGATION;
        // CLSID_BaleZipShell -> parent command with the six subcommands;
        // CLSID_BaleZipOpenVerb -> the single "--open" command (id 6).
        CCommand* c = new (std::nothrow) CCommand(
            IsEqualCLSID(_clsid, CLSID_BaleZipOpenVerb) ? 6 : 0);
        if (!c) return E_OUTOFMEMORY;
        const HRESULT hr = c->QueryInterface(riid, ppv);
        c->Release();
        return hr;
    }
    STDMETHODIMP LockServer(BOOL fLock) override
    {
        if (fLock) InterlockedIncrement(&g_dllRef);
        else InterlockedDecrement(&g_dllRef);
        return S_OK;
    }

private:
    CLSID _clsid;
    volatile LONG _ref;
};

extern "C" BOOL WINAPI DllMain(HINSTANCE hInst, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_hInst = hInst;
        DisableThreadLibraryCalls(hInst);
    }
    return TRUE;
}

extern "C" HRESULT WINAPI DllGetClassObject(REFCLSID rclsid, REFIID riid, void** ppv)
{
    if (!ppv) return E_POINTER;
    *ppv = nullptr;
    if (!IsEqualCLSID(rclsid, CLSID_BaleZipShell) &&
        !IsEqualCLSID(rclsid, CLSID_BaleZipOpenVerb)) return CLASS_E_CLASSNOTAVAILABLE;
    CClassFactory* f = new (std::nothrow) CClassFactory(rclsid);
    if (!f) return E_OUTOFMEMORY;
    const HRESULT hr = f->QueryInterface(riid, ppv);
    f->Release();
    return hr;
}

extern "C" HRESULT WINAPI DllCanUnloadNow()
{
    return g_dllRef == 0 ? S_OK : S_FALSE;
}

// Registration is owned by Inno Setup (or the MSIX sparse package in stage B),
// so these two entry points intentionally do nothing but satisfy regsvr32.
extern "C" HRESULT WINAPI DllRegisterServer() { return S_OK; }
extern "C" HRESULT WINAPI DllUnregisterServer() { return S_OK; }
