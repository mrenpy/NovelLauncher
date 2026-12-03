// overlay.cpp — DLL, инъектируемая в процесс игры.
//
// Хукает IDXGISwapChain::Present (D3D11) и wglSwapBuffers (OpenGL):
//  - "SHOW"  — запечённый PNG-тост в правом нижнем углу кадра ~2.6 сек;
//  - "SHOT <path>" — сохраняет backbuffer в момент свопа в PNG
//    (ровно тот кадр, что на экране; работает и в эксклюзивном fullscreen);
//  - "CHEAT <code>" — выполняет Python в главном потоке Ren'Py (через очередь
//    и насос в config.periodic_callbacks), отвечает "OK" / "ERR:<код>";
//  - "STATUS" — "OK menu=<0|1> renpy=<-1|0|1> input=<0|1>" (диагностика);
//  - Shift+Tab — оверлей-меню (разблокировка галереи), только в Ren'Py;
//    ввод перехватывается своей оконной процедурой и до игры не доходит.
//
// Для event-driven движков (Ren'Py/SDL — кадр только по событию) после
// команд и изменений меню помечаем окно к перерисовке (RedrawWindow, асинхронно),
// чтобы игра отрендерила свежий кадр, в который попадёт тост/меню.
//
// Билдится отдельно под x64 и x86 (битность должна совпадать с игрой).

#include <windows.h>
#include <windowsx.h>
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
#ifndef GL_PIXEL_UNPACK_BUFFER
#define GL_PIXEL_UNPACK_BUFFER 0x88EC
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

#define TOAST_SHOW_MS 2600

// ------------------------- общее состояние -------------------------

static volatile LONG64 g_showTick  = 0;  // GetTickCount64 момента последнего SHOW
static volatile LONG   g_d3dReady  = 0;
static volatile LONG   g_glReady   = 0;
static volatile LONG   g_shotReq   = 0;  // запрошен захват backbuffer'а
static volatile LONG   g_shotDone  = 0;  // захват завершён (успех в g_shotOk)
static volatile LONG   g_shotOk    = 0;

static WCHAR    g_dllDir[MAX_PATH];      // папка overlay dll — toast.png, payload
static WCHAR    g_shotPath[MAX_PATH];    // куда сохранять PNG
static HWND     g_hwnd = NULL;           // окно игры (для KickWindow и курсора)
static ULONG_PTR g_gdip = 0;             // GDI+ token

static int      g_texW = 0, g_texH = 0;
static uint8_t* g_pixels = nullptr;      // тост, BGRA premultiplied

static int SavePixelsPng(const WCHAR* path, const uint8_t* bgra,
                         int w, int h, bool flip, bool swapRB);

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
    if (g_hwnd && IsWindow(g_hwnd)) return g_hwnd;
    EnumGameCtx c = { NULL, 0 };
    EnumWindows(EnumGameWnd, (LPARAM)&c);
    if (c.best) g_hwnd = c.best;
    return g_hwnd;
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

static int LoadToastPixels()
{
    WCHAR path[MAX_PATH];
    lstrcpyW(path, g_dllDir);
    lstrcatW(path, L"toast.png");

    Gdiplus::Bitmap* bmp = Gdiplus::Bitmap::FromFile(path);
    if (!bmp || bmp->GetLastStatus() != Gdiplus::Ok) { if (bmp) delete bmp; return -1; }

    UINT w = bmp->GetWidth(), hgt = bmp->GetHeight();
    g_pixels = (uint8_t*)HeapAlloc(GetProcessHeap(), 0, w * hgt * 4);
    if (!g_pixels) { delete bmp; return -1; }

    Gdiplus::BitmapData bd;
    Gdiplus::Rect rc(0, 0, w, hgt);
    if (bmp->LockBits(&rc, Gdiplus::ImageLockModeRead,
                      PixelFormat32bppPARGB, &bd) == Gdiplus::Ok)
    {
        for (UINT y = 0; y < hgt; y++)
            memcpy(g_pixels + (size_t)y * w * 4,
                   (uint8_t*)bd.Scan0 + (int)y * bd.Stride, w * 4);
        bmp->UnlockBits(&bd);
        g_texW = (int)w; g_texH = (int)hgt;
    }
    delete bmp;
    return g_texW > 0 ? 0 : -1;
}

static CLSID PngClsid()
{
    CLSID clsid = {};
    UINT num = 0, size = 0;
    Gdiplus::GetImageEncodersSize(&num, &size);
    if (!num) return clsid;
    Gdiplus::ImageCodecInfo* info =
        (Gdiplus::ImageCodecInfo*)HeapAlloc(GetProcessHeap(), 0, size);
    if (info && Gdiplus::GetImageEncoders(num, size, info) == Gdiplus::Ok)
        for (UINT i = 0; i < num; i++)
            if (lstrcmpW(info[i].MimeType, L"image/png") == 0) { clsid = info[i].Clsid; break; }
    if (info) HeapFree(GetProcessHeap(), 0, info);
    return clsid;
}

/// Сохраняет буфер BGRA (top-down) как PNG. flip — переворачивает (GL bottom-up).
static int SavePixelsPng(const WCHAR* path, const uint8_t* bgra,
                         int w, int h, bool flip, bool swapRB)
{
    uint8_t* copy = (uint8_t*)HeapAlloc(GetProcessHeap(), 0, (size_t)w * h * 4);
    if (!copy) return -1;
    for (int y = 0; y < h; y++)
    {
        const uint8_t* src = bgra + (size_t)(flip ? h - 1 - y : y) * w * 4;
        uint8_t* dst = copy + (size_t)y * w * 4;
        if (swapRB)
            for (int x = 0; x < w; x++)
            {
                dst[x * 4 + 0] = src[x * 4 + 2];
                dst[x * 4 + 1] = src[x * 4 + 1];
                dst[x * 4 + 2] = src[x * 4 + 0];
                dst[x * 4 + 3] = src[x * 4 + 3];
            }
        else
            memcpy(dst, src, (size_t)w * 4);
    }

    Gdiplus::Bitmap bmp(w, h, w * 4, PixelFormat32bppARGB, copy);
    int ok = bmp.Save(path, &PngClsid(), NULL) == Gdiplus::Ok ? 0 : -1;
    HeapFree(GetProcessHeap(), 0, copy);
    return ok;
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

    if (s.rtv) s.rtv->Release();
    if (s.dsv) s.dsv->Release();
    if (s.blend) s.blend->Release();
    if (s.depth) s.depth->Release();
    if (s.rs) s.rs->Release();
    if (s.vs) s.vs->Release();
    for (UINT i = 0; i < s.vsNum; i++) if (s.vsInst[i]) s.vsInst[i]->Release();
    if (s.cb) s.cb->Release();
    for (UINT i = 0; i < s.psNum; i++) if (s.psInst[i]) s.psInst[i]->Release();
    if (s.srv) s.srv->Release();
    if (s.samp) s.samp->Release();
    if (s.gs) s.gs->Release();
    for (UINT i = 0; i < s.gsNum; i++) if (s.gsInst[i]) s.gsInst[i]->Release();
    if (s.layout) s.layout->Release();
    if (s.vb) s.vb->Release();
    if (s.ib) s.ib->Release();
}

