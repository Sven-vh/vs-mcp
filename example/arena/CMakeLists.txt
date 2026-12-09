# The program from the README video: something overwrites the player's health.
# Builds on its own (open this folder) or as part of ../CMakeLists.txt.
cmake_minimum_required(VERSION 3.15)
project(arena CXX)
add_executable(arena main.cpp)

# No console window (keeps a plain main()): debugging it does not pop up an extra window.
if(MSVC)
    target_link_options(arena PRIVATE /SUBSYSTEM:WINDOWS /ENTRY:mainCRTStartup)
endif()
