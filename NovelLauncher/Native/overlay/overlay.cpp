// overlay.cpp — DLL, инъектируемая в процесс игры.
//
// Хукает IDXGISwapChain::Present (D3D11) и wglSwapBuffers (OpenGL):
//  - "SHOW"  — запечённый PNG-тост в правом нижнем углу кадра ~2.6 сек;
//  - "SHOT <path>" — сохраняет backbuffer в момент свопа в PNG
//    (ровно тот кадр, что на экране; работает и в эксклюзивном fullscreen);
//  - "AGENT <команда>" — команда агенту в Ren'Py (nl_agent.py), отвечает
//    "OK <код> <текст>" / "ERR:<код>";
//  - "STATUS" — "OK renpy=<-1|0|1> input=<0|1> agent=<0|1>" (диагностика);
//  - "KEYS <код> <модификаторы>" — клавиши меню оверлея из настроек лаунчера
//    (код клавиши Windows; модификаторы: 1 Ctrl, 2 Alt, 4 Shift), отвечает "OK";
//  - клавиши меню (пока не пришло KEYS — Shift+Tab) — меню оверлея, только
//    в Ren'Py: клавишу перехватывает своя оконная процедура, а само меню
//    рисует игра (агент nl_agent.py).
//
// Для event-driven движков (Ren'Py/SDL — кадр только по событию) после
// команд помечаем окно к перерисовке (RedrawWindow, асинхронно), чтобы игра
// отрендерила свежий кадр, в который попадёт тост.
//
// Билдится отдельно под x64 и x86 (битность должна совпадать с игрой).

#include <windows.h>
#include <windowsx.h>
#include <sddl.h>
#include <stdint.h>
#include <stdio.h>
#include <shlwapi.h>
#include <psapi.h>
#include <d3d11.h>
#include <dxgi.h>
#include <d3dcompiler.h>
#include <gdiplus.h>
#include <gl/GL.h>
#include "minhook.h"

#ifndef GL_BGRA
#define GL_BGRA 0x80E1
#endif
#ifndef GL_TEXTURE0
#define GL_TEXTURE0 0x84C0
#endif
#ifndef GL_ARRAY_BUFFER
#define GL_ARRAY_BUFFER 0x8892
#endif
#ifndef GL_ARRAY_BUFFER_BINDING
#define GL_ARRAY_BUFFER_BINDING 0x8896
#endif
#ifndef GL_VERTEX_ARRAY_BINDING
#define GL_VERTEX_ARRAY_BINDING 0x85B5
#endif
#ifndef GL_STATIC_DRAW
#define GL_STATIC_DRAW 0x88E4
#endif
#ifndef GL_VERTEX_SHADER
#define GL_VERTEX_SHADER 0x8B31
#endif
#ifndef GL_FRAGMENT_SHADER
#define GL_FRAGMENT_SHADER 0x8B30
#endif
#ifndef GL_CURRENT_PROGRAM
#define GL_CURRENT_PROGRAM 0x8B8D
#endif
#ifndef GL_UNPACK_ROW_LENGTH
#define GL_UNPACK_ROW_LENGTH 0x0CF2
#endif
#ifndef GL_UNPACK_SKIP_PIXELS
#define GL_UNPACK_SKIP_PIXELS 0x0CF4
#endif
#ifndef GL_UNPACK_SKIP_ROWS
#define GL_UNPACK_SKIP_ROWS 0x0CF3
#endif
#ifndef GL_CLAMP_TO_EDGE
#define GL_CLAMP_TO_EDGE 0x812F
#endif
#ifndef GL_ACTIVE_TEXTURE
#define GL_ACTIVE_TEXTURE 0x84E0
#endif
#ifndef GL_PIXEL_UNPACK_BUFFER
#define GL_PIXEL_UNPACK_BUFFER 0x88EC
#endif
#ifndef GL_PIXEL_UNPACK_BUFFER_BINDING
#define GL_PIXEL_UNPACK_BUFFER_BINDING 0x88EF
#endif
#ifndef GL_PIXEL_PACK_BUFFER
#define GL_PIXEL_PACK_BUFFER 0x88EB
#endif
#ifndef GL_PIXEL_PACK_BUFFER_BINDING
#define GL_PIXEL_PACK_BUFFER_BINDING 0x88ED
#endif
#ifndef GL_PACK_ROW_LENGTH
#define GL_PACK_ROW_LENGTH 0x0D02
#endif
#ifndef GL_PACK_SKIP_PIXELS
#define GL_PACK_SKIP_PIXELS 0x0D04
#endif
#ifndef GL_PACK_SKIP_ROWS
#define GL_PACK_SKIP_ROWS 0x0D03
#endif

#pragma comment(lib, "shlwapi.lib")
#pragma comment(lib, "psapi.lib")
#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "dxgi.lib")
#pragma comment(lib, "d3dcompiler.lib")
#pragma comment(lib, "gdiplus.lib")
#pragma comment(lib, "opengl32.lib")
#pragma comment(lib, "user32.lib")
#pragma comment(lib, "gdi32.lib")
#pragma comment(lib, "kernel32.lib")
#pragma comment(lib, "advapi32.lib")

#define TOAST_SHOW_MS 2600

// ------------------------- общее состояние -------------------------

static volatile LONG   g_shuttingDown  = 0;
static volatile LONG   g_mhInitialized = 0;
static volatile LONG   g_launcherPid   = 0;
static HANDLE          g_stopEvent     = NULL;
static HANDLE          g_workerThread  = NULL;
static HANDLE          g_agentThread   = NULL;
static HANDLE          g_shotThread    = NULL;
static bool            g_csReady       = false;

static volatile LONG64 g_showTick  = 0;  // GetTickCount64 момента последнего SHOW
static volatile LONG   g_d3dReady  = 0;
static volatile LONG   g_glReady   = 0;
static volatile LONG   g_shotReq   = 0;  // запрошен захват backbuffer'а
static volatile LONG   g_shotOk    = 0;

static CRITICAL_SECTION g_shotCs;        // защищает g_shotPath, g_shotBusy, g_shotJob
static HANDLE           g_shotWakeEvent = NULL; // будит ShotThread
static HANDLE           g_shotDoneEvent = NULL; // завершён захват + сохранение PNG
static bool             g_shotBusy      = false;

static WCHAR    g_dllDir[MAX_PATH]   = {};      // папка overlay dll — toast.png, payload
static WCHAR    g_shotPath[MAX_PATH] = {};      // куда сохранять PNG (под g_shotCs)
static HWND     g_hwnd = NULL;                  // окно игры (для KickWindow и курсора)
static ULONG_PTR g_gdip = 0;                    // GDI+ token
static CLSID    g_pngClsid = {};                // кэшированный CLSID PNG-кодека GDI+
static bool     g_hasPngClsid = false;

static int      g_texW = 0, g_texH = 0;
static uint8_t* g_pixels = nullptr;             // тост, BGRA premultiplied

struct ShotJob
{
    uint8_t* pixels;
    int      w;
    int      h;
    int      stride;
    bool     swapRB;
    WCHAR    path[MAX_PATH];
};
static ShotJob g_shotJob      = {};
static bool    g_shotJobReady = false;

static int  SavePixelsPng(const WCHAR* path, uint8_t* pixels,
                          int w, int h, int stride, bool swapRB);
static void SubmitShot(uint8_t* pixels, int w, int h, int stride, bool swapRB);

// ------------------------- пробуждение event-driven игры ------------------

struct EnumGameCtx { HWND best; long bestArea; };

static BOOL CALLBACK EnumGameWnd(HWND w, LPARAM lp)
{
    DWORD pid = 0;
    GetWindowThreadProcessId(w, &pid);
    EnumGameCtx* c = (EnumGameCtx*)lp;
    // InternalGetWindowText читает заголовок без сообщения окну (GetWindowTextLength
    // для окна своего процесса шлёт WM_GETTEXTLENGTH и висит, если висит игра).
    WCHAR title[2];
    if (pid == GetCurrentProcessId() && IsWindowVisible(w) &&
        GetWindow(w, GW_OWNER) == NULL && InternalGetWindowText(w, title, 2) > 0)
    {
        RECT r;
        if (GetWindowRect(w, &r))
        {
            long area = (r.right - r.left) * (r.bottom - r.top);
            if (area > c->bestArea) { c->bestArea = area; c->best = w; }
        }
    }
    return TRUE;
}

/// Окно игры — самое большое видимое top-level окно процесса
/// (у SDL бывают вспомогательные окна — маленькое окно давало кривой
/// ScreenToClient и промахи хит-теста меню).
static HWND GameHwnd()
{
    HWND cur = (HWND)InterlockedCompareExchangePointer((PVOID*)&g_hwnd, NULL, NULL);
    if (cur && IsWindow(cur)) return cur;
    EnumGameCtx c = { NULL, 0 };
    EnumWindows(EnumGameWnd, (LPARAM)&c);
    if (c.best)
    {
        InterlockedExchangePointer((PVOID*)&g_hwnd, c.best);
        return c.best;
    }
    return cur;
}

/// (старое GameHwnd заменено на поиск самого большого окна выше)

static void KickWindow()
{
    HWND w = GameHwnd();
    if (w && IsWindow(w))
    {
        // Только пометить окно к перерисовке (WM_PAINT придёт, когда игра прокачает
        // сообщения). Не UpdateWindow: это синхронная отправка в поток игры — если
        // игра висит (например, после сна), наш поток повис бы вместе с ней.
        RedrawWindow(w, NULL, NULL, RDW_INVALIDATE | RDW_INTERNALPAINT);
    }
}

// ------------------------- PNG: декод спрайта / кодирование кадра --------

static int LoadToastFile(const WCHAR* name)
{
    WCHAR path[MAX_PATH];
    int pathLen = swprintf_s(path, MAX_PATH, L"%s%s", g_dllDir, name);
    if (pathLen <= 0 || pathLen >= MAX_PATH) return -1;
    if (GetFileAttributesW(path) == INVALID_FILE_ATTRIBUTES) return -1;

    Gdiplus::Bitmap* bmp = Gdiplus::Bitmap::FromFile(path);
    if (!bmp || bmp->GetLastStatus() != Gdiplus::Ok) { if (bmp) delete bmp; return -1; }

    UINT w = bmp->GetWidth(), hgt = bmp->GetHeight();
    if (w == 0 || hgt == 0 || w > 2048 || hgt > 2048) { delete bmp; return -1; }
    size_t bytes = (size_t)w * (size_t)hgt * 4;
    g_pixels = (uint8_t*)HeapAlloc(GetProcessHeap(), 0, bytes);
    if (!g_pixels) { delete bmp; return -1; }

    Gdiplus::BitmapData bd;
    Gdiplus::Rect rc(0, 0, w, hgt);
    if (bmp->LockBits(&rc, Gdiplus::ImageLockModeRead,
                      PixelFormat32bppPARGB, &bd) == Gdiplus::Ok)
    {
        for (UINT y = 0; y < hgt; y++)
            memcpy(g_pixels + (size_t)y * (size_t)w * 4,
                   (const uint8_t*)bd.Scan0 + (ptrdiff_t)y * bd.Stride, (size_t)w * 4);
        bmp->UnlockBits(&bd);
        g_texW = (int)w; g_texH = (int)hgt;
    }
    delete bmp;
    if (g_texW > 0) return 0;
    HeapFree(GetProcessHeap(), 0, g_pixels);
    g_pixels = nullptr;
    return -1;
}

/// Тост: toast_user.png — его рисует лаунчер, когда клавиша скриншота своя
/// (в подписи она названа), иначе стандартный toast.png с «F12».
static int LoadToastPixels()
{
    if (LoadToastFile(L"toast_user.png") == 0) return 0;
    return LoadToastFile(L"toast.png");
}

static void InitPngClsid()
{
    g_hasPngClsid = false;
    UINT num = 0, size = 0;
    if (Gdiplus::GetImageEncodersSize(&num, &size) != Gdiplus::Ok || !num || !size)
        return;
    Gdiplus::ImageCodecInfo* info =
        (Gdiplus::ImageCodecInfo*)HeapAlloc(GetProcessHeap(), 0, size);
    if (info && Gdiplus::GetImageEncoders(num, size, info) == Gdiplus::Ok)
    {
        for (UINT i = 0; i < num; i++)
        {
            if (lstrcmpW(info[i].MimeType, L"image/png") == 0)
            {
                g_pngClsid = info[i].Clsid;
                g_hasPngClsid = true;
                break;
            }
        }
    }
    if (info) HeapFree(GetProcessHeap(), 0, info);
}

/// Сохраняет top-down буфер BGRA (или RGBA при swapRB=true) в PNG.
/// Вызывается только из фонового ShotThread; владеет буфером pixels.
static int SavePixelsPng(const WCHAR* path, uint8_t* pixels,
                         int w, int h, int stride, bool swapRB)
{
    if (!path || !path[0] || !pixels || w <= 0 || h <= 0 || stride < w * 4 || !g_hasPngClsid)
        return -1;

    if (swapRB)
    {
        for (int y = 0; y < h; y++)
        {
            uint8_t* row = pixels + (size_t)y * (size_t)stride;
            for (int x = 0; x < w; x++)
            {
                uint8_t t = row[x * 4 + 0];
                row[x * 4 + 0] = row[x * 4 + 2];
                row[x * 4 + 2] = t;
            }
        }
    }

    Gdiplus::Bitmap bmp(w, h, stride, PixelFormat32bppARGB, pixels);
    if (bmp.GetLastStatus() != Gdiplus::Ok) return -1;
    return bmp.Save(path, &g_pngClsid, NULL) == Gdiplus::Ok ? 0 : -1;
}

