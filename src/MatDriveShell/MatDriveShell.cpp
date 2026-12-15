// MatDrive in the context menu of Windows 11's Explorer (the new one, not only "Weitere Optionen anzeigen").
//
// Windows 11 shows only commands of a program with a package identity there: MatDrive registers a sparse package (package/AppxManifest.xml, its files
// stay in the installed folder) whose manifest names this COM class as the verb "MatDrive" for files (*) and folders (Directory). Explorer loads this
// DLL in a surrogate (dllhost.exe) and asks the IExplorerCommand: the menu "MatDrive" with Freigeben …, Link kopieren, Versionen … (files only) and
// Im Browser öffnen – the same four commands as the classic verbs (ShellMenu.cs) and the app (AppCommands.cs).
//
// What it needs it reads from HKCU\Software\MatDrive\Shell, written by the app (ShellIntegration.cs) for the folder its engine syncs:
//   Root        the synced folder ("C:\Users\anna\MatDrive"); the menu shows only for ONE selected item below it, never for the folder itself
//   Executable  the installed MatDrive.exe; a command runs  "MatDrive.exe" --share "<path>"  (--copy-link, --versions, --open-web), which hands it to
//               the running MatDrive (single instance) – started outside the package, so MatDrive never runs with the package's identity.
// No value, no folder, several items or one elsewhere: the menu stays hidden. Nothing here touches the network or the file's content.

#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shobjidl_core.h>
#include <shlwapi.h>
#include <new>
#include <string>
#include <vector>

#pragma comment(lib, "shlwapi.lib")
#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "advapi32.lib")
#pragma comment(lib, "shell32.lib")
#pragma comment(lib, "user32.lib")

// The class of the verb (the same id in package/AppxManifest.xml): {6F1C0D35-7B2E-4C1A-9E57-2B8D6A41C0D1}
static const CLSID CLSID_MatDriveCommand = { 0x6f1c0d35, 0x7b2e, 0x4c1a, { 0x9e, 0x57, 0x2b, 0x8d, 0x6a, 0x41, 0xc0, 0xd1 } };

static LONG g_objects = 0;
static LONG g_locks = 0;

namespace
{
    enum class Kind { Root, Share, CopyLink, Versions, OpenWeb };

    const Kind SubCommands[] = { Kind::Share, Kind::CopyLink, Kind::Versions, Kind::OpenWeb };
    constexpr ULONG SubCommandCount = ARRAYSIZE(SubCommands);

    const wchar_t* Title(Kind kind)
    {
        switch (kind)
        {
        case Kind::Share: return L"Freigeben …";
        case Kind::CopyLink: return L"Link kopieren";
        case Kind::Versions: return L"Versionen …";
        case Kind::OpenWeb: return L"Im Browser öffnen";
        default: return L"MatDrive";
        }
    }

    const wchar_t* Argument(Kind kind)
    {
        switch (kind)
        {
        case Kind::Share: return L"--share";
        case Kind::CopyLink: return L"--copy-link";
        case Kind::Versions: return L"--versions";
        default: return L"--open-web";
        }
    }

    struct Config
    {
        std::wstring root;
        std::wstring executable;
    };

    bool ReadValue(const wchar_t* name, std::wstring& value)
    {
        DWORD size = 0;
        if (RegGetValueW(HKEY_CURRENT_USER, L"Software\\MatDrive\\Shell", name, RRF_RT_REG_SZ, nullptr, nullptr, &size) != ERROR_SUCCESS || size < sizeof(wchar_t))
        {
            return false;
        }

        std::vector<wchar_t> buffer(size / sizeof(wchar_t) + 1, L'\0');
        DWORD bytes = static_cast<DWORD>(buffer.size() * sizeof(wchar_t));
        if (RegGetValueW(HKEY_CURRENT_USER, L"Software\\MatDrive\\Shell", name, RRF_RT_REG_SZ, nullptr, buffer.data(), &bytes) != ERROR_SUCCESS)
        {
            return false;
        }

        value = buffer.data();
        return !value.empty();
    }

    bool ReadConfig(Config& config)
    {
        if (!ReadValue(L"Root", config.root) || !ReadValue(L"Executable", config.executable))
        {
            return false;
        }

        while (!config.root.empty() && (config.root.back() == L'\\' || config.root.back() == L'/'))
        {
            config.root.pop_back();
        }

        return !config.root.empty();
    }

