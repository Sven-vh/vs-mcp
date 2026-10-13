// Health demo: a tiny program with a bug for an AI agent to find with the debugger.
//
// Expected: 100 -> 70 (damage 30) -> 100 (heal 50, capped) -> 60 (damage 40), so the assert holds.
// Actual:   the assert fails. Ask your agent: "health_demo fails its assert - debug it in Visual Studio."

#include <cassert>
#include <cstdio>
#include <cstdlib>

int clampValue(int value, int high, int low) {
    if (value < low)  return low;
    if (value > high) return high;
    return value;
}

int applyDamage(int health, int damage) {
    int result = health - damage;
    return clampValue(result, 0, 100);
}

int applyHeal(int health, int amount) {
    int result = health + amount;
    return clampValue(result, 0, 100);
}

namespace {

    // Make a failed assert break straight into the debugger instead of showing the CRT's
    // "Abort / Retry / Ignore" box first.
    struct DebugAbortHandler {
        DebugAbortHandler() {
            // Clear _WRITE_ABORT_MSG (the dialog), keep _CALL_REPORTFAULT
            // (which makes an attached debugger break).
            _set_abort_behavior(_CALL_REPORTFAULT, _WRITE_ABORT_MSG | _CALL_REPORTFAULT);
        }
    };

    // Constructed during static initialization, i.e. before main() runs.
    const DebugAbortHandler g_debugAbortHandler;

} // namespace

int main() {
    int health = 100;

    health = applyDamage(health, 30);   // expect 70
    health = applyHeal(health, 50);     // expect 100 (capped)
    health = applyDamage(health, 40);   // expect 60

    printf("Health: %d\n", health);
    assert(health == 60);
}