/// Передаёт захваченный рендер-потоком буфер пикселей фоновому ShotThread.
/// При pixels == nullptr фиксирует ошибку захвата и сразу будит PipeServer.
static void SubmitShot(uint8_t* pixels, int w, int h, int stride, bool swapRB)
{
    EnterCriticalSection(&g_shotCs);
    if (!pixels || w <= 0 || h <= 0 || stride < w * 4
        || InterlockedCompareExchange(&g_shuttingDown, 0, 0) != 0)
    {
        if (pixels) HeapFree(GetProcessHeap(), 0, pixels);
        g_shotBusy = false;
        InterlockedExchange(&g_shotOk, 0);
        if (g_shotDoneEvent) SetEvent(g_shotDoneEvent);
        LeaveCriticalSection(&g_shotCs);
        return;
    }

    if (g_shotJobReady && g_shotJob.pixels)
        HeapFree(GetProcessHeap(), 0, g_shotJob.pixels);
    g_shotJob.pixels = pixels;
    g_shotJob.w = w;
    g_shotJob.h = h;
    g_shotJob.stride = stride;
    g_shotJob.swapRB = swapRB;
    wcscpy_s(g_shotJob.path, MAX_PATH, g_shotPath);
    g_shotJobReady = true;
    LeaveCriticalSection(&g_shotCs);
    if (g_shotWakeEvent) SetEvent(g_shotWakeEvent);
}

/// Фоновый поток кодирования и записи скриншотов: GDI+ и дисковый I/O не блокируют рендер игры.
static DWORD WINAPI ShotThread(LPVOID)
{
    HANDLE waits[2] = { g_stopEvent, g_shotWakeEvent };
    while (InterlockedCompareExchange(&g_shuttingDown, 0, 0) == 0)
    {
        DWORD wr = WaitForMultipleObjects(2, waits, FALSE, INFINITE);
        if (wr != WAIT_OBJECT_0 + 1) break;

        ShotJob job = {};
        bool hasJob = false;
        EnterCriticalSection(&g_shotCs);
        if (g_shotJobReady)
        {
            job = g_shotJob;
            g_shotJob = {};
            g_shotJobReady = false;
            hasJob = true;
        }
        LeaveCriticalSection(&g_shotCs);

        if (!hasJob) continue;

        int ok = -1;
        if (job.pixels)
        {
            ok = SavePixelsPng(job.path, job.pixels, job.w, job.h, job.stride, job.swapRB);
            HeapFree(GetProcessHeap(), 0, job.pixels);
        }

        EnterCriticalSection(&g_shotCs);
        InterlockedExchange(&g_shotOk, ok == 0 ? 1 : 0);
        g_shotBusy = false;
        if (g_shotDoneEvent) SetEvent(g_shotDoneEvent);
        LeaveCriticalSection(&g_shotCs);
    }

    EnterCriticalSection(&g_shotCs);
    if (g_shotJobReady && g_shotJob.pixels)
    {
        HeapFree(GetProcessHeap(), 0, g_shotJob.pixels);
        g_shotJob.pixels = nullptr;
        g_shotJobReady = false;
    }
    g_shotBusy = false;
    if (g_shotDoneEvent) SetEvent(g_shotDoneEvent);
    LeaveCriticalSection(&g_shotCs);
    return 0;
}

// ------------------------- D3D11 -------------------------

typedef HRESULT (WINAPI* PFN_Present)(IDXGISwapChain*, UINT, UINT);
typedef HRESULT (WINAPI* PFN_ResizeBuffers)(IDXGISwapChain*, UINT, UINT, UINT, DXGI_FORMAT, UINT);

static PFN_Present       OrigPresent = nullptr;
static PFN_ResizeBuffers OrigResize = nullptr;

static ID3D11Device*        g_dev = nullptr;
static ID3D11DeviceContext* g_ctx = nullptr;
static IDXGISwapChain*      g_swap = nullptr;
static ID3D11VertexShader*  g_vs = nullptr;
static ID3D11PixelShader*   g_ps = nullptr;
static ID3D11Buffer*        g_cb = nullptr;
static ID3D11Texture2D*     g_tex = nullptr;
static ID3D11ShaderResourceView* g_srv = nullptr;
static ID3D11SamplerState*  g_samp = nullptr;
static ID3D11BlendState*    g_blend = nullptr;
static ID3D11RasterizerState* g_rs = nullptr;
static ID3D11DepthStencilState* g_ds = nullptr;

static const char* SHADER_SRC =
    "cbuffer CB { float4 Rect; float4 Vp; };"
    "struct VO { float4 pos : SV_POSITION; float2 uv : TEXCOORD0; };"
    "Texture2D T; SamplerState S;"
    "VO VSMain(uint vid : SV_VertexID) {"
    "  float2 c[4] = { float2(0,0), float2(1,0), float2(0,1), float2(1,1) };"
    "  float2 corner = c[vid];"
    "  float2 px = Rect.xy + corner * Rect.zw;"
    "  VO o; o.pos = float4(px.x / Vp.x * 2.0 - 1.0, 1.0 - px.y / Vp.y * 2.0, 0.5, 1.0);"
    "  o.uv = corner; return o; }"
    "float4 PSMain(VO i) : SV_TARGET { return T.Sample(S, i.uv); }";

static void D3DReleaseAll();          // ниже, после ресурсов меню
static ULONGLONG g_d3dInitFailTick = 0;

static int D3DInitResourcesCore(IDXGISwapChain* swap);

/// Ресурсы оверлея на устройстве игры. При неудаче (например, устройство уже
/// потеряно) отпускаем всё созданное и 2 с не пробуем снова — не компилировать
/// шейдеры в каждом кадре.
static int D3DInitResources(IDXGISwapChain* swap)
{
    if (g_d3dReady) return 0;
    if (D3DInitResourcesCore(swap) == 0) return 0;
    D3DReleaseAll();
    g_d3dInitFailTick = GetTickCount64();
    return -1;
}

static int D3DInitResourcesCore(IDXGISwapChain* swap)
{
    if (!g_pixels || g_texW <= 0 || g_texH <= 0) return -1;
    if (swap->GetDevice(__uuidof(ID3D11Device), (void**)&g_dev) != S_OK || !g_dev)
        return -1;
    g_dev->GetImmediateContext(&g_ctx);
    if (!g_ctx) return -1;
    g_swap = swap;

    ID3DBlob* code = nullptr;
    if (FAILED(D3DCompile(SHADER_SRC, strlen(SHADER_SRC), "ov", nullptr, nullptr,
                          "VSMain", "vs_4_0", 0, 0, &code, nullptr))) return -1;
    if (FAILED(g_dev->CreateVertexShader(code->GetBufferPointer(),
            code->GetBufferSize(), nullptr, &g_vs))) { code->Release(); return -1; }
    code->Release();
    if (FAILED(D3DCompile(SHADER_SRC, strlen(SHADER_SRC), "ov", nullptr, nullptr,
                          "PSMain", "ps_4_0", 0, 0, &code, nullptr))) return -1;
    if (FAILED(g_dev->CreatePixelShader(code->GetBufferPointer(),
            code->GetBufferSize(), nullptr, &g_ps))) { code->Release(); return -1; }
    code->Release();

    D3D11_BUFFER_DESC cbd = {};
    cbd.ByteWidth = 32; cbd.Usage = D3D11_USAGE_DYNAMIC;
    cbd.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    cbd.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
    if (FAILED(g_dev->CreateBuffer(&cbd, nullptr, &g_cb))) return -1;

    D3D11_TEXTURE2D_DESC td = {};
    td.Width = g_texW; td.Height = g_texH; td.MipLevels = 1; td.ArraySize = 1;
    td.Format = DXGI_FORMAT_B8G8R8A8_UNORM; td.SampleDesc.Count = 1;
    td.Usage = D3D11_USAGE_IMMUTABLE; td.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    D3D11_SUBRESOURCE_DATA sd = { g_pixels, (UINT)(g_texW * 4), 0 };
    if (FAILED(g_dev->CreateTexture2D(&td, &sd, &g_tex))) return -1;
    if (FAILED(g_dev->CreateShaderResourceView(g_tex, nullptr, &g_srv))) return -1;

    D3D11_SAMPLER_DESC sam = {};
    sam.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
    sam.AddressU = sam.AddressV = sam.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
    g_dev->CreateSamplerState(&sam, &g_samp);

    D3D11_BLEND_DESC bd = {};
    bd.RenderTarget[0].BlendEnable = TRUE;
    bd.RenderTarget[0].SrcBlend = D3D11_BLEND_ONE;             // premultiplied
    bd.RenderTarget[0].DestBlend = D3D11_BLEND_INV_SRC_ALPHA;
    bd.RenderTarget[0].BlendOp = D3D11_BLEND_OP_ADD;
    bd.RenderTarget[0].SrcBlendAlpha = D3D11_BLEND_ONE;
    bd.RenderTarget[0].DestBlendAlpha = D3D11_BLEND_INV_SRC_ALPHA;
    bd.RenderTarget[0].BlendOpAlpha = D3D11_BLEND_OP_ADD;
    bd.RenderTarget[0].RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;
    g_dev->CreateBlendState(&bd, &g_blend);

    D3D11_RASTERIZER_DESC rd = {};
    rd.FillMode = D3D11_FILL_SOLID; rd.CullMode = D3D11_CULL_NONE;
    rd.DepthClipEnable = FALSE;
    g_dev->CreateRasterizerState(&rd, &g_rs);

    D3D11_DEPTH_STENCIL_DESC dd = {};
    dd.DepthEnable = FALSE; dd.StencilEnable = FALSE;
    g_dev->CreateDepthStencilState(&dd, &g_ds);

    InterlockedExchange(&g_d3dReady, 1);
    return 0;
}


// Состояние, которое трогаем — снимаем слепок и возвращаем на место.
struct D3DStateBackup
{
    ID3D11RenderTargetView* rtv; ID3D11DepthStencilView* dsv;
    ID3D11BlendState* blend; float bf[4]; UINT mask;
    ID3D11DepthStencilState* depth; UINT stencilRef;
    ID3D11RasterizerState* rs;
    D3D11_VIEWPORT vp[8]; UINT numVp;
    D3D11_RECT sr[8]; UINT numSr;
    ID3D11VertexShader* vs; ID3D11ClassInstance* vsInst[8]; UINT vsNum;
    ID3D11Buffer* cb;
    ID3D11PixelShader* ps; ID3D11ClassInstance* psInst[8]; UINT psNum;
    ID3D11ShaderResourceView* srv; ID3D11SamplerState* samp;
    ID3D11GeometryShader* gs; ID3D11ClassInstance* gsInst[8]; UINT gsNum;
    ID3D11InputLayout* layout; D3D11_PRIMITIVE_TOPOLOGY topo;
    ID3D11Buffer* vb; UINT stride, offset;
    ID3D11Buffer* ib; DXGI_FORMAT ifmt; UINT ioff;
};

static void D3DSave(D3DStateBackup& s)
{
    memset(&s, 0, sizeof s);
    s.numVp = 8; s.numSr = 8; s.vsNum = 8; s.psNum = 8; s.gsNum = 8;
    g_ctx->OMGetRenderTargets(1, &s.rtv, &s.dsv);
    g_ctx->OMGetBlendState(&s.blend, s.bf, &s.mask);
    g_ctx->OMGetDepthStencilState(&s.depth, &s.stencilRef);
    g_ctx->RSGetState(&s.rs);
    g_ctx->RSGetViewports(&s.numVp, s.vp);
    g_ctx->RSGetScissorRects(&s.numSr, s.sr);
    g_ctx->VSGetShader(&s.vs, s.vsInst, &s.vsNum);
    g_ctx->VSGetConstantBuffers(0, 1, &s.cb);
    g_ctx->PSGetShader(&s.ps, s.psInst, &s.psNum);
    g_ctx->PSGetShaderResources(0, 1, &s.srv);
    g_ctx->PSGetSamplers(0, 1, &s.samp);
    g_ctx->GSGetShader(&s.gs, s.gsInst, &s.gsNum);
    g_ctx->IAGetInputLayout(&s.layout);
    g_ctx->IAGetPrimitiveTopology(&s.topo);
    g_ctx->IAGetVertexBuffers(0, 1, &s.vb, &s.stride, &s.offset);
    g_ctx->IAGetIndexBuffer(&s.ib, &s.ifmt, &s.ioff);
}

