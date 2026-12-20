// Actors for one core with no stack of their own: an actor is a record
// that begins with the function called for each message to it, and the
// function returns before the next message is taken. Messages are two
// cells and wait in one queue, in the order they were posted. The program
// says QUEUE_LENGTH, a power of two, before it includes this.
#include <stdint.h>
#include "answer.h"

#define STALLED 0xDEADDEADu
#define OVERRUN 0xDEADF011u

struct actor;
typedef void (*handler)(struct actor *self, uint32_t first, uint32_t second);

struct actor {
    handler handle;
};

struct posted {
    struct actor *to;
    uint32_t first;
    uint32_t second;
};

static struct posted queue[QUEUE_LENGTH];
static unsigned queue_taken;
static unsigned queue_posted;

static void post(struct actor *to, uint32_t first, uint32_t second) {
    if (queue_posted - queue_taken == QUEUE_LENGTH) answer(OVERRUN);
    struct posted *place = &queue[queue_posted++ & (QUEUE_LENGTH - 1)];
    place->to = to;
    place->first = first;
    place->second = second;
}

static __attribute__((noreturn)) void run(void) {
    for (;;) {
        if (queue_taken == queue_posted) answer(STALLED);
        struct posted *next = &queue[queue_taken++ & (QUEUE_LENGTH - 1)];
        next->to->handle(next->to, next->first, next->second);
    }
}
