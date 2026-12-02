"""Send client output to the native Pudding UI game overlay."""

from collections import deque
from contextlib import contextmanager, redirect_stderr, redirect_stdout
import json
import os
from pathlib import Path
import subprocess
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
        worker.join(timeout=3.5)


def _show_overlay(game, tail, stop):
    hwnd = game.game_hwnd
    if not hwnd:
        raise RuntimeError("game window is not attached")
    root = Path(os.environ.get("LUMINE_HOME") or Path(__file__).resolve().parents[3])
    desktop = root / "Lumine2.exe"
    if not desktop.is_file():
        raise FileNotFoundError("the packaged Lumine2 desktop host is required for the game overlay")
    process = subprocess.Popen(
        [str(desktop), "--game-overlay", str(hwnd)],
        cwd=root,
        stdin=subprocess.PIPE,
        stderr=subprocess.PIPE,
        encoding="utf-8",
        errors="replace",
        creationflags=subprocess.CREATE_NO_WINDOW,
    )
    try:
        previous = None
        while not stop.is_set() and process.poll() is None:
            latest = tail.lines()
            if latest != previous:
                thoughts, logs = latest
                try:
                    process.stdin.write(json.dumps({"thoughts": thoughts, "logs": logs}, ensure_ascii=False) + "\n")
                    process.stdin.flush()
                except BrokenPipeError:
                    break
                previous = latest
            stop.wait(0.075)
    finally:
        try:
            process.stdin.close()
        except BrokenPipeError:
            pass
        process.stdin = None
        try:
            _, stderr = process.communicate(timeout=2)
        except subprocess.TimeoutExpired:
            process.terminate()
            _, stderr = process.communicate(timeout=1)
    if not stop.is_set():
        detail = stderr.strip() or f"exit code {process.returncode}"
        raise RuntimeError(detail)
