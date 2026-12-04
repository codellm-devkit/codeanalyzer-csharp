"""Console-script entry point: run the bundled ``cansharp`` binary.

``pip install codeanalyzer-csharp`` installs ``cansharp`` and ``codeanalyzer-csharp`` launchers
(see ``[project.scripts]`` in ``pyproject.toml``) that call :func:`main`, which hands the process
to the platform binary with every argument and the exit code passed through unchanged.
"""

from __future__ import annotations

import os
import subprocess
import sys

from . import bin_path


def main() -> "int | None":
    """Exec the bundled ``cansharp`` binary with the current argv (minus argv[0])."""
    binary = str(bin_path())
    args = [binary, *sys.argv[1:]]

    if os.name == "posix":
        # Replace this process: no Python process lingers; signals/exit codes go to cansharp.
        os.execv(binary, args)

    # Windows has no POSIX-like execv; spawn and propagate the code.
    return subprocess.call(args)


if __name__ == "__main__":
    sys.exit(main())