static void D3DRestore(D3DStateBackup& s)
{
    g_ctx->OMSetRenderTargets(1, &s.rtv, s.dsv);
    g_ctx->OMSetBlendState(s.blend, s.bf, s.mask);
    g_ctx->OMSetDepthStencilState(s.depth, s.stencilRef);
    g_ctx->RSSetState(s.rs);
    g_ctx->RSSetViewports(s.numVp, s.vp);
    g_ctx->RSSetScissorRects(s.numSr, s.sr);
    g_ctx->VSSetShader(s.vs, s.vsInst, s.vsNum);
    g_ctx->VSSetConstantBuffers(0, 1, &s.cb);
    g_ctx->PSSetShader(s.ps, s.psInst, s.psNum);
    g_ctx->PSSetShaderResources(0, 1, &s.srv);
    g_ctx->PSSetSamplers(0, 1, &s.samp);
    g_ctx->GSSetShader(s.gs, s.gsInst, s.gsNum);
    g_ctx->IASetInputLayout(s.layout);
    g_ctx->IASetPrimitiveTopology(s.topo);
    g_ctx->IASetVertexBuffers(0, 1, &s.vb, &s.stride, &s.offset);
    g_ctx->IASetIndexBuffer(s.ib, s.ifmt, s.ioff);

    if (s.rtv) { s.rtv->Release(); s.rtv = nullptr; }
    if (s.dsv) { s.dsv->Release(); s.dsv = nullptr; }
    if (s.blend) { s.blend->Release(); s.blend = nullptr; }
    if (s.depth) { s.depth->Release(); s.depth = nullptr; }
    if (s.rs) { s.rs->Release(); s.rs = nullptr; }
    if (s.vs) { s.vs->Release(); s.vs = nullptr; }
    for (UINT i = 0; i < s.vsNum; i++) if (s.vsInst[i]) { s.vsInst[i]->Release(); s.vsInst[i] = nullptr; }
    if (s.cb) { s.cb->Release(); s.cb = nullptr; }
    if (s.ps) { s.ps->Release(); s.ps = nullptr; }
    for (UINT i = 0; i < s.psNum; i++) if (s.psInst[i]) { s.psInst[i]->Release(); s.psInst[i] = nullptr; }
    if (s.srv) { s.srv->Release(); s.srv = nullptr; }
    if (s.samp) { s.samp->Release(); s.samp = nullptr; }
    if (s.gs) { s.gs->Release(); s.gs = nullptr; }
    for (UINT i = 0; i < s.gsNum; i++) if (s.gsInst[i]) { s.gsInst[i]->Release(); s.gsInst[i] = nullptr; }
    if (s.layout) { s.layout->Release(); s.layout = nullptr; }
    if (s.vb) { s.vb->Release(); s.vb = nullptr; }
    if (s.ib) { s.ib->Release(); s.ib = nullptr; }
}

/// Рисует спрайт srv размером tw×th в точке (x,y) поверх backbuffer'а.
static void DrawQuadD3D(ID3D11RenderTargetView* rtv,
                        ID3D11ShaderResourceView* srv, int tw, int th,
                        float x, float y, float vw, float vh)
{
    if (vw < 8 || vh < 8) return;

    float cbData[8] = { x, y, (float)tw, (float)th, vw, vh, 0.f, 0.f };
    D3D11_MAPPED_SUBRESOURCE m;
    if (FAILED(g_ctx->Map(g_cb, 0, D3D11_MAP_WRITE_DISCARD, 0, &m))) return;
    memcpy(m.pData, cbData, sizeof cbData);
    g_ctx->Unmap(g_cb, 0);

    D3DStateBackup old;
    D3DSave(old);

    g_ctx->OMSetRenderTargets(1, &rtv, nullptr);
    g_ctx->OMSetBlendState(g_blend, nullptr, 0xffffffff);
    g_ctx->OMSetDepthStencilState(g_ds, 0);
    g_ctx->RSSetState(g_rs);
    D3D11_VIEWPORT vp = { 0.f, 0.f, vw, vh, 0.f, 1.f };
    g_ctx->RSSetViewports(1, &vp);
    D3D11_RECT full = { 0, 0, (LONG)vw, (LONG)vh };
    g_ctx->RSSetScissorRects(1, &full);
    g_ctx->VSSetShader(g_vs, nullptr, 0);
    g_ctx->VSSetConstantBuffers(0, 1, &g_cb);
    g_ctx->PSSetShader(g_ps, nullptr, 0);
    g_ctx->PSSetShaderResources(0, 1, &srv);
    g_ctx->PSSetSamplers(0, 1, &g_samp);
    g_ctx->IASetInputLayout(nullptr);
    g_ctx->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
    g_ctx->IASetVertexBuffers(0, 0, nullptr, nullptr, nullptr);
    g_ctx->IASetIndexBuffer(nullptr, DXGI_FORMAT_UNKNOWN, 0);
    g_ctx->Draw(4, 0);

    D3DRestore(old);
}

// ------------------------- захват кадра (SHOT) -----------------------------

static void CaptureD3D(IDXGISwapChain* swap)
{
    if (InterlockedExchange(&g_shotReq, 0) == 0) return;

    bool captured = false;
    int capW = 0, capH = 0;
    bool capSwapRB = false;
    bool mapped = false;
    ID3D11Device* dev = nullptr;
    ID3D11DeviceContext* ctx = nullptr;
    ID3D11Texture2D *back = nullptr, *resolved = nullptr, *stag = nullptr;
    uint8_t* buf = nullptr;

    __try
    {
        do
        {
            if (FAILED(swap->GetDevice(__uuidof(ID3D11Device), (void**)&dev)) || !dev) break;
            dev->GetImmediateContext(&ctx);
            if (!ctx) break;
            if (FAILED(swap->GetBuffer(0, __uuidof(ID3D11Texture2D), (void**)&back)) || !back) break;

            D3D11_TEXTURE2D_DESC d;
            back->GetDesc(&d);
            if (d.Width < 8 || d.Height < 8 || d.Width > 16384 || d.Height > 16384) break;
            bool swapRB = (d.Format == DXGI_FORMAT_R8G8B8A8_UNORM ||
                           d.Format == DXGI_FORMAT_R8G8B8A8_UNORM_SRGB);
            bool bgra = (d.Format == DXGI_FORMAT_B8G8R8A8_UNORM ||
                         d.Format == DXGI_FORMAT_B8G8R8A8_UNORM_SRGB);
            if (!swapRB && !bgra) break;   // HDR/10bit — не поддерживаем

            ID3D11Texture2D* src = back;
            if (d.SampleDesc.Count > 1)      // MSAA → resolve
            {
                D3D11_TEXTURE2D_DESC rd = d;
                rd.SampleDesc.Count = 1; rd.SampleDesc.Quality = 0;
                rd.Usage = D3D11_USAGE_DEFAULT; rd.BindFlags = 0;
                rd.CPUAccessFlags = 0; rd.MiscFlags = 0;
                if (FAILED(dev->CreateTexture2D(&rd, nullptr, &resolved))) break;
                ctx->ResolveSubresource(resolved, 0, back, 0, d.Format);
                src = resolved;
            }

            D3D11_TEXTURE2D_DESC sd2 = d;
            sd2.SampleDesc.Count = 1; sd2.SampleDesc.Quality = 0;
            sd2.Usage = D3D11_USAGE_STAGING; sd2.BindFlags = 0;
            sd2.CPUAccessFlags = D3D11_CPU_ACCESS_READ; sd2.MiscFlags = 0;
            if (FAILED(dev->CreateTexture2D(&sd2, nullptr, &stag))) break;
            ctx->CopyResource(stag, src);

            D3D11_MAPPED_SUBRESOURCE m;
            if (FAILED(ctx->Map(stag, 0, D3D11_MAP_READ, 0, &m))) break;
            mapped = true;
            int w = (int)d.Width, h = (int)d.Height;
            size_t rowBytes = (size_t)w * 4;
            buf = (uint8_t*)HeapAlloc(GetProcessHeap(), 0, rowBytes * (size_t)h);
            if (buf)
            {
                for (int y = 0; y < h; y++)
                    memcpy(buf + (size_t)y * rowBytes,
                           (const uint8_t*)m.pData + (size_t)y * m.RowPitch, rowBytes);
                capW = w;
                capH = h;
                capSwapRB = swapRB;
                captured = true;
            }
            ctx->Unmap(stag, 0);
            mapped = false;
        }
        while (0);
    }
    __except (EXCEPTION_EXECUTE_HANDLER) { }

    if (mapped && ctx && stag) ctx->Unmap(stag, 0);
    if (stag) { stag->Release(); stag = nullptr; }
    if (resolved) { resolved->Release(); resolved = nullptr; }
    if (back) { back->Release(); back = nullptr; }
    if (ctx) { ctx->Release(); ctx = nullptr; }
    if (dev) { dev->Release(); dev = nullptr; }

    if (captured && buf)
        SubmitShot(buf, capW, capH, capW * 4, capSwapRB);
    else
    {
        if (buf) HeapFree(GetProcessHeap(), 0, buf);
        SubmitShot(nullptr, 0, 0, 0, false);
    }
}

// ------------------------- OpenGL -------------------------

typedef BOOL (WINAPI* PFN_wglSwapBuffers)(HDC);
static PFN_wglSwapBuffers OrigWglSwap = nullptr;
static GLuint g_glTex = 0;

typedef void    (APIENTRY* PFN_UseProgram)(GLuint);
typedef GLuint  (APIENTRY* PFN_CreateShader)(GLenum);
typedef void    (APIENTRY* PFN_DeleteShader)(GLuint);
typedef void    (APIENTRY* PFN_ShaderSource)(GLuint, GLsizei, const char**, const GLint*);
typedef void    (APIENTRY* PFN_CompileShader)(GLuint);
typedef GLuint  (APIENTRY* PFN_CreateProgram)();
typedef void    (APIENTRY* PFN_AttachShader)(GLuint, GLuint);
typedef void    (APIENTRY* PFN_LinkProgram)(GLuint);
typedef void    (APIENTRY* PFN_GenVertexArrays)(GLsizei, GLuint*);
typedef void    (APIENTRY* PFN_BindVertexArray)(GLuint);
typedef void    (APIENTRY* PFN_GenBuffers)(GLsizei, GLuint*);
typedef void    (APIENTRY* PFN_BindBuffer)(GLenum, GLuint);
typedef void    (APIENTRY* PFN_BufferData)(GLenum, ptrdiff_t, const void*, GLenum);
typedef void    (APIENTRY* PFN_EnableVertexAttribArray)(GLuint);
typedef void    (APIENTRY* PFN_VertexAttribPointer)(GLuint, GLint, GLenum, GLboolean, GLsizei, const void*);
typedef void    (APIENTRY* PFN_Uniform4f)(GLint, GLfloat, GLfloat, GLfloat, GLfloat);
typedef void    (APIENTRY* PFN_Uniform2f)(GLint, GLfloat, GLfloat);
typedef void    (APIENTRY* PFN_Uniform1i)(GLint, GLint);
typedef GLint   (APIENTRY* PFN_GetUniformLocation)(GLuint, const char*);
typedef void    (APIENTRY* PFN_GetShaderiv)(GLuint, GLenum, GLint*);
typedef void    (APIENTRY* PFN_GetProgramiv)(GLuint, GLenum, GLint*);
typedef void    (APIENTRY* PFN_ActiveTexture)(GLenum);

static PFN_UseProgram              pUseProgram;
static PFN_CreateShader            pCreateShader;
static PFN_DeleteShader            pDeleteShader;
static PFN_ShaderSource            pShaderSource;
static PFN_CompileShader           pCompileShader;
static PFN_CreateProgram           pCreateProgram;
static PFN_AttachShader            pAttachShader;
static PFN_LinkProgram             pLinkProgram;
static PFN_GenVertexArrays         pGenVertexArrays;
static PFN_BindVertexArray         pBindVertexArray;
static PFN_GenBuffers              pGenBuffers;
static PFN_BindBuffer              pBindBuffer;
static PFN_BufferData              pBufferData;
static PFN_EnableVertexAttribArray pEnableVertexAttribArray;
static PFN_VertexAttribPointer     pVertexAttribPointer;
static PFN_Uniform4f               pUniform4f;
static PFN_Uniform2f               pUniform2f;
static PFN_Uniform1i               pUniform1i;
static PFN_GetUniformLocation      pGetUniformLocation;
static PFN_ActiveTexture           pActiveTexture;

static void CaptureGL(HDC hdc)
{
    if (InterlockedExchange(&g_shotReq, 0) == 0) return;

    bool captured = false;
    int W = 0, H = 0;
    uint8_t* buf = nullptr;
    uint8_t* rowTmp = nullptr;
    __try
    {
        HWND w = WindowFromDC(hdc);
        RECT rc;
        if (w && GetClientRect(w, &rc))
        {
            W = rc.right - rc.left;
            H = rc.bottom - rc.top;
        }
        if (W >= 8 && H >= 8 && W <= 16384 && H <= 16384)
        {
            size_t rowBytes = (size_t)W * 4;
            buf = (uint8_t*)HeapAlloc(GetProcessHeap(), 0, rowBytes * (size_t)H);
            if (buf)
            {
                GLint oldRb = GL_BACK;
                GLint oldAlign = 4, oldRowLen = 0, oldSkipPix = 0, oldSkipRows = 0, oldPbo = 0;
                glGetIntegerv(GL_READ_BUFFER, &oldRb);
                glGetIntegerv(GL_PACK_ALIGNMENT, &oldAlign);
                glGetIntegerv(GL_PACK_ROW_LENGTH, &oldRowLen);
                glGetIntegerv(GL_PACK_SKIP_PIXELS, &oldSkipPix);
                glGetIntegerv(GL_PACK_SKIP_ROWS, &oldSkipRows);
                if (pBindBuffer)
                {
                    glGetIntegerv(GL_PIXEL_PACK_BUFFER_BINDING, &oldPbo);
                    if (oldPbo) pBindBuffer(GL_PIXEL_PACK_BUFFER, 0);
                }

                glReadBuffer(GL_BACK);
                glPixelStorei(GL_PACK_ALIGNMENT, 4);
                glPixelStorei(GL_PACK_ROW_LENGTH, 0);
                glPixelStorei(GL_PACK_SKIP_PIXELS, 0);
                glPixelStorei(GL_PACK_SKIP_ROWS, 0);
                glReadPixels(0, 0, W, H, GL_BGRA, GL_UNSIGNED_BYTE, buf);

                if (pBindBuffer && oldPbo) pBindBuffer(GL_PIXEL_PACK_BUFFER, (GLuint)oldPbo);
                glPixelStorei(GL_PACK_ROW_LENGTH, oldRowLen);
                glPixelStorei(GL_PACK_SKIP_PIXELS, oldSkipPix);
                glPixelStorei(GL_PACK_SKIP_ROWS, oldSkipRows);
                glPixelStorei(GL_PACK_ALIGNMENT, oldAlign);
                glReadBuffer(oldRb);

                // Переворот строк (OpenGL bottom-up -> top-down) в памяти без GDI+/диска.
                rowTmp = (uint8_t*)HeapAlloc(GetProcessHeap(), 0, rowBytes);
                if (rowTmp)
                {
                    for (int y = 0; y < H / 2; y++)
                    {
                        uint8_t* top = buf + (size_t)y * rowBytes;
                        uint8_t* bot = buf + (size_t)(H - 1 - y) * rowBytes;
                        memcpy(rowTmp, top, rowBytes);
                        memcpy(top, bot, rowBytes);
                        memcpy(bot, rowTmp, rowBytes);
                    }
                    HeapFree(GetProcessHeap(), 0, rowTmp);
                    rowTmp = nullptr;
                    captured = true;
                }
            }
        }
    }
    __except (EXCEPTION_EXECUTE_HANDLER) { }

    if (rowTmp) HeapFree(GetProcessHeap(), 0, rowTmp);
    if (captured && buf)
        SubmitShot(buf, W, H, W * 4, false);
    else
    {
        if (buf) HeapFree(GetProcessHeap(), 0, buf);
        SubmitShot(nullptr, 0, 0, 0, false);
    }
}

