// Debugger playground for the Visual Studio MCP Debugger: one program, many debugger situations.
//
// Run without arguments for the normal path. Pass one argument to exercise an edge case:
//   assert  - failing assert -> CRT "Abort/Retry/Ignore" dialog in the debuggee
//   crash   - null pointer write -> unhandled access violation (0xC0000005)
//   throw   - unhandled C++ exception
//   spin    - endless loop (test debug_break / pause)
//   exit3   - returns exit code 3
//   deep    - deep recursion (long call stack)

#include <chrono>
#include <cstdint>
#include <cassert>
#include <cstdio>
#include <iostream>
#include <map>
#include <memory>
#include <stdexcept>
#include <string>
#include <string_view>
#include <thread>
#include <vector>

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>

struct Point { int32_t x; int32_t y; };

struct Inventory {                          // nested aggregate: expand children in Watch
	std::string owner = "player";
	std::vector<int32_t> slots = { 1, 2, 3 };
	std::map<std::string, int32_t> counts = { { "apple", 3 }, { "pear", 7 } };
	Point spawn = { -1, 2 };
	Point* target = nullptr;                // null pointer, set later
	std::unique_ptr<Point> owned;           // smart pointer display
};

int32_t factorial(int32_t n) {            // recursion: watch the call stack grow
	if (n <= 1) return 1;
	int32_t prev = factorial(n - 1);      // local per frame
	return n * prev;
}

int32_t sumArray(const int32_t* data, int32_t count) {
	int32_t total = 0;
	for (int32_t i = 0; i < count; ++i) { // conditional breakpoint: i == 3
		total += data[i];                 // watch total, i, data[i]
	}
	return total;
}

static void worker(int32_t id, int32_t* out) {
	int32_t acc = 0;
	for (int32_t i = 0; i < 1000; ++i) {
		acc += i % (id + 2);
	}
	*out = acc;                           // breakpoint here hits on two worker threads
}

static int32_t mayThrow(int32_t value) {
	if (value > 2) throw std::runtime_error("value too large");
	return value * 2;
}

static int32_t depth(int32_t level) {
	if (level == 0) return 0;
	return 1 + depth(level - 1);
}

static int32_t runMode(std::string_view mode) {
	if (mode == "assert") {
		int32_t answer = 41;
		assert(answer == 42);              // fails in Debug builds
		return answer;
	}
	if (mode == "crash") {
		volatile int32_t* nowhere = nullptr;
		*nowhere = 1;                      // access violation
		return 2;
	}
	if (mode == "throw") {
		return mayThrow(10);               // not caught anywhere
	}
	if (mode == "spin") {
		volatile bool keepGoing = true;    // set_variable keepGoing false to leave
		int64_t ticks = 0;
		while (keepGoing) {
			++ticks;
			std::this_thread::sleep_for(std::chrono::milliseconds(20));
		}
		return static_cast<int32_t>(ticks % 100);
	}
	if (mode == "exit3") {
		return 3;
	}
	if (mode == "deep") {
		return depth(200);
	}
	std::printf("unknown mode '%.*s'\n", static_cast<int>(mode.size()), mode.data());
	return 1;
}

int main(int argc, char** argv) {
	std::printf("mcp_debugger test start\n");
	OutputDebugStringA("mcp_debugger: hello from OutputDebugString\n");

	int32_t numbers[5] = { 10, 20, 30, 40, 50 };
	Point p = { 3, 4 };
	Point* pp = &p;                       // expand the pointer in Watch

	int32_t sum = sumArray(numbers, 5);   // F11 (step into) here
	pp->x += sum;                         // modify and watch p.x change
	int32_t fact = factorial(5);          // step into, check Call Stack

	Inventory inv;
	inv.target = &inv.spawn;
	inv.owned = std::make_unique<Point>(Point{ 7, 8 });
	inv.slots.push_back(sum);
	std::string message = "hello debugger";

	int32_t caught = 0;
	try {
		caught = mayThrow(5);             // first-chance exception, caught below
	}
	catch (const std::exception& e) {
		std::printf("caught: %s\n", e.what());
		caught = -1;
	}

	int32_t results[2] = { 0, 0 };
	std::thread t1(worker, 1, &results[0]);
	std::thread t2(worker, 2, &results[1]);
	t1.join();
	t2.join();

	for (int32_t frame = 0; frame < 10; ++frame) {   // hit-count breakpoint target
		std::cout << "frame " << frame << '\n';
	}

	assert(sum == 150);                   // break on assert failure
	assert(fact == 120);

	std::printf("done: sum=%d fact=%d caught=%d p.x=%d workers=%d,%d msg=%s\n",
		sum, fact, caught, p.x, results[0], results[1], message.c_str());
	OutputDebugStringA("mcp_debugger: finished\n");

	return argc > 1 ? runMode(argv[1]) : 0;
}
