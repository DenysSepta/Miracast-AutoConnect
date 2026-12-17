"""Double-click on Windows. The console-free launcher writes the same report as lab.py run."""
import sys
import traceback
from contextlib import redirect_stderr, redirect_stdout

sys.dont_write_bytecode = True
from lab import OUT, automatic, fresh

first_run = sys.argv[1:] == ["fresh"]
directory = OUT / "fresh" if first_run else OUT
directory.mkdir(parents=True, exist_ok=True)
with (directory / "run.log").open("w", encoding="utf-8", buffering=1) as log:
    with redirect_stdout(log), redirect_stderr(log):
        try:
            if first_run:
                fresh()
            else:
                automatic()
        except Exception:
            traceback.print_exc()
            sys.exit(1)