// ------------------------- GL: современный путь (core profile) -------------
// RenPy 8.x и прочие современные игры создают core-контекст — glBegin/glEnd
// там невалидны (GL_INVALID_OPERATION). Рисуем через шейдер+VBO+VAO,
// функции GL 3.x+ добываем через wglGetProcAddress.

static GLuint g_glProg = 0, g_glVao = 0, g_glVbo = 0;
static GLint  g_uRect = -1, g_uVp = -1;
static int    g_glModern = -1;          // -1 не пробовали, 0 нет, 1 есть

static const char* GL_VS =
    "#version 130\n"
    "in vec2 P; in vec2 T; out vec2 uv;"
    "uniform vec4 R; uniform vec2 V;"
    "void main(){vec2 q=R.xy+P*R.zw;"
    " gl_Position=vec4(q.x/V.x*2.0-1.0,1.0-q.y/V.y*2.0,0.0,1.0); uv=T;}";
static const char* GL_FS =
    "#version 130\n"
    "in vec2 uv; out vec4 o; uniform sampler2D S;"
    "void main(){o=texture(S,uv);}";

static int GLModernInit()
{
    if (g_glModern >= 0) return g_glModern;

    #define R(n) p##n = (PFN_##n)wglGetProcAddress("gl"#n); if (!p##n) { g_glModern = 0; return 0; }
    R(UseProgram) R(CreateShader) R(DeleteShader) R(ShaderSource) R(CompileShader)
    R(CreateProgram) R(AttachShader) R(LinkProgram) R(GenVertexArrays)
    R(BindVertexArray) R(GenBuffers) R(BindBuffer) R(BufferData)
    R(EnableVertexAttribArray) R(VertexAttribPointer) R(Uniform4f)
    R(Uniform2f) R(Uniform1i) R(GetUniformLocation) R(ActiveTexture)
    #undef R

    GLuint vs = pCreateShader(GL_VERTEX_SHADER);
    pShaderSource(vs, 1, &GL_VS, NULL);
    pCompileShader(vs);
    GLuint fs = pCreateShader(GL_FRAGMENT_SHADER);
    pShaderSource(fs, 1, &GL_FS, NULL);
    pCompileShader(fs);
    g_glProg = pCreateProgram();
    pAttachShader(g_glProg, vs);
    pAttachShader(g_glProg, fs);
    pLinkProgram(g_glProg);
    pDeleteShader(vs);
    pDeleteShader(fs);
    g_uRect = pGetUniformLocation(g_glProg, "R");
    g_uVp   = pGetUniformLocation(g_glProg, "V");

    GLint oldVao = 0, oldBuf = 0;
    glGetIntegerv(GL_VERTEX_ARRAY_BINDING, &oldVao);
    glGetIntegerv(GL_ARRAY_BUFFER_BINDING, &oldBuf);

    pGenVertexArrays(1, &g_glVao);
    pBindVertexArray(g_glVao);
    pGenBuffers(1, &g_glVbo);
    pBindBuffer(GL_ARRAY_BUFFER, g_glVbo);
    static const float verts[16] = {
        0,0, 0,0,   1,0, 1,0,   0,1, 0,1,   1,1, 1,1 };
    pBufferData(GL_ARRAY_BUFFER, sizeof verts, verts, GL_STATIC_DRAW);
    pEnableVertexAttribArray(0);
    pVertexAttribPointer(0, 2, GL_FLOAT, GL_FALSE, 16, (const void*)0);
    pEnableVertexAttribArray(1);
    pVertexAttribPointer(1, 2, GL_FLOAT, GL_FALSE, 16, (const void*)8);
    pBindVertexArray((GLuint)oldVao);
    pBindBuffer(GL_ARRAY_BUFFER, (GLuint)oldBuf);

    g_glModern = (g_glProg && g_glVao && g_uRect >= 0) ? 1 : 0;
    return g_glModern;
}

/// Рисует текстуру tw×th в точке (x,y) — современный GL-путь.
static void DrawSpriteGLModern(GLuint tex, int tw, int th, float x, float y,
                               int vw, int vh)
{
    if (!GLModernInit()) return;

    GLint oldProg = 0, oldVao = 0, oldBuf = 0, oldActiveTex = GL_TEXTURE0, oldTex = 0;
    GLboolean oldBlend = glIsEnabled(GL_BLEND);
    GLboolean oldDepth = glIsEnabled(GL_DEPTH_TEST);
    GLboolean oldSciss = glIsEnabled(GL_SCISSOR_TEST);
    glGetIntegerv(GL_CURRENT_PROGRAM, &oldProg);
    glGetIntegerv(GL_VERTEX_ARRAY_BINDING, &oldVao);
    glGetIntegerv(GL_ARRAY_BUFFER_BINDING, &oldBuf);
    glGetIntegerv(GL_ACTIVE_TEXTURE, &oldActiveTex);

    pActiveTexture(GL_TEXTURE0);
    glGetIntegerv(GL_TEXTURE_BINDING_2D, &oldTex);

    pUseProgram(g_glProg);
    pBindVertexArray(g_glVao);
    glEnable(GL_BLEND);
    glBlendFunc(GL_ONE, GL_ONE_MINUS_SRC_ALPHA);
    glDisable(GL_DEPTH_TEST);
    glDisable(GL_SCISSOR_TEST);
    glBindTexture(GL_TEXTURE_2D, tex);
    pUniform4f(g_uRect, x, y, (float)tw, (float)th);
    pUniform2f(g_uVp, (float)vw, (float)vh);
    glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);

    glBindTexture(GL_TEXTURE_2D, (GLuint)oldTex);
    pActiveTexture((GLenum)oldActiveTex);
    pUseProgram((GLuint)oldProg);
    pBindVertexArray((GLuint)oldVao);
    pBindBuffer(GL_ARRAY_BUFFER, (GLuint)oldBuf);
    if (oldBlend) glEnable(GL_BLEND); else glDisable(GL_BLEND);
    if (oldDepth) glEnable(GL_DEPTH_TEST); else glDisable(GL_DEPTH_TEST);
    if (oldSciss) glEnable(GL_SCISSOR_TEST); else glDisable(GL_SCISSOR_TEST);
}

/// Рисует текстуру tw×th в точке (x,y) поверх GL-кадра (screen coords).
/// Современный путь при возможности, иначе — immediate-mode fallback.
static void DrawSpriteGL(GLuint tex, int tw, int th, float x, float y,
                         int vw, int vh)
{
    if (GLModernInit()) { DrawSpriteGLModern(tex, tw, th, x, y, vw, vh); return; }

    glPushAttrib(GL_ALL_ATTRIB_BITS);
    glPushClientAttrib(GL_CLIENT_ALL_ATTRIB_BITS);

    glEnable(GL_TEXTURE_2D);
    glBindTexture(GL_TEXTURE_2D, tex);
    glEnable(GL_BLEND);
    glBlendFunc(GL_ONE, GL_ONE_MINUS_SRC_ALPHA);   // premultiplied
    glDisable(GL_DEPTH_TEST);
    glDisable(GL_LIGHTING);
    glDisable(GL_SCISSOR_TEST);
    glDisable(GL_CULL_FACE);
    glColor4f(1.f, 1.f, 1.f, 1.f);

    glMatrixMode(GL_PROJECTION);
    glPushMatrix();
    glLoadIdentity();
    glOrtho(0, vw, vh, 0, -1, 1);                  // top-left origin
    glMatrixMode(GL_MODELVIEW);
    glPushMatrix();
    glLoadIdentity();

    float x2 = x + tw, y2 = y + th;
    glBegin(GL_QUADS);
    glTexCoord2f(0, 0); glVertex2f(x,  y);
    glTexCoord2f(1, 0); glVertex2f(x2, y);
    glTexCoord2f(1, 1); glVertex2f(x2, y2);
    glTexCoord2f(0, 1); glVertex2f(x,  y2);
    glEnd();

    glMatrixMode(GL_MODELVIEW);  glPopMatrix();
    glMatrixMode(GL_PROJECTION); glPopMatrix();
    glPopClientAttrib();
    glPopAttrib();
}

// ------------------------- Ren'Py: агент и меню -------------------------
//
// Меню оверлея рисует сама игра: агент nl_agent.py (лежит рядом с DLL) работает
// внутри Ren'Py и показывает меню своим Displayable в отдельном контексте.
// DLL только:
//  - определяет, что игра на Ren'Py;
//  - перехватывает клавиши меню (Shift+Tab, если в настройках лаунчера не заданы
//    другие) своей оконной процедурой поверх процедуры игры (в Ren'Py Tab —
//    переключатель пропуска, а Shift при этом не учитывается) и передаёт
//    агенту команду «menu»;
//  - доставляет агенту команды лаунчера и возвращает ответы.
// В играх не на Ren'Py меню нет, и клавиши меню уходят игре нетронутыми.

static volatile LONG g_isRenPy = -1;            // -1 ещё не знаем, 0 нет, 1 да
static volatile LONG g_agentLoaded = 0;         // агент хотя бы раз загружен
static volatile LONG g_menuReq = 0;             // нажаты клавиши меню — передать агенту
// Клавиши меню одним числом: код клавиши | модификаторы << 16 (1 Ctrl, 2 Alt, 4 Shift).
// Меняет команда KEYS из потока pipe, читают оконная процедура игры и AgentThread.
static volatile LONG g_menuKey = VK_TAB | (4 << 16);
static HWND   g_subHwnd = NULL;                 // окно, где стоит наша оконная процедура
static const WCHAR* NL_ORIG_PROC = L"NL.OVL.OrigWndProc";
static volatile LONG g_swallowVk = 0;           // нажатие этой клавиши проглочено — глотаем и отпускание
static CRITICAL_SECTION g_agentCs;              // загрузка агента — по одному потоку
static CRITICAL_SECTION g_slotCs;               // выдача/возврат слотов ответов агента

// ------------------------- embedded Python (Ren'Py) -----------------------
// Ren'Py — embedded Python (py2.7 у RenPy 7 / py3 у RenPy 8) внутри процесса
// игры. Его C-API доступен из загруженного python*.dll.
//
// Ren'Py не потокобезопасен, поэтому игровое состояние меняет только его
// главный поток: агент ставит «насос» в config.periodic_callbacks (Ren'Py
// вызывает их раз в 50 мс, пока ждёт ввода), а мы лишь кладём команды в очередь.
// Из своих потоков напрямую выполняем только безопасные мелочи (WakeGame,
// проверка sys.modules, загрузка модуля агента).

#define PYRC_NO_PYTHON  (-1)   // в процессе нет python*.dll
#define PYRC_NO_SYMBOLS (-2)   // нет нужных функций C-API
#define PYRC_NOT_READY  (-3)   // интерпретатор или игра ещё не готовы
#define PYRC_NOT_RENPY  (-4)   // это не Ren'Py (или он ещё грузится)
#define PYRC_TIMEOUT    (-5)   // игра не выполнила команду вовремя
#define PYRC_EXCEPTION  (-6)   // исключение в коде (трассировка в %TEMP%\nl_overlay.log)
#define PYRC_NO_AGENT   (-7)   // рядом с DLL нет nl_agent.py

static HMODULE g_py = NULL;    // python*.dll — грузится вместе с игрой и не выгружается

static HMODULE FindPython()
{
    HMODULE cached = (HMODULE)InterlockedCompareExchangePointer((PVOID*)&g_py, NULL, NULL);
    if (cached) return cached;
    // Имя модуля у разных сборок разное: python39.dll, libpython3.12.dll
    // (RenPy 8.5), python27.dll (RenPy 7). Ищем по подстроке "python" и
    // проверяем наличие обязательных экспортов (отсекаем заглушку python3.dll).
    HMODULE mods[512]; DWORD need = 0;
    if (!EnumProcessModules(GetCurrentProcess(), mods, sizeof mods, &need))
        return NULL;
    int count = (int)(need / sizeof(HMODULE));
    if (count > 512) count = 512;
    for (int i = 0; i < count; i++)
    {
        WCHAR base[MAX_PATH];
        if (GetModuleBaseNameW(GetCurrentProcess(), mods[i], base, MAX_PATH) == 0)
            continue;
        WCHAR low[MAX_PATH];
        int j;
        for (j = 0; base[j] && j < MAX_PATH - 1; j++)
            low[j] = (WCHAR)tolower(base[j]);
        low[j] = 0;
        if (wcsstr(low, L"python") && wcsstr(low, L".dll")
            && !wcsstr(low, L"librenpython")    // librenpython — не интерпретатор
            && lstrcmpW(low, L"python3.dll") != 0)
        {
            if (GetProcAddress(mods[i], "Py_IsInitialized")
                && GetProcAddress(mods[i], "PyGILState_Ensure")
                && GetProcAddress(mods[i], "PyGILState_Release")
                && GetProcAddress(mods[i], "PyRun_SimpleString"))
            {
                InterlockedExchangePointer((PVOID*)&g_py, mods[i]);
                return mods[i];
            }
        }
    }
    return NULL;
}

