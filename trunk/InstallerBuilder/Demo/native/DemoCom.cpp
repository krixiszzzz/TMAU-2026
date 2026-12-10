#include "DemoCom.h"
#include <objbase.h>
#include <new>
#include <cwchar>

static HMODULE moduleHandle;
static LONG objectCount;
static LONG serverLocks;
static constexpr wchar_t ClassName[] = L"InstallerBuilder full demo COM component";

// An intentionally small COM object: IUnknown is sufficient to verify activation.
class DemoObject final : public IUnknown
{
    LONG references = 1;
public:
    DemoObject() { InterlockedIncrement(&objectCount); }
    ~DemoObject() { InterlockedDecrement(&objectCount); }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** result) override
    {
        if (!result) return E_POINTER;
        *result = nullptr;
        if (iid != IID_IUnknown) return E_NOINTERFACE;
        *result = static_cast<IUnknown*>(this); AddRef(); return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return static_cast<ULONG>(InterlockedIncrement(&references)); }
    ULONG STDMETHODCALLTYPE Release() override
    {
        const auto count = InterlockedDecrement(&references);
        if (!count) delete this;
        return static_cast<ULONG>(count);
    }
};

class DemoFactory final : public IClassFactory
{
    LONG references = 1;
public:
    DemoFactory() { InterlockedIncrement(&objectCount); }
    ~DemoFactory() { InterlockedDecrement(&objectCount); }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid, void** result) override
    {
        if (!result) return E_POINTER;
        *result = nullptr;
        if (iid != IID_IUnknown && iid != IID_IClassFactory) return E_NOINTERFACE;
        *result = static_cast<IClassFactory*>(this); AddRef(); return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return static_cast<ULONG>(InterlockedIncrement(&references)); }
    ULONG STDMETHODCALLTYPE Release() override
    {
        const auto count = InterlockedDecrement(&references);
        if (!count) delete this;
        return static_cast<ULONG>(count);
    }
    HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* outer, REFIID iid, void** result) override
    {
        if (!result) return E_POINTER;
        *result = nullptr;
        if (outer) return CLASS_E_NOAGGREGATION;
        auto object = new (std::nothrow) DemoObject;
        if (!object) return E_OUTOFMEMORY;
        const auto hr = object->QueryInterface(iid, result);
        object->Release(); return hr;
    }
    HRESULT STDMETHODCALLTYPE LockServer(BOOL lock) override
    {
        if (lock) InterlockedIncrement(&serverLocks); else InterlockedDecrement(&serverLocks);
        return S_OK;
    }
};

extern "C" HRESULT __stdcall DllGetClassObject(REFCLSID clsid, REFIID iid, void** result)
{
    if (!result) return E_POINTER;
    *result = nullptr;
    if (clsid != DemoClassId) return CLASS_E_CLASSNOTAVAILABLE;
    auto factory = new (std::nothrow) DemoFactory;
    if (!factory) return E_OUTOFMEMORY;
    const auto hr = factory->QueryInterface(iid, result);
    factory->Release(); return hr;
}

extern "C" HRESULT __stdcall DllCanUnloadNow()
{
    return !objectCount && !serverLocks ? S_OK : S_FALSE;
}

static bool Matches(HKEY key, const wchar_t* name, const wchar_t* expected)
{
    wchar_t value[32768]{};
    DWORD size = sizeof(value), type = 0;
    const auto status = RegQueryValueExW(key, name, nullptr, &type, reinterpret_cast<BYTE*>(value), &size);
    return status == ERROR_SUCCESS && type == REG_SZ && size >= sizeof(wchar_t) &&
        size <= sizeof(value) && value[size / sizeof(wchar_t) - 1] == L'\0' && !_wcsicmp(value, expected);
}

static HRESULT ModulePath(wchar_t (&path)[32768])
{
    const auto size = GetModuleFileNameW(moduleHandle, path, ARRAYSIZE(path));
    if (!size) return HRESULT_FROM_WIN32(GetLastError());
    return size < ARRAYSIZE(path) ? S_OK : HRESULT_FROM_WIN32(ERROR_INSUFFICIENT_BUFFER);
}