/// Рисует спрайт srv размером tw×th в точке (x,y) поверх backbuffer'а.
static void DrawQuadD3D(IDXGISwapChain* swap, ID3D11RenderTargetView* rtv,
                        ID3D11ShaderResourceView* srv, int tw, int th, float x, float y)
{
    DXGI_SWAP_CHAIN_DESC sd;
    if (FAILED(swap->GetDesc(&sd))) return;
    float vw = (float)sd.BufferDesc.Width, vh = (float)sd.BufferDesc.Height;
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

    int ok = -1;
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
            int w = (int)d.Width, h = (int)d.Height;
            buf = (uint8_t*)HeapAlloc(GetProcessHeap(), 0, (size_t)w * h * 4);
            if (buf)
            {
                for (int y = 0; y < h; y++)
                    memcpy(buf + (size_t)y * w * 4,
                           (uint8_t*)m.pData + (size_t)y * m.RowPitch, (size_t)w * 4);
            }
            ctx->Unmap(stag, 0);
            if (buf)
                ok = SavePixelsPng(g_shotPath, buf, w, h, false, swapRB);
        }
        while (0);
    }
    __except (EXCEPTION_EXECUTE_HANDLER) { }

    if (buf) HeapFree(GetProcessHeap(), 0, buf);
    if (stag) stag->Release();
    if (resolved) resolved->Release();
    if (back) back->Release();
    if (dev) dev->Release();

    InterlockedExchange(&g_shotOk, ok == 0 ? 1 : 0);
    InterlockedExchange(&g_shotDone, 1);
}

// ------------------------- OpenGL -------------------------

typedef BOOL (WINAPI* PFN_wglSwapBuffers)(HDC);
static PFN_wglSwapBuffers OrigWglSwap = nullptr;
static GLuint g_glTex = 0;
static GLuint g_glMenuTex = 0;

static void CaptureGL(HDC hdc)
{
    if (InterlockedExchange(&g_shotReq, 0) == 0) return;

    int ok = -1;
    uint8_t* buf = nullptr;
    __try
    {
        HWND w = WindowFromDC(hdc);
        RECT rc;
        int W = 0, H = 0;
        if (w && GetClientRect(w, &rc))
        {
            W = rc.right - rc.left;
            H = rc.bottom - rc.top;
        }
        if (W >= 8 && H >= 8)
        {
            buf = (uint8_t*)HeapAlloc(GetProcessHeap(), 0, (size_t)W * H * 4);
            if (buf)
            {
                GLint oldRb = GL_BACK;
                glGetIntegerv(GL_READ_BUFFER, &oldRb);
                glReadBuffer(GL_BACK);
                glPixelStorei(GL_PACK_ALIGNMENT, 4);
                glReadPixels(0, 0, W, H, GL_BGRA, GL_UNSIGNED_BYTE, buf);
                glReadBuffer(oldRb);
                ok = SavePixelsPng(g_shotPath, buf, W, H, true, false); // GL bottom-up
            }
        }
    }
    __except (EXCEPTION_EXECUTE_HANDLER) { }
    if (buf) HeapFree(GetProcessHeap(), 0, buf);
    InterlockedExchange(&g_shotOk, ok == 0 ? 1 : 0);
    InterlockedExchange(&g_shotDone, 1);
}

// ------------------------- GL: современный путь (core profile) -------------
// RenPy 8.x и прочие современные игры создают core-контекст — glBegin/glEnd
// там невалидны (GL_INVALID_OPERATION). Рисуем через шейдер+VBO+VAO,
// функции GL 3.x+ добываем через wglGetProcAddress.

typedef void    (APIENTRY* PFN_UseProgram)(GLuint);
typedef GLuint  (APIENTRY* PFN_CreateShader)(GLenum);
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
    R(UseProgram) R(CreateShader) R(ShaderSource) R(CompileShader)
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
    g_uRect = pGetUniformLocation(g_glProg, "R");
    g_uVp   = pGetUniformLocation(g_glProg, "V");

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
    pBindVertexArray(0);
    pBindBuffer(GL_ARRAY_BUFFER, 0);

    g_glModern = (g_glProg && g_glVao && g_uRect >= 0) ? 1 : 0;
    return g_glModern;
}

/// Рисует текстуру tw×th в точке (x,y) — современный GL-путь.
static void DrawSpriteGLModern(GLuint tex, int tw, int th, float x, float y,
                               int vw, int vh)
{
    if (!GLModernInit()) return;

    GLint oldProg = 0, oldVao = 0, oldBuf = 0, oldTex = 0;
    GLboolean oldBlend = glIsEnabled(GL_BLEND);
    GLboolean oldDepth = glIsEnabled(GL_DEPTH_TEST);
    GLboolean oldSciss = glIsEnabled(GL_SCISSOR_TEST);
    glGetIntegerv(GL_CURRENT_PROGRAM, &oldProg);
    glGetIntegerv(GL_VERTEX_ARRAY_BINDING, &oldVao);
    glGetIntegerv(GL_ARRAY_BUFFER_BINDING, &oldBuf);
    glGetIntegerv(GL_TEXTURE_BINDING_2D, &oldTex);

    pUseProgram(g_glProg);
    pBindVertexArray(g_glVao);
    glEnable(GL_BLEND);
    glBlendFunc(GL_ONE, GL_ONE_MINUS_SRC_ALPHA);
    glDisable(GL_DEPTH_TEST);
    glDisable(GL_SCISSOR_TEST);
    pActiveTexture(GL_TEXTURE0);
    glBindTexture(GL_TEXTURE_2D, tex);
    pUniform4f(g_uRect, x, y, (float)tw, (float)th);
    pUniform2f(g_uVp, (float)vw, (float)vh);
    glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);

    pUseProgram((GLuint)oldProg);
    pBindVertexArray((GLuint)oldVao);
    pBindBuffer(GL_ARRAY_BUFFER, (GLuint)oldBuf);
    glBindTexture(GL_TEXTURE_2D, (GLuint)oldTex);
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

