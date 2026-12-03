// NativeMenuHost.cpp —— 注入 explorer.exe，通过命名管道为外部程序弹系统 Win11 原生文件菜单。
// 原理：为文件所在文件夹创建一个隐藏的 File Explorer 视图（分层 alpha=1 + WS_EX_TRANSPARENT），
//       选中目标文件并把视图挪到请求的屏幕坐标，然后向视图发 WM_CONTEXTMENU，由系统绘制/执行菜单。
//       菜单弹层用 WinEvent 跟踪，不逐个 SetWindowPos(HWND_TOPMOST)，避免撕裂。
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shobjidl.h>
#include <shlobj.h>
#include <shlguid.h>
#include <shlwapi.h>
#include <exdisp.h>
#include <servprov.h>
#include <UIAutomation.h>
#include <dwmapi.h>
#include <wrl/client.h>
#include <cstdio>
#include <cstdarg>
#include <share.h>
#include <string>
#include <vector>
#include <mutex>

#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "oleaut32.lib")
#pragma comment(lib, "shell32.lib")
#pragma comment(lib, "shlwapi.lib")
#pragma comment(lib, "uiautomationcore.lib")
#pragma comment(lib, "dwmapi.lib")
#pragma comment(lib, "user32.lib")

using Microsoft::WRL::ComPtr;

// ---------------- 管道协议 ----------------
#pragma pack(push, 1)
struct MsgHeader
{
    UINT32 magic;      // 'NDM1'
    UINT32 cmd;        // 1=show, 2=preload
    UINT32 id;         // 请求 id，原样回传
    INT32  x;
    INT32  y;
    UINT32 count;      // 路径数量（show 可多选）
    UINT64 owner;      // 调用方窗口 HWND（可 0）
};

struct MsgResp
{
    UINT32 magic;
    UINT32 id;
    UINT32 status;     // 0=ok, 1=fail, 2=no view, 3=no menu
    wchar_t automationId[128];
    wchar_t name[128];
};
#pragma pack(pop)

static const UINT32 kMagic = 0x314D444E; // 'NDM1' little-endian
static const wchar_t* kPipeName = L"\\\\.\\pipe\\NewDesktop.NativeMenu";

// ---------------- 全局 ----------------
static FILE* g_log = nullptr;
static HINSTANCE g_inst = nullptr;
static volatile LONG g_menuPending = 0;
static HWINEVENTHOOK g_winEvent = nullptr;

static std::mutex g_popupMutex;
static std::vector<HWND> g_popupList;
static HANDLE g_popupSeen = nullptr;
static HANDLE g_popupGone = nullptr;

struct ViewEntry
{
    std::wstring folder;
    HWND cab;
    HWND island;
    std::wstring selected;
    int offsetX = 0;
    int offsetY = 0;
    int cabW = 0;
    int cabH = 0;
    bool offsetValid = false;
};

static std::vector<ViewEntry> g_views;
static std::mutex g_viewMutex;

static void Log(const wchar_t* fmt, ...)
{
    if (!g_log) return;
    va_list ap;
    va_start(ap, fmt);
    vfwprintf(g_log, fmt, ap);
    va_end(ap);
    fwprintf(g_log, L"\n");
    fflush(g_log);
}

// ---------------- 窗口/视图 ----------------
static HWND FindIsland(HWND cab)
{
    HWND island = nullptr;
    EnumChildWindows(cab, [](HWND h, LPARAM p) -> BOOL {
        wchar_t cls[128] = {};
        GetClassNameW(h, cls, _countof(cls));
        if (!_wcsicmp(cls, L"FileExplorer_FolderViewIsland"))
        {
            *reinterpret_cast<HWND*>(p) = h;
            return FALSE;
        }
        return TRUE;
    }, reinterpret_cast<LPARAM>(&island));
    if (island) return island;

    HWND defView = nullptr;
    EnumChildWindows(cab, [](HWND h, LPARAM p) -> BOOL {
        wchar_t cls[128] = {};
        GetClassNameW(h, cls, _countof(cls));
        if (!_wcsicmp(cls, L"SHELLDLL_DefView"))
        {
            *reinterpret_cast<HWND*>(p) = h;
            return FALSE;
        }
        return TRUE;
    }, reinterpret_cast<LPARAM>(&defView));
    if (!defView) return nullptr;
    HWND dui = FindWindowExW(defView, nullptr, L"DirectUIHWND", nullptr);
    return dui ? dui : defView;
}

