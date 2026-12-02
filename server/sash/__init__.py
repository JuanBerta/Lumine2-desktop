"""SASH: a real-time serving engine for Qwen3.5 action/reasoning models.

Run the server with ``python -m sash.server``; ``--reasoning`` (default) or
``--no-reasoning`` selects how the model and its context behave.
"""

import sys

ENGINE = "sash"


def _configure_windows_triton() -> None:
    """Resolve the bundled compiler and CUDA files in a relocated Triton wheel."""
    import os
    import sysconfig
    from importlib.util import find_spec
    from pathlib import Path

    spec = find_spec("triton")
    if spec is None or not spec.origin:
        return
    triton_dir = Path(spec.origin).resolve().parent
    if triton_dir == (Path(sysconfig.get_path("platlib")) / "triton").resolve():
        return

    compiler = triton_dir / "runtime" / "tcc" / "tcc.exe"
    if not os.environ.get("CC") and compiler.is_file():
        os.environ["CC"] = str(compiler)

    cuda = triton_dir / "backends" / "nvidia"
    if (not (os.environ.get("CUDA_PATH") or os.environ.get("CUDA_HOME"))
            and all((cuda / file).is_file() for file in (
                "bin/ptxas.exe", "include/cuda.h", "lib/x64/cuda.lib",
            ))):
        os.environ["CUDA_PATH"] = str(cuda)
        os.environ["CUDA_HOME"] = str(cuda)


if sys.platform == "win32":
    _configure_windows_triton()