// ------------------------- оверлей-меню -------------------------
//
// Меню есть только в Ren'Py-играх: в остальных Shift+Tab уходит игре нетронутым.
// Ввод перехватывается своей оконной процедурой поверх процедуры игры (GameWndProc):
//  - Shift+Tab открывает и закрывает меню и до игры не доходит (в Ren'Py Tab —
//    переключатель пропуска, а Shift при этом не учитывается);
//  - пока меню открыто, клавиши, клики и колесо в игру не попадают; отпускание
//    кнопки или клавиши, нажатие которой мы проглотили, тоже глотаем — иначе
//    Ren'Py увидел бы mouseup и пролистнул реплику.
// Если подменить процедуру не удалось — запасной путь: опрос GetAsyncKeyState.

#define MENU_W 460
#define MENU_H 250
#define MENU_ITEM_UNLOCK 0
#define MENU_ITEM_CLOSE  1

static volatile LONG g_menuOpen = 0;
static volatile LONG g_menuHover = -1;          // подсветка пункта
static volatile LONG g_menuVer = 0;             // версия битмапа меню
static volatile LONG g_menuDirty = 0;           // меню надо перерисовать и показать
static volatile LONG g_menuStatusErr = 0;       // статус — ошибка (красным)
static volatile LONG g_pendingItem = -1;        // пункт, по которому кликнули в окне игры
static uint8_t* g_menuPixels = nullptr;         // BGRA premult, MENU_W×MENU_H
static WCHAR  g_menuStatus[160] = L"";
static int    g_lastD3dVer = -1, g_lastGlVer = -1;

static ID3D11Texture2D* g_menuTex = nullptr;
static ID3D11ShaderResourceView* g_menuSrv = nullptr;

static volatile LONG g_isRenPy = -1;            // -1 ещё не знаем, 0 нет, 1 да
static HWND   g_subHwnd = NULL;                 // окно, где стоит наша оконная процедура
static const WCHAR* NL_ORIG_PROC = L"NL.OVL.OrigWndProc";
static volatile LONG g_swallowMk = 0;           // MK_* кнопок, чьё нажатие проглочено
static volatile BYTE g_swallowKey[256];         // клавиши, чьё нажатие проглочено

/// Прямоугольник пункта меню (локальные координаты).
static void MenuItemRect(int item, RECT* r)
{
    r->left = 16; r->right = MENU_W - 16;
    if (item == MENU_ITEM_UNLOCK) { r->top = 58;  r->bottom = 96;  }
    else                          { r->top = 104; r->bottom = 142; }
}

/// Хит-тест: возвращает индекс пункта или -1.
static int MenuHit(int x, int y)
{
    RECT r;
    MenuItemRect(MENU_ITEM_UNLOCK, &r);
    if (x >= r.left && x < r.right && y >= r.top && y < r.bottom)
        return MENU_ITEM_UNLOCK;
    MenuItemRect(MENU_ITEM_CLOSE, &r);
    if (x >= r.left && x < r.right && y >= r.top && y < r.bottom)
        return MENU_ITEM_CLOSE;
    return -1;
}

/// Пересобирает пиксели меню через GDI+ (тёмная панель + пункты + статус).
static void RenderMenuPixels()
{
    if (!g_menuPixels)
        g_menuPixels = (uint8_t*)HeapAlloc(GetProcessHeap(), 0, MENU_W * MENU_H * 4);
    if (!g_menuPixels) return;

    Gdiplus::Bitmap bmp(MENU_W, MENU_H, PixelFormat32bppPARGB);
    Gdiplus::Graphics g(&bmp);
    g.SetSmoothingMode(Gdiplus::SmoothingModeAntiAlias);

    Gdiplus::GraphicsPath path;
    int rad = 12;
    path.AddArc(0, 0, rad * 2, rad * 2, 180, 90);
    path.AddArc(MENU_W - rad * 2 - 1, 0, rad * 2, rad * 2, 270, 90);
    path.AddArc(MENU_W - rad * 2 - 1, MENU_H - rad * 2 - 1, rad * 2, rad * 2, 0, 90);
    path.AddArc(0, MENU_H - rad * 2 - 1, rad * 2, rad * 2, 90, 90);
    path.CloseFigure();
    Gdiplus::SolidBrush panel(Gdiplus::Color(235, 14, 17, 23));
    Gdiplus::Pen border(Gdiplus::Color(90, 255, 255, 255), 1.2f);
    g.FillPath(&panel, &path);
    g.DrawPath(&border, &path);

    Gdiplus::FontFamily fam(L"Segoe UI");
    Gdiplus::Font fTitle(&fam, 15, Gdiplus::FontStyleBold, Gdiplus::UnitPixel);
    Gdiplus::Font fItem(&fam, 14, Gdiplus::FontStyleRegular, Gdiplus::UnitPixel);
    Gdiplus::Font fHint(&fam, 11, Gdiplus::FontStyleRegular, Gdiplus::UnitPixel);
    Gdiplus::SolidBrush txtHi(Gdiplus::Color(255, 235, 240, 250));
    Gdiplus::SolidBrush txtDim(Gdiplus::Color(200, 160, 170, 185));
    Gdiplus::SolidBrush txtOk(Gdiplus::Color(255, 120, 220, 140));
    Gdiplus::SolidBrush txtErr(Gdiplus::Color(255, 255, 138, 128));

    g.DrawString(L"NovelLauncher", -1, &fTitle,
                 Gdiplus::PointF(18, 14), &txtHi);
    Gdiplus::Pen sep(Gdiplus::Color(60, 255, 255, 255), 1.f);
    g.DrawLine(&sep, 16.f, 42.f, (float)MENU_W - 16, 42.f);

    // Меню показывается только в Ren'Py, поэтому приписка «(Ren'Py)» не нужна.
    const WCHAR* items[2] = { L"Разблокировать галерею", L"Закрыть" };
    for (int i = 0; i < 2; i++)
    {
        RECT r;
        MenuItemRect(i, &r);
        if (g_menuHover == i)
        {
            Gdiplus::SolidBrush hb(Gdiplus::Color(60, 80, 140, 255));
            g.FillRectangle(&hb, (Gdiplus::REAL)r.left, (Gdiplus::REAL)r.top,
                            (Gdiplus::REAL)(r.right - r.left),
                            (Gdiplus::REAL)(r.bottom - r.top));
        }
        g.DrawString(items[i], -1, &fItem,
                     Gdiplus::PointF((Gdiplus::REAL)r.left + 12,
                                     (Gdiplus::REAL)r.top + 9), &txtHi);
    }

    if (g_menuStatus[0])
        g.DrawString(g_menuStatus, -1, &fItem,
                     Gdiplus::PointF(18, 160), g_menuStatusErr ? &txtErr : &txtOk);

    g.DrawString(L"Shift+Tab / Esc — закрыть меню", -1, &fHint,
                 Gdiplus::PointF(18, (Gdiplus::REAL)MENU_H - 28), &txtDim);

    Gdiplus::BitmapData bd;
    Gdiplus::Rect rc(0, 0, MENU_W, MENU_H);
    if (bmp.LockBits(&rc, Gdiplus::ImageLockModeRead,
                     PixelFormat32bppPARGB, &bd) == Gdiplus::Ok)
    {
        for (int y = 0; y < MENU_H; y++)
            memcpy(g_menuPixels + (size_t)y * MENU_W * 4,
                   (uint8_t*)bd.Scan0 + (int)y * bd.Stride, MENU_W * 4);
        bmp.UnlockBits(&bd);
    }
    InterlockedIncrement(&g_menuVer);
}

