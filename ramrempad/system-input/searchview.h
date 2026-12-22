#pragma once
#include "protocol.h"

namespace rrp {
// Search draws over desktop topmost windows. Keep the view on the TSF
// thread as an owned IME popup; Rime, layout and hit testing stay in RAMREM.
class SearchView {
    HWND window = nullptr, owner = nullptr;
    HMODULE module = nullptr;
    ATOM atom = 0;
    CandidateView image;
    DWORD pressed = 0, clicked = 0;
    int wheel = 0;
    ULONGLONG lastWheel = 0;
    POINT down{}, point{};

    static LRESULT CALLBACK procedure(HWND hwnd, UINT msg, WPARAM w, LPARAM l) {
        if (msg == WM_NCCREATE) {
            auto create = reinterpret_cast<CREATESTRUCTW*>(l);
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, reinterpret_cast<LONG_PTR>(create->lpCreateParams));
        }
        auto self = reinterpret_cast<SearchView*>(GetWindowLongPtrW(hwnd, GWLP_USERDATA));
        if (self) switch (msg) {
        case WM_MOUSEACTIVATE: return MA_NOACTIVATE;
        case WM_ERASEBKGND: return 1;
        case WM_PAINT: {
            PAINTSTRUCT paint{};
            HDC dc = BeginPaint(hwnd, &paint);
            const auto& view = self->image;
            if (dc && view.pixels) {
                const auto& h = view.header;
                BITMAPINFO info{};
                info.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
                info.bmiHeader.biWidth = h.width;
                info.bmiHeader.biHeight = -h.height; // top-down, opaque BGRX
                info.bmiHeader.biPlanes = 1;
                info.bmiHeader.biBitCount = 32;
                SetDIBitsToDevice(dc, 0, 0, h.width, h.height, 0, 0, 0, h.height, view.pixels.get(), &info, DIB_RGB_COLORS);
            }
            EndPaint(hwnd, &paint);
            return 0;
        }
        case WM_MOUSEWHEEL: {
            const int delta = GET_WHEEL_DELTA_WPARAM(w);
            if (!delta) return 0;
            self->pressed = self->clicked = 0;
            const auto now = GetTickCount64();
            if (now - self->lastWheel > 500 || (delta < 0) != (self->wheel < 0)) self->wheel = 0;
            self->lastWheel = now;
            self->wheel += delta;
            // Drain one page per poll, bounding queued motion on fast wheels.
            constexpr int limit = WHEEL_DELTA * 8;
            if (self->wheel > limit) self->wheel = limit;
            if (self->wheel < -limit) self->wheel = -limit;
            return 0;
        }
        case WM_LBUTTONDOWN:
            self->wheel = 0;
            self->pressed = self->revision();
            self->down = {short(LOWORD(l)), short(HIWORD(l))};
            return 0;
        case WM_LBUTTONUP:
            self->point = {short(LOWORD(l)), short(HIWORD(l))};
            if (self->pressed && self->pressed == self->revision() &&
                abs(self->point.x - self->down.x) <= GetSystemMetrics(SM_CXDRAG) &&
                abs(self->point.y - self->down.y) <= GetSystemMetrics(SM_CYDRAG))
                self->clicked = self->pressed;
            self->pressed = 0;
            return 0;
        case WM_CANCELMODE: self->wheel = 0; self->pressed = self->clicked = 0; return 0;
        case WM_NCDESTROY:
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, 0);
            self->window = self->owner = nullptr;
            self->wheel = 0;
            self->pressed = self->clicked = 0;
            self->image = {};
            break;
        }
        return DefWindowProcW(hwnd, msg, w, l);
    }

    bool registerClass() {
        if (atom) return true;
        if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                reinterpret_cast<LPCWSTR>(&procedure), &module)) return false;
        static LONG next = 0;
        wchar_t name[72]{};
        StringCchPrintfW(name, ARRAYSIZE(name), L"RAMREM.Candidates.%lu.%ld",
                         GetCurrentThreadId(), InterlockedIncrement(&next));
        WNDCLASSEXW cls{};
        cls.cbSize = sizeof(cls);
        cls.style = CS_IME;
        cls.lpfnWndProc = procedure;
        cls.hInstance = module;
        cls.hCursor = LoadCursorW(nullptr, IDC_ARROW);
        cls.lpszClassName = name;
        atom = RegisterClassExW(&cls);
        return atom != 0;
    }

