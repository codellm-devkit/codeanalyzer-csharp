"""Prebuilt ``cansharp`` (codeanalyzer-csharp) backend binary for CLDK.

This package carries the platform-specific ``cansharp`` executable (a framework-dependent
single-file .NET app built from this repo) and exposes its filesystem path. CLDK's Python SDK
depends on this package and calls :func:`bin_path` to locate the analyzer.

Each wheel is platform-tagged and contains the single binary for that platform; pip resolves
the correct wheel at install time. The binary needs the .NET 10 runtime; full-fidelity analysis
of a .NET project also needs the .NET SDK (targeting packs) and a prior ``dotnet restore``.
"""

from __future__ import annotations

import os
import stat
import sys
from importlib import resources
from pathlib import Path

__version__ = "0.2.0"

__all__ = ["bin_path", "__version__"]

_BINARY_NAME = "cansharp" + (".exe" if sys.platform == "win32" else "")


def bin_path() -> Path:
    """Return the absolute path to the bundled ``cansharp`` binary.

    Raises:
        FileNotFoundError: if the wheel for this platform did not include a binary
            (an unsupported platform, or a source/dev install with no build run).
    """
    resource = resources.files("codeanalyzer_csharp") / "_bin" / _BINARY_NAME
    with resources.as_file(resource) as extracted:
        path = Path(extracted)

    if not path.exists():
        raise FileNotFoundError(
            f"Bundled cansharp binary not found at {path}. "
            "This usually means there is no prebuilt wheel for your platform; build it with "
            "`dotnet publish src/Cansharp -c Release` and point CLDK at it via "
            "analysis_backend_path or by placing it on PATH."
        )

    # Wheels may not preserve the executable bit on POSIX; restore it best-effort.
    if os.name == "posix":
        mode = path.stat().st_mode
        path.chmod(mode | stat.S_IEXEC | stat.S_IXGRP | stat.S_IXOTH)

    return path