/// Начало меню в клиентских координатах окна игры.
static void MenuOrigin(int* ox, int* oy)
{
    RECT rc;
    HWND w = GameHwnd();
    if (w && GetClientRect(w, &rc))
    {
        *ox = (rc.right - rc.left - MENU_W) / 2;
        *oy = (rc.bottom - rc.top - MENU_H) / 2;
    }
    else { *ox = 40; *oy = 40; }
}

static void OpenMenu()
{
    g_menuStatus[0] = 0;
    InterlockedExchange(&g_menuStatusErr, 0);
    InterlockedExchange(&g_menuHover, -1);
    InterlockedExchange(&g_menuOpen, 1);
    InterlockedExchange(&g_menuDirty, 1);
}

static void CloseMenu()
{
    InterlockedExchange(&g_menuOpen, 0);
    InterlockedExchange(&g_menuDirty, 1);
}

static void SetMenuStatus(const WCHAR* text, bool error)
{
    lstrcpynW(g_menuStatus, text, 160);
    InterlockedExchange(&g_menuStatusErr, error ? 1 : 0);
    InterlockedExchange(&g_menuDirty, 1);
}

// ------------------------- embedded Python (Ren'Py) -----------------------
// Ren'Py — embedded Python (py2.7 у RenPy 7 / py3 у RenPy 8) внутри процесса
// игры. Его C-API доступен из загруженного python*.dll.
//
// Ren'Py не потокобезопасен, поэтому игровое состояние меняем только из его
// главного потока: при первой команде ставим «насос» в config.periodic_callbacks
// (Ren'Py вызывает их раз в 50 мс, пока ждёт ввода), а сам код кладём в очередь.
// Из своих потоков напрямую выполняем только безопасные мелочи (WakeGame,
// проверка sys.modules).

#define PYRC_NO_PYTHON  (-1)   // в процессе нет python*.dll
#define PYRC_NO_SYMBOLS (-2)   // нет нужных функций C-API
#define PYRC_NOT_READY  (-3)   // интерпретатор ещё не инициализирован
#define PYRC_NOT_RENPY  (-4)   // это не Ren'Py (или он ещё грузится)
#define PYRC_TIMEOUT    (-5)   // игра не выполнила команду вовремя
#define PYRC_EXCEPTION  (-6)   // исключение в коде (трассировка в %TEMP%\nl_overlay.log)

static HMODULE g_py = NULL;    // python*.dll — грузится вместе с игрой и не выгружается

static HMODULE FindPython()
{
    if (g_py) return g_py;
    // Имя модуля у разных сборок разное: python39.dll, libpython3.12.dll
    // (RenPy 8.5), python27.dll (RenPy 7). Ищем по подстроке "python".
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
            && !wcsstr(low, L"librenpython"))   // librenpython — не интерпретатор
        {
            g_py = mods[i];
            return g_py;
        }
    }
    return NULL;
}

/// Выполняет Python-код прямо в текущем потоке (под GIL). 0 — ок, иначе PYRC_*.
/// Только для потокобезопасных мелочей: состояние игры меняет RunInGame.
static int RunPython(const char* code)
{
    HMODULE py = FindPython();
    if (!py) return PYRC_NO_PYTHON;

    typedef int   (*PFN_IsInit)();
    typedef int   (*PFN_Ensure)();
    typedef void  (*PFN_Release)(int);
    typedef int   (*PFN_RunStr)(const char*);

    PFN_IsInit  isInit  = (PFN_IsInit) GetProcAddress(py, "Py_IsInitialized");
    PFN_Ensure  ensure  = (PFN_Ensure) GetProcAddress(py, "PyGILState_Ensure");
    PFN_Release release = (PFN_Release)GetProcAddress(py, "PyGILState_Release");
    PFN_RunStr  run     = (PFN_RunStr) GetProcAddress(py, "PyRun_SimpleString");
    if (!isInit || !ensure || !release || !run) return PYRC_NO_SYMBOLS;
    // GIL до инициализации интерпретатора брать нельзя — процесс упадёт.
    if (!isInit()) return PYRC_NOT_READY;

    int state = ensure();
    int rc = run(code);
    release(state);
    return rc == 0 ? 0 : PYRC_EXCEPTION;
}

// Агент в игре: модуль _nl с очередью команд и насосом в periodic_callbacks.
// Повторный запуск безопасен: насос ставится один раз (после перезагрузки
// скрипта Ren'Py пересоздаёт config — тогда поставится снова).
// Совместим с py2.7 (Ren'Py 7) и py3 (Ren'Py 8).
static const char* PY_BOOT = R"PY(
def _nl_boot():
    import sys
    m = sys.modules.get('_nl')
    if m is None:
        import types
        m = types.ModuleType('_nl')
        m.q = []
        def pump(m=m):
            while m.q:
                code, done, res = m.q.pop(0)
                rc = -6
                try:
                    import renpy
                    ns = {'__name__': '_nl_cmd', 'renpy': renpy,
                          'rx': renpy.exports, 'store': renpy.store}
                    eval(compile(code, '<nl>', 'exec'), ns)
                    rc = int(ns.get('nl_result', 0))
                except Exception:
                    try:
                        import os, traceback
                        f = open(os.path.join(os.environ.get('TEMP', '.'), 'nl_overlay.log'), 'a')
                        traceback.print_exc(file=f)
                        f.close()
                    except Exception:
                        pass
                try:
                    import ctypes
                    ctypes.c_long.from_address(res).value = rc
                    ctypes.c_long.from_address(done).value = 1
                except Exception:
                    pass
        m.pump = pump
        sys.modules['_nl'] = m
    import renpy
    cfg = renpy.config
    cbs = getattr(cfg, 'periodic_callbacks', None)
    if isinstance(cbs, list):
        if m.pump not in cbs:
            cbs.append(m.pump)
    else:
        old = getattr(cfg, 'periodic_callback', None)
        if not getattr(old, '_nl', False):
            def chain(old=old, p=m.pump):
                p()
                if old is not None:
                    old()
            chain._nl = True
            cfg.periodic_callback = chain
