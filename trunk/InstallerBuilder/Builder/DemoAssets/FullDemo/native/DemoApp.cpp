#include "DemoCom.h"
#include <objbase.h>
#include <shellapi.h>
#include <string>

static int SelfTest()
{
    wchar_t path[32768]{};
    const auto size = GetModuleFileNameW(nullptr, path, ARRAYSIZE(path));
    if (!size || size >= ARRAYSIZE(path)) return 10;
    auto directory = std::wstring(path);
    directory.resize(directory.find_last_of(L"\\/") + 1);
    const auto dll = LoadLibraryExW((directory + L"DemoCom64.dll").c_str(), nullptr,
        LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
    if (!dll) return 11;
    using GetClassObject = HRESULT (__stdcall*)(REFCLSID, REFIID, void**);
    using CanUnload = HRESULT (__stdcall*)();
    // FARPROC must be converted to the signatures of these documented exports.
#pragma warning(suppress: 4191)
    const auto getFactory = reinterpret_cast<GetClassObject>(GetProcAddress(dll, "DllGetClassObject"));
#pragma warning(suppress: 4191)
    const auto canUnload = reinterpret_cast<CanUnload>(GetProcAddress(dll, "DllCanUnloadNow"));
    int result = 12;
    if (getFactory && canUnload && canUnload() == S_OK)
    {
        IClassFactory* factory = nullptr;
        if (SUCCEEDED(getFactory(DemoClassId, IID_IClassFactory, reinterpret_cast<void**>(&factory))))
        {
            IUnknown* object = nullptr;
            if (SUCCEEDED(factory->CreateInstance(nullptr, IID_IUnknown, reinterpret_cast<void**>(&object))))
            {
                result = canUnload() == S_FALSE ? 0 : 13;
                object->Release();
            }
            factory->Release();
            if (canUnload() != S_OK) result = 14;
        }
    }
    FreeLibrary(dll); return result;
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int)
{
    int count = 0;
    auto args = CommandLineToArgvW(GetCommandLineW(), &count);
    if (!args) return 1;
    const bool selfTest = count == 2 && !wcscmp(args[1], L"--self-test");
    const bool registrationTest = count == 2 && !wcscmp(args[1], L"--check-registration");
    const auto argument = count > 1 ? std::wstring(args[1]) : L"Файл не передан.";
    LocalFree(args);
    if (selfTest) return SelfTest(); // Loads our DLL directly; no registry writes or COM registration.
    if (registrationTest)
    {
        const auto initialized = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
        if (FAILED(initialized)) return 20;
        IUnknown* object = nullptr;
        const auto hr = CoCreateInstance(DemoClassId, nullptr, CLSCTX_INPROC_SERVER, IID_IUnknown, reinterpret_cast<void**>(&object));
        if (object) object->Release();
        CoUninitialize(); return SUCCEEDED(hr) ? 0 : 21;
    }
    const auto message = L"Демонстрационное приложение работает.\n\n"
        L"Это автономный EXE для Windows, без установки .NET.\n"
        L"Компоненты пакета: Program, Docs и Saves.\n\nОткрываемый файл:\n" + argument;
    MessageBoxW(nullptr, message.c_str(), L"InstallerBuilder Full Demo", MB_OK | MB_ICONINFORMATION);
    return 0;
}
