"""Double-click to test setup on a new disposable Android TV."""
from pathlib import Path
import runpy
import sys

sys.argv[1:] = ["fresh"]
runpy.run_path(str(Path(__file__).with_name("run.pyw")), run_name="__main__")
