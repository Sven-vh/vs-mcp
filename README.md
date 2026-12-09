<div align="center">

# MCP Debugger for Visual Studio

**Let your AI coding agent drive the Visual Studio debugger (2022 and 2026).**<br>
It sets the breakpoints, steps through the code, reads the variables - and tells you what is wrong.

[![Build](https://github.com/Sven-vh/VsMcpDebugger/actions/workflows/build.yml/badge.svg)](https://github.com/Sven-vh/VsMcpDebugger/actions/workflows/build.yml)
[![Latest release](https://img.shields.io/github/v/release/Sven-vh/VsMcpDebugger?label=download&color=5C2D91)](https://github.com/Sven-vh/VsMcpDebugger/releases/latest)
![Visual Studio 2022 | 2026](https://img.shields.io/badge/Visual%20Studio-2022%20%7C%202026-5C2D91?logo=visualstudio&logoColor=white)
![MCP](https://img.shields.io/badge/MCP-Claude%20Code%20%7C%20any%20client-D97757)

### [⬇&nbsp; Download VsMcpDebugger.vsix](https://github.com/Sven-vh/VsMcpDebugger/releases/latest/download/VsMcpDebugger.vsix)

[Install](#-install) · [Try it](#-try-it) · [In Visual Studio](#-in-visual-studio) · [For AI agents](#-for-ai-agents) · [Development](#-development)

</div>

<a href="docs/media/demo.mp4"><img src="docs/media/demo.gif" alt="Claude Code sets a data breakpoint in Visual Studio and finds the line that overwrites the player's health" width="100%"></a>

<p align="center"><sub>▶ <i>"The hero should end with 60 HP, but the game prints 6578516. Something is overwriting health. Find out what with the debugger."</i> - Claude Code puts a data breakpoint on <code>health</code>, Visual Studio stops on the exact line that overwrites it, and Claude explains the buffer overflow (sped up while it thinks, <a href="docs/media/demo.mp4">video</a>, <a href="example/arena/main.cpp">the program</a>).</sub></p>

## ✨ What it does

You describe the problem; the agent uses the real Visual Studio debugger to investigate it - the same
one you use, in your own Visual Studio window, so you can watch every step.

| You ask | The agent |
|---|---|
| *"The assert at the end fails - find out why."* | sets breakpoints, runs (F5 / F10), steps in and out, reads the locals, reports the cause |
| *"Something keeps overwriting `health` - what?"* | sets a **data breakpoint** on it; the program stops right after the line that changed it (`Data: hero.health = 104 (was 80)`) |
| *"Break in `Update()` when `health < 0`."* | adds a conditional breakpoint and waits for it to hit |
| *"Step through that loop until `total > 100`."* | steps for you and returns one line per step: line, and the values that changed |
| *"Skip that call" / "run that again"* | moves the yellow arrow (Set Next Statement), refusing moves that would corrupt the stack |
| *"Why does it crash with the `crash` argument?"* | launches the program, catches the access violation, shows the line and the null pointer |
| *"Stop when that exception is thrown."* | turns on break-when-thrown for that exception type and runs to the `throw` |
| *"What's in `inventory` at that point?"* | expands structs, pointers, `std::vector` / `std::map` / `std::string`, or dumps raw memory |
| *"It hangs - where is it stuck?"* | pauses the program, groups the threads by call stack (Parallel Stacks), freezes threads |
| *"Attach to the running game."* | lists the processes and attaches to it |
| *"Fix it and check again."* | edits, applies the change while paused (Edit and Continue) or rebuilds, runs it again |

Everything a person does in the debugger: **build · start / attach · breakpoints (conditions, hit
counts, tracepoints, data breakpoints, thread filters, groups) · step over / into / out · run to
line · set next statement · pause · call stack · threads and parallel stacks · locals · watches ·
evaluate · change variables · memory · registers · modules · exception settings · Edit and Continue ·
Output window · the program's console · assert and crash dialogs**. Works with C++ (including CMake
"Open Folder" projects) and .NET.

### ⚡ Built for agents

Each tool call is a round trip for the agent, so the tools are designed to need few of them and to
answer briefly:

- **Every stop reports only what changed** - changed locals with their old value, the call stack only
  when it changed, runtime frames collapsed, short relative paths.
- **`batch`** runs several steps in one call (*set breakpoint → start → read three values*) and stops
  early if something unexpected happens.
- **`step_until`** steps until a condition or line and returns a compact trace instead of dozens of
  step + inspect calls.
- **Breakpoints by code text** (`text="total += data[i]"`) keep working after edits shift line numbers.

## 📦 Install

> [!TIP]
> **Easiest: ask your AI.** Paste this into Claude Code (or your agent of choice):
>
> *Install the Visual Studio MCP Debugger for me: https://github.com/Sven-vh/VsMcpDebugger*
>
> It follows the [instructions for AI agents](#-for-ai-agents) below. It will ask you to close Visual
> Studio for a moment, because extensions can only be installed while VS is closed.

**Or do it yourself (1 minute):**

1. **[Download VsMcpDebugger.vsix](https://github.com/Sven-vh/VsMcpDebugger/releases/latest/download/VsMcpDebugger.vsix)** (always the latest build).
2. **Close Visual Studio**, double-click the downloaded file and click **Install**.
   (Windows may say the extension isn't signed - that's expected, install anyway.)
3. **Start Visual Studio.** A bar appears at the top - click **Set up Claude Code**:

   <img src="docs/media/setup-bar.png" alt="Set up Claude Code bar in Visual Studio" width="760">

   No bar? Use **Tools > MCP Debugger: Set up Claude Code**.
4. **Start a new Claude Code session** and ask it to debug something. That's it.

Requirements: Windows, Visual Studio 2022 or 2026 (Community, Professional or Enterprise), and
[Claude Code](https://claude.com/claude-code) - or any other MCP client
([see below](#other-mcp-clients)). Updating = installing a newer .vsix the same way.

## 🧪 Try it

The [`example`](example) folder has small programs to try it on. In Visual Studio: **File > Open > Folder...**
→ `example`, pick a target in the **Startup Item** dropdown, then ask your agent:

- **`arena`** (the program from the video; also opens on its own: `example/arena`) - *"The hero should end with
  60 HP, but the game prints 6578516. Something is overwriting health. Find out what with the debugger."*
- **`health_demo`** - *"health_demo fails its assert. Debug it in Visual Studio and tell me why."*
- **`playground`** - *"Run playground with the crash argument and tell me which line crashes and why."*
  It also has `assert`, `throw`, `spin` (endless loop), `exit3` and `deep` modes - see [example/README.md](example/README.md).

## 🧭 In Visual Studio

| Where | What |
|---|---|
| **Tools > MCP Debugger: Enabled** | On/off switch. Off = agents cannot see or control this Visual Studio at all. |
| **Tools > Options > MCP Debugger** | Settings: what agents may do (start/step, build, breakpoints, change variables, click dialogs, run any VS command), timeouts, how much detail they get. |
| **View > Other Windows > MCP Debugger** | Status: connected agents, current debugger state, the agent's watch list, and a log of every request. |

**Safe by design:** everything stays on your PC - the extension only listens on a local named pipe
that only your Windows account can open. Agents see the same debugger you do; you can take over at
any time. Running arbitrary VS commands is off by default.

<details>
<summary><b>Troubleshooting</b></summary>

| Symptom | Fix |
|---|---|
| The agent has no `vs-debugger` tools | Start a *new* Claude Code session after setup. Check with `claude mcp get vs-debugger` (should say *Connected*). Re-run **Tools > MCP Debugger: Set up Claude Code**. |
| *"No Visual Studio instance with the MCP Debugger extension is running"* | Start Visual Studio. If it is running, check **Extensions > Manage Extensions > Installed** for *MCP Debugger*. |
| *"The MCP Debugger is disabled"* | **Tools > MCP Debugger: Enabled**. |
| *"Not permitted: ..."* | That action is switched off in **Tools > Options > MCP Debugger > Permissions**. |
| The agent can't see `printf` output | Programs without a console window (GUI apps) have nowhere to print to; the agent then reads the Output window instead (OutputDebugString, tracepoints, exceptions). For console apps, VS may close the console when debugging stops (*Tools > Options > Debugging > General > Automatically close the console*) - turn that off, or let the agent read it while paused. |

</details>

---

## 🤖 For AI agents

This section is written for you, the agent. Read it fully before installing or using the debugger.

### What it is

```
your MCP client ──stdio──> VsMcpBridge.exe ──named pipe (current user only)──> MCP Debugger extension inside devenv.exe ──> EnvDTE / debugger
```

- **VSIX extension** - runs inside Visual Studio 2022/2026, does all debugger work, waits for breaks
  asynchronously. Every running VS instance writes `%LOCALAPPDATA%\VsMcpDebugger\instances\<pid>.json`
  (`pipe`, `solution`, `enabled`, ...) and listens on `\\.\pipe\VsMcpDebugger-<pid>`.
- **Bridge** `VsMcpBridge.exe` - a dependency-free .NET Framework 4.8 stdio MCP server, bundled in
  the VSIX and deployed to the stable path `%LOCALAPPDATA%\VsMcpDebugger\bridge\VsMcpBridge.exe`. It
  owns the tool schemas, so the tools exist even before VS starts (calls then explain what is missing).
- **Skill** `vs-debugger` - usage guide for Claude Code, bundled in the VSIX, installed to
  `%USERPROFILE%\.claude\skills\vs-debugger\SKILL.md`. Once installed it loads automatically when
  debugging comes up; it is the authoritative "how to use the tools" reference.

### Installing it for your user

**1. Check whether it is already there.**

```powershell
claude mcp get vs-debugger                                   # registered + "Connected"?
Test-Path "$env:LOCALAPPDATA\VsMcpDebugger\bridge\VsMcpBridge.exe"
Get-ChildItem "$env:LOCALAPPDATA\VsMcpDebugger\instances" -ErrorAction SilentlyContinue   # a VS with the extension is running
```

If your tool list already contains `mcp__vs-debugger__*` tools, call `vs_status` and skip to
[using it](#using-it).

**2. Prerequisites.** Windows, Visual Studio 2022 or 2026 (`& "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -version "[17.0,19.0)" -property displayName`),
and the Claude Code CLI on PATH (`claude --version`).

**3. Ask the user to close Visual Studio** (save their work first). The VSIX installer refuses to run
while `devenv.exe` is open. **Never kill Visual Studio yourself** - it may hold unsaved work. If the user
wants to keep VS open for now, run the installer with `-SkipVsix`: that connects Claude Code right away
and the extension can be installed later.

**4. Run the installer** - it downloads the latest release, installs the VSIX into every VS 2022/2026
instance, extracts the bridge, registers the MCP server (user scope) and installs the skill. It is
idempotent; re-run it to update.

```powershell
$installer = "$env:TEMP\Install-VsMcpDebugger.ps1"
Invoke-WebRequest https://github.com/Sven-vh/VsMcpDebugger/releases/latest/download/Install-VsMcpDebugger.ps1 -OutFile $installer -UseBasicParsing
powershell -ExecutionPolicy Bypass -File $installer            # add -SkipVsix if VS must stay open
```

Installer switches: `-VsixPath <file>` (use a local .vsix), `-SkipVsix`, `-SkipClaude`, `-Uninstall`,
`-Repo owner/name`. If the download is blocked (proxy, firewall), download the .vsix from the
[releases page](https://github.com/Sven-vh/VsMcpDebugger/releases/latest) by hand and pass `-VsixPath`;
for a private fork, a logged-in GitHub CLI (`gh auth login`) is used as a fallback.

<details>
<summary>Manual installation (what the script does)</summary>

```powershell
$vs   = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -version "[17.0,19.0)" -latest -property installationPath
$vsix = "$env:TEMP\VsMcpDebugger.vsix"      # downloaded from the latest release
& "$vs\Common7\IDE\VSIXInstaller.exe" /quiet $vsix          # VS must be closed; exit code 0 = OK
# The VSIX is a zip: bridge/VsMcpBridge.exe and skill/vs-debugger/SKILL.md are inside.
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::OpenRead($vsix)
New-Item -ItemType Directory -Force "$env:LOCALAPPDATA\VsMcpDebugger\bridge", "$env:USERPROFILE\.claude\skills\vs-debugger" | Out-Null
foreach ($e in $zip.Entries) {
  if ($e.FullName -like 'bridge/*' -and $e.Name) { [IO.Compression.ZipFileExtensions]::ExtractToFile($e, "$env:LOCALAPPDATA\VsMcpDebugger\bridge\$($e.Name)", $true) }
  if ($e.FullName -eq 'skill/vs-debugger/SKILL.md') { [IO.Compression.ZipFileExtensions]::ExtractToFile($e, "$env:USERPROFILE\.claude\skills\vs-debugger\SKILL.md", $true) }
}
$zip.Dispose()
claude mcp add --scope user vs-debugger -- "$env:LOCALAPPDATA\VsMcpDebugger\bridge\VsMcpBridge.exe"
```
</details>

**5. Verify and hand over.** `claude mcp get vs-debugger` must say *Connected*. Then tell the user:
start Visual Studio and open their project, and **start a new Claude Code session** (MCP tools load at
session start; `/mcp` can reconnect). In that session `vs_status` should name their solution/folder.

#### Other MCP clients

The bridge is a plain stdio MCP server without arguments:

```json
{ "mcpServers": { "vs-debugger": { "command": "C:\\Users\\<user>\\AppData\\Local\\VsMcpDebugger\\bridge\\VsMcpBridge.exe" } } }
```

`--pid <devenv pid>` (or env `VSMCP_PID`) pins one Visual Studio instance; `--list` prints the running ones.

### Using it

The `vs-debugger` skill has the full guide; the essentials:

```
vs_status                                             # which VS, solution, debugger state
bp_add(file="src/foo.cpp", line=42, condition="i == 3")   # or text="code on that line" instead of line
debug_start(mode="run")          # F5 - builds, runs to the first breakpoint ("step_over" = F10: stop at main)
step_over / step_into / step_out / debug_continue / run_to_line
step_until(until="total > 100", trace=["i", "total"])     # many steps, one call, one trace line per step
batch(calls=[{tool: "bp_add", args: {...}}, {tool: "debug_start"}, {tool: "evaluate", args: {...}}])
set_next_statement(offset=-3)   # drag the yellow arrow: go back to re-run code, or line=N to skip ahead
get_locals(depth=1) · evaluate(expressions=["p.x", "i"]) · watch_add([...]) · set_variable("x", "5")
get_callstack → select_frame(n) · get_threads → select_thread(id) · get_parallel_stacks · evaluate_all_threads("x")
bp_add(data="p.x") · read_memory("buf", size=64) · exception_settings(action="set", name="std::runtime_error", break_when_thrown=true)
get_console_output (console, or the Output window if there is none) · get_output(pane="Debug") · get_error_list
debug_stop                       # then remove the breakpoints and watches you added
```

- Execution tools **wait** until the debugger breaks or the program exits (default 20 s, `timeout_seconds`)
  and return a report: `STATE`, location, source with `->` at the current line, call stack, locals,
  watches, new debug output. No polling needed.
- Built for few round trips and small outputs: reports are **deltas** (only changed locals/watches, call
  stack only when it changed, runtime frames collapsed; `report="full"` for everything), `batch` runs
  several tools in one call, `step_until(until="total > 100", trace=["i","total"])` replaces a loop of
  step + evaluate calls, and `evaluate(expressions=[...])` reads many values at once.
- `Not started: the build failed` comes with the compiler errors - fix and retry. Stale binaries are never launched.
- `RUNNING, but the debuggee is showing a dialog box` (failed assert): `debuggee_dialog(action="click", button="Retry")` breaks at the assert.
- `BLOCKED: Visual Studio is showing a modal dialog` includes the dialog text: `debuggee_dialog(target="vs", ...)` or ask the user.
- CMake / Open Folder: `debug_start` uses the user's selected startup item. For another target use
  `debug_start(exe="<folder>/out/build/x64-Debug/bin/<target>.exe", args="...", build=true)`.
- Be a good guest in the user's IDE: don't stop their session or delete their breakpoints unless asked;
  clean up after yourself.

<details>
<summary>All 49 tools</summary>

| Area | Tools |
|---|---|
| Session | `vs_status`, `vs_list_instances`, `vs_select_instance`, `get_events` |
| Build | `build`, `get_error_list` |
| Execution | `debug_start`, `debug_attach`, `debug_stop`, `debug_restart`, `debug_break`, `debug_continue`, `step_over`, `step_into`, `step_out`, `step_until` (step until a condition/line, with a trace), `run_to_line`, `set_next_statement`, `wait_for_break`, `get_location` |
| Batching | `batch` (several tools in one call) |
| Breakpoints | `bp_add` (line/function/data breakpoints, conditions, tracepoints, groups, thread filters), `bp_remove`, `bp_set_enabled`, `bp_list`, `exception_settings` (break when thrown) |
| Inspection | `get_callstack`, `select_frame`, `get_threads`, `select_thread`, `get_locals`, `evaluate`, `set_variable`, `watch_add`, `watch_remove`, `watch_list` |
| Threads / processes | `thread_freeze`, `get_parallel_stacks`, `evaluate_all_threads`, `get_registers`, `get_modules`, `list_processes` |
| Memory | `read_memory` (hex dump / typed values / strings), `write_memory` |
| Edit and Continue | `apply_code_changes` |
| Output | `get_output`, `get_console_output` |
| Dialogs | `debuggee_dialog` (read / click / close message boxes of the program or of VS) |
| Escape hatch | `vs_execute_command` (off unless the user enables it) |

</details>

<details>
<summary>Error messages and what to do</summary>

| Message | Meaning / action |
|---|---|
| `No Visual Studio instance with the MCP Debugger extension is running` | Ask the user to start VS (or install the extension). |
| `... the MCP Debugger is disabled there` | The user switched it off; ask them, never work around it. |
| `Not permitted: the user has turned off '...'` | A permission in Tools > Options > MCP Debugger. |
| `Several Visual Studio instances are running; connected to pid N` | `vs_list_instances` + `vs_select_instance(pid)`. |
| `'main.cpp' is ambiguous` | Pass a path relative to the solution folder, or absolute. |
| `NOT BOUND (yet)` on a breakpoint | No code on that line, or the module isn't loaded yet. |
| `Debugging ABORTED: ... msvsmon.exe crashed` | Rare VS failure; start again. |
| `Visual Studio did not answer ... within Ns` | VS is busy or showing a dialog; check `vs_status` / ask the user. |

</details>

**Uninstall:** `Install-VsMcpDebugger.ps1 -Uninstall` (VS closed), or Extensions > Manage Extensions
plus `claude mcp remove --scope user vs-debugger`.

---

## 🛠 Development

```powershell
.\build.ps1                                            # Release -> dist\VsMcpDebugger.vsix (+ dist\bridge, installer script)
.\build.ps1 -Configuration Debug -InstallExp -Launch  # try it in the experimental instance (devenv /rootSuffix Exp)
.\tests\reinstall_exp.ps1                              # close Exp, rebuild, reinstall, reopen on example\
.\install.ps1                                          # install the local dist\ build for real (VS closed)
python tests\mcp_call.py vs_status                     # call any tool through the real bridge
python tests\mcp_call.py --seq "bp_list" "get_events"  # several calls in one MCP session
```

No "Visual Studio extension development" workload needed - the VSSDK build tools come from NuGet.
`tests\scenario_*.py` are end-to-end scenarios against the `example` programs;
`.\tests\run_all.ps1 -VsPid <pid>` runs the self-checking ones (`fast`, `set_next`, `threads`,
`bp_memory`, `polish`) and prints PASS/FAIL. `tests\bench.py` measures latency and output size per
tool. `tests\*.ps1` poke at a VS instance from outside (DTE, windows, screenshots).

**CI:** [`.github/workflows/build.yml`](.github/workflows/build.yml) builds every push to `main`,
stamps version `0.2.<run number>`, and publishes it as the latest release with `VsMcpDebugger.vsix` and
`Install-VsMcpDebugger.ps1`.

```
src/VsMcpDebugger/           VS extension (VSIX)
  VsMcpDebuggerPackage.cs    lifecycle, enable/disable, discovery file, menu commands, Claude Code setup offer
  Debugging/                 DebuggerController (+ Execution / Breakpoints / Inspection / Output / Build /
                             Report (delta reports) / Trace (step_until) / Threads / Memory / Anchors (text=)),
                             ToolRouter (tool -> handler + permissions), NativeDialogs (Win32 + UI Automation), EventLog
  Server/                    PipeServer, BridgeDeployer, ClaudeCodeSetup, McpActivityLog
  Options/                   Tools > Options page, settings snapshot
  UI/                        status tool window, "Set up Claude Code" info bar
src/VsMcpBridge/             stdio MCP server: McpServer, Tools (schemas), VsConnection, ConsoleReader
skill/vs-debugger/SKILL.md   the Claude Code skill (bundled into the VSIX)
scripts/                     Install-VsMcpDebugger.ps1 (also attached to every release)
example/                     arena (the video) + health_demo + playground test programs (CMake)
docs/media/                  demo video, GIF, screenshots
```

## 📄 License

[MIT](LICENSE) © 2026 Sven van Huessen. Visual Studio is a trademark of Microsoft; Claude and Claude Code
are trademarks of Anthropic. This is an independent project, not affiliated with either.
