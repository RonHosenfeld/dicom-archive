"""
Create or update ./.venv from ./requirements.txt. Used by agent/run.sh and
tools/test-pacs/run.sh; run it from the directory that holds requirements.txt:

    python3 -I ../tools/ensure_venv.py

Setup runs only when requirements.txt or the Python version changes. It is safe
when several processes start at once (Aspire launches four agents from the same
directory): they serialise on a kernel file lock, which the OS releases when the
holder exits for any reason, including SIGKILL. An interrupted setup can therefore
never leave a lock behind that blocks later starts.
"""

import fcntl
import hashlib
import os
import shutil
import subprocess
import sys

VENV = ".venv"
STAMP = os.path.join(VENV, ".requirements.sha256")
LOCK = ".venv-setup.lock"
LEGACY_LOCK_DIR = ".venv.lock"  # left by the old mkdir-based run.sh


def wanted() -> str:
    with open("requirements.txt", "rb") as f:
        return hashlib.sha256(sys.version.encode() + b"\0" + f.read()).hexdigest()


def up_to_date(want: str) -> bool:
    try:
        with open(STAMP) as f:
            return f.read().strip() == want
    except FileNotFoundError:
        return False


def main() -> int:
    want = wanted()
    if up_to_date(want):
        return 0

    with open(LOCK, "w") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)  # waits while another process sets up
        if up_to_date(want):              # it finished while we waited
            return 0

        shutil.rmtree(LEGACY_LOCK_DIR, ignore_errors=True)
        print(f"Setting up Python environment in {os.path.abspath(VENV)} ...", flush=True)
        subprocess.run([sys.executable, "-m", "venv", "--clear", VENV], check=True)
        subprocess.run([os.path.join(VENV, "bin", "pip"), "install", "-q",
                        "--disable-pip-version-check", "-r", "requirements.txt"], check=True)
        with open(STAMP, "w") as f:
            f.write(want)
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except subprocess.CalledProcessError as e:
        print(f"Python environment setup failed: {e}", file=sys.stderr)
        sys.exit(e.returncode or 1)
