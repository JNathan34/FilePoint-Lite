// Native Explorer namespace view. Server access and credentials live in FilePoint.
#define UNICODE
#define _UNICODE
#ifndef _WIN32_WINNT
#define _WIN32_WINNT 0x0A00
#endif
#include <windows.h>
#include <shlobj.h>
#include <commctrl.h>
#include <sddl.h>
#include <uxtheme.h>
#include <string>
#include <vector>
#include <memory>
#include <algorithm>
#include <stdexcept>

static const CLSID CLSID_FilePointRecycle = {0xd4eb4e87,0x11d0,0x4c0a,{0xb6,0xf5,0x7b,0x78,0x62,0x53,0xe9,0x02}};
static HINSTANCE module;
static LONG objects;
static constexpr UINT Complete = WM_APP + 73;
static constexpr int RefreshId=101, RestoreId=102, RestoreAllId=103, EmptyId=104, DeleteId=105;

struct Row { std::wstring id, name, location, deleted, type; };
struct Result { bool restore=false, remove=false; std::vector<Row> rows; std::wstring error; };

static void Transfer(HANDLE pipe, void* data, DWORD length, bool write) {
    auto bytes=static_cast<BYTE*>(data);
    while(length) {
        DWORD count=0;
        BOOL ok=write ? WriteFile(pipe,bytes,length,&count,nullptr) : ReadFile(pipe,bytes,length,&count,nullptr);
        if(!ok || !count) throw std::runtime_error("pipe");
        bytes+=count; length-=count;
    }
}
static DWORD ReadNumber(HANDLE pipe) { DWORD n; Transfer(pipe,&n,4,false); return n; }
static void WriteNumber(HANDLE pipe,DWORD n) { Transfer(pipe,&n,4,true); }
static std::wstring ReadText(HANDLE pipe) {
    DWORD n=ReadNumber(pipe); if(n>16384) throw std::runtime_error("length");
    std::wstring value(n,L'\0'); if(n) Transfer(pipe,value.data(),n*2,false); return value;
}
static void WriteText(HANDLE pipe,const std::wstring& text) {
    WriteNumber(pipe,static_cast<DWORD>(text.size()));
    if(!text.empty()) Transfer(pipe,const_cast<wchar_t*>(text.data()),static_cast<DWORD>(text.size()*2),true);
}
static std::wstring PipeName() {
    HANDLE token=nullptr;
    if(!OpenProcessToken(GetCurrentProcess(),TOKEN_QUERY,&token)) throw std::runtime_error("token");
    DWORD length=0; GetTokenInformation(token,TokenUser,nullptr,0,&length);
    std::vector<BYTE> bytes(length);
    BOOL ok=GetTokenInformation(token,TokenUser,bytes.data(),length,&length); CloseHandle(token);
    if(!ok) throw std::runtime_error("token");
    LPWSTR sid=nullptr;
    if(!ConvertSidToStringSidW(reinterpret_cast<TOKEN_USER*>(bytes.data())->User.Sid,&sid)) throw std::runtime_error("sid");
    std::wstring name=L"\\\\.\\pipe\\FilePoint.Recycle."; name+=sid; LocalFree(sid); return name;
}
static std::unique_ptr<Result> Request(DWORD operation,const std::vector<std::wstring>& ids) {
    auto result=std::make_unique<Result>();
    HANDLE pipe=INVALID_HANDLE_VALUE;
    try {
        auto name=PipeName();
        WaitNamedPipeW(name.c_str(),5000);
        pipe=CreateFileW(name.c_str(),GENERIC_READ|GENERIC_WRITE,0,nullptr,OPEN_EXISTING,0,nullptr);
        if(pipe==INVALID_HANDLE_VALUE) throw std::runtime_error("connect");
        WriteNumber(pipe,1); WriteNumber(pipe,operation); WriteNumber(pipe,static_cast<DWORD>(ids.size()));
        for(const auto& id:ids) WriteText(pipe,id);
        if(ReadNumber(pipe)!=1) throw std::runtime_error("version");
        if(ReadNumber(pipe)!=0) result->error=ReadText(pipe);
        else {
            result->restore=ReadNumber(pipe)!=0; result->remove=ReadNumber(pipe)!=0;
            DWORD count=ReadNumber(pipe); if(count>10000) throw std::runtime_error("count");
            for(DWORD i=0;i<count;i++) {
                Row row; row.id=ReadText(pipe); row.name=ReadText(pipe); row.location=ReadText(pipe);
                row.deleted=ReadText(pipe); row.type=ReadText(pipe); result->rows.push_back(std::move(row));
            }
        }
    } catch(...) { result->error=L"FilePoint is not available. Connect FilePoint Lite, then select Refresh."; }
    if(pipe!=INVALID_HANDLE_VALUE) CloseHandle(pipe);
    return result;
}

