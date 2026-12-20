// The Forth benchmarks' ring of threads, made the way `ring` makes it: the
// first thread spawns the rest one at a time, each told the one before it
// and saying its own name back, then sends the count to the last and
// relays with them. Whoever's hands the count runs out in answers.
#define THREAD_COUNT THREADS
#define STACK_WORDS 64
#define MESSAGE_COUNT 4
#include "threads.h"

static void relay(name next) {
    for (;;) {
        uint32_t count, unused;
        receive(&count, &unused);
        count--;
        if (count == 0) answer(1);
        send(next, count, 0);
    }
}

static void node(uint32_t first, uint32_t next) {
    send(first, self(), 0);
    relay(next);
}

unsigned kernel(void) {
    name next = self();

    for (unsigned left = THREADS - 1; left != 0; left--) {
        uint32_t unused;
        spawn(node, self(), next);
        receive(&next, &unused);
    }

    send(next, HOPS, 0);
    relay(next);
    return 0;
}