public:
    ~SearchView() { destroy(); }
    DWORD revision() const { return image.header.revision; }
    bool available() const { return window != nullptr; }
    bool prepare(ITfContext* ctx, HWND focus) {
        Ptr<ITfContextView> view;
        HWND target = nullptr;
        if (FAILED(ctx->GetActiveView(view.put())) || !view || FAILED(view->GetWnd(&target)) ||
            !target || GetWindowThreadProcessId(target, nullptr) != GetCurrentThreadId()) target = focus;
        if (!target || GetWindowThreadProcessId(target, nullptr) != GetCurrentThreadId()) return false;
        if (window && owner == target) return true;
        if (window) destroy();
        if (!registerClass()) return false;
        window = CreateWindowExW(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TOPMOST,
            MAKEINTATOM(atom), L"RAMREM", WS_POPUP, 0, 0, 0, 0, target, nullptr, module, this);
        owner = window ? target : nullptr;
        return window != nullptr;
    }

    void present(Response& reply) {
        if (!reply.composing()) { hide(); return; }
        if (!window || !reply.view.pixels) return;
        const auto h = reply.view.header;
        bool showing = !IsWindowVisible(window);
        bool resize = h.width != image.header.width || h.height != image.header.height || h.radius != image.header.radius;
        const bool repaint = !showing && !resize && h.revision == revision() &&
            h.x == image.header.x && h.y == image.header.y;
        image = std::move(reply.view);
        if (repaint) {
            InvalidateRect(window, nullptr, FALSE);
            return;
        }
        if (resize) {
            int diameter = 2 * h.radius;
            HRGN region = CreateRoundRectRgn(0, 0, h.width + 1, h.height + 1, diameter, diameter);
            if (region && !SetWindowRgn(window, region, FALSE)) DeleteObject(region);
        }
        if (!window || !SetWindowPos(window, HWND_TOPMOST, h.x, h.y, h.width, h.height,
                SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_SHOWWINDOW)) { destroy(); return; }
        InvalidateRect(window, nullptr, FALSE);
        UpdateWindow(window);
        if (window) NotifyWinEvent(showing ? EVENT_OBJECT_IME_SHOW : EVENT_OBJECT_IME_CHANGE, window, OBJID_CLIENT, 0);
    }

    bool takePointer(Packet& packet) {
        if (abs(wheel) >= WHEEL_DELTA && window && IsWindowVisible(window)) {
            packet.command = Command::Key;
            packet.key = wheel > 0 ? 0xff55 : 0xff56; // PageUp / PageDown
            wheel += wheel > 0 ? -WHEEL_DELTA : WHEEL_DELTA;
            return true;
        }
        if (!clicked) return false;
        DWORD version = clicked;
        clicked = 0;
        if (!window || version != revision() || !IsWindowVisible(window) || point.x < 0 || point.y < 0 ||
            point.x >= image.header.width || point.y >= image.header.height) return false;
        packet.command = Command::Pick;
        packet.key = version;
        packet.x = point.x;
        packet.y = point.y;
        return true;
    }
    void hide() {
        wheel = 0;
        pressed = clicked = 0;
        if (window && IsWindowVisible(window)) {
            ShowWindow(window, SW_HIDE);
            if (window) NotifyWinEvent(EVENT_OBJECT_IME_HIDE, window, OBJID_CLIENT, 0);
        }
        image = {};
    }
    void destroy() {
        hide();
        if (window) DestroyWindow(window);
        if (atom && !window && UnregisterClassW(MAKEINTATOM(atom), module)) atom = 0;
    }
#ifdef RRP_TEST_CLIENT
    HWND testWindow() const { return window; }
#endif
};
}