    // The ONE selected item below the folder: its path and whether it is a folder. False for none, several, one elsewhere or the folder itself.
    bool SelectedItem(IShellItemArray* items, const Config& config, std::wstring& path, bool& folder)
    {
        DWORD count = 0;
        if (items == nullptr || FAILED(items->GetCount(&count)) || count != 1)
        {
            return false;
        }

        IShellItem* item = nullptr;
        if (FAILED(items->GetItemAt(0, &item)))
        {
            return false;
        }

        PWSTR name = nullptr;
        const HRESULT hr = item->GetDisplayName(SIGDN_FILESYSPATH, &name);
        SFGAOF attributes = 0;
        if (SUCCEEDED(hr))
        {
            item->GetAttributes(SFGAO_FOLDER | SFGAO_STREAM, &attributes);
        }

        item->Release();
        if (FAILED(hr) || name == nullptr)
        {
            return false;
        }

        path = name;
        CoTaskMemFree(name);
        // a .zip is a folder AND a stream to the shell: a file for MatDrive
        folder = (attributes & SFGAO_FOLDER) != 0 && (attributes & SFGAO_STREAM) == 0;

        const std::wstring prefix = config.root + L"\\";
        return path.size() > prefix.size()
            && CompareStringOrdinal(path.c_str(), static_cast<int>(prefix.size()), prefix.c_str(), static_cast<int>(prefix.size()), TRUE) == CSTR_EQUAL;
    }

    // Starts MatDrive outside the package (a child of the surrogate would inherit the package's identity otherwise).
    void Run(const std::wstring& executable, const std::wstring& arguments)
    {
        std::wstring commandLine = L"\"" + executable + L"\" " + arguments;
        std::vector<wchar_t> line(commandLine.begin(), commandLine.end());
        line.push_back(L'\0');

        STARTUPINFOEXW startup{};
        startup.StartupInfo.cb = sizeof(startup);
        PROCESS_INFORMATION process{};
        DWORD flags = 0;

        SIZE_T size = 0;
        InitializeProcThreadAttributeList(nullptr, 1, 0, &size);
        std::vector<BYTE> list(size);
        DWORD policy = PROCESS_CREATION_DESKTOP_APP_BREAKAWAY_OVERRIDE;
        auto attributes = reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(list.data());
        if (size > 0 && InitializeProcThreadAttributeList(attributes, 1, 0, &size))
        {
            if (UpdateProcThreadAttribute(attributes, 0, PROC_THREAD_ATTRIBUTE_DESKTOP_APP_POLICY, &policy, sizeof(policy), nullptr, nullptr))
            {
                startup.lpAttributeList = attributes;
                flags = EXTENDED_STARTUPINFO_PRESENT;
            }
        }

        BOOL started = CreateProcessW(executable.c_str(), line.data(), nullptr, nullptr, FALSE, flags, nullptr, nullptr, &startup.StartupInfo, &process);
        if (!started && flags != 0)
        {
            // an older Windows without the attribute: start it as it is
            STARTUPINFOW plain{};
            plain.cb = sizeof(plain);
            started = CreateProcessW(executable.c_str(), line.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &plain, &process);
        }

        if (started)
        {
            AllowSetForegroundWindow(process.dwProcessId);
            CloseHandle(process.hThread);
            CloseHandle(process.hProcess);
        }

        if (startup.lpAttributeList != nullptr)
        {
            DeleteProcThreadAttributeList(attributes);
        }
    }

    class Command final : public IExplorerCommand
    {
    public:
        explicit Command(Kind kind) : _kind(kind) { InterlockedIncrement(&g_objects); }

        // IUnknown
        IFACEMETHODIMP QueryInterface(REFIID riid, void** result) override
        {
            if (result == nullptr)
            {
                return E_POINTER;
            }

            if (riid == IID_IUnknown || riid == __uuidof(IExplorerCommand))
            {
                *result = static_cast<IExplorerCommand*>(this);
                AddRef();
                return S_OK;
            }

            *result = nullptr;
            return E_NOINTERFACE;
        }

        IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_references); }

        IFACEMETHODIMP_(ULONG) Release() override
        {
            const ULONG references = InterlockedDecrement(&_references);
            if (references == 0)
            {
                delete this;
            }

            return references;
        }

        // IExplorerCommand
        IFACEMETHODIMP GetTitle(IShellItemArray*, LPWSTR* name) override { return SHStrDupW(Title(_kind), name); }

        IFACEMETHODIMP GetIcon(IShellItemArray*, LPWSTR* icon) override
        {
            *icon = nullptr;
            Config config;
            if (_kind != Kind::Root || !ReadConfig(config))
            {
                return E_NOTIMPL;
            }

            const std::wstring resource = config.executable + L",0";
            return SHStrDupW(resource.c_str(), icon);
        }

        IFACEMETHODIMP GetToolTip(IShellItemArray*, LPWSTR* tip) override
        {
            *tip = nullptr;
            return E_NOTIMPL;
        }

        IFACEMETHODIMP GetCanonicalName(GUID* name) override
        {
            *name = GUID_NULL;
            return S_OK;
        }

        IFACEMETHODIMP GetState(IShellItemArray* items, BOOL, EXPCMDSTATE* state) override
        {
            *state = ECS_HIDDEN;
            Config config;
            std::wstring path;
            bool folder = false;
            if (!ReadConfig(config) || !SelectedItem(items, config, path, folder) || (_kind == Kind::Versions && folder))
            {
                return S_OK;
            }

            *state = ECS_ENABLED;
            return S_OK;
        }

        IFACEMETHODIMP Invoke(IShellItemArray* items, IBindCtx*) override
        {
            Config config;
            std::wstring path;
            bool folder = false;
            if (_kind != Kind::Root && ReadConfig(config) && SelectedItem(items, config, path, folder))
            {
                Run(config.executable, std::wstring(Argument(_kind)) + L" \"" + path + L"\"");
            }

            return S_OK;
        }

        IFACEMETHODIMP GetFlags(EXPCMDFLAGS* flags) override
        {
            *flags = _kind == Kind::Root ? ECF_HASSUBCOMMANDS : ECF_DEFAULT;
            return S_OK;
        }

        IFACEMETHODIMP EnumSubCommands(IEnumExplorerCommand** commands) override;

    private:
        ~Command() { InterlockedDecrement(&g_objects); }

        LONG _references = 1;
        Kind _kind;
    };

    class SubCommandList final : public IEnumExplorerCommand
    {
    public:
        SubCommandList() { InterlockedIncrement(&g_objects); }

        IFACEMETHODIMP QueryInterface(REFIID riid, void** result) override
        {
            if (result == nullptr)
            {
                return E_POINTER;
            }

            if (riid == IID_IUnknown || riid == __uuidof(IEnumExplorerCommand))
            {
                *result = static_cast<IEnumExplorerCommand*>(this);
                AddRef();
                return S_OK;
            }

            *result = nullptr;
            return E_NOINTERFACE;
        }

        IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_references); }

        IFACEMETHODIMP_(ULONG) Release() override
        {
            const ULONG references = InterlockedDecrement(&_references);
            if (references == 0)
            {
                delete this;
            }

            return references;
        }

        IFACEMETHODIMP Next(ULONG wanted, IExplorerCommand** commands, ULONG* fetched) override
        {
            ULONG count = 0;
            while (count < wanted && _next < SubCommandCount)
            {
                auto command = new (std::nothrow) Command(SubCommands[_next]);
                if (command == nullptr)
                {
                    break;
                }

                commands[count++] = command;
                _next++;
            }

            if (fetched != nullptr)
            {
                *fetched = count;
            }

            return count == wanted ? S_OK : S_FALSE;
        }

        IFACEMETHODIMP Skip(ULONG count) override
        {
            _next = _next + count > SubCommandCount ? SubCommandCount : _next + count;
            return _next < SubCommandCount ? S_OK : S_FALSE;
        }

        IFACEMETHODIMP Reset() override
        {
            _next = 0;
            return S_OK;
        }

        IFACEMETHODIMP Clone(IEnumExplorerCommand** copy) override
        {
            *copy = nullptr;
            return E_NOTIMPL;
        }

    private:
        ~SubCommandList() { InterlockedDecrement(&g_objects); }

        LONG _references = 1;
        ULONG _next = 0;
    };

    IFACEMETHODIMP Command::EnumSubCommands(IEnumExplorerCommand** commands)
    {
        *commands = nullptr;
        if (_kind != Kind::Root)
        {
            return E_NOTIMPL;
        }

        auto list = new (std::nothrow) SubCommandList();
        if (list == nullptr)
        {
            return E_OUTOFMEMORY;
        }

        *commands = list;
        return S_OK;
    }

    class Factory final : public IClassFactory
    {
    public:
        IFACEMETHODIMP QueryInterface(REFIID riid, void** result) override
        {
            if (result == nullptr)
            {
                return E_POINTER;
            }

            if (riid == IID_IUnknown || riid == IID_IClassFactory)
            {
                *result = static_cast<IClassFactory*>(this);
                AddRef();
                return S_OK;
            }

            *result = nullptr;
            return E_NOINTERFACE;
        }

        // one static factory: its references do not keep the DLL (LockServer does)
        IFACEMETHODIMP_(ULONG) AddRef() override { return 2; }
        IFACEMETHODIMP_(ULONG) Release() override { return 1; }

        IFACEMETHODIMP CreateInstance(IUnknown* outer, REFIID riid, void** result) override
        {
            if (result == nullptr)
            {
                return E_POINTER;
            }

            *result = nullptr;
            if (outer != nullptr)
            {
                return CLASS_E_NOAGGREGATION;
            }

            auto command = new (std::nothrow) Command(Kind::Root);
            if (command == nullptr)
            {
                return E_OUTOFMEMORY;
            }

            const HRESULT hr = command->QueryInterface(riid, result);
            command->Release();
            return hr;
        }

        IFACEMETHODIMP LockServer(BOOL lock) override
        {
            if (lock)
            {
                InterlockedIncrement(&g_locks);
            }
            else
            {
                InterlockedDecrement(&g_locks);
            }

            return S_OK;
        }
    };

    Factory g_factory;
}

STDAPI DllGetClassObject(REFCLSID clsid, REFIID riid, void** result)
{
    if (result == nullptr)
    {
        return E_POINTER;
    }

    *result = nullptr;
    if (clsid != CLSID_MatDriveCommand)
    {
        return CLASS_E_CLASSNOTAVAILABLE;
    }

    return g_factory.QueryInterface(riid, result);
}

STDAPI DllCanUnloadNow()
{
    return g_objects == 0 && g_locks == 0 ? S_OK : S_FALSE;
}

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        DisableThreadLibraryCalls(module);
    }

    return TRUE;
}