static std::vector<HWND> SnapshotCabinets()
{
    std::vector<HWND> out;
    EnumWindows([](HWND h, LPARAM p) -> BOOL {
        DWORD pid = 0;
        GetWindowThreadProcessId(h, &pid);
        if (pid != GetCurrentProcessId()) return TRUE;
        wchar_t cls[128] = {};
        GetClassNameW(h, cls, _countof(cls));
        if (!_wcsicmp(cls, L"CabinetWClass")) reinterpret_cast<std::vector<HWND>*>(p)->push_back(h);
        return TRUE;
    }, reinterpret_cast<LPARAM>(&out));
    return out;
}

static void MakeInvisible(HWND cab, HWND owner)
{
    if (owner)
    {
        SetLastError(0);
        SetWindowLongPtrW(cab, GWLP_HWNDPARENT, reinterpret_cast<LONG_PTR>(owner));
        Log(L"[host] cab owner=%p -> GW_OWNER=%p err=%lu",
            owner, GetWindow(cab, GW_OWNER), GetLastError());
    }
    LONG_PTR ex = GetWindowLongPtrW(cab, GWL_EXSTYLE);
    ex |= WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_TRANSPARENT;
    ex &= ~WS_EX_APPWINDOW;
    SetWindowLongPtrW(cab, GWL_EXSTYLE, ex);
    BOOL ok = SetLayeredWindowAttributes(cab, 0, 1, LWA_ALPHA);
    Log(L"[hide] cab=%p layered=%d err=%lu", cab, ok, GetLastError());
}

// ---------------- UIA ----------------
static bool FindItemByName(IUIAutomation* uia, HWND island, const wchar_t* name,
                           bool select, RECT* out)
{
    if (!uia) return false;
    ComPtr<IUIAutomationElement> root;
    if (FAILED(uia->ElementFromHandle(island, &root)) || !root) return false;

    VARIANT ct;
    VariantInit(&ct);
    ct.vt = VT_I4;
    ct.lVal = UIA_ListItemControlTypeId;
    ComPtr<IUIAutomationCondition> cType;
    if (FAILED(uia->CreatePropertyCondition(UIA_ControlTypePropertyId, ct, &cType)) || !cType)
        return false;

    VARIANT nm;
    VariantInit(&nm);
    nm.vt = VT_BSTR;
    nm.bstrVal = SysAllocString(name);
    ComPtr<IUIAutomationCondition> cName;
    HRESULT hn = uia->CreatePropertyCondition(UIA_NamePropertyId, nm, &cName);
    VariantClear(&nm);
    if (FAILED(hn) || !cName) return false;

    ComPtr<IUIAutomationCondition> cAnd;
    if (FAILED(uia->CreateAndCondition(cType.Get(), cName.Get(), &cAnd)) || !cAnd)
        return false;

    ComPtr<IUIAutomationElement> item;
    if (FAILED(root->FindFirst(TreeScope_Descendants, cAnd.Get(), &item)) || !item)
        return false;

    if (select)
    {
        ComPtr<IUnknown> patUnk;
        if (SUCCEEDED(item->GetCurrentPattern(UIA_SelectionItemPatternId, &patUnk)) && patUnk)
        {
            ComPtr<IUIAutomationSelectionItemPattern> pat;
            if (SUCCEEDED(patUnk.As(&pat)) && pat) pat->Select();
        }
    }

    RECT rc = {};
    if (SUCCEEDED(item->get_CurrentBoundingRectangle(&rc)))
    {
        *out = rc;
        return true;
    }
    return false;
}