class View final : public IShellView {
    LONG refs=1;
    HWND window=nullptr, list=nullptr, status=nullptr, toolbar=nullptr;
    HIMAGELIST commandImages=nullptr;
    IShellBrowser* browser=nullptr;
    FOLDERSETTINGS settings{FVM_DETAILS,FWF_AUTOARRANGE};
    std::vector<Row> rows;
    bool busy=false, canRestore=false, canDelete=false, dark=false, descending=false;
    int sortColumn=0;
    HFONT font=nullptr;
    HBRUSH background=nullptr;
    CRITICAL_SECTION gate;
    std::unique_ptr<Result> pending;
    struct Job { View* view; HWND target; HMODULE hold=nullptr; DWORD operation; std::vector<std::wstring> ids; };

    static LRESULT CALLBACK ListSubclass(HWND hwnd,UINT message,WPARAM w,LPARAM l,UINT_PTR,DWORD_PTR data) {
        auto self=reinterpret_cast<View*>(data);
        if(message==WM_NOTIFY && self->dark) {
            auto draw=reinterpret_cast<NMCUSTOMDRAW*>(l);
            if(draw->hdr.hwndFrom==ListView_GetHeader(hwnd) && draw->hdr.code==NM_CUSTOMDRAW) {
                if(draw->dwDrawStage==CDDS_PREPAINT)return CDRF_NOTIFYITEMDRAW;
                if(draw->dwDrawStage==CDDS_ITEMPREPAINT) {
                    int saved=SaveDC(draw->hdc);
                    SetDCBrushColor(draw->hdc,RGB(38,38,38));
                    FillRect(draw->hdc,&draw->rc,static_cast<HBRUSH>(GetStockObject(DC_BRUSH)));
                    wchar_t text[256]{}; HDITEMW item{};item.mask=HDI_TEXT;item.pszText=text;item.cchTextMax=256;
                    Header_GetItem(draw->hdr.hwndFrom,static_cast<int>(draw->dwItemSpec),&item);
                    RECT rect=draw->rc;rect.left+=8;rect.right-=6;
                    SetTextColor(draw->hdc,RGB(235,235,235));SetBkMode(draw->hdc,TRANSPARENT);
                    SelectObject(draw->hdc,self->font);
                    DrawTextW(draw->hdc,text,-1,&rect,DT_LEFT|DT_SINGLELINE|DT_VCENTER|DT_END_ELLIPSIS|DT_NOPREFIX);
                    RestoreDC(draw->hdc,saved);return CDRF_SKIPDEFAULT;
                }
            }
        }
        if(message==WM_NCDESTROY)RemoveWindowSubclass(hwnd,ListSubclass,1);
        return DefSubclassProc(hwnd,message,w,l);
    }

