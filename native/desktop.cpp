// .NET Framework hosting for the WPF UI and the compatibility codecs.
// Only the managed entry point uses the CLR. Its assembly is an RCDATA
// resource of this executable and is never copied to a temporary file.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <oleauto.h>
#include <mscoree.h>
#include <zstd.h>
#include <cstdio>
#include <memory>
#include <utility>

namespace {
// The public System._AppDomain interface in mscorlib.tlb is IUnknown-based.
// Describe the prefix up to Load(Byte[]). Only Load_3 is called. The returned
// System._Assembly is dual, so normal Automation works from there on.
struct Domain;
struct AppDomainPrefix {
    void* unknown[3];
    void* dispatch[4];
    void* object[4];
    void* lifetime[2];
    void* evidence;
    void* eventAccessors[14];
    void* defineDynamicAssembly[9];
    void* createInstance[6];
    void* loadByName[2];
    HRESULT(STDMETHODCALLTYPE* loadBytes)(Domain*, SAFEARRAY*, IDispatch**);
};
struct Domain {
    const AppDomainPrefix* api;
};
constexpr IID iidDomain = {0x05f696dc, 0x2b29, 0x3663, {0xad, 0x8b, 0xc4, 0x38, 0x9c, 0xf2, 0xa7, 0x13}};

void check(HRESULT hr) {
    if (FAILED(hr)) throw hr;
}
template <class T> struct Ptr {
    T* value = nullptr;
    T* operator->() { return value; }
    ~Ptr() {
        if (value) value->Release();
    }
};
struct Value : VARIANT {
    Value() { VariantInit(this); }
    Value(const Value&) = delete;
    Value(Value&& v) noexcept : VARIANT(v) { VariantInit(&v); }
    ~Value() { VariantClear(this); }
    IDispatch* object() {
        if (vt != VT_DISPATCH || !pdispVal) throw E_NOINTERFACE;
        return pdispVal;
    }
};

Value invoke(IDispatch* object, const wchar_t* name, Value* arg = nullptr) {
    DISPID id;
    auto method = const_cast<wchar_t*>(name);
    check(object->GetIDsOfNames(IID_NULL, &method, 1, LOCALE_INVARIANT, &id));
    DISPPARAMS params = {arg, nullptr, arg ? 1u : 0u, 0};
    Value result;
    check(
        object->Invoke(id, IID_NULL, LOCALE_INVARIANT, DISPATCH_METHOD, &params, &result, nullptr, nullptr));
    return result;
}

// Only the small WPF assembly is needed at startup. Resolve other assemblies
// from individually compressed resources upon the first request from the CLR.
int unpack(LPCWSTR id, void* dest, int capacity) {
    auto res = FindResourceW(nullptr, id, MAKEINTRESOURCEW(10));
    if (!res) return 0;
    auto data = static_cast<const unsigned char*>(LockResource(LoadResource(nullptr, res)));
    DWORD len = SizeofResource(nullptr, res);
    if (!data || len < 4) return -1;
    DWORD size;
    memcpy(&size, data, 4);
    if (!size || size > 64 * 1024 * 1024) return -1;
    if (!dest) return (int)size;
    if (capacity != (int)size || ZSTD_decompress(dest, size, data + 4, len - 4) != size) return -1;
    return (int)size;
}

void load_wpf(Domain* domain, IDispatch** assembly) {
    auto id = MAKEINTRESOURCEW(102);
    int size = unpack(id, nullptr, 0);
    if (size <= 0) throw E_UNEXPECTED;
    Value bytes;
    bytes.vt = VT_ARRAY | VT_UI1;
    bytes.parray = SafeArrayCreateVector(VT_UI1, 0, size);
    if (!bytes.parray) throw E_OUTOFMEMORY;
    if (unpack(id, bytes.parray->pvData, size) != size) throw E_UNEXPECTED;
    check(domain->api->loadBytes(domain, bytes.parray, assembly));
}
} // namespace

extern "C" __declspec(dllexport) int __stdcall MoaResource(LPCWSTR name, void* data, int capacity) {
    if (!name || wcsncmp(name, L"CODEC_", 6)) return 0;
    return unpack(name, data, capacity);
}

int run_desktop(bool cli) {
    try {
        check(CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED));
        struct Apartment {
            ~Apartment() { CoUninitialize(); }
        } apartment;
        auto core = LoadLibraryExW(L"mscoree.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
        using Bind = HRESULT(WINAPI*)(LPCWSTR, LPCWSTR, DWORD, REFCLSID, REFIID, void**);
        auto bind = core ? reinterpret_cast<Bind>(GetProcAddress(core, "CorBindToRuntimeEx")) : nullptr;
        if (!bind) throw E_NOINTERFACE;
        const CLSID hostClass = {0xcb2f6723, 0xab3a, 0x11d2, {0x9c, 0x40, 0, 0xc0, 0x4f, 0xa3, 0xa, 0x3e}};
        Ptr<ICorRuntimeHost> host;
        check(bind(L"v4.0.30319", L"wks", 0, hostClass, __uuidof(ICorRuntimeHost), (void**)&host.value));
        check(host->Start());
        Ptr<IUnknown> current, app;
        check(host->GetDefaultDomain(&current.value));
        check(current->QueryInterface(iidDomain, (void**)&app.value));
        Ptr<IDispatch> assembly;
        load_wpf(reinterpret_cast<Domain*>(app.value), &assembly.value);
        Value name;
        name.vt = VT_BSTR;
        name.bstrVal = SysAllocString(L"MoaZip.HostedApp");
        if (!name.bstrVal) throw E_OUTOFMEMORY;
        auto entry = invoke(assembly.value, L"CreateInstance", &name);
        auto status = invoke(entry.object(), L"Run");
        return status.vt == VT_I4 ? status.lVal : 2;
    } catch (HRESULT hr) {
        if (cli)
            fprintf(stderr, "MoaZip .NET Framework startup failure: 0x%08lx\n", (unsigned long)hr);
        else {
            wchar_t message[200];
            swprintf(
                message, 200,
                L"모아집을 시작할 수 없습니다. .NET Framework 4.8 설치와 파일 상태를 확인하세요. (0x%08lX)",
                (unsigned long)hr);
            MessageBoxW(nullptr, message, L"모아집", MB_OK | MB_ICONERROR);
        }
        return 2;
    }
}