/// Выполняет Python-код прямо в текущем потоке (под GIL). 0 — ок, иначе PYRC_*.
/// Только для потокобезопасных мелочей: состояние игры меняет агент.
static int RunPython(const char* code)
{
    if (InterlockedCompareExchange(&g_shuttingDown, 0, 0) != 0)
        return PYRC_NOT_READY;

    HMODULE py = FindPython();
    if (!py) return PYRC_NO_PYTHON;

    typedef int   (*PFN_IsInit)();
    typedef int   (*PFN_IsFin)();
    typedef int   (*PFN_Ensure)();
    typedef void  (*PFN_Release)(int);
    typedef int   (*PFN_RunStr)(const char*);

    PFN_IsInit  isInit  = (PFN_IsInit) GetProcAddress(py, "Py_IsInitialized");
    PFN_Ensure  ensure  = (PFN_Ensure) GetProcAddress(py, "PyGILState_Ensure");
    PFN_Release release = (PFN_Release)GetProcAddress(py, "PyGILState_Release");
    PFN_RunStr  run     = (PFN_RunStr) GetProcAddress(py, "PyRun_SimpleString");
    if (!isInit || !ensure || !release || !run) return PYRC_NO_SYMBOLS;
    // GIL до инициализации или во время финализации интерпретатора брать нельзя — процесс упадёт.
    if (!isInit()) return PYRC_NOT_READY;
    PFN_IsFin isFin = (PFN_IsFin)GetProcAddress(py, "Py_IsFinalizing");
    if (!isFin) isFin = (PFN_IsFin)GetProcAddress(py, "_Py_IsFinalizing");
    if (isFin && isFin()) return PYRC_NOT_READY;
    if (InterlockedCompareExchange(&g_shuttingDown, 0, 0) != 0)
        return PYRC_NOT_READY;

    int state = ensure();
    int rc = run(code);
    release(state);
    return rc == 0 ? 0 : PYRC_EXCEPTION;
}

/// Hex-запись байтов в конец строки (никаких проблем с кавычками и кодировкой).
static char* AppendHex(char* dst, const char* src, size_t len)
{
    static const char hexd[] = "0123456789abcdef";
    for (size_t i = 0; i < len; i++)
    {
        unsigned char c = (unsigned char)src[i];
        *dst++ = hexd[c >> 4];
        *dst++ = hexd[c & 15];
    }
    *dst = 0;
    return dst;
}

// Загрузчик агента. Выполняется в нашем потоке под GIL и делает только безопасное:
// читает nl_agent.py, исполняет тело модуля (одни определения) и ставит насос
// в config.periodic_callbacks. Повторный вызов дёшев: насос на месте — выход.
// После перезагрузки скрипта Ren'Py пересоздаёт config — агент ставится заново.
// Итог пишет в переменную по адресу st: 1 — агент на месте, 2 — игра ещё грузится.
static const char* PY_LOADER =
    "def _nl_load(path_hex, st):\n"
    "    import sys, ctypes\n"
    "    import renpy\n"
    "    if getattr(renpy.game, 'interface', None) is None:\n"
    "        ctypes.c_long.from_address(st).value = 2\n"
    "        return\n"
    "    cfg = renpy.config\n"
    "    m = sys.modules.get('_nl')\n"
    "    if m is None or not m.installed(cfg):\n"
    "        import binascii, io, types\n"
    "        path = binascii.unhexlify(path_hex).decode('utf-8')\n"
    "        f = io.open(path, 'rb')\n"
    "        try:\n"
    "            src = f.read()\n"
    "        finally:\n"
    "            f.close()\n"
    "        if src[:3] == b'\\xef\\xbb\\xbf':\n"
    "            src = src[3:]\n"
    "        m = types.ModuleType('_nl')\n"
    "        m.__file__ = path\n"
    "        eval(compile(src, 'nl_agent.py', 'exec'), m.__dict__)\n"
    "        sys.modules['_nl'] = m\n"
    "        m.install(cfg)\n"
    "    ctypes.c_long.from_address(st).value = 1\n";

/// Загружает агента в игру, если его там ещё нет. 0 — агент на месте, иначе PYRC_*.
static int AgentEnsure()
{
    WCHAR path[MAX_PATH];
    int pathLen = swprintf_s(path, MAX_PATH, L"%s%s", g_dllDir, L"nl_agent.py");
    if (pathLen <= 0 || pathLen >= MAX_PATH) return PYRC_NO_AGENT;
    if (GetFileAttributesW(path) == INVALID_FILE_ATTRIBUTES) return PYRC_NO_AGENT;

    char utf8[MAX_PATH * 4];
    int n = WideCharToMultiByte(CP_UTF8, 0, path, -1, utf8, sizeof utf8, NULL, NULL);
    if (n <= 1) return PYRC_NO_AGENT;

    // Загрузку могут запросить два потока сразу (служебный и pipe) — по очереди.
    static volatile LONG status;
    static char stmt[4096 + MAX_PATH * 8];
    EnterCriticalSection(&g_agentCs);

    InterlockedExchange(&status, 0);
    size_t pos = strlen(PY_LOADER);
    if (pos + 64 + (size_t)(n - 1) * 2 + 64 >= sizeof stmt)
    {
        LeaveCriticalSection(&g_agentCs);
        return PYRC_NO_AGENT;
    }
    memcpy(stmt, PY_LOADER, pos);
    int added = _snprintf_s(stmt + pos, sizeof stmt - pos, _TRUNCATE, "_nl_load('");
    if (added < 0)
    {
        LeaveCriticalSection(&g_agentCs);
        return PYRC_EXCEPTION;
    }
    pos += (size_t)added;
    char* end = AppendHex(stmt + pos, utf8, (size_t)n - 1);
    _snprintf_s(end, sizeof stmt - (size_t)(end - stmt), _TRUNCATE, "', %llu)\ndel _nl_load\n",
                (unsigned long long)(uintptr_t)&status);
    int rc = RunPython(stmt);
    LONG st = InterlockedCompareExchange(&status, 0, 0);
    LeaveCriticalSection(&g_agentCs);

    if (rc == PYRC_EXCEPTION) return st == 1 ? 0 : PYRC_NOT_RENPY;
    if (rc != 0) return rc;
    if (st == 2) return PYRC_NOT_READY;
    if (st != 1) return PYRC_NOT_RENPY;
    InterlockedExchange(&g_agentLoaded, 1);
    return 0;
}

// Слоты ответов: агент пишет в них через ctypes, когда команда выполнена.
// Состояния inUse: 0 — свободен, 1 — занят активным вызовом, 2 — брошен по таймауту
// (не переиспользуется, пока Python не выставит done == 1, чтобы запоздалый ответ
// не перезаписал чужой активный слот).
#define AGENT_TEXT_CAP 16384
#define PY_SLOT_COUNT  16
struct PySlot
{
    volatile LONG inUse;
    volatile LONG gen;
    volatile LONG done;
    volatile LONG result;
    char text[AGENT_TEXT_CAP];
};
static PySlot g_pySlots[PY_SLOT_COUNT];
static LONG   g_pyNextIdx = 0;

static PySlot* AcquirePySlot(LONG* outGen)
{
    EnterCriticalSection(&g_slotCs);
    // Сначала освобождаем брошенные слоты, в которые Python уже успел дописать ответ.
    for (int i = 0; i < PY_SLOT_COUNT; i++)
    {
        if (g_pySlots[i].inUse == 2 && InterlockedCompareExchange(&g_pySlots[i].done, 0, 0) == 1)
            g_pySlots[i].inUse = 0;
    }

    PySlot* picked = NULL;
    for (int k = 0; k < PY_SLOT_COUNT; k++)
    {
        int idx = (g_pyNextIdx + k) % PY_SLOT_COUNT;
        if (g_pySlots[idx].inUse == 0)
        {
            g_pyNextIdx = (idx + 1) % PY_SLOT_COUNT;
            picked = &g_pySlots[idx];
            picked->inUse = 1;
            picked->gen++;
            if (outGen) *outGen = picked->gen;
            InterlockedExchange(&picked->done, 0);
            InterlockedExchange(&picked->result, 0);
            picked->text[0] = 0;
            break;
        }
    }
    LeaveCriticalSection(&g_slotCs);
    return picked;
}

static void ReleasePySlot(PySlot* s, LONG expectedGen, bool abandoned)
{
    if (!s) return;
    EnterCriticalSection(&g_slotCs);
    if (s->gen == expectedGen)
    {
        if (abandoned && InterlockedCompareExchange(&s->done, 0, 0) == 0)
            s->inUse = 2; // ждём, пока Python допишет ответ
        else
            s->inUse = 0;
    }
    LeaveCriticalSection(&g_slotCs);
}

/// Кладёт команду в очередь агента; её выполнит главный поток Ren'Py.
/// kind: "py" — Python-код, "cmd" — команда агента (menu, state, set, do).
/// timeoutMs = 0 — не ждать ответа. Возвращает код ответа (>= 0) или PYRC_*;
/// текст ответа (UTF-8) — в reply.
static int AgentCall(const char* kind, const char* payload, DWORD timeoutMs,
                     char* reply, int replyCap)
{
    if (reply && replyCap > 0) reply[0] = 0;
    if (InterlockedCompareExchange(&g_shuttingDown, 0, 0) != 0) return PYRC_NOT_READY;
    int rc = AgentEnsure();
    if (rc != 0) return rc;

    PySlot* s = NULL;
    LONG slotGen = 0;
    if (timeoutMs)
    {
        s = AcquirePySlot(&slotGen);
        if (!s) return PYRC_TIMEOUT;
    }

    size_t len = strlen(payload);
    size_t cap = len * 2 + 320;
    char* stmt = (char*)HeapAlloc(GetProcessHeap(), 0, cap);
    if (!stmt)
    {
        ReleasePySlot(s, slotGen, false);
        return PYRC_EXCEPTION;
    }
    int pos = _snprintf_s(stmt, cap, _TRUNCATE,
        "import sys, binascii\nsys.modules['_nl'].q.append(('%s', binascii.unhexlify('", kind);
    if (pos < 0 || (size_t)pos + len * 2 + 128 >= cap)
    {
        HeapFree(GetProcessHeap(), 0, stmt);
        ReleasePySlot(s, slotGen, false);
        return PYRC_EXCEPTION;
    }
    char* end = AppendHex(stmt + pos, payload, len);
    _snprintf_s(end, cap - (size_t)(end - stmt), _TRUNCATE, "'), %llu, %llu, %llu, %d))\n",
                (unsigned long long)(uintptr_t)(s ? &s->done : NULL),
                (unsigned long long)(uintptr_t)(s ? &s->result : NULL),
                (unsigned long long)(uintptr_t)(s ? s->text : NULL),
                s ? AGENT_TEXT_CAP : 0);
    rc = RunPython(stmt);
    HeapFree(GetProcessHeap(), 0, stmt);
    if (rc != 0)
    {
        ReleasePySlot(s, slotGen, false);
        return PYRC_NOT_RENPY;
    }
    if (!s) return 0;

    ULONGLONG t0 = GetTickCount64();
    while (InterlockedCompareExchange(&s->done, 0, 0) == 0)
    {
        if (InterlockedCompareExchange(&g_shuttingDown, 0, 0) != 0
            || GetTickCount64() - t0 > timeoutMs)
        {
            ReleasePySlot(s, slotGen, true);
            return PYRC_TIMEOUT;
        }
        if (g_stopEvent)
        {
            if (WaitForSingleObject(g_stopEvent, 15) != WAIT_TIMEOUT)
            {
                ReleasePySlot(s, slotGen, true);
                return PYRC_TIMEOUT;
            }
        }
        else
            Sleep(15);
    }
    if (reply && replyCap > 0) lstrcpynA(reply, s->text, replyCap);
    int res = (int)InterlockedCompareExchange(&s->result, 0, 0);
    ReleasePySlot(s, slotGen, false);
    return res;
}

// Разбудить event-driven игру: Win32-kick + Python REDRAW (Ren'Py).
// Ren'Py игнорирует WM_PAINT сам по себе — спим пока не придёт событие.
// pygame.event.post (SDL_PushEvent) потокобезопасен — можно из своего потока.
static void WakeGame()
{
    KickWindow();
    if (InterlockedCompareExchange(&g_isRenPy, 0, 0) == 1)
    {
        const char* wake =
            "import renpy\n"
            "_nl_if = getattr(renpy.game, 'interface', None)\n"
            "if _nl_if is not None:\n"
            "    _nl_if.force_redraw = True\n"
            "    _nl_ev = getattr(_nl_if, 'redraw_event', None)\n"
            "    if _nl_ev is not None:\n"
            "        try:\n"
            "            import pygame_sdl2 as _nl_pg\n"
            "        except ImportError:\n"
            "            import pygame as _nl_pg\n"
            "        _nl_pg.event.post(_nl_ev)\n"
            "del _nl_if\n";
        RunPython(wake);
    }
}