    static DWORD WINAPI Work(void* parameter) {
        std::unique_ptr<Job> job(static_cast<Job*>(parameter));
        auto result=Request(job->operation,job->ids);
        EnterCriticalSection(&job->view->gate); job->view->pending=std::move(result); LeaveCriticalSection(&job->view->gate);
        if(reinterpret_cast<View*>(GetWindowLongPtrW(job->target,GWLP_USERDATA))==job->view)
            PostMessageW(job->target,Complete,0,0);
        auto view=job->view; HMODULE hold=job->hold; job.reset(); view->Release();
        // The last view reference can disappear on this worker. Keep the DLL
        // mapped until the thread has actually stopped executing its code.
        FreeLibraryAndExitThread(hold,0);
    }
    void Load(DWORD operation=1,std::vector<std::wstring> ids={}) {
        if(busy) return;
        busy=true; EnableButtons(); SetWindowTextW(status,operation==1 ? L"Loading deleted items..." : operation==2 ? L"Restoring items..." : L"Emptying selected items...");
        auto job=std::make_unique<Job>(); job->view=this; job->target=window; job->operation=operation; job->ids=std::move(ids);
        if(!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS,reinterpret_cast<LPCWSTR>(&Work),&job->hold)) {
            busy=false; EnableButtons(); SetWindowTextW(status,L"Could not start the request. Select Refresh to try again.");return;
        }
        AddRef(); HANDLE thread=CreateThread(nullptr,0,Work,job.get(),0,nullptr);
        if(thread) { job.release(); CloseHandle(thread); }
        else { FreeLibrary(job->hold); Release(); busy=false; EnableButtons(); SetWindowTextW(status,L"Could not start the request. Select Refresh to try again."); }
    }
    std::vector<std::wstring> Selection(bool all=false) {
        std::vector<std::wstring> ids;
        for(int i=0;i<static_cast<int>(rows.size());i++)
            if(all || (ListView_GetItemState(list,i,LVIS_SELECTED)&LVIS_SELECTED)) ids.push_back(rows[i].id);
        return ids;
    }
    void EnableButtons() {
        if(!list) return;
        bool selected=ListView_GetSelectedCount(list)>0;
        SendMessageW(toolbar,TB_ENABLEBUTTON,RefreshId,MAKELONG(!busy,0));
        SendMessageW(toolbar,TB_ENABLEBUTTON,RestoreId,MAKELONG(!busy&&canRestore&&selected,0));
        SendMessageW(toolbar,TB_ENABLEBUTTON,RestoreAllId,MAKELONG(!busy&&canRestore&&!rows.empty(),0));
        SendMessageW(toolbar,TB_ENABLEBUTTON,EmptyId,MAKELONG(!busy&&canDelete&&!rows.empty(),0));
        SendMessageW(toolbar,TB_ENABLEBUTTON,DeleteId,MAKELONG(!busy&&canDelete&&selected,0));
        SendMessageW(toolbar,TB_HIDEBUTTON,RestoreId,MAKELONG(!selected,0));
        SendMessageW(toolbar,TB_HIDEBUTTON,DeleteId,MAKELONG(!selected,0));
    }
    void Command(int command) {
        if(busy) return;
        if(command==RefreshId) { Load(); return; }
        bool remove=command==EmptyId || command==DeleteId;
        if(remove ? !canDelete : !canRestore) return;
        auto ids=Selection(command==EmptyId || command==RestoreAllId);
        if(ids.empty()) return;
        if(remove) {
            auto text=command==EmptyId ? L"Permanently delete all items currently shown in the FilePoint Recycle Bin?\n\nThis cannot be undone." :
                L"Permanently delete the selected items from the FilePoint server?\n\nThis cannot be undone.";
            if(MessageBoxW(window,text,L"FilePoint Recycle Bin",MB_YESNO|MB_ICONWARNING|MB_DEFBUTTON2)!=IDYES) return;
        }
        Load(remove ? 3 : 2,std::move(ids));
    }
    void Fill() {
        auto field=[&](const Row& row)->const std::wstring& {
            if(sortColumn==1) return row.location;
            if(sortColumn==2) return row.deleted;
            if(sortColumn==3) return row.type;
            return row.name;
        };
        std::stable_sort(rows.begin(),rows.end(),[&](const Row& a,const Row& b) {
            int order=CompareStringOrdinal(field(a).c_str(),-1,field(b).c_str(),-1,TRUE)-CSTR_EQUAL;
            return descending ? order>0 : order<0;
        });
        SendMessageW(list,WM_SETREDRAW,FALSE,0); ListView_DeleteAllItems(list);
        for(int i=0;i<static_cast<int>(rows.size());i++) {
            auto& row=rows[i]; LVITEMW item{}; item.mask=LVIF_TEXT|LVIF_IMAGE; item.iItem=i; item.pszText=row.name.data();
            SHFILEINFOW info{};
            SHGetFileInfoW(row.name.c_str(),row.type==L"File folder"?FILE_ATTRIBUTE_DIRECTORY:FILE_ATTRIBUTE_NORMAL,
                &info,sizeof(info),SHGFI_SYSICONINDEX|SHGFI_SMALLICON|SHGFI_USEFILEATTRIBUTES); item.iImage=info.iIcon;
            ListView_InsertItem(list,&item); ListView_SetItemText(list,i,1,row.location.data());
            ListView_SetItemText(list,i,2,row.deleted.data()); ListView_SetItemText(list,i,3,row.type.data());
        }
        SendMessageW(list,WM_SETREDRAW,TRUE,0); InvalidateRect(list,nullptr,TRUE); EnableButtons();
    }
    void CompleteRequest() {
        EnterCriticalSection(&gate); auto result=std::move(pending); LeaveCriticalSection(&gate);
        busy=false;
        if(result && result->error.empty()) {
            canRestore=result->restore; canDelete=result->remove; rows=std::move(result->rows); Fill();
            std::wstring text=rows.empty()?L"The Recycle Bin is empty.":std::to_wstring(rows.size())+L" deleted items";
            SetWindowTextW(status,text.c_str());
            ShowWindow(status,SW_HIDE);
            if(browser)browser->SetStatusTextSB(text.c_str());
        } else {
            ShowWindow(status,SW_SHOW);
            SetWindowTextW(status,result?result->error.c_str():L"Select Refresh to try again.");
            // Preserve the last displayed list on a network failure. Stale actions
            // are validated against the current server bin by the bridge.
        }
        EnableButtons();
        RECT rect{}; GetClientRect(window,&rect); Layout(rect.right,rect.bottom);
    }
    void Layout(int width,int height) {
        auto scale=[&](int value){return MulDiv(value,GetDpiForWindow(window),96);};
        MoveWindow(toolbar,0,0,width,scale(40),TRUE);
        SendMessageW(toolbar,TB_AUTOSIZE,0,0);
        RECT bar{}; GetWindowRect(toolbar,&bar);
        int top=bar.bottom-bar.top;
        int footer=IsWindowVisible(status)?scale(34):0;
        MoveWindow(list,0,top,width,std::max(0,height-top-footer),TRUE);
        MoveWindow(status,scale(14),std::max(top,height-scale(28)),std::max(0,width-scale(28)),scale(24),TRUE);
    }
    void CreateControls() {
        HIGHCONTRASTW contrast{sizeof(contrast)}; SystemParametersInfoW(SPI_GETHIGHCONTRAST,sizeof(contrast),&contrast,0);
        DWORD light=1,size=sizeof(light);
        RegGetValueW(HKEY_CURRENT_USER,L"Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize",L"AppsUseLightTheme",RRF_RT_REG_DWORD,nullptr,&light,&size);
        dark=light==0 && !(contrast.dwFlags&HCF_HIGHCONTRASTON);
        COLORREF bg=dark?RGB(25,25,25):GetSysColor(COLOR_WINDOW), fg=dark?RGB(240,240,240):GetSysColor(COLOR_WINDOWTEXT);
        background=CreateSolidBrush(bg);
        NONCLIENTMETRICSW metrics{sizeof(metrics)}; SystemParametersInfoForDpi(SPI_GETNONCLIENTMETRICS,sizeof(metrics),&metrics,0,GetDpiForWindow(window));
        font=CreateFontIndirectW(&metrics.lfMessageFont);
        toolbar=CreateWindowExW(0,TOOLBARCLASSNAMEW,nullptr,WS_CHILD|WS_VISIBLE|WS_TABSTOP|TBSTYLE_FLAT|TBSTYLE_LIST|TBSTYLE_WRAPABLE|CCS_NORESIZE|CCS_NOPARENTALIGN|CCS_NODIVIDER,0,0,0,0,window,nullptr,module,nullptr);
        SendMessageW(toolbar,TB_BUTTONSTRUCTSIZE,sizeof(TBBUTTON),0);
        SendMessageW(toolbar,TB_SETEXTENDEDSTYLE,0,TBSTYLE_EX_MIXEDBUTTONS|TBSTYLE_EX_DOUBLEBUFFER);
        SendMessageW(toolbar,WM_SETFONT,reinterpret_cast<WPARAM>(font),TRUE);
        SetWindowTheme(toolbar,dark?L"DarkMode_Explorer":L"Explorer",nullptr);
        int iconSize=MulDiv(20,GetDpiForWindow(window),96);
        commandImages=ImageList_Create(iconSize,iconSize,ILC_COLOR32,5,0);
        const wchar_t* names[]={L"Empty Recycle Bin",L"Restore all items",L"Restore selected items",L"Delete permanently",L"Refresh"};
        const int ids[]={EmptyId,RestoreAllId,RestoreId,DeleteId,RefreshId};
        const SHSTOCKICONID stock[]={SIID_DELETE,SIID_FOLDERBACK,SIID_FOLDERBACK,SIID_DELETE,SIID_FOLDER};
        for(int i=0;i<5;i++) {
            SHSTOCKICONINFO icon{sizeof(icon)};
            int image=I_IMAGENONE;
            if(i!=4 && SUCCEEDED(SHGetStockIconInfo(stock[i],SHGSI_ICON|SHGSI_SMALLICON,&icon))) {
                image=ImageList_AddIcon(commandImages,icon.hIcon); DestroyIcon(icon.hIcon);
            }
            TBBUTTON button{}; button.iBitmap=image; button.idCommand=ids[i]; button.fsState=TBSTATE_ENABLED;
            button.fsStyle=BTNS_BUTTON|BTNS_AUTOSIZE|BTNS_SHOWTEXT; button.iString=reinterpret_cast<INT_PTR>(names[i]);
            SendMessageW(toolbar,TB_ADDBUTTONSW,1,reinterpret_cast<LPARAM>(&button));
        }
        SendMessageW(toolbar,TB_SETIMAGELIST,0,reinterpret_cast<LPARAM>(commandImages));
        SendMessageW(toolbar,TB_SETPADDING,0,MAKELPARAM(MulDiv(20,GetDpiForWindow(window),96),MulDiv(16,GetDpiForWindow(window),96)));
        list=CreateWindowExW(0,WC_LISTVIEWW,L"Deleted items",WS_CHILD|WS_VISIBLE|WS_TABSTOP|LVS_REPORT|LVS_SHOWSELALWAYS,0,0,0,0,window,nullptr,module,nullptr);
        SendMessageW(list,WM_SETFONT,reinterpret_cast<WPARAM>(font),TRUE);
        ListView_SetExtendedListViewStyle(list,LVS_EX_FULLROWSELECT|LVS_EX_DOUBLEBUFFER|LVS_EX_LABELTIP);
        SetWindowTheme(list,dark?L"DarkMode_Explorer":L"Explorer",nullptr);
        SetWindowSubclass(list,ListSubclass,1,reinterpret_cast<DWORD_PTR>(this));
        ListView_SetBkColor(list,bg); ListView_SetTextBkColor(list,bg); ListView_SetTextColor(list,fg);
        SHFILEINFOW info{}; auto images=reinterpret_cast<HIMAGELIST>(SHGetFileInfoW(L"folder",FILE_ATTRIBUTE_DIRECTORY,&info,sizeof(info),SHGFI_SYSICONINDEX|SHGFI_SMALLICON|SHGFI_USEFILEATTRIBUTES));
        ListView_SetImageList(list,images,LVSIL_SMALL);
        const wchar_t* columns[]={L"Name",L"Original Location",L"Date Deleted",L"Item type"};
        const int widths[]={240,360,180,140};
        for(int i=0;i<4;i++) { LVCOLUMNW column{}; column.mask=LVCF_TEXT|LVCF_WIDTH; column.pszText=const_cast<LPWSTR>(columns[i]); column.cx=MulDiv(widths[i],GetDpiForWindow(window),96); ListView_InsertColumn(list,i,&column); }
        status=CreateWindowExW(0,L"STATIC",L"Loading deleted items...",WS_CHILD|WS_VISIBLE,0,0,0,0,window,nullptr,module,nullptr);
        SendMessageW(status,WM_SETFONT,reinterpret_cast<WPARAM>(font),TRUE);
        EnableButtons(); RECT rect; GetClientRect(window,&rect); Layout(rect.right,rect.bottom); Load();
    }
    static LRESULT CALLBACK WindowProc(HWND hwnd,UINT message,WPARAM w,LPARAM l) {
        auto self=reinterpret_cast<View*>(GetWindowLongPtrW(hwnd,GWLP_USERDATA));
        if(message==WM_NCCREATE) {
            self=static_cast<View*>(reinterpret_cast<CREATESTRUCTW*>(l)->lpCreateParams);
            self->window=hwnd; SetWindowLongPtrW(hwnd,GWLP_USERDATA,reinterpret_cast<LONG_PTR>(self));
        }
        if(!self) return DefWindowProcW(hwnd,message,w,l);
        switch(message) {
            case WM_CREATE: self->CreateControls(); return 0;
            case WM_SIZE: self->Layout(LOWORD(l),HIWORD(l)); return 0;
            case WM_SETFOCUS: SetFocus(self->list); if(self->browser) self->browser->OnViewWindowActive(self); return 0;
            case WM_COMMAND: self->Command(LOWORD(w)); return 0;
            case Complete: self->CompleteRequest(); return 0;
            case WM_DRAWITEM: {
                auto draw=reinterpret_cast<DRAWITEMSTRUCT*>(l);
                if(!self->dark || draw->CtlType!=ODT_BUTTON)break;
                bool disabled=(draw->itemState&ODS_DISABLED)!=0, pressed=(draw->itemState&ODS_SELECTED)!=0;
                HBRUSH brush=CreateSolidBrush(pressed?RGB(64,64,64):RGB(42,42,42));
                HPEN pen=CreatePen(PS_SOLID,1,RGB(75,75,75));
                int saved=SaveDC(draw->hDC);SelectObject(draw->hDC,brush);SelectObject(draw->hDC,pen);
                RoundRect(draw->hDC,draw->rcItem.left,draw->rcItem.top,draw->rcItem.right,draw->rcItem.bottom,6,6);
                wchar_t text[128]{};GetWindowTextW(draw->hwndItem,text,128);
                SetBkMode(draw->hDC,TRANSPARENT);SetTextColor(draw->hDC,disabled?RGB(125,125,125):RGB(240,240,240));SelectObject(draw->hDC,self->font);
                DrawTextW(draw->hDC,text,-1,&draw->rcItem,DT_CENTER|DT_SINGLELINE|DT_VCENTER|DT_NOPREFIX);
                if(draw->itemState&ODS_FOCUS){RECT focus=draw->rcItem;InflateRect(&focus,-4,-4);DrawFocusRect(draw->hDC,&focus);}
                RestoreDC(draw->hDC,saved);DeleteObject(brush);DeleteObject(pen);return TRUE;
            }
            case WM_NOTIFY: {
                auto notification=reinterpret_cast<NMHDR*>(l);
                if(notification->hwndFrom==self->list) {
                    if(notification->code==LVN_ITEMCHANGED) self->EnableButtons();
                    if(notification->code==LVN_COLUMNCLICK) {
                        int column=reinterpret_cast<NMLISTVIEW*>(l)->iSubItem;
                        self->descending=column==self->sortColumn?!self->descending:false; self->sortColumn=column; self->Fill();
                    }
                    if(notification->code==NM_DBLCLK) {
                        int selected=ListView_GetNextItem(self->list,-1,LVNI_SELECTED);
                        if(selected>=0 && selected<static_cast<int>(self->rows.size())) {
                            const auto& row=self->rows[selected];
                            auto detail=row.name+L"\n\nOriginal location: "+row.location+L"\nDate deleted: "+row.deleted;
                            MessageBoxW(hwnd,detail.c_str(),L"Deleted item",MB_OK|MB_ICONINFORMATION);
                        }
                    }
                }
                return 0;
            }
            case WM_CONTEXTMENU: {
                HMENU menu=CreatePopupMenu();
                AppendMenuW(menu,MF_STRING|(!self->busy&&self->canRestore&&ListView_GetSelectedCount(self->list)?0:MF_GRAYED),RestoreId,L"Restore");
                AppendMenuW(menu,MF_STRING|(!self->busy&&self->canDelete&&ListView_GetSelectedCount(self->list)?0:MF_GRAYED),DeleteId,L"Delete permanently");
                POINT point{static_cast<short>(LOWORD(l)),static_cast<short>(HIWORD(l))}; if(l==-1) { GetCursorPos(&point); }
                int command=TrackPopupMenu(menu,TPM_RETURNCMD|TPM_RIGHTBUTTON,point.x,point.y,0,hwnd,nullptr); DestroyMenu(menu);
                if(command) self->Command(command); return 0;
            }
            case WM_CTLCOLORSTATIC: {
                auto dc=reinterpret_cast<HDC>(w); SetTextColor(dc,self->dark?RGB(220,220,220):GetSysColor(COLOR_WINDOWTEXT));
                SetBkMode(dc,TRANSPARENT); return reinterpret_cast<LRESULT>(self->background);
            }
            case WM_ERASEBKGND: { RECT rect; GetClientRect(hwnd,&rect); FillRect(reinterpret_cast<HDC>(w),&rect,self->background); return 1; }
            case WM_NCDESTROY: SetWindowLongPtrW(hwnd,GWLP_USERDATA,0); self->window=nullptr; return DefWindowProcW(hwnd,message,w,l);
        }
        return DefWindowProcW(hwnd,message,w,l);
    }
