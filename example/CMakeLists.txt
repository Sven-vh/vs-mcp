# Example programs for trying the MCP Debugger.
# Visual Studio: File > Open > Folder... -> this folder, pick a target in the Startup Item dropdown.
cmake_minimum_required(VERSION 3.15)
project(McpDebuggerExamples CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_RUNTIME_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/bin")

# A small program with a bug to hunt (start here).
add_executable(health_demo health/main.cpp)

# One program exercising many debugger situations; pass a mode as the first argument:
# assert | crash | throw | spin | exit3 | deep (none = normal run).
add_executable(playground playground/main.cpp)

# The program from the README video (also opens on its own: example/arena).
add_subdirectory(arena)
