"""Runs the checks the README describes, on this machine.

    python tools/see_it_run.py           scripts/check.sh in Docker
    python tools/see_it_run.py --bench   the same with BENCH=1 (the timing run)

In Docker (mcr.microsoft.com/dotnet/sdk:8.0 with python3, limited to 4 CPUs) on a copy of the project:
scripts/check.sh builds the solution (the tray app against the Windows Forms reference pack), checks the
formatting, runs the xUnit tests, recomputes the password hash with Python, and runs deckless-cli against the
fake OBS in its own process.

Not covered here, because it needs a Windows desktop: the tray app itself, RegisterHotKey, and a real OBS.
tools/windows_check.py runs those.
Exit code 1 when a check fails.
"""
import pathlib
import re
import subprocess
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent
sys.stdout.reconfigure(encoding="utf-8", errors="replace")
IMAGE = "mcr.microsoft.com/dotnet/sdk:8.0"
results = []


def check(name, good, detail=""):
    results.append(bool(good))
    print(("ok   " if good else "FAIL ") + name, detail, flush=True)


def main():
    bench = "--bench" in sys.argv
    script = ("apt-get update -qq >/dev/null && apt-get install -y -qq python3 >/dev/null 2>&1;"
              " mkdir /w && cd /src && tar --exclude='./*/*/bin' --exclude='./*/*/obj' -cf - . | tar -xf - -C /w && cd /w"
              " && dotnet --version && " + ("BENCH=1 " if bench else "") + "scripts/check.sh; echo \"check exit $?\"")
    ran = subprocess.run(["docker", "run", "--rm", "--cpus=4", "-v", f"{ROOT}:/src:ro", "-v", "deckless-nuget:/root/.nuget/packages",
                          IMAGE, "bash", "-c", script], capture_output=True, timeout=3000)
    said = re.sub(r"\x1b\[[0-9;]*m", "", ran.stdout.decode("utf-8", "replace") + ran.stderr.decode("utf-8", "replace"))
    sdk = re.search(r"^8\.\d+\.\d+", said, re.M)
    print("     .NET SDK " + (sdk.group(0) if sdk else "?"))
    tests = re.search(r"Passed!.*?Failed:\s*(\d+), Passed:\s*(\d+).*", said)
    check("the xUnit tests pass", tests and tests.group(1) == "0", " ".join(tests.group(0).split()) if tests else said[-1500:])
    check("the password hash recomputed with Python matches", "hash ok:" in said)
    cli = re.search(r".*cli checks.*|.*\d+ of \d+.*", said)
    check("scripts/check.sh passes: build, format, tests, hash, deckless-cli against the fake OBS",
          "check exit 0" in said, (cli.group(0).strip() if cli else "") if "check exit 0" in said else said[-2500:])
    if bench:
        start = said.find("== bench") if "== bench" in said else max(0, len(said) - 4000)
        print(said[start:][:4000])
    print(sum(results), "of", len(results))
    return 0 if all(results) else 1


if __name__ == "__main__":
    sys.exit(main())