_nl_boot()
del _nl_boot
)PY";

// Слоты результатов: насос пишет в них через ctypes, когда команда выполнена.
struct PySlot { volatile LONG done; volatile LONG result; };
static PySlot g_pySlots[32];
static volatile LONG g_pySeq = 0;

/// Выполняет код в главном потоке Ren'Py и ждёт результата до timeoutMs.
/// Возвращает nl_result из кода (>= 0) или PYRC_*.
static int RunInGame(const char* code, DWORD timeoutMs)
{
    int rc = RunPython(PY_BOOT);
    if (rc != 0) return rc == PYRC_EXCEPTION ? PYRC_NOT_RENPY : rc;

    PySlot* s = &g_pySlots[(InterlockedIncrement(&g_pySeq) - 1) & 31];
    InterlockedExchange(&s->done, 0);
    InterlockedExchange(&s->result, 0);

    // Код передаём в hex: никаких проблем с кавычками и кодировкой.
    size_t len = strlen(code);
    size_t cap = len * 2 + 256;
    char* stmt = (char*)HeapAlloc(GetProcessHeap(), 0, cap);
    if (!stmt) return PYRC_EXCEPTION;
    int pos = _snprintf_s(stmt, cap, _TRUNCATE,
        "import sys, binascii\nsys.modules['_nl'].q.append((binascii.unhexlify('");
    static const char hexd[] = "0123456789abcdef";
    for (size_t i = 0; i < len; i++)
    {
        unsigned char c = (unsigned char)code[i];
        stmt[pos++] = hexd[c >> 4];
        stmt[pos++] = hexd[c & 15];
    }
    _snprintf_s(stmt + pos, cap - pos, _TRUNCATE, "'), %llu, %llu))\n",
                (unsigned long long)(uintptr_t)&s->done,
                (unsigned long long)(uintptr_t)&s->result);
    rc = RunPython(stmt);
    HeapFree(GetProcessHeap(), 0, stmt);
    if (rc != 0) return PYRC_NOT_RENPY;

    ULONGLONG t0 = GetTickCount64();
    while (!s->done)
    {
        if (GetTickCount64() - t0 > timeoutMs) return PYRC_TIMEOUT;
        Sleep(15);
    }
    return (int)s->result;
}