static bool FindSelectedItemRect(IUIAutomation* uia, HWND island, RECT* out)
{
    if (!uia) return false;
    ComPtr<IUIAutomationElement> root;
    if (FAILED(uia->ElementFromHandle(island, &root)) || !root) return false;

    VARIANT ct;
    VariantInit(&ct);
    ct.vt = VT_I4;
    ct.lVal = UIA_ListItemControlTypeId;
    ComPtr<IUIAutomationCondition> cType;
    if (FAILED(uia->CreatePropertyCondition(UIA_ControlTypePropertyId, ct, &cType)) || !cType)
        return false;

    VARIANT sel;
    VariantInit(&sel);
    sel.vt = VT_BOOL;
    sel.boolVal = VARIANT_TRUE;
    ComPtr<IUIAutomationCondition> cSel;
    if (FAILED(uia->CreatePropertyCondition(UIA_SelectionItemIsSelectedPropertyId, sel, &cSel)) || !cSel)
        return false;

    ComPtr<IUIAutomationCondition> cAnd;
    if (FAILED(uia->CreateAndCondition(cType.Get(), cSel.Get(), &cAnd)) || !cAnd)
        return false;

    ComPtr<IUIAutomationElement> item;
    if (FAILED(root->FindFirst(TreeScope_Descendants, cAnd.Get(), &item)) || !item)
        return false;

    RECT rc = {};
    if (SUCCEEDED(item->get_CurrentBoundingRectangle(&rc)))
    {
        *out = rc;
        return true;
    }
    return false;
}

// ---------------- 打开隐藏视图 ----------------
static bool OpenFileView(const std::wstring& path, HWND owner, HWND* cab, HWND* island, int timeoutMs)
{
    auto before = SnapshotCabinets();
    InterlockedExchange(&g_menuPending, 1);

    IShellItem* item = nullptr;
    HRESULT hr = SHCreateItemFromParsingName(path.c_str(), nullptr, IID_PPV_ARGS(&item));
    Log(L"[open] '%s' SHCreateItemFromParsingName hr=0x%08X", path.c_str(), hr);
    if (FAILED(hr) || !item)
    {
        InterlockedExchange(&g_menuPending, 0);
        return false;
    }

    PIDLIST_ABSOLUTE pidl = nullptr;
    hr = SHGetIDListFromObject(item, &pidl);
    if (SUCCEEDED(hr) && pidl)
    {
        hr = SHOpenFolderAndSelectItems(pidl, 0, nullptr, 0);
        Log(L"[open] SHOpenFolderAndSelectItems hr=0x%08X", hr);
        CoTaskMemFree(pidl);
    }
    item->Release();
    InterlockedExchange(&g_menuPending, 0);

    if (FAILED(hr)) return false;

    for (int elapsed = 0; elapsed < timeoutMs; elapsed += 100)
    {
        Sleep(100);
        auto after = SnapshotCabinets();
        for (HWND h : after)
        {
            bool isNew = true;
            for (HWND b : before) if (b == h) isNew = false;
            if (!isNew) continue;
            HWND isl = FindIsland(h);
            if (isl)
            {
                *cab = h;
                *island = isl;
                Log(L"[open] cab=%p island=%p", h, isl);
                return true;
            }
        }
    }
    Log(L"[open] 没有找到新的 CabinetWClass");
    return false;
}

static std::wstring ParentFolderOf(const std::wstring& path)
{
    wchar_t buf[MAX_PATH * 2] = {};
    wcsncpy_s(buf, path.c_str(), _TRUNCATE);
    PathRemoveFileSpecW(buf);
    return buf;
}

static bool EnsureView(const std::wstring& path, HWND owner, ViewEntry* out)
{
    std::wstring folder = ParentFolderOf(path);
    std::lock_guard<std::mutex> lock(g_viewMutex);

    for (auto& v : g_views)
    {
        if (_wcsicmp(v.folder.c_str(), folder.c_str()) == 0 &&
            IsWindow(v.cab) && IsWindow(v.island))
        {
            *out = v;
            if (owner) SetWindowLongPtrW(v.cab, GWLP_HWNDPARENT, reinterpret_cast<LONG_PTR>(owner));
            return true;
        }
    }

    ULONGLONG t0 = GetTickCount64();
    HWND cab = nullptr, island = nullptr;
    if (!OpenFileView(path, owner, &cab, &island, 8000)) return false;
    MakeInvisible(cab, owner);
    ViewEntry e{ folder, cab, island };
    g_views.push_back(e);
    *out = e;
    Log(L"[cache] new view folder=%s cab=%p island=%p cost=%llums",
        folder.c_str(), cab, island, GetTickCount64() - t0);
    return true;
}

