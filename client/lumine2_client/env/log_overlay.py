"""Show recent client output in its own Win32 window over the game."""

from collections import deque
from contextlib import contextmanager, redirect_stderr, redirect_stdout
import ctypes
from ctypes import wintypes
import sys
import threading


class _LogTail:
    def __init__(self):
        self.lock = threading.Lock()
        self.text = ""
        self.thoughts = deque(maxlen=12)

    def append(self, text):
        with self.lock:
            self.text = (self.text + text)[-4096:]

    def add_thought(self, step, text):
        if text := text.strip():
            with self.lock:
                self.thoughts.appendleft(f"#{step}  {text[:4096]}")

    def lines(self):
        with self.lock:
            logs = tuple(line.strip() for line in reversed(self.text.splitlines()) if line.strip())
            return tuple(self.thoughts), logs[:8]


class _Tee:
    def __init__(self, original, tail):
        self.original = original
        self.tail = tail

    def write(self, text):
        written = self.original.write(text)
        self.tail.append(text)
        return written

    def __getattr__(self, name):
        return getattr(self.original, name)


@contextmanager
def game_log_overlay(game):
    """Mirror console output until the client exits. Overlay errors are nonfatal."""
    if game.monitor_index is not None:
        raise ValueError("The log overlay requires game window capture")
    tail, stop = _LogTail(), threading.Event()
    stderr = sys.stderr

    def show():
        try:
            _show_overlay(game, tail, stop)
        except Exception as exc:
            print(f"Game log overlay unavailable: {exc}", file=stderr, flush=True)

    worker = threading.Thread(target=show, name="game-log-overlay", daemon=True)
    worker.start()
    try:
        with redirect_stdout(_Tee(sys.stdout, tail)), redirect_stderr(_Tee(stderr, tail)):
            yield tail
    finally:
        stop.set()
        worker.join(timeout=1)


