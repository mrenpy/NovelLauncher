// gltest.cpp — минимальное OpenGL-приложение для проверки оверлея:
// окно + legacy GL контекст + SwapBuffers ~60fps.
#include <windows.h>
#include <gl/GL.h>
#pragma comment(lib, "opengl32.lib")
#pragma comment(lib, "user32.lib")
#pragma comment(lib, "gdi32.lib")

static LRESULT CALLBACK WndProc(HWND h, UINT m, WPARAM w, LPARAM l)
{
    if (m == WM_DESTROY) { PostQuitMessage(0); return 0; }
    return DefWindowProc(h, m, w, l);
}

int WINAPI WinMain(HINSTANCE inst, HINSTANCE, LPSTR, int)
{
    WNDCLASSA wc = { 0 };
    wc.lpfnWndProc = WndProc; wc.hInstance = inst;
    wc.lpszClassName = "NLOVL_GlTest"; wc.hCursor = LoadCursor(NULL, IDC_ARROW);
    wc.style = CS_OWNDC;
    RegisterClassA(&wc);
    HWND w = CreateWindowExA(0, wc.lpszClassName, "OpenGL overlay test",
        WS_OVERLAPPEDWINDOW, 200, 200, 900, 620, NULL, NULL, inst, NULL);
    ShowWindow(w, SW_SHOW);

    HDC dc = GetDC(w);
    PIXELFORMATDESCRIPTOR pfd = { sizeof(pfd), 1 };
    pfd.dwFlags = PFD_DRAW_TO_WINDOW | PFD_SUPPORT_OPENGL | PFD_DOUBLEBUFFER;
    pfd.iPixelType = PFD_TYPE_RGBA; pfd.cColorBits = 32;
    int pf = ChoosePixelFormat(dc, &pfd);
    SetPixelFormat(dc, pf, &pfd);
    HGLRC glrc = wglCreateContext(dc);
    wglMakeCurrent(dc, glrc);

    MSG msg;
    float hue = 0.f;
    while (true)
    {
        while (PeekMessage(&msg, NULL, 0, 0, PM_REMOVE))
        {
            if (msg.message == WM_QUIT) return 0;
            TranslateMessage(&msg); DispatchMessage(&msg);
        }
        hue += 0.002f; if (hue > 1) hue -= 1;
        glViewport(0, 0, 900, 620);
        glClearColor(0.08f + 0.25f*hue, 0.10f, 0.18f, 1.f);
        glClear(GL_COLOR_BUFFER_BIT);
        SwapBuffers(dc);
        Sleep(16);
    }
}