static void UpdateViewOffset(const std::wstring& folder, const std::wstring& selected,
                             int offX, int offY, int cabW, int cabH, bool valid)
{
    std::lock_guard<std::mutex> lock(g_viewMutex);
    for (auto& v : g_views)
    {
        if (_wcsicmp(v.folder.c_str(), folder.c_str()) == 0)
        {
            v.selected = selected;
            v.offsetX = offX;
            v.offsetY = offY;
            v.cabW = cabW;
            v.cabH = cabH;
            v.offsetValid = valid;
            return;
        }
    }
}

// 在缓存的隐藏视图里选中一组文件（同一文件夹）
static bool SelectItemsInView(HWND cab, const std::vector<std::wstring>& paths)
{
    if (paths.empty()) return false;

    ComPtr<IShellWindows> windows;
    if (FAILED(CoCreateInstance(CLSID_ShellWindows, nullptr, CLSCTX_ALL,
                                IID_PPV_ARGS(&windows))) || !windows)
        return false;

    long count = 0;
    windows->get_Count(&count);
    ComPtr<IShellBrowser> browser;
    for (long i = 0; i < count; ++i)
    {
        VARIANT idx;
        VariantInit(&idx);
        idx.vt = VT_I4;
        idx.lVal = i;

        ComPtr<IDispatch> disp;
        if (FAILED(windows->Item(idx, &disp)) || !disp) continue;

        ComPtr<IWebBrowser2> wb;
        if (FAILED(disp.As(&wb)) || !wb) continue;

        SHANDLE_PTR hwnd = 0;
        if (FAILED(wb->get_HWND(&hwnd)) || reinterpret_cast<HWND>(hwnd) != cab) continue;

        ComPtr<IServiceProvider> sp;
        if (FAILED(disp.As(&sp)) || !sp) continue;
        sp->QueryService(SID_STopLevelBrowser, IID_PPV_ARGS(&browser));
        break;
    }

    if (!browser)
    {
        Log(L"[select] cab=%p 找不到 IShellBrowser", cab);
        return false;
    }

    ComPtr<IShellView> view;
    if (FAILED(browser->QueryActiveShellView(&view)) || !view)
    {
        Log(L"[select] QueryActiveShellView 失败");
        return false;
    }

    for (size_t i = 0; i < paths.size(); ++i)
    {
        IShellItem* item = nullptr;
        if (FAILED(SHCreateItemFromParsingName(paths[i].c_str(), nullptr,
                                               IID_PPV_ARGS(&item))) || !item)
            return false;

        PIDLIST_ABSOLUTE pidl = nullptr;
        HRESULT hr = SHGetIDListFromObject(item, &pidl);
        item->Release();
        if (FAILED(hr) || !pidl) return false;

        PCUITEMID_CHILD child = ILFindLastID(pidl);
        UINT flags = SVSI_SELECT | SVSI_ENSUREVISIBLE;
        if (i == 0) flags |= SVSI_DESELECTOTHERS | SVSI_FOCUSED;
        view->SelectItem(child, static_cast<SVSIF>(flags));
        CoTaskMemFree(pidl);
    }

    Log(L"[select] cab=%p items=%zu selected", cab, paths.size());
    return true;
}