/// Ren'Py ли в процессе. Меню и перехват ввода включаются только для него.
static void DetectRenPy(int attempt)
{
    if (!FindPython())
    {
        if (attempt >= 30) InterlockedExchange(&g_isRenPy, 0);   // не Python-игра
        return;
    }
    int rc = RunPython("import sys\nif 'renpy.config' not in sys.modules: raise ImportError('nl')\n");
    if (rc == 0) InterlockedExchange(&g_isRenPy, 1);
    else if (rc != PYRC_NOT_READY && attempt >= 60) InterlockedExchange(&g_isRenPy, 0);
}

/// Есть ли у этой игры сохранённые настройки оверлея (nl_overlay.json в папке
/// сохранений). 1 — есть, 2 — нет, 0 — игра ещё грузится (спросить позже).
/// С настройками агент загружается сразу, без них — по первому Shift+Tab.
static int AgentHasSettings()
{
    static volatile LONG status;
    char stmt[512];
    InterlockedExchange(&status, 0);
    _snprintf_s(stmt, sizeof stmt, _TRUNCATE,
        "import renpy, os, ctypes\n"
        "if getattr(renpy.game, 'interface', None) is not None:\n"
        "    _nl_d = getattr(renpy.config, 'savedir', None)\n"
        "    ctypes.c_long.from_address(%llu).value = 1 if (_nl_d and os.path.isfile(os.path.join(_nl_d, 'nl_overlay.json'))) else 2\n"
        "    del _nl_d\n",
        (unsigned long long)(uintptr_t)&status);
    if (RunPython(stmt) != 0) return 0;
    return (int)status;
}

/// Игра сейчас на переднем плане? GetAsyncKeyState видит нажатия во всей системе,
/// поэтому без этой проверки Shift+Tab в другой программе срабатывал бы в игре.
static bool GameIsForeground()
{
    HWND fg = GetForegroundWindow();
    if (!fg) return false;
    DWORD pid = 0;
    GetWindowThreadProcessId(fg, &pid);
    return pid == GetCurrentProcessId();
}

// ------------------------- перехват клавиш меню -------------------------

/// Ctrl / Alt / Shift, зажатые сейчас: 1, 2, 4. async — по состоянию клавиатуры
/// (для опроса из своего потока), иначе — на момент сообщения окна игры.
static int HeldMods(bool async)
{
    int mods = 0;
    if ((async ? GetAsyncKeyState(VK_CONTROL) : GetKeyState(VK_CONTROL)) & 0x8000) mods |= 1;
    if ((async ? GetAsyncKeyState(VK_MENU) : GetKeyState(VK_MENU)) & 0x8000) mods |= 2;
    if ((async ? GetAsyncKeyState(VK_SHIFT) : GetKeyState(VK_SHIFT)) & 0x8000) mods |= 4;
    return mods;
}

/// true — сообщение проглотить. Глотаем только клавиши меню целиком (нажатие,
/// символ и отпускание клавиши): остальной ввод при открытом меню разбирает само
/// меню внутри Ren'Py. Модификаторы должны совпасть точно: Shift+Tab не
/// срабатывает на Ctrl+Shift+Tab.
static bool FilterInput(UINT msg, WPARAM wp, LPARAM lp)
{
    if (g_isRenPy != 1) return false;
    switch (msg)
    {
    case WM_KEYDOWN: case WM_SYSKEYDOWN:     // с Alt нажатие приходит как WM_SYSKEYDOWN
    {
        LONG key = g_menuKey;
        if ((LONG)(wp & 0xFF) == (key & 0xFF) && HeldMods(false) == ((key >> 16) & 7))
        {
            if (!(lp & (1 << 30))) InterlockedExchange(&g_menuReq, 1);   // не автоповтор
            g_swallowVk = key & 0xFF;
            return true;
        }
        return false;
    }
    case WM_KEYUP: case WM_SYSKEYUP:
        // Отпускание глотаем, только если глотали нажатие.
        if (g_swallowVk && (LONG)(wp & 0xFF) == g_swallowVk) { g_swallowVk = 0; return true; }
        return false;
    case WM_CHAR: case WM_DEADCHAR: case WM_SYSCHAR: case WM_SYSDEADCHAR:
        // Символ от проглоченного нажатия (Tab, буква с Ctrl) игре тоже не нужен.
        // Клавишу уже отпустили, а отпускание до нас не дошло — больше не глотаем.
        if (g_swallowVk && !(GetKeyState((int)g_swallowVk) & 0x8000)) g_swallowVk = 0;
        return g_swallowVk != 0;
    case WM_KILLFOCUS:
        g_swallowVk = 0;                     // отпускание уйдёт другому окну
        return false;
    }
    return false;
}

static LRESULT CALLBACK GameWndProc(HWND h, UINT msg, WPARAM wp, LPARAM lp)
{
    WNDPROC orig = (WNDPROC)GetPropW(h, NL_ORIG_PROC);
    if (msg == WM_NCDESTROY)
    {
        // Окно уничтожается — возвращаем процедуру игры, новое окно подхватим заново.
        if (orig) SetWindowLongPtrW(h, GWLP_WNDPROC, (LONG_PTR)orig);
        RemovePropW(h, NL_ORIG_PROC);
        InterlockedCompareExchangePointer((PVOID*)&g_subHwnd, NULL, h);
    }
    else if (FilterInput(msg, wp, lp))
        return 0;
    return orig ? CallWindowProcW(orig, h, msg, wp, lp) : DefWindowProcW(h, msg, wp, lp);
}

/// Ставит GameWndProc поверх оконной процедуры игры (один раз на окно).
static void EnsureSubclass()
{
    HWND w = GameHwnd();
    if (!w || w == g_subHwnd || !IsWindow(w)) return;
    if (GetPropW(w, NL_ORIG_PROC)) { g_subHwnd = w; return; }   // уже наша

    LONG_PTR cur = GetWindowLongPtrW(w, GWLP_WNDPROC);
    if (!cur) return;
    // Свойство — до подмены: первое же сообщение должно найти процедуру игры.
    SetPropW(w, NL_ORIG_PROC, (HANDLE)cur);
    LONG_PTR prev = SetWindowLongPtrW(w, GWLP_WNDPROC, (LONG_PTR)GameWndProc);
    if (!prev) { RemovePropW(w, NL_ORIG_PROC); return; }
    if (prev != cur) SetPropW(w, NL_ORIG_PROC, (HANDLE)prev);
    InterlockedExchangePointer((PVOID*)&g_subHwnd, w);
}

static void RemoveSubclass()
{
    HWND h = (HWND)InterlockedExchangePointer((PVOID*)&g_subHwnd, NULL);
    if (!h || !IsWindow(h)) return;
    WNDPROC orig = (WNDPROC)GetPropW(h, NL_ORIG_PROC);
    if (orig && GetWindowLongPtrW(h, GWLP_WNDPROC) == (LONG_PTR)GameWndProc)
        SetWindowLongPtrW(h, GWLP_WNDPROC, (LONG_PTR)orig);
    RemovePropW(h, NL_ORIG_PROC);
}

/// Служебный поток: определяет Ren'Py, ставит перехват клавиш меню, загружает
/// агента и передаёт ему запрос меню, будит игру по окончании тоста.
/// В простое не делает ничего, кроме короткой проверки раз в 30 мс.
static DWORD WINAPI AgentThread(LPVOID)
{
    bool wasCombo = false;
    LONG64 toastWoken = 0;
    int detectAttempt = 0;
    ULONGLONG lastDetect = 0, lastSettings = 0;
    bool settingsChecked = false;

    while (InterlockedCompareExchange(&g_shuttingDown, 0, 0) == 0)
    {
        ULONGLONG now = GetTickCount64();
        if (g_isRenPy < 0 && now - lastDetect >= 1000)
        {
            lastDetect = now;
            DetectRenPy(++detectAttempt);
        }
        if (g_isRenPy == 1) EnsureSubclass();

        // Тост истёк — будим игру один раз, иначе он остался бы в последнем кадре.
        LONG64 st = InterlockedCompareExchange64(&g_showTick, 0, 0);
        if (st && st != toastWoken && now - (ULONGLONG)st >= TOAST_SHOW_MS + 50)
        {
            toastWoken = st;
            WakeGame();
        }

        // Настройки оверлея для этой игры сохранены — агент нужен сразу.
        if (g_isRenPy == 1 && !settingsChecked && now - lastSettings >= 1000)
        {
            lastSettings = now;
            int has = AgentHasSettings();
            if (has == 1) settingsChecked = AgentEnsure() == 0;
            else if (has == 2) settingsChecked = true;
        }

        if (g_isRenPy == 1 && !g_subHwnd)
        {
            // Запасной путь без перехвата: опрос клавиш (сама клавиша при этом доходит до игры).
            LONG key = g_menuKey;
            bool combo = (GetAsyncKeyState(key & 0xFF) & 0x8000) && HeldMods(true) == ((key >> 16) & 7);
            if (combo && !wasCombo && GameIsForeground()) InterlockedExchange(&g_menuReq, 1);
            wasCombo = combo;
        }

        if (InterlockedExchange(&g_menuReq, 0) && g_isRenPy == 1)
            AgentCall("cmd", "menu", 0, NULL, 0);

        if (g_stopEvent)
        {
            if (WaitForSingleObject(g_stopEvent, 30) != WAIT_TIMEOUT)
                break;
        }
        else
            Sleep(30);
    }
    return 0;
}

// ------------------------- рендер поверх кадра -------------------------

/// Есть ли что рисовать в этом кадре. В простое оверлей не делает ни одного
/// вызова D3D/GL: меньше работы в каждом кадре и меньше риска после потери
/// видеоустройства (сон, сброс драйвера).
static bool OverlayHasWork()
{
    return g_pixels && GetTickCount64() - (ULONGLONG)g_showTick < TOAST_SHOW_MS;
}

template <class T> static void SafeRelease(T*& p)
{
    if (p) { p->Release(); p = nullptr; }
}

/// Отпустить все ресурсы оверлея на устройстве D3D (оно потеряно или сменилось:
/// после сна или сброса драйвера игра пересоздаёт устройство).
static void D3DReleaseAll()
{
    SafeRelease(g_srv); SafeRelease(g_tex); SafeRelease(g_cb);
    SafeRelease(g_vs); SafeRelease(g_ps); SafeRelease(g_samp);
    SafeRelease(g_blend); SafeRelease(g_rs); SafeRelease(g_ds);
    SafeRelease(g_ctx); SafeRelease(g_dev);
    g_swap = nullptr;
    InterlockedExchange(&g_d3dReady, 0);
}

static void DrawOverlayD3D(IDXGISwapChain* swap, const DXGI_SWAP_CHAIN_DESC* desc)
{
    if (!g_pixels || !OverlayHasWork() || !desc) return;

    // Наши ресурсы — на том же устройстве, что у этого swapchain? Потерянное
    // устройство отпускаем и начинаем заново; второе живое устройство игры
    // (видео, второе окно) не трогаем — рисуем только на своём.
    ID3D11Device* dev = nullptr;
    if (FAILED(swap->GetDevice(__uuidof(ID3D11Device), (void**)&dev)) || !dev) return;
    bool foreign = false;
    if (g_d3dReady && dev != g_dev)
    {
        if (g_dev->GetDeviceRemovedReason() != S_OK) D3DReleaseAll();
        else foreign = true;
    }
    bool removed = dev->GetDeviceRemovedReason() != S_OK;
    dev->Release();
    if (foreign || removed) return;

    if (!g_d3dReady)
    {
        if (GetTickCount64() - g_d3dInitFailTick < 2000) return;
        if (D3DInitResources(swap) != 0) return;
    }

    // RTV — только на этот кадр: ссылка на задний буфер между кадрами мешала бы
    // игре вызвать ResizeBuffers (DXGI_ERROR_INVALID_CALL).
    ID3D11Texture2D* back = nullptr;
    if (FAILED(swap->GetBuffer(0, __uuidof(ID3D11Texture2D), (void**)&back)) || !back) return;
    ID3D11RenderTargetView* rtv = nullptr;
    HRESULT hr = g_dev->CreateRenderTargetView(back, nullptr, &rtv);
    back->Release();
    if (FAILED(hr) || !rtv) return;

    float vw = (float)desc->BufferDesc.Width, vh = (float)desc->BufferDesc.Height;

    if (g_pixels && GetTickCount64() - (ULONGLONG)g_showTick < TOAST_SHOW_MS)
        DrawQuadD3D(rtv, g_srv, g_texW, g_texH,
                    vw - (g_texW + 28.f), vh - (g_texH + 28.f), vw, vh);
    rtv->Release();
}

static HRESULT WINAPI HookPresent(IDXGISwapChain* swap, UINT sync, UINT flags)
{
    if (InterlockedCompareExchange(&g_shuttingDown, 0, 0) != 0)
        return OrigPresent(swap, sync, flags);

    __try
    {
        HWND curHwnd = (HWND)InterlockedCompareExchangePointer((PVOID*)&g_hwnd, NULL, NULL);
        bool needHwnd = (!curHwnd || !IsWindow(curHwnd));
        // DXGI_PRESENT_TEST — проверка состояния без вывода кадра: рисовать некуда.
        bool canDraw = !(flags & DXGI_PRESENT_TEST);
        bool needShot = canDraw && (InterlockedCompareExchange(&g_shotReq, 0, 0) != 0);
        bool needToast = canDraw && OverlayHasWork();

        DXGI_SWAP_CHAIN_DESC desc = {};
        bool hasDesc = false;
        if (needHwnd || needShot || needToast)
        {
            hasDesc = SUCCEEDED(swap->GetDesc(&desc));
            if (hasDesc && desc.OutputWindow)
                InterlockedExchangePointer((PVOID*)&g_hwnd, desc.OutputWindow);
        }
        if (needShot) CaptureD3D(swap);
        if (needToast && hasDesc) DrawOverlayD3D(swap, &desc);
    }
    __except (EXCEPTION_EXECUTE_HANDLER) { }
    return OrigPresent(swap, sync, flags);
}