def _show_overlay(game, tail, stop):
    import win32api as api
    import win32con as con
    import win32gui as gui

    # Keep all overlay geometry in physical pixels, even on mixed-DPI displays.
    user32 = ctypes.WinDLL("user32", use_last_error=True)
    user32.SetThreadDpiAwarenessContext.argtypes = [wintypes.HANDLE]
    user32.SetThreadDpiAwarenessContext.restype = wintypes.HANDLE
    user32.SetThreadDpiAwarenessContext(ctypes.c_void_p(-4))  # Per-monitor aware V2
    user32.GetDpiForWindow.argtypes = [wintypes.HWND]
    user32.GetDpiForWindow.restype = wintypes.UINT

    lines, dpi, font_dpi = ((), ()), 96, None
    brush = gui.CreateSolidBrush(api.RGB(21, 24, 30))
    font = hwnd = atom = None
    instance = api.GetModuleHandle(None)

    def paint(window, message, wparam, lparam):
        if message == con.WM_MOUSEACTIVATE:
            return con.MA_NOACTIVATE
        if message == con.WM_ERASEBKGND:
            return 1
        if message != con.WM_PAINT:
            return gui.DefWindowProc(window, message, wparam, lparam)
        dc, paint_state = gui.BeginPaint(window)
        try:
            bounds = gui.GetClientRect(window)
            gui.FillRect(dc, bounds, brush)
            if font is not None:
                previous = gui.SelectObject(dc, font)
                try:
                    _draw_text(gui, con, api, dc, bounds, lines, dpi)
                finally:
                    gui.SelectObject(dc, previous)
        finally:
            gui.EndPaint(window, paint_state)
        return 0

    try:
        window_class = gui.WNDCLASS()
        window_class.hInstance = instance
        window_class.lpszClassName = "Lumine2GameLogOverlay"
        window_class.lpfnWndProc = paint
        atom = gui.RegisterClass(window_class)
        flags = (con.WS_EX_LAYERED | con.WS_EX_TRANSPARENT | con.WS_EX_NOACTIVATE
                 | con.WS_EX_TOOLWINDOW | con.WS_EX_TOPMOST)
        # An independent top-level HWND stays outside the game's WGC capture item.
        hwnd = gui.CreateWindowEx(flags, atom, "Lumine2 游戏日志", con.WS_POPUP,
                                  0, 0, 0, 0, None, None, instance, None)
        gui.SetLayeredWindowAttributes(hwnd, 0, 223, con.LWA_ALPHA)
        previous_bounds = None
        while not stop.is_set():
            gui.PumpWaitingMessages()
            target = game.game_hwnd
            bounds = None
            if target and gui.GetForegroundWindow() == target:
                _, _, width, height = gui.GetClientRect(target)
                x, y = gui.ClientToScreen(target, (0, 0))
                dpi = user32.GetDpiForWindow(target) or 96
                inset = 12 * dpi // 96
                if width >= 240 * dpi // 96 and height >= 200 * dpi // 96:
                    overlay_height = min(296 * dpi // 96, height - 2 * inset)
                    bounds = (x + inset, y + height - inset - overlay_height,
                              min(width - 2 * inset, 650 * dpi // 96), overlay_height, dpi)
            if bounds != previous_bounds:
                if bounds is None:
                    gui.ShowWindow(hwnd, con.SW_HIDE)
                else:
                    if font_dpi != dpi:
                        font_settings = gui.LOGFONT()
                        font_settings.lfFaceName = "Microsoft YaHei UI"
                        font_settings.lfHeight = -(14 * dpi // 96)
                        next_font = gui.CreateFontIndirect(font_settings)
                        if font is not None:
                            gui.DeleteObject(font)
                        font, font_dpi = next_font, dpi
                    gui.SetWindowPos(hwnd, con.HWND_TOPMOST, *bounds[:4],
                                     con.SWP_NOACTIVATE | con.SWP_NOOWNERZORDER | con.SWP_SHOWWINDOW)
                    gui.InvalidateRect(hwnd, None, False)
                previous_bounds = bounds
            latest = tail.lines()
            if latest != lines:
                lines = latest
                if bounds is not None:
                    gui.InvalidateRect(hwnd, None, False)
            stop.wait(0.075)
    finally:
        if hwnd is not None and gui.IsWindow(hwnd):
            gui.DestroyWindow(hwnd)
        if atom is not None:
            gui.UnregisterClass(atom, instance)
        if font is not None:
            gui.DeleteObject(font)
        gui.DeleteObject(brush)


def _draw_text(gui, con, api, dc, bounds, lines, dpi):
    _, _, width, height = bounds
    split = height * 3 // 4
    pad, row = 4 * dpi // 96, 18 * dpi // 96
    divider = gui.CreateSolidBrush(api.RGB(74, 83, 99))
    try:
        gui.FillRect(dc, (0, split, width, split + max(1, dpi // 96)), divider)
    finally:
        gui.DeleteObject(divider)
    gui.SetBkMode(dc, con.TRANSPARENT)
    thoughts, logs = lines
    _draw_pane(gui, con, api, dc, width, 0, split, pad, row, "推理",
               thoughts or ("等待模型输出推理文字…",))
    _draw_pane(gui, con, api, dc, width, split, height, pad, row, "Lumine2 游戏日志",
               logs)


def _draw_pane(gui, con, api, dc, width, top, bottom, pad, row, title, lines):
    gui.SetTextColor(dc, api.RGB(160, 206, 255))
    y = top + pad
    gui.DrawText(dc, title, -1, (pad, y, width - pad, y + row), con.DT_SINGLELINE)
    gui.SetTextColor(dc, api.RGB(245, 248, 253))
    flags = con.DT_WORDBREAK | con.DT_END_ELLIPSIS | con.DT_NOPREFIX
    y += row
    row_height = gui.GetTextMetrics(dc)["Height"]
    for line in lines:
        available = (bottom - pad - y) // row_height * row_height
        if available < row_height:
            break
        measured, _ = gui.DrawText(dc, line, -1, (pad, 0, width - pad, 0), flags | con.DT_CALCRECT)
        text_bottom = y + min(available, max(row_height, measured))
        gui.DrawText(dc, line, -1, (pad, y, width - pad, text_bottom), flags)
        y = text_bottom + pad // 2