// ---------------- WinEvent ----------------
static void CALLBACK PreShowProc(HWINEVENTHOOK, DWORD event, HWND hwnd,
                                 LONG idObject, LONG, DWORD, DWORD)
{
    if (idObject != OBJID_WINDOW || !hwnd) return;
    wchar_t cls[64] = {};
    GetClassNameW(hwnd, cls, _countof(cls));

    if (wcsstr(cls, L"PopupWindowSiteBridge"))
    {
        if (event == EVENT_OBJECT_CREATE || event == EVENT_OBJECT_SHOW)
        {
            {
                std::lock_guard<std::mutex> lock(g_popupMutex);
                bool found = false;
                for (HWND h : g_popupList) if (h == hwnd) { found = true; break; }
                if (!found) g_popupList.push_back(hwnd);
            }
            if (g_popupSeen) SetEvent(g_popupSeen);
        }
        else if (event == EVENT_OBJECT_HIDE || event == EVENT_OBJECT_DESTROY)
        {
            bool empty = false;
            {
                std::lock_guard<std::mutex> lock(g_popupMutex);
                for (auto it = g_popupList.begin(); it != g_popupList.end(); ++it)
                {
                    if (*it == hwnd) { g_popupList.erase(it); break; }
                }
                empty = g_popupList.empty();
            }
            if (empty && g_popupGone) SetEvent(g_popupGone);
        }
        return;
    }

    if (InterlockedCompareExchange(&g_menuPending, 1, 1) == 0) return;
    if (_wcsicmp(cls, L"CabinetWClass") != 0) return;

    LONG_PTR ex = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
    SetWindowLongPtrW(hwnd, GWL_EXSTYLE, (ex | WS_EX_TOOLWINDOW | WS_EX_LAYERED) & ~WS_EX_APPWINDOW);
    SetLayeredWindowAttributes(hwnd, 0, 1, LWA_ALPHA);
    Log(L"[prehide] event=%lu CabinetWClass hwnd=%p", event, hwnd);
}

static void ResetPopupTracking()
{
    std::lock_guard<std::mutex> lock(g_popupMutex);
    g_popupList.clear();
    if (g_popupSeen) ResetEvent(g_popupSeen);
    if (g_popupGone) ResetEvent(g_popupGone);
}

static void GetTrackedPopups(std::vector<HWND>* out)
{
    std::lock_guard<std::mutex> lock(g_popupMutex);
    *out = g_popupList;
}

static bool PopupListEmpty()
{
    std::lock_guard<std::mutex> lock(g_popupMutex);
    return g_popupList.empty();
}

static bool IsRealPopup(HWND h)
{
    if (!IsWindowVisible(h)) return false;
    RECT r = {};
    if (!GetWindowRect(h, &r)) return false;
    return (r.right - r.left) > 8 && (r.bottom - r.top) > 8;
}

// 记录鼠标当前悬停的菜单项（用于回传命令）
static void CaptureHoveredItem(IUIAutomation* uia, std::wstring* lastId, std::wstring* lastName)
{
    if (!uia) return;
    POINT cur = {};
    GetCursorPos(&cur);

    VARIANT var;
    VariantInit(&var);
    var.vt = VT_I4;
    var.lVal = UIA_MenuItemControlTypeId;
    ComPtr<IUIAutomationCondition> cond;
    if (FAILED(uia->CreatePropertyCondition(UIA_ControlTypePropertyId, var, &cond)) || !cond)
        return;

    std::vector<HWND> popups;
    GetTrackedPopups(&popups);
    for (HWND p : popups)
    {
        if (!IsRealPopup(p)) continue;
        ComPtr<IUIAutomationElement> root;
        if (FAILED(uia->ElementFromHandle(p, &root)) || !root) continue;
        ComPtr<IUIAutomationElementArray> items;
        if (FAILED(root->FindAll(TreeScope_Descendants, cond.Get(), &items)) || !items) continue;

        int n = 0;
        items->get_Length(&n);
        for (int i = 0; i < n; ++i)
        {
            ComPtr<IUIAutomationElement> item;
            if (FAILED(items->GetElement(i, &item)) || !item) continue;
            RECT rc = {};
            if (FAILED(item->get_CurrentBoundingRectangle(&rc))) continue;
            if (!PtInRect(&rc, cur)) continue;

            BSTR id = nullptr, name = nullptr;
            item->get_CurrentAutomationId(&id);
            item->get_CurrentName(&name);
            if (id && *id) *lastId = id;
            if (name && *name) *lastName = name;
            if (id) SysFreeString(id);
            if (name) SysFreeString(name);
            return;
        }
    }
}