// Разбудить event-driven игру: Win32-kick + Python REDRAW (Ren'Py).
// Ren'Py игнорирует WM_PAINT сам по себе — спим пока не придёт событие.
// pygame.event.post (SDL_PushEvent) потокобезопасен — можно из своего потока.
static void WakeGame()
{
    KickWindow();
    if (g_isRenPy == 1)
    {
        const char* wake =
            "import renpy,pygame\n"
            "renpy.game.interface.force_redraw=True\n"
            "pygame.event.post(renpy.game.interface.redraw_event)\n";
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

/// Читает unlock_gallery.py из папки DLL и выполняет в главном потоке игры.
static void MenuUnlockGallery()
{
    WCHAR path[MAX_PATH];
    lstrcpyW(path, g_dllDir);
    lstrcatW(path, L"unlock_gallery.py");

    HANDLE f = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, NULL,
                           OPEN_EXISTING, 0, NULL);
    if (f == INVALID_HANDLE_VALUE)
    {
        SetMenuStatus(L"Нет unlock_gallery.py рядом с overlay", true);
        return;
    }
    DWORD sz = GetFileSize(f, NULL);
    char* code = (char*)HeapAlloc(GetProcessHeap(), 0, sz + 1);
    if (!code) { CloseHandle(f); return; }
    DWORD rd = 0;
    ReadFile(f, code, sz, &rd, NULL);
    CloseHandle(f);
    code[rd] = 0;
    // UTF-8 BOM срезаем — компилятору Python нужен чистый текст
    char* p = code;
    if (rd >= 3 && (uint8_t)code[0] == 0xEF) p += 3;

    int rc = RunInGame(p, 5000);
    HeapFree(GetProcessHeap(), 0, code);

    WCHAR msg[160];
    if (rc > 0)
    {
        wsprintfW(msg, L"Готово, изменений: %d", rc);
        SetMenuStatus(msg, false);
    }
    else if (rc == 0)            SetMenuStatus(L"Всё уже открыто", false);
    else if (rc == PYRC_TIMEOUT) SetMenuStatus(L"Игра не ответила — попробуйте ещё раз", true);
    else if (rc == PYRC_EXCEPTION)
        SetMenuStatus(L"Ошибка скрипта (см. %TEMP%\\nl_overlay.log)", true);
    else if (rc == PYRC_NOT_READY) SetMenuStatus(L"Игра ещё загружается", true);
    else                         SetMenuStatus(L"Не удалось подключиться к Ren'Py", true);
}

/// Игра сейчас на переднем плане? GetAsyncKeyState видит нажатия во всей системе,
/// поэтому без этой проверки Shift+Tab или клик в другой программе срабатывали бы в игре.
static bool GameIsForeground()
{
    HWND fg = GetForegroundWindow();
    if (!fg) return false;
    DWORD pid = 0;
    GetWindowThreadProcessId(fg, &pid);
    return pid == GetCurrentProcessId();
}

// ------------------------- перехват ввода игры -------------------------

/// Клик по меню в клиентских координатах окна игры (из оконной процедуры).
/// «Закрыть» — сразу; остальные пункты выполняет поток меню.
static void MenuClickAt(int cx, int cy)
{
    int ox, oy;
    MenuOrigin(&ox, &oy);
    int hit = MenuHit(cx - ox, cy - oy);
    if (hit == MENU_ITEM_CLOSE) CloseMenu();
    else if (hit >= 0) InterlockedExchange(&g_pendingItem, hit);
}

static LONG MouseFlag(UINT msg, WPARAM wp)
{
    switch (msg)
    {
    case WM_LBUTTONDOWN: case WM_LBUTTONUP: case WM_LBUTTONDBLCLK: return MK_LBUTTON;
    case WM_RBUTTONDOWN: case WM_RBUTTONUP: case WM_RBUTTONDBLCLK: return MK_RBUTTON;
    case WM_MBUTTONDOWN: case WM_MBUTTONUP: case WM_MBUTTONDBLCLK: return MK_MBUTTON;
    case WM_XBUTTONDOWN: case WM_XBUTTONUP: case WM_XBUTTONDBLCLK:
        return GET_XBUTTON_WPARAM(wp) == XBUTTON1 ? MK_XBUTTON1 : MK_XBUTTON2;
    }
    return 0;
}

/// true — сообщение проглотить. Для сообщений мыши может убрать из wParam флаги
/// кнопок, чьё нажатие проглочено: SDL сверяет их и иначе «дожал» бы кнопку.
static bool FilterInput(UINT msg, WPARAM* wp, LPARAM lp)
{
    if (g_isRenPy != 1) return false;
    bool open = g_menuOpen != 0;
    bool repeat = (lp & (1 << 30)) != 0;

    switch (msg)
    {
    case WM_KEYDOWN:
    {
        UINT vk = (UINT)(*wp & 0xFF);
        if (vk == VK_TAB && (GetKeyState(VK_SHIFT) & 0x8000))
        {
            if (!repeat) { if (open) CloseMenu(); else OpenMenu(); }
            g_swallowKey[vk] = 1;
            return true;
        }
        if (!open) return false;
        if (vk == VK_ESCAPE && !repeat) CloseMenu();
        g_swallowKey[vk] = 1;
        return true;
    }
    case WM_KEYUP:
    {
        // Отпускание глотаем, только если глотали нажатие: иначе, например,
        // Shift, нажатый до открытия меню, «залип» бы в игре.
        UINT vk = (UINT)(*wp & 0xFF);
        if (g_swallowKey[vk]) { g_swallowKey[vk] = 0; return true; }
        return false;
    }
    case WM_CHAR: case WM_DEADCHAR:
        return open || (*wp == L'\t' && g_swallowKey[VK_TAB]);

    case WM_LBUTTONDOWN: case WM_LBUTTONDBLCLK:
    case WM_RBUTTONDOWN: case WM_RBUTTONDBLCLK:
    case WM_MBUTTONDOWN: case WM_MBUTTONDBLCLK:
    case WM_XBUTTONDOWN: case WM_XBUTTONDBLCLK:
        if (open)
        {
            LONG mk = MouseFlag(msg, *wp);
            InterlockedOr(&g_swallowMk, mk);
            if (mk == MK_LBUTTON)
                MenuClickAt(GET_X_LPARAM(lp), GET_Y_LPARAM(lp));
            return true;
        }
        *wp &= ~(WPARAM)g_swallowMk;
        return false;

    case WM_LBUTTONUP: case WM_RBUTTONUP: case WM_MBUTTONUP: case WM_XBUTTONUP:
    {
        LONG mk = MouseFlag(msg, *wp);
        if (g_swallowMk & mk) { InterlockedAnd(&g_swallowMk, ~mk); return true; }
        *wp &= ~(WPARAM)g_swallowMk;
        return false;
    }
    case WM_MOUSEMOVE:
        *wp &= ~(WPARAM)g_swallowMk;
        return false;

    case WM_MOUSEWHEEL: case WM_MOUSEHWHEEL:
        return open;     // колесо в Ren'Py — откат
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
        if (g_subHwnd == h) g_subHwnd = NULL;
    }
    else if (FilterInput(msg, &wp, lp))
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
    g_subHwnd = w;
}

/// Поток меню: определяет Ren'Py, ставит перехват ввода, обрабатывает клики
/// по пунктам и показывает изменения меню. Игру будит только когда меню
/// меняется (открылось, закрылось, сменилась подсветка или статус) —
/// не 60 раз в секунду, как раньше.
static DWORD WINAPI MenuThread(LPVOID)
{
    bool wasCombo = false, wasEsc = false, wasBtn = false;
    LONG shownOpen = 0;
    LONG64 toastWoken = 0;
    int detectAttempt = 0;
    ULONGLONG lastDetect = 0;

    for (;;)
    {
        ULONGLONG now = GetTickCount64();
        if (g_isRenPy < 0 && now - lastDetect >= 1000)
        {
            lastDetect = now;
            DetectRenPy(++detectAttempt);
        }
        if (g_isRenPy == 1) EnsureSubclass();

        // Тост истёк — будим игру один раз, иначе он остался бы в последнем кадре.
        LONG64 st = g_showTick;
        if (st && st != toastWoken && now - (ULONGLONG)st >= TOAST_SHOW_MS + 50)
        {
            toastWoken = st;
            WakeGame();
        }

        if (!GameIsForeground())
        {
            // Игра в фоне: меню закрываем и ввод не читаем. Запоминаем нажатое,
            // чтобы не сработать «задним числом» при возврате в игру.
            if (g_menuOpen) CloseMenu();
            wasCombo = (GetAsyncKeyState(VK_SHIFT) & 0x8000) && (GetAsyncKeyState(VK_TAB) & 0x8000);
            wasEsc = (GetAsyncKeyState(VK_ESCAPE) & 0x8000) != 0;
            wasBtn = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
        }
        else if (g_isRenPy == 1 && !g_subHwnd)
        {
            // Запасной путь без перехвата: опрос клавиш (ввод доходит и до игры).
            bool combo = (GetAsyncKeyState(VK_SHIFT) & 0x8000) && (GetAsyncKeyState(VK_TAB) & 0x8000);
            if (combo && !wasCombo) { if (g_menuOpen) CloseMenu(); else OpenMenu(); }
            wasCombo = combo;

            bool esc = (GetAsyncKeyState(VK_ESCAPE) & 0x8000) != 0;
            if (esc && !wasEsc && g_menuOpen) CloseMenu();
            wasEsc = esc;

            bool btn = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
            if (btn && !wasBtn && g_menuOpen)
            {
                HWND gw = GameHwnd();
                POINT p;
                if (gw && GetCursorPos(&p) && ScreenToClient(gw, &p))
                    MenuClickAt(p.x, p.y);
            }
            wasBtn = btn;
        }

        // Подсветка пункта под курсором.
        if (g_menuOpen)
        {
            HWND gw = GameHwnd();
            POINT p;
            if (gw && GetCursorPos(&p) && ScreenToClient(gw, &p))
            {
                int ox, oy;
                MenuOrigin(&ox, &oy);
                LONG hov = MenuHit(p.x - ox, p.y - oy);
                if (hov != g_menuHover)
                {
                    InterlockedExchange(&g_menuHover, hov);
                    InterlockedExchange(&g_menuDirty, 1);
                }
            }
        }

        LONG item = InterlockedExchange(&g_pendingItem, -1);
        if (item == MENU_ITEM_UNLOCK && g_menuOpen)
        {
            SetMenuStatus(L"Выполняю…", false);
            RenderMenuPixels();
            WakeGame();
            MenuUnlockGallery();      // ждёт главный поток игры, до 5 с
        }

        LONG open = g_menuOpen;
        if (InterlockedExchange(&g_menuDirty, 0) || open != shownOpen)
        {
            if (open) RenderMenuPixels();
            shownOpen = open;
            WakeGame();               // один свежий кадр — с меню или уже без него
        }

        Sleep(open ? 16 : 30);
    }
    return 0;
}

// ------------------------- рендер поверх кадра -------------------------

/// Есть ли что рисовать в этом кадре. В простое оверлей не делает ни одного
/// вызова D3D/GL: меньше работы в каждом кадре и меньше риска после потери
/// видеоустройства (сон, сброс драйвера).
static bool OverlayHasWork()
{
    return g_menuOpen
        || (g_pixels && GetTickCount64() - (ULONGLONG)g_showTick < TOAST_SHOW_MS);
}

template <class T> static void SafeRelease(T*& p)
{
    if (p) { p->Release(); p = nullptr; }
}

/// Отпустить все ресурсы оверлея на устройстве D3D (оно потеряно или сменилось:
/// после сна или сброса драйвера игра пересоздаёт устройство).
static void D3DReleaseAll()
{
    SafeRelease(g_menuSrv); SafeRelease(g_menuTex);
    SafeRelease(g_srv); SafeRelease(g_tex); SafeRelease(g_cb);
    SafeRelease(g_vs); SafeRelease(g_ps); SafeRelease(g_samp);
    SafeRelease(g_blend); SafeRelease(g_rs); SafeRelease(g_ds);
    SafeRelease(g_ctx); SafeRelease(g_dev);
    g_swap = nullptr;
    g_lastD3dVer = -1;
    InterlockedExchange(&g_d3dReady, 0);
}

static void DrawOverlayD3D(IDXGISwapChain* swap)
{
    if (!OverlayHasWork()) return;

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

    DXGI_SWAP_CHAIN_DESC sd;
    if (FAILED(swap->GetDesc(&sd))) { rtv->Release(); return; }
    float vw = (float)sd.BufferDesc.Width, vh = (float)sd.BufferDesc.Height;

    if (g_pixels && GetTickCount64() - (ULONGLONG)g_showTick < TOAST_SHOW_MS)
        DrawQuadD3D(swap, rtv, g_srv, g_texW, g_texH,
                    vw - (g_texW + 28.f), vh - (g_texH + 28.f));

    if (g_menuOpen && g_menuPixels)
    {
        if (g_lastD3dVer != g_menuVer)
        {
            if (!g_menuTex)
            {
                D3D11_TEXTURE2D_DESC td = {};
                td.Width = MENU_W; td.Height = MENU_H;
                td.MipLevels = 1; td.ArraySize = 1;
                td.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
                td.SampleDesc.Count = 1; td.Usage = D3D11_USAGE_DEFAULT;
                td.BindFlags = D3D11_BIND_SHADER_RESOURCE;
                if (SUCCEEDED(g_dev->CreateTexture2D(&td, nullptr, &g_menuTex)))
                    g_dev->CreateShaderResourceView(g_menuTex, nullptr, &g_menuSrv);
            }
            if (g_menuTex && g_menuSrv)
            {
                g_ctx->UpdateSubresource(g_menuTex, 0, nullptr,
                                       g_menuPixels, MENU_W * 4, 0);
                g_lastD3dVer = g_menuVer;
            }
        }
        if (g_menuSrv)
        {
            int ox, oy;
            MenuOrigin(&ox, &oy);           // client≈backbuffer для оконных игр
            // Свой курсор не рисуем: системный и так виден и двоился с нашим.
            DrawQuadD3D(swap, rtv, g_menuSrv, MENU_W, MENU_H, (float)ox, (float)oy);
        }
    }
    rtv->Release();
}

static HRESULT WINAPI HookPresent(IDXGISwapChain* swap, UINT sync, UINT flags)
{
    __try
    {
        {
            DXGI_SWAP_CHAIN_DESC d;
            // swapchain-окно авторитетнее эвристики EnumWindows
            if (SUCCEEDED(swap->GetDesc(&d)) && d.OutputWindow)
                g_hwnd = d.OutputWindow;
        }
        // DXGI_PRESENT_TEST — проверка состояния без вывода кадра: рисовать некуда.
        if (!(flags & DXGI_PRESENT_TEST))
        {
            if (g_shotReq) CaptureD3D(swap);
            DrawOverlayD3D(swap);
        }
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
    if (!OverlayHasWork()) return;
    HGLRC ctx = wglGetCurrentContext();
    if (!ctx) return;
    if (ctx != g_glCtx)
    {
        // Игра сменила контекст (Ren'Py пересоздаёт его, например, после сна):
        // наши имена текстур и программы принадлежат прежнему контексту. Не удаляем
        // их (в новом контексте эти номера чужие) — просто создаём всё заново.
        g_glTex = 0; g_glMenuTex = 0;
        g_glProg = 0; g_glVao = 0; g_glVbo = 0;
        g_glModern = -1; g_lastGlVer = -1;
        InterlockedExchange(&g_glReady, 0);
        g_glCtx = ctx;
    }

    if (!g_glTex)
    {
        glGenTextures(1, &g_glTex);
        if (!g_glTex) return;
        glBindTexture(GL_TEXTURE_2D, g_glTex);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP);
        GLResetUnpack();
        glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, g_texW, g_texH, 0,
                     GL_BGRA, GL_UNSIGNED_BYTE, g_pixels);
        InterlockedExchange(&g_glReady, 1);
    }

    GLint vp[4];
    glGetIntegerv(GL_VIEWPORT, vp);
    int vw = vp[2], vh = vp[3];
    if (vw < 8 || vh < 8) return;

    if (g_pixels && GetTickCount64() - (ULONGLONG)g_showTick < TOAST_SHOW_MS)
        DrawSpriteGL(g_glTex, g_texW, g_texH,
                     vw - (g_texW + 28.f), vh - (g_texH + 28.f), vw, vh);

    if (g_menuOpen && g_menuPixels)
    {
        if (!g_glMenuTex) glGenTextures(1, &g_glMenuTex);
        if (g_lastGlVer != g_menuVer && g_glMenuTex)
        {
            glBindTexture(GL_TEXTURE_2D, g_glMenuTex);
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP);
            glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP);
            GLResetUnpack();
            glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, MENU_W, MENU_H, 0,
                         GL_BGRA, GL_UNSIGNED_BYTE, g_menuPixels);
            g_lastGlVer = g_menuVer;
        }
        if (g_glMenuTex)
        {
            int ox, oy;
            MenuOrigin(&ox, &oy);
            DrawSpriteGL(g_glMenuTex, MENU_W, MENU_H, (float)ox, (float)oy, vw, vh);
        }
    }
}

