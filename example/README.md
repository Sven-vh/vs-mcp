# Examples

Small C++ programs to try the MCP Debugger with. Open this folder in Visual Studio 2022
(**File > Open > Folder...**), wait for CMake to finish, and choose a target in the **Startup Item**
dropdown on the toolbar.

## `arena` - who overwrites the health? (the README video)

```
hit(hero, 30);
heal(hero, 10);
setName(hero, "Sir Galahad");   // name is char[8]...
hit(hero, 20);
printf("%s: %d HP\n", hero.name, hero.health);   // expect 60, prints 6578516
```

Select `arena.exe` (or open `example/arena` on its own), then ask your agent:

> *"The hero should end with 60 HP, but the game prints 6578516. Something is overwriting health. Find out what with the debugger."*

A good session puts a **data breakpoint** on `hero.health` and continues: Visual Studio stops in
`hit`, then `heal` (expected changes), then inside `setName` with `i == 8` - the loop writes past
`name[8]` into `health` (`104 (was 80)`: the letter `h`). The program has no console window, so
debugging it does not pop up an extra window.

## `health_demo` - find the bug

```
health = applyDamage(health, 30);   // expect 70
health = applyHeal(health, 50);     // expect 100 (capped)
health = applyDamage(health, 40);   // expect 60
assert(health == 60);               // ...but it fails
```

Select `health_demo.exe` as the startup item, then ask your agent:

> *"health_demo fails its assert. Debug it in Visual Studio and tell me why."*

A good agent session sets a breakpoint in `clampValue`, steps through the calls, notices that
`value=70, high=0, low=100` and finds the swapped arguments. (The program turns the CRT's assert
dialog off, so a failed assert breaks straight into the debugger.)

## `playground` - every situation in one program

Select `playground.exe`. Without arguments it runs a normal path with structs, pointers,
`std::vector` / `std::map` / `std::string` / `std::unique_ptr`, recursion, a caught exception, two
worker threads, `printf`/`std::cout` and `OutputDebugString` output. Line references for prompts:

| Line | What |
|---|---|
| 48 | loop body in `sumArray` - try a conditional breakpoint `i == 3` |
| 58 | runs on two worker threads |
| 112 / 114 | calls into `sumArray` / recursive `factorial` - step into them |
| 138 | loop of 10 - try a hit-count breakpoint |

Edge cases (the agent launches them with `debug_start(exe=..., args="<mode>")`; the exe is at
`out/build/x64-Debug/bin/playground.exe`):

| Mode | What happens |
|---|---|
| `assert` | failed `assert` -> CRT *Abort/Retry/Ignore* dialog in the program |
| `crash` | null-pointer write -> access violation |
| `throw` | unhandled C++ exception |
| `spin` | endless loop - pause it; `set_variable keepGoing false` lets it exit |
| `exit3` | exits with code 3 |
| `deep` | 200-deep recursion |

Prompts to try:

> *"Run playground with the crash argument and tell me which line crashes and why."*
>
> *"Break in sumArray when i is 3 and show me total and data[i]."*
>
> *"Start playground with spin, pause it after a second, then make it exit cleanly."*