// ---------------- 显示菜单 ----------------
static void ShowFileMenu(const std::vector<std::wstring>& paths, POINT pt, HWND owner,
                         IUIAutomation* uia, MsgResp* resp)
{
    if (paths.empty())
    {
        resp->status = 1;
        return;
    }

    // 多选必须同一文件夹，否则交给调用方回退老菜单
    std::wstring folder = ParentFolderOf(paths[0]);
    for (size_t i = 1; i < paths.size(); ++i)
    {
        if (_wcsicmp(ParentFolderOf(paths[i]).c_str(), folder.c_str()) != 0)
        {
            Log(L"[menu] 多选跨文件夹，回退");
            resp->status = 4;
            return;
        }
    }

    Log(L"\n[menu] items=%zu first='%s' pos=%ld,%ld owner=%p",
        paths.size(), paths[0].c_str(), pt.x, pt.y, owner);

    ViewEntry v;
    if (!EnsureView(paths[0], owner, &v))
    {
        resp->status = 2;
        return;
    }

    // 在同一个隐藏视图里选中整组（第一个带 DESELECTOTHERS/FOCUSED）
    if (!SelectItemsInView(v.cab, paths))
    {
        resp->status = 5;
        return;
    }

    std::wstring fileName = PathFindFileNameW(paths[0].c_str());
    RECT cabRect = {};
    GetWindowRect(v.cab, &cabRect);
    int cw = cabRect.right - cabRect.left;
    int ch = cabRect.bottom - cabRect.top;

    int nx = 0, ny = 0;
    bool fast = v.offsetValid &&
                _wcsicmp(v.selected.c_str(), fileName.c_str()) == 0 &&
                v.cabW == cw && v.cabH == ch;
    if (fast)
    {
        nx = pt.x - v.offsetX;
        ny = pt.y - v.offsetY;
    }
    else
    {
        RECT itemRect = {};
        bool got = false;
        bool nameFound = false;
        for (int i = 0; i < 8 && !got; ++i)
        {
            // 不改选中态，只取被点击项的矩形
            got = FindItemByName(uia, v.island, fileName.c_str(), false, &itemRect);
            if (got) nameFound = true;
            if (!got)
            {
                std::wstring stem = fileName;
                size_t dot = stem.find_last_of(L'.');
                if (dot != std::wstring::npos) stem.resize(dot);
                got = FindItemByName(uia, v.island, stem.c_str(), false, &itemRect);
                if (got) nameFound = true;
            }
            if (!got) got = FindSelectedItemRect(uia, v.island, &itemRect);
            if (!got) Sleep(20);
        }
        if (!got)
        {
            itemRect = cabRect;
            Log(L"[pos] 取不到选中项，用窗口左上角");
        }
        nx = cabRect.left + (pt.x - itemRect.left);
        ny = cabRect.top + (pt.y - itemRect.top);
        if (got && nameFound)
        {
            UpdateViewOffset(v.folder, fileName,
                             itemRect.left - cabRect.left,
                             itemRect.top - cabRect.top,
                             cw, ch, true);
        }
    }

    SetWindowPos(v.cab, nullptr, nx, ny, cw, ch, SWP_NOZORDER | SWP_NOACTIVATE);
    SetForegroundWindow(v.cab);

    ResetPopupTracking();
    SendMessageW(v.island, WM_CONTEXTMENU, (WPARAM)v.island, (LPARAM)-1);

    // 等菜单弹层出现
    bool shown = false;
    if (g_popupSeen && WaitForSingleObject(g_popupSeen, 4000) == WAIT_OBJECT_0)
        shown = true;
    if (!shown)
    {
        resp->status = 3;
        Log(L"[menu] 菜单没有出现");
        return;
    }

    // 菜单打开期间记录鼠标悬停项，关闭由 WinEvent 通知
    std::wstring lastId, lastName;
    ULONGLONG start = GetTickCount64();
    while (GetTickCount64() - start < 120000)
    {
        CaptureHoveredItem(uia, &lastId, &lastName);

        if (!PopupListEmpty())
        {
            WaitForSingleObject(g_popupGone, 100);
            continue;
        }
        // 列表空：给 300ms 宽限，防止子菜单重建
        if (WaitForSingleObject(g_popupSeen, 300) != WAIT_OBJECT_0) break;
    }

    if (!lastId.empty()) wcsncpy_s(resp->automationId, lastId.c_str(), _TRUNCATE);
    if (!lastName.empty()) wcsncpy_s(resp->name, lastName.c_str(), _TRUNCATE);
    resp->status = 0;
    Log(L"[menu] closed id=%s name=%s", resp->automationId, resp->name);
}