extern "C" HRESULT __stdcall DllRegisterServer()
{
    wchar_t path[32768]{};
    auto hr = ModulePath(path); if (FAILED(hr)) return hr;
    HKEY key = nullptr;
    auto status = RegCreateKeyExW(HKEY_LOCAL_MACHINE, DemoClassKey, 0, nullptr, 0, KEY_READ | KEY_WRITE, nullptr, &key, nullptr);
    if (status != ERROR_SUCCESS) return HRESULT_FROM_WIN32(status);
    HKEY server = nullptr;
    // Never replace another module at this demonstration CLSID.
    status = RegOpenKeyExW(key, L"InprocServer32", 0, KEY_READ, &server);
    if (status == ERROR_SUCCESS)
    {
        const bool ours = Matches(server, nullptr, path);
        RegCloseKey(server); server = nullptr;
        if (!ours) { RegCloseKey(key); return HRESULT_FROM_WIN32(ERROR_ALREADY_EXISTS); }
    }
    else if (status != ERROR_FILE_NOT_FOUND) { RegCloseKey(key); return HRESULT_FROM_WIN32(status); }
    status = RegSetValueExW(key, nullptr, 0, REG_SZ, reinterpret_cast<const BYTE*>(ClassName), sizeof(ClassName));
    if (status == ERROR_SUCCESS)
        status = RegCreateKeyExW(key, L"InprocServer32", 0, nullptr, 0, KEY_READ | KEY_WRITE, nullptr, &server, nullptr);
    if (status == ERROR_SUCCESS)
        status = RegSetValueExW(server, nullptr, 0, REG_SZ, reinterpret_cast<const BYTE*>(path), static_cast<DWORD>((wcslen(path) + 1) * sizeof(wchar_t)));
    if (status == ERROR_SUCCESS)
        status = RegSetValueExW(server, L"ThreadingModel", 0, REG_SZ, reinterpret_cast<const BYTE*>(L"Both"), sizeof(L"Both"));
    if (server) RegCloseKey(server);
    RegCloseKey(key); return HRESULT_FROM_WIN32(status);
}

static LSTATUS DeleteIfEmpty(HKEY parent, const wchar_t* name)
{
    HKEY key = nullptr;
    auto status = RegOpenKeyExW(parent, name, 0, KEY_READ, &key);
    if (status == ERROR_FILE_NOT_FOUND) return ERROR_SUCCESS;
    if (status != ERROR_SUCCESS) return status;
    DWORD children = 0, values = 0;
    status = RegQueryInfoKeyW(key, nullptr, nullptr, nullptr, &children, nullptr, nullptr, &values, nullptr, nullptr, nullptr, nullptr);
    RegCloseKey(key);
    if (status != ERROR_SUCCESS) return status;
    return !children && !values ? RegDeleteKeyW(parent, name) : ERROR_DIR_NOT_EMPTY;
}

extern "C" HRESULT __stdcall DllUnregisterServer()
{
    wchar_t path[32768]{};
    auto hr = ModulePath(path); if (FAILED(hr)) return hr;
    HKEY key = nullptr;
    auto status = RegOpenKeyExW(HKEY_LOCAL_MACHINE, DemoClassKey, 0, KEY_READ | KEY_WRITE, &key);
    if (status == ERROR_FILE_NOT_FOUND) return S_OK;
    if (status != ERROR_SUCCESS) return HRESULT_FROM_WIN32(status);
    HKEY server = nullptr;
    status = RegOpenKeyExW(key, L"InprocServer32", 0, KEY_READ | KEY_WRITE, &server);
    if (status == ERROR_SUCCESS)
    {
        if (!Matches(server, nullptr, path) || !Matches(server, L"ThreadingModel", L"Both"))
        { RegCloseKey(server); RegCloseKey(key); return HRESULT_FROM_WIN32(ERROR_ALREADY_EXISTS); }
        status = RegDeleteValueW(server, nullptr);
        if (status == ERROR_SUCCESS) status = RegDeleteValueW(server, L"ThreadingModel");
        RegCloseKey(server);
    }
    else if (status == ERROR_FILE_NOT_FOUND) status = ERROR_SUCCESS;
    if (status == ERROR_SUCCESS) status = DeleteIfEmpty(key, L"InprocServer32");
    if (status == ERROR_SUCCESS && Matches(key, nullptr, ClassName)) status = RegDeleteValueW(key, nullptr);
    RegCloseKey(key);
    if (status == ERROR_SUCCESS) status = DeleteIfEmpty(HKEY_LOCAL_MACHINE, DemoClassKey);
    return HRESULT_FROM_WIN32(status);
}

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH) moduleHandle = instance;
    return TRUE;
}