static HRESULT WINAPI HookResize(IDXGISwapChain* swap, UINT count, UINT w, UINT h,
                                 DXGI_FORMAT fmt, UINT flags)
{
    // Ссылок на задние буферы между кадрами мы не держим (RTV — на один кадр),
    // поэтому ResizeBuffers игры проходит. Хук оставлен как точка расширения.
    return OrigResize(swap, count, w, h, fmt, flags);
}

/// Сброс PIXEL_STORE, который могла оставить игра — иначе glTexImage2D
/// читает наш буфер с чужим ROW_LENGTH/SKIP/PBO и текстура превращается в шум.
static void GLResetUnpack()
{
    glPixelStorei(GL_UNPACK_ROW_LENGTH, 0);
    glPixelStorei(GL_UNPACK_SKIP_PIXELS, 0);
    glPixelStorei(GL_UNPACK_SKIP_ROWS, 0);
    glPixelStorei(GL_UNPACK_ALIGNMENT, 4);
    if (pBindBuffer) pBindBuffer(GL_PIXEL_UNPACK_BUFFER, 0); // игра могла оставить PBO
}

static HGLRC g_glCtx = NULL;   // контекст, в котором созданы GL-ресурсы оверлея

static void DrawOverlayGL()
{
    if (!g_pixels || !OverlayHasWork()) return;
    HGLRC ctx = wglGetCurrentContext();
    if (!ctx) return;
    if (ctx != g_glCtx)
    {
        // Игра сменила контекст (Ren'Py пересоздаёт его, например, после сна):
        // наши имена текстур и программы принадлежат прежнему контексту. Не удаляем
        // их (в новом контексте эти номера чужие) — просто создаём всё заново.
        g_glTex = 0;
        g_glProg = 0; g_glVao = 0; g_glVbo = 0;
        g_glModern = -1;
        InterlockedExchange(&g_glReady, 0);
        g_glCtx = ctx;
    }

    // Инициализируем указатели GL 3.x заранее, чтобы pActiveTexture/pBindBuffer
    // были доступны уже при создании текстуры.
    GLModernInit();

    if (!g_glTex)
    {
        GLint oldActiveTex = GL_TEXTURE0, oldTex = 0;
        GLint oldRowLen = 0, oldSkipPix = 0, oldSkipRows = 0, oldAlign = 4, oldPbo = 0;
        if (pActiveTexture)
        {
            glGetIntegerv(GL_ACTIVE_TEXTURE, &oldActiveTex);
            pActiveTexture(GL_TEXTURE0);
        }
        glGetIntegerv(GL_TEXTURE_BINDING_2D, &oldTex);
        glGetIntegerv(GL_UNPACK_ROW_LENGTH, &oldRowLen);
        glGetIntegerv(GL_UNPACK_SKIP_PIXELS, &oldSkipPix);
        glGetIntegerv(GL_UNPACK_SKIP_ROWS, &oldSkipRows);
        glGetIntegerv(GL_UNPACK_ALIGNMENT, &oldAlign);
        if (pBindBuffer) glGetIntegerv(GL_PIXEL_UNPACK_BUFFER_BINDING, &oldPbo);

        glGenTextures(1, &g_glTex);
        if (g_glTex)
        {
            glBindTexture(GL_TEXTURE_2D, g_glTex);
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
            GLResetUnpack();
            glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, g_texW, g_texH, 0,
                         GL_BGRA, GL_UNSIGNED_BYTE, g_pixels);
            InterlockedExchange(&g_glReady, 1);
        }

        if (pBindBuffer) pBindBuffer(GL_PIXEL_UNPACK_BUFFER, (GLuint)oldPbo);
        glPixelStorei(GL_UNPACK_ROW_LENGTH, oldRowLen);
        glPixelStorei(GL_UNPACK_SKIP_PIXELS, oldSkipPix);
        glPixelStorei(GL_UNPACK_SKIP_ROWS, oldSkipRows);
        glPixelStorei(GL_UNPACK_ALIGNMENT, oldAlign);
        glBindTexture(GL_TEXTURE_2D, (GLuint)oldTex);
        if (pActiveTexture) pActiveTexture((GLenum)oldActiveTex);
        if (!g_glTex) return;
    }

    GLint vp[4];
    glGetIntegerv(GL_VIEWPORT, vp);
    int vw = vp[2], vh = vp[3];
    if (vw < 8 || vh < 8) return;

    if (g_pixels && GetTickCount64() - (ULONGLONG)g_showTick < TOAST_SHOW_MS)
        DrawSpriteGL(g_glTex, g_texW, g_texH,
                     vw - (g_texW + 28.f), vh - (g_texH + 28.f), vw, vh);
}

static BOOL WINAPI HookWglSwap(HDC hdc)
{
    if (InterlockedCompareExchange(&g_shuttingDown, 0, 0) != 0)
        return OrigWglSwap(hdc);

    __try
    {
        HWND curHwnd = (HWND)InterlockedCompareExchangePointer((PVOID*)&g_hwnd, NULL, NULL);
        if (!curHwnd || !IsWindow(curHwnd))
        {
            // DC окна авторитетнее эвристики EnumWindows
            HWND w = WindowFromDC(hdc);
            if (w) InterlockedExchangePointer((PVOID*)&g_hwnd, w);
        }
        if (InterlockedCompareExchange(&g_shotReq, 0, 0) != 0) CaptureGL(hdc);
        DrawOverlayGL();
    }
    __except (EXCEPTION_EXECUTE_HANDLER) { }
    return OrigWglSwap(hdc);
}

// ------------------------- установка хуков -------------------------

// Адрес Present/ResizeBuffers берём из vtable собственного временного swapchain.
static int InstallD3DHook()
{
    HMODULE d3d11 = GetModuleHandleW(L"d3d11.dll");
    if (!d3d11) d3d11 = LoadLibraryW(L"d3d11.dll");
    HMODULE dxgi = GetModuleHandleW(L"dxgi.dll");
    if (!dxgi) dxgi = LoadLibraryW(L"dxgi.dll");
    if (!d3d11 || !dxgi) return -1;

    typedef HRESULT (WINAPI* PFN_D3D11CreateDeviceAndSwapChain)(IDXGIAdapter*,
        D3D_DRIVER_TYPE, HMODULE, UINT, const D3D_FEATURE_LEVEL*, UINT, UINT,
        const DXGI_SWAP_CHAIN_DESC*, IDXGISwapChain**,
        ID3D11Device**, D3D_FEATURE_LEVEL*, ID3D11DeviceContext**);

    PFN_D3D11CreateDeviceAndSwapChain createSwap =
        (PFN_D3D11CreateDeviceAndSwapChain)GetProcAddress(d3d11, "D3D11CreateDeviceAndSwapChain");
    if (!createSwap) return -1;

    WNDCLASSA wc = { 0 };
    wc.lpfnWndProc = DefWindowProcA;
    wc.hInstance = GetModuleHandleA(NULL);
    wc.lpszClassName = "NLOVL_TmpWnd";
    RegisterClassA(&wc);
    HWND tmp = CreateWindowExA(0, wc.lpszClassName, "nl", 0,
        0, 0, 32, 32, NULL, NULL, wc.hInstance, NULL);
    if (!tmp) return -1;

    DXGI_SWAP_CHAIN_DESC sd = {};
    sd.BufferCount = 1; sd.BufferDesc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
    sd.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    sd.OutputWindow = tmp; sd.SampleDesc.Count = 1; sd.Windowed = TRUE;
    sd.SwapEffect = DXGI_SWAP_EFFECT_DISCARD;

    IDXGISwapChain* swap = nullptr;
    ID3D11Device* dev = nullptr;
    ID3D11DeviceContext* ctx = nullptr;
    HRESULT hr = createSwap(nullptr, D3D_DRIVER_TYPE_HARDWARE, NULL, 0,
        nullptr, 0, D3D11_SDK_VERSION, &sd, &swap, &dev, nullptr, &ctx);
    if (FAILED(hr) || !swap)
    {
        DestroyWindow(tmp); return -1;
    }

    void** vtbl = *(void***)swap;
    void* pPresent = vtbl[8];        // IDXGISwapChain::Present
    void* pResize  = vtbl[13];       // IDXGISwapChain::ResizeBuffers

    MH_CreateHook(pPresent, &HookPresent, (void**)&OrigPresent);
    MH_CreateHook(pResize,  &HookResize,  (void**)&OrigResize);
    MH_EnableHook(pPresent);
    MH_EnableHook(pResize);

    swap->Release(); dev->Release(); ctx->Release();
    DestroyWindow(tmp);
    return 0;
}

static int InstallGLHook()
{
    HMODULE gl = GetModuleHandleW(L"opengl32.dll");
    if (!gl) gl = LoadLibraryW(L"opengl32.dll"); // поднимаем заранее — игра получит тот же модуль
    if (!gl) return -1;
    void* fn = GetProcAddress(gl, "wglSwapBuffers");
    if (!fn) return -1;
    if (MH_CreateHook(fn, &HookWglSwap, (void**)&OrigWglSwap) != MH_OK) return -1;
    if (MH_EnableHook(fn) != MH_OK) return -1;
    return 0;
}

// ------------------------- IPC: named pipe -------------------------

static bool HasDotDotSegment(const WCHAR* path)
{
    const WCHAR* p = path;
    while (*p)
    {
        while (*p == L'\\' || *p == L'/') p++;
        const WCHAR* start = p;
        while (*p && *p != L'\\' && *p != L'/') p++;
        size_t segLen = (size_t)(p - start);
        if (segLen == 2 && start[0] == L'.' && start[1] == L'.')
            return true;
    }
    return false;
}

static bool EndsWithPng(const WCHAR* path)
{
    size_t len = wcslen(path);
    return len >= 5 && _wcsicmp(path + len - 4, L".png") == 0;
}

/// Проверяет, что путь скриншота валиден: без сегментов "..", оканчивается
/// на ".png" и после канонизации лежит строго внутри <папка_лаунчера>\screenshots\.
static bool ValidateShotPath(const WCHAR* rawPath, WCHAR* outCanon, size_t outCap)
{
    if (!rawPath || !rawPath[0] || !outCanon || outCap < MAX_PATH) return false;
    if (rawPath[0] == L'\\' && rawPath[1] == L'\\') return false; // UNC / device path
    if (rawPath[0] && rawPath[1] && wcschr(rawPath + 2, L':') != nullptr) return false; // ADS
    if (HasDotDotSegment(rawPath)) return false;
    if (!EndsWithPng(rawPath)) return false;

    // Разрешённый каталог: <родитель папки overlay>\screenshots\ .
    WCHAR parent[MAX_PATH];
    if (wcscpy_s(parent, MAX_PATH, g_dllDir) != 0) return false;
    size_t plen = wcslen(parent);
    while (plen > 0 && (parent[plen - 1] == L'\\' || parent[plen - 1] == L'/'))
        parent[--plen] = 0;
    while (plen > 0 && parent[plen - 1] != L'\\' && parent[plen - 1] != L'/')
        parent[--plen] = 0;
    while (plen > 0 && (parent[plen - 1] == L'\\' || parent[plen - 1] == L'/'))
        parent[--plen] = 0;
    if (plen == 0) return false;

    WCHAR rawRoot[MAX_PATH];
    int rn = swprintf_s(rawRoot, MAX_PATH, L"%s\\screenshots\\", parent);
    if (rn <= 0 || rn >= MAX_PATH) return false;

    WCHAR allowedRoot[MAX_PATH];
    DWORD rlen = GetFullPathNameW(rawRoot, MAX_PATH, allowedRoot, nullptr);
    if (rlen == 0 || rlen >= MAX_PATH - 1) return false;
    if (allowedRoot[rlen - 1] != L'\\')
    {
        allowedRoot[rlen++] = L'\\';
        allowedRoot[rlen] = 0;
    }

    DWORD clen = GetFullPathNameW(rawPath, (DWORD)outCap, outCanon, nullptr);
    if (clen == 0 || clen >= outCap) return false;
    if (!EndsWithPng(outCanon)) return false;
    if (clen <= rlen || _wcsnicmp(outCanon, allowedRoot, rlen) != 0) return false;
    return true;
}

static HANDLE CreateOverlayPipe(const WCHAR* wname, DWORD outBufSize, DWORD inBufSize)
{
    SECURITY_ATTRIBUTES sa = {};
    sa.nLength = sizeof(sa);
    sa.bInheritHandle = FALSE;
    // Явный DACL: полный доступ только текущему владельцу (OW) и SYSTEM (SY).
    if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
            L"D:P(A;;GA;;;OW)(A;;GA;;;SY)", SDDL_REVISION_1,
            &sa.lpSecurityDescriptor, NULL))
    {
        return INVALID_HANDLE_VALUE;
    }

    HANDLE pipe = CreateNamedPipeW(wname,
        PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED | FILE_FLAG_FIRST_PIPE_INSTANCE,
        PIPE_TYPE_MESSAGE | PIPE_READMODE_MESSAGE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS,
        1, outBufSize, inBufSize, 0, &sa);
    LocalFree(sa.lpSecurityDescriptor);
    return pipe;
}

static bool PipeWaitOverlapped(HANDLE pipe, OVERLAPPED* ov, DWORD* transferred, DWORD timeoutMs)
{
    HANDLE waits[2] = { g_stopEvent, ov->hEvent };
    DWORD wr = WaitForMultipleObjects(2, waits, FALSE, timeoutMs);
    if (wr == WAIT_OBJECT_0 + 1)
        return GetOverlappedResult(pipe, ov, transferred, FALSE) != FALSE;
    CancelIo(pipe);
    DWORD dummy = 0;
    GetOverlappedResult(pipe, ov, &dummy, TRUE);
    return false;
}

