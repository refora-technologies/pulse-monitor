# Keeps measurements, traces, logs and paths from one computer out of the repository, and fails
# the build when it finds one.
#
#     python tests/checks/hygiene.py              checks every tracked file
#     python tests/checks/hygiene.py --self-test  proves each rule catches what it is for
#

import re
import subprocess
import sys
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]

# Traces, dumps and logs: measurement output, never source.
BANNED_SUFFIXES = (".etl", ".dmp", ".trace", ".evtx", ".log", ".blg")
BANNED_NAMES = re.compile(r"(^|/)pulse-diagnostics-[^/]*\.txt$", re.IGNORECASE)

# The project's own folders. A file in any other one is not part of it.
FOLDERS = {".github", ".vscode", "controls", "converters", "core", "docs", "ingame", "languages",
           "linux", "models", "release-notes", "resources", "services", "tests", "viewmodels", "views"}

# A path inside someone's Windows profile, or on a drive other than C:, is a path from one
# machine. %USERPROFILE% and environment variables are fine; they are what code should use.
PERSONAL_PATH = re.compile(r"\b[A-Za-z]:[\\/]+(?:Users|Documents and Settings)[\\/]+(?![%$])\w"
                           r"|\b[D-Zd-z]:[\\/]+\w")

# Anything bigger than this needs a reason to be in the repository.
MAX_BYTES = 1_000_000
ALLOWED_LARGE = {
    # Which country an address is in. DB-IP replaces its list every month, so a build cannot
    # fetch the one it was made from (Resources/Network/pack-countries.py).
    "Resources/Network/countries.bin",
}

TEXT_SUFFIXES = (".cs", ".xaml", ".py", ".ps1", ".iss", ".csproj", ".md", ".txt", ".yml",
                 ".yaml", ".json", ".manifest", ".gitignore", ".sh", ".cmd", ".bat")


def problems(files, read):
    """Every rule broken by these files. `read(path)` returns its text, or None."""
    found = []
    for path in files:
        p = path.replace("\\", "/")
        low = p.lower()
        if low.endswith(BANNED_SUFFIXES) or BANNED_NAMES.search(p):
            found.append(("measurement or log file", p))
        if "/" in low and low.split("/")[0] not in FOLDERS:
            found.append(("not one of the project's folders", p))
        size = read(p, size=True)
        if size is not None and size > MAX_BYTES and p not in ALLOWED_LARGE:
            found.append((f"file over {MAX_BYTES:,} bytes", p))
        # This file is exempt from the path rule only: its self-test holds made-up example paths.
        if p == "tests/checks/hygiene.py":
            continue
        if low.endswith(TEXT_SUFFIXES) or "." not in Path(p).name:
            text = read(p)
            if text:
                for n, line in enumerate(text.splitlines(), 1):
                    if PERSONAL_PATH.search(line):
                        found.append(("path from one machine", f"{p}:{n}"))
    return found


def read_repo(path, size=False):
    f = REPO / path
    if not f.is_file():
        return None
    if size:
        return f.stat().st_size
    try:
        return f.read_text(encoding="utf-8-sig", errors="replace")
    except OSError:
        return None


def self_test():
    """Feeds made-up files through the rules; each must be caught, and clean ones must not."""
    samples = {
        "trace-r1.etl": "",
        "notes/pulse-diagnostics-20261018-101010.txt": "",
        "scratch/run-all.py": "",
        "old copy/x.md": "",
        "Services/Thing.cs": 'var p = @"C:\\Users\\someone\\AppData\\Local";',
        "build.ps1": "Copy-Item D:\\work\\pulse\\x.exe .",
        "big.bin": None,
    }
    clean = {
        "Services/Fine.cs": 'var p = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);',
        "setup.iss": 'Source: "C:\\Program Files\\x"; DestDir: "{app}"',
        "README.md": "Paths are shown as %USERPROFILE%\\AppData\\Roaming\\Refora\\Pulse.",
    }

    def fake(path, size=False):
        if size:
            return 5_000_000 if path == "big.bin" else 10
        return samples.get(path, clean.get(path))

    ok = True
    caught = {p.split(":")[0] for _, p in problems(list(samples), fake)}
    for name in samples:
        hit = name in caught
        ok &= hit
        print(f"  {'PASS' if hit else 'FAIL'}  caught: {name}")
    for name in clean:
        hit = bool(problems([name], fake))
        ok &= not hit
        print(f"  {'PASS' if not hit else 'FAIL'}  left alone: {name}")
    total = len(samples) + len(clean)
    failed = sum(1 for n in samples if n not in caught) + sum(1 for n in clean if problems([n], fake))
    print(f"\n{total - failed} passed, {failed} failed")
    return 0 if ok else 1


def left_out(setup, tracked, on_disk):
    """Files the installer is built from that are here but not in the repository. It builds on
    this PC and nowhere else. Programs are the exception: they are fetched or built, and pinned."""
    tracked = {f.lower() for f in tracked}
    missing = []
    for pattern in re.findall(r'(?m)^Source: "(Resources\\[^"]+)"', setup):
        for path in on_disk(pattern.replace("\\", "/")):
            if not path.lower().endswith(".exe") and path.lower() not in tracked:
                missing.append(("the installer needs it, but it is not in the repository", path))
    return missing


def main():
    if "--self-test" in sys.argv:
        return self_test()
    def listed(*how):
        return subprocess.run(["git", "ls-files", *how], cwd=REPO, capture_output=True, text=True,
                              check=True).stdout.splitlines()

    # The rules look at what is about to be committed too, so a file fails here before it is in
    # the history rather than after. What the installer needs has to be committed already.
    files = listed()
    found = problems(files + listed("--others", "--exclude-standard"), read_repo)
    found += left_out((REPO / "setup.iss").read_text(encoding="utf-8-sig"), files,
                      lambda pattern: [p.relative_to(REPO).as_posix() for p in REPO.glob(pattern)])
    print(f"Checked {len(files)} tracked files.")
    for rule, where in found:
        print(f"  FAIL  {rule}: {where}")
    print(f"\n{0 if found else 1} passed, {1 if found else 0} failed")
    return 1 if found else 0


if __name__ == "__main__":
    sys.exit(main())