static BOOL WINAPI HookWglSwap(HDC hdc)
{
    __try
    {
        {
            // DC окна авторитетнее эвристики EnumWindows
            HWND w = WindowFromDC(hdc);
            if (w) g_hwnd = w;
        }
        if (g_shotReq) CaptureGL(hdc);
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

static DWORD WINAPI PipeServer(LPVOID)
{
    char name[64];
    wsprintfA(name, "\\\\.\\pipe\\NL.OVL.%u", GetCurrentProcessId());

    for (;;)
    {
        HANDLE pipe = CreateNamedPipeA(name,
            PIPE_ACCESS_DUPLEX,                    // клиент пишет — мы отвечаем
            PIPE_TYPE_MESSAGE | PIPE_READMODE_MESSAGE | PIPE_WAIT,
            1, 8192, 256, 0, NULL);
        if (pipe == INVALID_HANDLE_VALUE) { Sleep(1000); continue; }

        ConnectNamedPipe(pipe, NULL); // ждём клиента лаунчера

        char buf[8192]; DWORD n;
        while (ReadFile(pipe, buf, sizeof buf, &n, NULL) && n > 0)
        {
            if (n >= 6 && memcmp(buf, "STATUS", 6) == 0)
            {
                // Диагностика: открыто ли меню, Ren'Py ли игра, перехвачен ли ввод.
                char reply[96];
                int rl = wsprintfA(reply, "OK menu=%d renpy=%d input=%d",
                                   g_menuOpen ? 1 : 0, (int)g_isRenPy, g_subHwnd ? 1 : 0);
                DWORD wn;
                WriteFile(pipe, reply, rl, &wn, NULL);
            }
            else if (n >= 4 && memcmp(buf, "SHOW", 4) == 0)
            {
                InterlockedExchange64(&g_showTick, (LONG64)GetTickCount64());
                WakeGame();            // event-driven игры — разбудить кадр
            }
            else if (n > 6 && memcmp(buf, "CHEAT ", 6) == 0)
            {
                // Код выполняется в главном потоке игры (см. RunInGame).
                if (n >= sizeof buf) n = sizeof buf - 1;
                buf[n] = 0;
                int rc = RunInGame(buf + 6, 3000);
                char reply[32];
                int rl = rc >= 0
                    ? wsprintfA(reply, "OK")
                    : wsprintfA(reply, "ERR:%d", rc);
                DWORD wn;
                WriteFile(pipe, reply, rl, &wn, NULL);
                WakeGame();
            }
            else if (n > 5 && memcmp(buf, "SHOT ", 5) == 0)
            {
                // Путь в UTF-8 — конвертим в wide и ждём захват до 3 сек.
                if (n >= sizeof buf) n = sizeof buf - 1;
                buf[n] = 0;
                MultiByteToWideChar(CP_UTF8, 0, buf + 5, -1,
                                    g_shotPath, MAX_PATH);
                InterlockedExchange(&g_shotDone, 0);
                InterlockedExchange(&g_shotReq, 1);
                WakeGame();            // форсировать свежий Present

                ULONGLONG t0 = GetTickCount64();
                while (!g_shotDone && GetTickCount64() - t0 < 3000)
                    Sleep(10);
                // Кадра не было (игра свёрнута, спит или висит) — снимаем запрос,
                // иначе он сработал бы «задним числом» на первом кадре после пробуждения.
                if (!g_shotDone) InterlockedExchange(&g_shotReq, 0);

                const char* reply =
                    (g_shotDone && g_shotOk) ? "OK" : "ERR";
                DWORD wn;
                WriteFile(pipe, reply, (DWORD)strlen(reply), &wn, NULL);
            }
            else
            {
                // Неизвестная команда: отвечаем, иначе клиент ждал бы ответа вечно
                // и держал единственный экземпляр pipe.
                const char* reply = "ERR:unknown";
                DWORD wn;
                WriteFile(pipe, reply, (DWORD)strlen(reply), &wn, NULL);
            }
        }
        FlushFileBuffers(pipe);
        DisconnectNamedPipe(pipe);
        CloseHandle(pipe);
    }
    return 0;
}

// ------------------------- вход -------------------------

static DWORD WINAPI Worker(LPVOID param)
{
    HMODULE self = (HMODULE)param;

    Gdiplus::GdiplusStartupInput gsi;
    if (Gdiplus::GdiplusStartup(&g_gdip, &gsi, NULL) != Gdiplus::Ok)
        return 0;
    if (LoadToastPixels() != 0)
        return 0; // без спрайта оверлей бессмыслен — завершаем поток молча

    MH_Initialize();
    InstallD3DHook();
    InstallGLHook();

    HANDLE mt = CreateThread(NULL, 0, MenuThread, NULL, 0, NULL);
    if (mt) CloseHandle(mt);

    PipeServer(NULL); // блокируется до конца процесса
    return 0;
}

BOOL WINAPI DllMain(HMODULE h, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        DisableThreadLibraryCalls(h);
        // Папка DLL — понадобится toast.png и unlock_gallery.py.
        if (GetModuleFileNameW(h, g_dllDir, MAX_PATH))
        {
            WCHAR* s = g_dllDir + lstrlenW(g_dllDir);
            while (s > g_dllDir && s[-1] != L'\\') s--;
            *s = 0;
        }
        HANDLE t = CreateThread(NULL, 0, Worker, h, 0, NULL);
        if (t) CloseHandle(t);
    }
    return TRUE;
}