// ---------------- 管道 ----------------
static bool ReadAll(HANDLE pipe, void* buf, DWORD bytes)
{
    BYTE* p = reinterpret_cast<BYTE*>(buf);
    DWORD done = 0;
    while (done < bytes)
    {
        DWORD got = 0;
        if (!ReadFile(pipe, p + done, bytes - done, &got, nullptr) || got == 0)
            return false;
        done += got;
    }
    return true;
}

static void HandleClient(HANDLE pipe, IUIAutomation* uia)
{
    MsgHeader h = {};
    if (!ReadAll(pipe, &h, sizeof(h)) || h.magic != kMagic ||
        h.count == 0 || h.count > 64)
        return;

    std::vector<std::wstring> paths;
    paths.reserve(h.count);
    for (UINT32 i = 0; i < h.count; ++i)
    {
        UINT32 chars = 0;
        if (!ReadAll(pipe, &chars, sizeof(chars)) || chars == 0 || chars > 32768)
            return;
        std::wstring p(chars, L'\0');
        if (!ReadAll(pipe, &p[0], chars * sizeof(wchar_t)))
            return;
        paths.push_back(std::move(p));
    }

    MsgResp resp = {};
    resp.magic = kMagic;
    resp.id = h.id;

    if (h.cmd == 2) // preload
    {
        ViewEntry v;
        resp.status = EnsureView(paths[0], reinterpret_cast<HWND>(h.owner), &v) ? 0 : 2;
        Log(L"[preload] '%s' status=%u", paths[0].c_str(), resp.status);
    }
    else if (h.cmd == 1) // show
    {
        ShowFileMenu(paths, POINT{ h.x, h.y }, reinterpret_cast<HWND>(h.owner), uia, &resp);
    }
    else
    {
        resp.status = 1;
    }

    DWORD written = 0;
    WriteFile(pipe, &resp, sizeof(resp), &written, nullptr);
    FlushFileBuffers(pipe);
}

static DWORD WINAPI PipeThread(LPVOID)
{
    wchar_t temp[MAX_PATH] = {};
    GetTempPathW(MAX_PATH, temp);
    std::wstring logPath = temp;
    logPath += L"nativemenu.log";
    g_log = _wfsopen(logPath.c_str(), L"a, ccs=UTF-8", _SH_DENYNO);
    Log(L"\n==== NativeMenuHost loaded pid=%lu", GetCurrentProcessId());

    HRESULT hr = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    ComPtr<IUIAutomation> uia;
    CoCreateInstance(CLSID_CUIAutomation, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&uia));

    g_popupSeen = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    g_popupGone = CreateEventW(nullptr, FALSE, FALSE, nullptr);

    g_winEvent = SetWinEventHook(EVENT_OBJECT_CREATE, EVENT_OBJECT_HIDE, g_inst,
                                 PreShowProc, GetCurrentProcessId(), 0, WINEVENT_INCONTEXT);

    Log(L"[pipe] start co=0x%08X uia=%p hook=%p", hr, uia.Get(), g_winEvent);

    for (;;)
    {
        HANDLE pipe = CreateNamedPipeW(kPipeName,
                                       PIPE_ACCESS_DUPLEX,
                                       PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT,
                                       1, 4096, 4096, 0, nullptr);
        if (pipe == INVALID_HANDLE_VALUE)
        {
            Log(L"[pipe] CreateNamedPipe failed err=%lu", GetLastError());
            Sleep(1000);
            continue;
        }

        BOOL connected = ConnectNamedPipe(pipe, nullptr);
        if (!connected && GetLastError() != ERROR_PIPE_CONNECTED)
        {
            CloseHandle(pipe);
            continue;
        }

        HandleClient(pipe, uia.Get());

        DisconnectNamedPipe(pipe);
        CloseHandle(pipe);
    }
    return 0;
}

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        DisableThreadLibraryCalls(module);
        g_inst = reinterpret_cast<HINSTANCE>(module);
        CloseHandle(CreateThread(nullptr, 0, PipeThread, nullptr, 0, nullptr));
    }
    return TRUE;
}
