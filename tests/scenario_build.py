"""Build failure handling: inject a compile error into the playground, debug_start must refuse with the errors; then restore."""
from pathlib import Path
import shutil
import sys
from mcp_call import Client
EXAMPLE = Path(__file__).resolve().parent.parent / "example"

SRC = str(EXAMPLE / "playground" / "main.cpp")
BACKUP = str(EXAMPLE / "_main_backup.cpp")
EXE = str(EXAMPLE / "out" / "build" / "x64-Debug" / "bin" / "playground.exe")

sys.stdout.reconfigure(encoding="utf-8")
shutil.copyfile(SRC, BACKUP)
c = Client()
c.call("debug_stop", {})
try:
    text = open(SRC, encoding="utf-8").read()
    open(SRC, "w", encoding="utf-8").write(text.replace("int32_t total = 0;", "int32_t total = 0 // missing semicolon\n\tundefined_function();", 1))
    for name, args in [("debug_start", {"exe": EXE, "build": True}), ("get_error_list", {"errors_only": True, "max": 5})]:
        err, out = c.call(name, args)
        print(f"=== {name}{'  [ERROR]' if err else ''}\n{out}\n")
finally:
    shutil.copyfile(BACKUP, SRC)
    print("main.cpp restored")
    err, out = c.call("build", {})
    print(f"=== build after restore{'  [ERROR]' if err else ''}\n{out.splitlines()[0]}")
    c.close()