public:
    View() { InterlockedIncrement(&objects); InitializeCriticalSection(&gate); }
    ~View() { if(browser) browser->Release(); if(commandImages) ImageList_Destroy(commandImages); if(font) DeleteObject(font); if(background) DeleteObject(background); DeleteCriticalSection(&gate); InterlockedDecrement(&objects); }
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid,void** out) override {
        if(!out) return E_POINTER; *out=nullptr;
        if(iid==IID_IUnknown||iid==IID_IShellView||iid==IID_IOleWindow) *out=static_cast<IShellView*>(this);
        if(!*out) return E_NOINTERFACE; AddRef(); return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override { return InterlockedIncrement(&refs); }
    ULONG STDMETHODCALLTYPE Release() override { auto n=InterlockedDecrement(&refs); if(!n) delete this; return n; }
    HRESULT STDMETHODCALLTYPE GetWindow(HWND* hwnd) override { if(!hwnd)return E_POINTER; *hwnd=window; return S_OK; }
    HRESULT STDMETHODCALLTYPE ContextSensitiveHelp(BOOL) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE TranslateAccelerator(MSG* msg) override {
        if(msg->message==WM_KEYDOWN) {
            if(msg->wParam==VK_F5) { Command(RefreshId); return S_OK; }
            if(msg->wParam==VK_DELETE) { Command(DeleteId); return S_OK; }
            if(msg->wParam=='A' && (GetKeyState(VK_CONTROL)&0x8000)) { ListView_SetItemState(list,-1,LVIS_SELECTED,LVIS_SELECTED); return S_OK; }
        }
        return S_FALSE;
    }
    HRESULT STDMETHODCALLTYPE EnableModeless(BOOL) override { return S_OK; }
    HRESULT STDMETHODCALLTYPE UIActivate(UINT state) override { if(state==SVUIA_ACTIVATE_FOCUS) SetFocus(list); return S_OK; }
    HRESULT STDMETHODCALLTYPE Refresh() override { Load(); return S_OK; }
    HRESULT STDMETHODCALLTYPE CreateViewWindow(IShellView*,LPCFOLDERSETTINGS fs,IShellBrowser* host,RECT* rect,HWND* hwnd) override {
        if(!host||!rect||!hwnd)return E_POINTER;
        browser=host; browser->AddRef(); if(fs) settings=*fs;
        INITCOMMONCONTROLSEX controls{sizeof(controls),ICC_LISTVIEW_CLASSES|ICC_BAR_CLASSES}; InitCommonControlsEx(&controls);
        WNDCLASSW wc{}; wc.lpfnWndProc=WindowProc; wc.hInstance=module; wc.hCursor=LoadCursorW(nullptr,IDC_ARROW); wc.lpszClassName=L"FilePoint.RecycleView";
        RegisterClassW(&wc); HWND parent; host->GetWindow(&parent);
        *hwnd=CreateWindowExW(WS_EX_CONTROLPARENT,wc.lpszClassName,L"FilePoint Recycle Bin",WS_CHILD|WS_VISIBLE|WS_CLIPCHILDREN,
            rect->left,rect->top,rect->right-rect->left,rect->bottom-rect->top,parent,nullptr,module,this);
        return *hwnd ? S_OK : HRESULT_FROM_WIN32(GetLastError());
    }
    HRESULT STDMETHODCALLTYPE DestroyViewWindow() override {
        if(window)DestroyWindow(window);
        // Release the apartment-bound browser on the UI thread, even if a
        // pending worker keeps this view alive after navigation.
        if(browser){browser->Release();browser=nullptr;}
        return S_OK;
    }
    HRESULT STDMETHODCALLTYPE GetCurrentInfo(LPFOLDERSETTINGS fs) override { if(!fs)return E_POINTER; *fs=settings; fs->ViewMode=FVM_DETAILS; return S_OK; }
    HRESULT STDMETHODCALLTYPE AddPropertySheetPages(DWORD,LPFNSVADDPROPSHEETPAGE,LPARAM) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE SaveViewState() override { return S_OK; }
    HRESULT STDMETHODCALLTYPE SelectItem(PCUITEMID_CHILD,SVSIF) override { return E_NOTIMPL; }
    HRESULT STDMETHODCALLTYPE GetItemObject(UINT,REFIID,void** out) override { if(out)*out=nullptr; return E_NOINTERFACE; }
};

