#ifndef UNICODE
#define UNICODE
#endif
#define _UNICODE
#include <windows.h>
#include <shlobj.h>
#include <sddl.h>
#include <atomic>
#include <iostream>
#include <string>
#include <vector>

static std::atomic<bool> wrongThread=false;
class Browser final : public IShellBrowser {
    LONG refs=1; HWND window; DWORD owner=GetCurrentThreadId();
public:
    explicit Browser(HWND parent):window(parent){}
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid,void** out) override {
        if(!out)return E_POINTER;*out=nullptr;
        if(iid==IID_IUnknown||iid==IID_IShellBrowser||iid==IID_IOleWindow)*out=this;
        if(!*out)return E_NOINTERFACE;AddRef();return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override{return InterlockedIncrement(&refs);}
    ULONG STDMETHODCALLTYPE Release() override{if(GetCurrentThreadId()!=owner)wrongThread=true;auto n=InterlockedDecrement(&refs);if(!n)delete this;return n;}
    HRESULT STDMETHODCALLTYPE GetWindow(HWND* out) override{if(!out)return E_POINTER;*out=window;return S_OK;}
    HRESULT STDMETHODCALLTYPE ContextSensitiveHelp(BOOL) override{return E_NOTIMPL;}
    HRESULT STDMETHODCALLTYPE InsertMenusSB(HMENU,LPOLEMENUGROUPWIDTHS) override{return E_NOTIMPL;}
    HRESULT STDMETHODCALLTYPE SetMenuSB(HMENU,HOLEMENU,HWND) override{return S_OK;}
    HRESULT STDMETHODCALLTYPE RemoveMenusSB(HMENU) override{return S_OK;}
    HRESULT STDMETHODCALLTYPE SetStatusTextSB(LPCWSTR) override{return S_OK;}
    HRESULT STDMETHODCALLTYPE EnableModelessSB(BOOL) override{return S_OK;}
    HRESULT STDMETHODCALLTYPE TranslateAcceleratorSB(MSG*,WORD) override{return S_FALSE;}
    HRESULT STDMETHODCALLTYPE BrowseObject(PCUIDLIST_RELATIVE,UINT) override{return E_NOTIMPL;}
    HRESULT STDMETHODCALLTYPE GetViewStateStream(DWORD,IStream** out) override{if(out)*out=nullptr;return E_NOTIMPL;}
    HRESULT STDMETHODCALLTYPE GetControlWindow(UINT,HWND* out) override{if(out)*out=nullptr;return E_NOTIMPL;}
    HRESULT STDMETHODCALLTYPE SendControlMsg(UINT,UINT,WPARAM,LPARAM,LRESULT*) override{return E_NOTIMPL;}
    HRESULT STDMETHODCALLTYPE QueryActiveShellView(IShellView** out) override{if(out)*out=nullptr;return E_NOTIMPL;}
    HRESULT STDMETHODCALLTYPE OnViewWindowActive(IShellView*) override{return S_OK;}
    HRESULT STDMETHODCALLTYPE SetToolbarItems(LPTBBUTTONSB,UINT,UINT) override{return E_NOTIMPL;}
};
static std::wstring PipeName() {
    HANDLE token; if(!OpenProcessToken(GetCurrentProcess(),TOKEN_QUERY,&token))return L"";
    DWORD length=0;GetTokenInformation(token,TokenUser,nullptr,0,&length);std::vector<BYTE> data(length);
    BOOL ok=GetTokenInformation(token,TokenUser,data.data(),length,&length);CloseHandle(token);if(!ok)return L"";
    LPWSTR sid=nullptr;if(!ConvertSidToStringSidW(reinterpret_cast<TOKEN_USER*>(data.data())->User.Sid,&sid))return L"";
    std::wstring result=L"\\\\.\\pipe\\FilePoint.Recycle.";result+=sid;LocalFree(sid);return result;
}
struct Fixture { HANDLE pipe, started, reply; std::atomic<bool> valid=false; };
static DWORD WINAPI Serve(void* parameter) {
    auto test=static_cast<Fixture*>(parameter);
    if(!ConnectNamedPipe(test->pipe,nullptr) && GetLastError()!=ERROR_PIPE_CONNECTED)return 1;
    DWORD request[3]{}, count=0, received=0;
    while(received<sizeof(request)) {
        if(!ReadFile(test->pipe,reinterpret_cast<BYTE*>(request)+received,sizeof(request)-received,&count,nullptr)||!count) {
            SetEvent(test->started);return 2;
        }
        received+=count;
    }
    if(request[0]!=1 || request[1]!=1 || request[2]!=0) { SetEvent(test->started);return 2; }
    test->valid=true;SetEvent(test->started);
    WaitForSingleObject(test->reply,10000);
    DWORD response[]={1,0,1,1,0};
    WriteFile(test->pipe,response,sizeof(response),&count,nullptr);FlushFileBuffers(test->pipe);
    DisconnectNamedPipe(test->pipe);return 0;
}
static bool WaitWithMessages(HANDLE event,DWORD timeout) {
    ULONGLONG end=GetTickCount64()+timeout;
    do {
        MSG msg;while(PeekMessageW(&msg,nullptr,0,0,PM_REMOVE)){TranslateMessage(&msg);DispatchMessageW(&msg);}
        if(WaitForSingleObject(event,10)==WAIT_OBJECT_0)return true;
    } while(GetTickCount64()<end);
    return false;
}
int wmain(int argc,wchar_t** argv) {
    if(argc!=2){std::cerr<<"Pass the native Shell DLL path.\n";return 1;}
    auto require=[](bool value,const char* message){if(!value){std::cerr<<message<<"\n";ExitProcess(2);}};
    CoInitializeEx(nullptr,COINIT_APARTMENTTHREADED);
    Fixture test{};
    test.pipe=CreateNamedPipeW(PipeName().c_str(),PIPE_ACCESS_DUPLEX|FILE_FLAG_FIRST_PIPE_INSTANCE,
        PIPE_TYPE_BYTE|PIPE_READMODE_BYTE|PIPE_WAIT|PIPE_REJECT_REMOTE_CLIENTS,1,4096,4096,0,nullptr);
    require(test.pipe!=INVALID_HANDLE_VALUE,"Quit FilePoint before the isolated lifetime test.");
    test.started=CreateEventW(nullptr,TRUE,FALSE,nullptr);test.reply=CreateEventW(nullptr,TRUE,FALSE,nullptr);
    HANDLE server=CreateThread(nullptr,0,Serve,&test,0,nullptr);require(server!=nullptr,"Create fixture thread");
    HMODULE library=LoadLibraryW(argv[1]);require(library!=nullptr,"Load the Shell library");
    using GetFactory=HRESULT(WINAPI*)(REFCLSID,REFIID,void**);
    using CanUnload=HRESULT(WINAPI*)();
    auto getFactory=reinterpret_cast<GetFactory>(GetProcAddress(library,"DllGetClassObject"));
    auto canUnload=reinterpret_cast<CanUnload>(GetProcAddress(library,"DllCanUnloadNow"));
    require(getFactory&&canUnload,"Find COM exports");
    const CLSID clsid={0xd4eb4e87,0x11d0,0x4c0a,{0xb6,0xf5,0x7b,0x78,0x62,0x53,0xe9,0x02}};
    IClassFactory* factory=nullptr;require(SUCCEEDED(getFactory(clsid,IID_IClassFactory,reinterpret_cast<void**>(&factory))),"Create factory");
    IShellFolder* folder=nullptr;require(SUCCEEDED(factory->CreateInstance(nullptr,IID_IShellFolder,reinterpret_cast<void**>(&folder))),"Create folder");
    IShellView* view=nullptr;require(SUCCEEDED(folder->CreateViewObject(nullptr,IID_IShellView,reinterpret_cast<void**>(&view))),"Create view");
    HWND parent=CreateWindowExW(0,L"STATIC",L"FilePoint lifetime check",WS_OVERLAPPEDWINDOW,0,0,800,600,nullptr,nullptr,GetModuleHandleW(nullptr),nullptr);
    require(parent!=nullptr,"Create isolated hidden host");
    auto browser=new Browser(parent);FOLDERSETTINGS settings{FVM_DETAILS,FWF_AUTOARRANGE};RECT rect{0,0,800,600};HWND child=nullptr;
    require(SUCCEEDED(view->CreateViewWindow(nullptr,&settings,browser,&rect,&child)),"Create the actual child view");
    require(WaitWithMessages(test.started,5000)&&test.valid,"Hold a real view request pending");
    view->DestroyViewWindow();view->Release();folder->Release();factory->Release();browser->Release();DestroyWindow(parent);
    require(canUnload()==S_FALSE,"A pending worker must retain the view");
    std::wstring path=argv[1];auto slash=path.find_last_of(L"\\/");std::wstring name=path.substr(slash==std::wstring::npos?0:slash+1);
    FreeLibrary(library);
    require(GetModuleHandleW(name.c_str())!=nullptr,"The worker must retain the DLL after the host closes");
    SetEvent(test.reply);require(WaitWithMessages(server,5000),"Finish the pending pipe response");
    ULONGLONG end=GetTickCount64()+5000;
    while(GetModuleHandleW(name.c_str()) && GetTickCount64()<end)Sleep(10);
    require(GetModuleHandleW(name.c_str())==nullptr,"Unload the DLL only after the worker exits");
    require(!wrongThread,"Release the browser on its owning UI thread");
    CloseHandle(server);CloseHandle(test.pipe);CloseHandle(test.started);CloseHandle(test.reply);CoUninitialize();
    std::cout<<"Passed closing a real view during a pending request, UI-thread browser release and safe worker DLL lifetime.\n";return 0;
}