static bool PipeRead(HANDLE pipe, HANDLE ioEvent, char* buf, DWORD cap, DWORD* outBytes)
{
    *outBytes = 0;
    OVERLAPPED ov = {};
    ov.hEvent = ioEvent;
    ResetEvent(ioEvent);
    if (ReadFile(pipe, buf, cap, outBytes, &ov))
        return *outBytes > 0;
    if (GetLastError() != ERROR_IO_PENDING)
        return false;
    return PipeWaitOverlapped(pipe, &ov, outBytes, INFINITE) && *outBytes > 0;
}

static void PipeReply(HANDLE pipe, HANDLE ioEvent, const char* text)
{
    DWORD wn = 0;
    DWORD len = (DWORD)strlen(text);
    OVERLAPPED ov = {};
    ov.hEvent = ioEvent;
    ResetEvent(ioEvent);
    if (!WriteFile(pipe, text, len, &wn, &ov) && GetLastError() == ERROR_IO_PENDING)
        PipeWaitOverlapped(pipe, &ov, &wn, 2000);
}

static DWORD WINAPI PipeServer(LPVOID)
{
    WCHAR wname[64];
    swprintf_s(wname, 64, L"\\\\.\\pipe\\NL.OVL.%u", GetCurrentProcessId());

    HANDLE ioEvent = CreateEventW(NULL, TRUE, FALSE, NULL);
    if (!ioEvent) return 0;

    static char buf[32768];                       // команда лаунчера
    static char text[AGENT_TEXT_CAP];             // ответ агента
    static char reply[AGENT_TEXT_CAP + 64];

    HANDLE pipe = INVALID_HANDLE_VALUE;

    while (InterlockedCompareExchange(&g_shuttingDown, 0, 0) == 0)
    {
        // Удерживаем один экземпляр канала (FILE_FLAG_FIRST_PIPE_INSTANCE) между клиентами,
        // исключая окно для Pipe Squatting при пересоздании.
        if (pipe == INVALID_HANDLE_VALUE)
        {
            pipe = CreateOverlayPipe(wname, sizeof reply, sizeof buf);
            if (pipe == INVALID_HANDLE_VALUE)
            {
                if (WaitForSingleObject(g_stopEvent, 1000) != WAIT_TIMEOUT) break;
                continue;
            }
        }

        OVERLAPPED ov = {};
        ov.hEvent = ioEvent;
        ResetEvent(ioEvent);
        BOOL connected = ConnectNamedPipe(pipe, &ov); // ждём клиента лаунчера
        if (!connected)
        {
            DWORD err = GetLastError();
            if (err == ERROR_IO_PENDING)
            {
                DWORD dummy = 0;
                connected = PipeWaitOverlapped(pipe, &ov, &dummy, INFINITE);
            }
            else if (err == ERROR_PIPE_CONNECTED)
            {
                connected = TRUE;
            }
            else
            {
                CloseHandle(pipe);
                pipe = INVALID_HANDLE_VALUE;
                continue;
            }
        }
        if (!connected || InterlockedCompareExchange(&g_shuttingDown, 0, 0) != 0)
        {
            if (InterlockedCompareExchange(&g_shuttingDown, 0, 0) != 0) break;
            DisconnectNamedPipe(pipe);
            continue;
        }

        // Запоминаем PID подключившегося лаунчера для адресного AllowSetForegroundWindow в агенте.
        ULONG clientPid = 0;
        if (GetNamedPipeClientProcessId(pipe, &clientPid) && clientPid != 0)
        {
            if ((ULONG)InterlockedExchange(&g_launcherPid, (LONG)clientPid) != clientPid)
            {
                WCHAR pidBuf[16];
                if (swprintf_s(pidBuf, 16, L"%lu", clientPid) > 0)
                    SetEnvironmentVariableW(L"NL_LAUNCHER_PID", pidBuf);
            }
        }

        DWORD n = 0;
        while (InterlockedCompareExchange(&g_shuttingDown, 0, 0) == 0
               && PipeRead(pipe, ioEvent, buf, sizeof buf - 1, &n))
        {
            buf[n] = 0;
            if (n >= 6 && memcmp(buf, "STATUS", 6) == 0)
            {
                // Диагностика: Ren'Py ли игра, перехвачен ли ввод, загружен ли агент.
                wsprintfA(reply, "OK renpy=%d input=%d agent=%d",
                          (int)g_isRenPy, g_subHwnd ? 1 : 0, (int)g_agentLoaded);
                PipeReply(pipe, ioEvent, reply);
            }
            else if (n >= 4 && memcmp(buf, "SHOW", 4) == 0)
            {
                InterlockedExchange64(&g_showTick, (LONG64)GetTickCount64());
                WakeGame();            // event-driven игры — разбудить кадр
            }
            else if (n > 5 && memcmp(buf, "KEYS ", 5) == 0)
            {
                // Клавиши меню из настроек лаунчера: код клавиши и модификаторы.
                int vk = 0, mods = -1;
                if (sscanf_s(buf + 5, "%d %d", &vk, &mods) == 2
                    && vk > 0 && vk < 0xFF && mods >= 0 && mods <= 7)
                {
                    InterlockedExchange(&g_menuKey, vk | (mods << 16));
                    PipeReply(pipe, ioEvent, "OK");
                }
                else PipeReply(pipe, ioEvent, "ERR:keys");
            }
            else if (n > 6 && memcmp(buf, "AGENT ", 6) == 0)
            {
                // AGENT <команда> — команда агенту (state, set, do, menu, info, line, choices, vars).
                int rc = AgentCall("cmd", buf + 6, 5000, text, sizeof text);
                if (rc < 0) wsprintfA(reply, "ERR:%d", rc);
                else _snprintf_s(reply, sizeof reply, _TRUNCATE, "OK %d %s", rc, text);
                PipeReply(pipe, ioEvent, reply);
            }
            else if (n > 5 && memcmp(buf, "SHOT ", 5) == 0)
            {
                // Путь в UTF-8 — валидируем длину, расширение .png, отсутствие ".." и каталог screenshots\.
                WCHAR tmpPath[MAX_PATH];
                WCHAR canonPath[MAX_PATH];
                int wlen = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS,
                                               buf + 5, -1, tmpPath, MAX_PATH);
                if (wlen <= 1 || wlen > MAX_PATH)
                {
                    PipeReply(pipe, ioEvent, "ERR");
                    continue;
                }
                tmpPath[wlen - 1] = 0;
                if (!ValidateShotPath(tmpPath, canonPath, MAX_PATH))
                {
                    PipeReply(pipe, ioEvent, "ERR");
                    continue;
                }

                bool accepted = false;
                EnterCriticalSection(&g_shotCs);
                if (!g_shotBusy)
                {
                    g_shotBusy = true;
                    wcscpy_s(g_shotPath, MAX_PATH, canonPath);
                    InterlockedExchange(&g_shotOk, 0);
                    ResetEvent(g_shotDoneEvent);
                    InterlockedExchange(&g_shotReq, 1);
                    accepted = true;
                }
                LeaveCriticalSection(&g_shotCs);

                if (!accepted)
                {
                    PipeReply(pipe, ioEvent, "ERR");
                    continue;
                }

                WakeGame();            // форсировать свежий Present

                HANDLE waits[2] = { g_shotDoneEvent, g_stopEvent };
                DWORD wr = WaitForMultipleObjects(2, waits, FALSE, 3000);
                if (wr == WAIT_OBJECT_0)
                {
                    PipeReply(pipe, ioEvent,
                              InterlockedCompareExchange(&g_shotOk, 0, 0) ? "OK" : "ERR");
                }
                else
                {
                    // Кадра не было или сохранение не успело: если рендер ещё не забрал запрос,
                    // снимаем g_shotReq и сбрасываем g_shotBusy; иначе ждём завершения в ShotThread.
                    EnterCriticalSection(&g_shotCs);
                    if (InterlockedExchange(&g_shotReq, 0) == 1)
                        g_shotBusy = false;
                    LeaveCriticalSection(&g_shotCs);
                    if (wr == WAIT_OBJECT_0 + 1) break;
                    PipeReply(pipe, ioEvent, "ERR");
                }
            }
            else
            {
                // Неизвестная команда: отвечаем, иначе клиент ждал бы ответа вечно
                // и держал единственный экземпляр pipe.
                PipeReply(pipe, ioEvent, "ERR:unknown");
            }
        }
        if (InterlockedCompareExchange(&g_shuttingDown, 0, 0) == 0)
            FlushFileBuffers(pipe);
        DisconnectNamedPipe(pipe);
    }

    if (pipe != INVALID_HANDLE_VALUE) CloseHandle(pipe);
    CloseHandle(ioEvent);
    return 0;
}

// ------------------------- вход -------------------------

static DWORD WINAPI Worker(LPVOID)
{
    Gdiplus::GdiplusStartupInput gsi;
    if (Gdiplus::GdiplusStartup(&g_gdip, &gsi, NULL) == Gdiplus::Ok)
    {
        InitPngClsid();
        // Отсутствие toast.png не критично — пропускаем только отрисовку тоста.
        LoadToastPixels();
    }
    else
    {
        g_gdip = 0;
    }

    if (InterlockedCompareExchange(&g_shuttingDown, 0, 0) != 0)
        return 0;

    if (MH_Initialize() == MH_OK)
    {
        InterlockedExchange(&g_mhInitialized, 1);
        InstallD3DHook();
        InstallGLHook();
    }

    if (InterlockedCompareExchange(&g_shuttingDown, 0, 0) != 0)
        return 0;

    g_shotThread = CreateThread(NULL, 0, ShotThread, NULL, 0, NULL);
    g_agentThread = CreateThread(NULL, 0, AgentThread, NULL, 0, NULL);

    PipeServer(NULL); // блокируется до g_stopEvent / конца процесса
    return 0;
}

BOOL WINAPI DllMain(HMODULE h, DWORD reason, LPVOID lpvReserved)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        DisableThreadLibraryCalls(h);
        // Папка DLL — понадобится toast.png и nl_agent.py.
        if (GetModuleFileNameW(h, g_dllDir, MAX_PATH))
        {
            WCHAR* s = g_dllDir + lstrlenW(g_dllDir);
            while (s > g_dllDir && s[-1] != L'\\') s--;
            *s = 0;
        }
        InitializeCriticalSection(&g_agentCs);
        InitializeCriticalSection(&g_shotCs);
        InitializeCriticalSection(&g_slotCs);
        g_csReady = true;

        g_stopEvent = CreateEventW(NULL, TRUE, FALSE, NULL);
        g_shotWakeEvent = CreateEventW(NULL, FALSE, FALSE, NULL);
        g_shotDoneEvent = CreateEventW(NULL, TRUE, TRUE, NULL);
        if (g_stopEvent && g_shotWakeEvent && g_shotDoneEvent)
            g_workerThread = CreateThread(NULL, 0, Worker, h, 0, NULL);
    }
    else if (reason == DLL_PROCESS_DETACH)
    {
        InterlockedExchange(&g_shuttingDown, 1);
        if (g_stopEvent) SetEvent(g_stopEvent);
        if (g_shotWakeEvent) SetEvent(g_shotWakeEvent);
        if (g_shotDoneEvent) SetEvent(g_shotDoneEvent);

        // Процесс завершается ОС: не ждём фоновые потоки под Loader Lock.
        if (lpvReserved != NULL)
            return TRUE;

        // Динамическая выгрузка (FreeLibrary): ждём потоки с ограниченным таймаутом.
        bool allExited = true;
        if (g_workerThread)
        {
            if (WaitForSingleObject(g_workerThread, 1000) != WAIT_OBJECT_0)
                allExited = false;
            CloseHandle(g_workerThread);
            g_workerThread = NULL;
        }
        HANDLE subThreads[2];
        DWORD nSub = 0;
        if (g_agentThread) subThreads[nSub++] = g_agentThread;
        if (g_shotThread)  subThreads[nSub++] = g_shotThread;
        if (nSub > 0)
        {
            if (WaitForMultipleObjects(nSub, subThreads, TRUE, 1000) != WAIT_OBJECT_0)
                allExited = false;
            if (g_agentThread) { CloseHandle(g_agentThread); g_agentThread = NULL; }
            if (g_shotThread)  { CloseHandle(g_shotThread);  g_shotThread  = NULL; }
        }

        RemoveSubclass();

        if (InterlockedExchange(&g_mhInitialized, 0))
        {
            MH_DisableHook(MH_ALL_HOOKS);
            MH_Uninitialize();
        }

        D3DReleaseAll();

        if (g_pixels)
        {
            HeapFree(GetProcessHeap(), 0, g_pixels);
            g_pixels = nullptr;
            g_texW = g_texH = 0;
        }

        if (g_gdip)
        {
            Gdiplus::GdiplusShutdown(g_gdip);
            g_gdip = 0;
        }

        if (allExited)
        {
            if (g_stopEvent)     { CloseHandle(g_stopEvent);     g_stopEvent = NULL; }
            if (g_shotWakeEvent) { CloseHandle(g_shotWakeEvent); g_shotWakeEvent = NULL; }
            if (g_shotDoneEvent) { CloseHandle(g_shotDoneEvent); g_shotDoneEvent = NULL; }
            if (g_csReady)
            {
                DeleteCriticalSection(&g_slotCs);
                DeleteCriticalSection(&g_shotCs);
                DeleteCriticalSection(&g_agentCs);
                g_csReady = false;
            }
        }
    }
    return TRUE;
}