class EmptyEnumeration final : public IEnumIDList {
    LONG refs=1;
public:
    EmptyEnumeration(){InterlockedIncrement(&objects);} ~EmptyEnumeration(){InterlockedDecrement(&objects);}
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid,void** out) override { if(!out)return E_POINTER;*out=nullptr;if(iid==IID_IUnknown||iid==IID_IEnumIDList)*out=this; if(!*out)return E_NOINTERFACE;AddRef();return S_OK; }
    ULONG STDMETHODCALLTYPE AddRef() override{return InterlockedIncrement(&refs);}
    ULONG STDMETHODCALLTYPE Release() override{auto n=InterlockedDecrement(&refs);if(!n)delete this;return n;}
    HRESULT STDMETHODCALLTYPE Next(ULONG,PITEMID_CHILD* item,ULONG* fetched) override {if(item)*item=nullptr;if(fetched)*fetched=0;return S_FALSE;}
    HRESULT STDMETHODCALLTYPE Skip(ULONG) override{return S_FALSE;}
    HRESULT STDMETHODCALLTYPE Reset() override{return S_OK;}
    HRESULT STDMETHODCALLTYPE Clone(IEnumIDList** out) override{if(!out)return E_POINTER;*out=new EmptyEnumeration();return S_OK;}
};
class RecycleFolder final : public IShellFolder,public IPersistFolder2 {
    LONG refs=1; PIDLIST_ABSOLUTE location=nullptr;
public:
    RecycleFolder(){InterlockedIncrement(&objects);} ~RecycleFolder(){CoTaskMemFree(location);InterlockedDecrement(&objects);}
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid,void** out) override {
        if(!out)return E_POINTER;*out=nullptr;
        if(iid==IID_IUnknown||iid==IID_IShellFolder)*out=static_cast<IShellFolder*>(this);
        else if(iid==IID_IPersist||iid==IID_IPersistFolder||iid==IID_IPersistFolder2)*out=static_cast<IPersistFolder2*>(this);
        if(!*out)return E_NOINTERFACE;AddRef();return S_OK;
    }
    ULONG STDMETHODCALLTYPE AddRef() override{return InterlockedIncrement(&refs);}
    ULONG STDMETHODCALLTYPE Release() override{auto n=InterlockedDecrement(&refs);if(!n)delete this;return n;}
    HRESULT STDMETHODCALLTYPE GetClassID(CLSID* out) override{if(!out)return E_POINTER;*out=CLSID_FilePointRecycle;return S_OK;}
    HRESULT STDMETHODCALLTYPE Initialize(PCIDLIST_ABSOLUTE pidl) override{CoTaskMemFree(location);location=ILCloneFull(pidl);return location?S_OK:E_OUTOFMEMORY;}
    HRESULT STDMETHODCALLTYPE GetCurFolder(PIDLIST_ABSOLUTE* out) override{if(!out)return E_POINTER;*out=location?ILCloneFull(location):nullptr;return S_OK;}
    HRESULT STDMETHODCALLTYPE ParseDisplayName(HWND,IBindCtx*,LPWSTR,ULONG*,PIDLIST_RELATIVE* out,ULONG*) override{if(out)*out=nullptr;return E_INVALIDARG;}
    HRESULT STDMETHODCALLTYPE EnumObjects(HWND,SHCONTF,IEnumIDList** out) override{if(!out)return E_POINTER;*out=new EmptyEnumeration();return S_OK;}
    HRESULT STDMETHODCALLTYPE BindToObject(PCUIDLIST_RELATIVE,IBindCtx*,REFIID,void** out) override{if(out)*out=nullptr;return E_NOINTERFACE;}
    HRESULT STDMETHODCALLTYPE BindToStorage(PCUIDLIST_RELATIVE,IBindCtx*,REFIID,void** out) override{if(out)*out=nullptr;return E_NOINTERFACE;}
    HRESULT STDMETHODCALLTYPE CompareIDs(LPARAM,PCUIDLIST_RELATIVE,PCUIDLIST_RELATIVE) override{return S_OK;}
    HRESULT STDMETHODCALLTYPE CreateViewObject(HWND,REFIID iid,void** out) override{
        if(!out)return E_POINTER;*out=nullptr; if(iid!=IID_IShellView)return E_NOINTERFACE;
        auto view=new View();auto hr=view->QueryInterface(iid,out);view->Release();return hr;
    }
    HRESULT STDMETHODCALLTYPE GetAttributesOf(UINT,PCUITEMID_CHILD_ARRAY,SFGAOF* flags) override{if(!flags)return E_POINTER;*flags&=SFGAO_FOLDER|SFGAO_BROWSABLE;return S_OK;}
    HRESULT STDMETHODCALLTYPE GetUIObjectOf(HWND,UINT,PCUITEMID_CHILD_ARRAY,REFIID,UINT*,void** out) override{if(out)*out=nullptr;return E_NOINTERFACE;}
    HRESULT STDMETHODCALLTYPE GetDisplayNameOf(PCUITEMID_CHILD,SHGDNF,STRRET* out) override{
        if(!out)return E_POINTER;out->uType=STRRET_WSTR;const wchar_t text[]=L"Recycle Bin";
        out->pOleStr=static_cast<LPWSTR>(CoTaskMemAlloc(sizeof(text)));if(!out->pOleStr)return E_OUTOFMEMORY;memcpy(out->pOleStr,text,sizeof(text));return S_OK;
    }
    HRESULT STDMETHODCALLTYPE SetNameOf(HWND,PCUITEMID_CHILD,LPCWSTR,SHGDNF,PITEMID_CHILD* out) override{if(out)*out=nullptr;return E_ACCESSDENIED;}
};
class Factory final : public IClassFactory {
    LONG refs=1;
public:
    Factory(){InterlockedIncrement(&objects);}~Factory(){InterlockedDecrement(&objects);}
    HRESULT STDMETHODCALLTYPE QueryInterface(REFIID iid,void** out) override{if(!out)return E_POINTER;*out=nullptr;if(iid==IID_IUnknown||iid==IID_IClassFactory)*out=this;if(!*out)return E_NOINTERFACE;AddRef();return S_OK;}
    ULONG STDMETHODCALLTYPE AddRef() override{return InterlockedIncrement(&refs);}
    ULONG STDMETHODCALLTYPE Release() override{auto n=InterlockedDecrement(&refs);if(!n)delete this;return n;}
    HRESULT STDMETHODCALLTYPE CreateInstance(IUnknown* outer,REFIID iid,void** out) override{if(outer)return CLASS_E_NOAGGREGATION;auto folder=new RecycleFolder();auto hr=folder->QueryInterface(iid,out);folder->Release();return hr;}
    HRESULT STDMETHODCALLTYPE LockServer(BOOL lock) override{if(lock)InterlockedIncrement(&objects);else InterlockedDecrement(&objects);return S_OK;}
};
extern "C" __declspec(dllexport) HRESULT WINAPI DllGetClassObject(REFCLSID clsid,REFIID iid,void** out) {
    if(clsid!=CLSID_FilePointRecycle)return CLASS_E_CLASSNOTAVAILABLE;
    auto factory=new Factory();auto hr=factory->QueryInterface(iid,out);factory->Release();return hr;
}
extern "C" __declspec(dllexport) HRESULT WINAPI DllCanUnloadNow(){
    if(InterlockedCompareExchange(&objects,0,0)!=0)return S_FALSE;
    UnregisterClassW(L"FilePoint.RecycleView",module);return S_OK;
}
BOOL WINAPI DllMain(HINSTANCE instance,DWORD reason,LPVOID){if(reason==DLL_PROCESS_ATTACH){module=instance;DisableThreadLibraryCalls(instance);}return TRUE;}
