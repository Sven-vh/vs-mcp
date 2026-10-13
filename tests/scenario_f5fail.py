"""What does VS's own F5 build do on a compile error in Open Folder mode? (build=false skips our build step)"""
from pathlib import Path
import shutil
import subprocess
import sys
from mcp_call import Client
EXAMPLE = Path(__file__).resolve().parent.parent / "example"

SRC = str(EXAMPLE / "playground" / "main.cpp")
BACKUP = str(EXAMPLE / "_main_backup.cpp")
PID = sys.argv[1]

sys.stdout.reconfigure(encoding="utf-8")
shutil.copyfile(SRC, BACKUP)
c = Client()
try:
    text = open(SRC, encoding="utf-8").read()
    open(SRC, "w", encoding="utf-8").write(text.replace("int32_t total = 0;", "int32_t total = 0 // missing semicolon", 1))
    err, out = c.call("debug_start", {"mode": "run", "build": False, "timeout_seconds": 30})
    print(f"=== debug_start{'  [ERROR]' if err else ''}\n{out}\n")
    print(subprocess.run(["powershell", "-File", str(Path(__file__).parent / "windows.ps1"), "-ProcessId", PID], capture_output=True, text=True).stdout)
    err, out = c.call("debuggee_dialog", {"target": "vs"})
    print(f"=== debuggee_dialog vs{'  [ERROR]' if err else ''}\n{out}\n")
finally:
    shutil.copyfile(BACKUP, SRC)
    print("main.cpp restored")
    c.close()
