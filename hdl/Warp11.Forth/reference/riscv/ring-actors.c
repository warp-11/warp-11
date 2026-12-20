// The same ring with an actor a record: each passes the count on one
// lower to the next, and whoever's hands it runs out in answers.
#define QUEUE_LENGTH 4
#include "actors.h"

struct relay {
    struct actor actor;
    struct relay *next;
};

static struct relay ring[THREADS];

static void pass(struct actor *self, uint32_t count, uint32_t unused) {
    (void)unused;
    count--;
    if (count == 0) answer(1);
    post(&((struct relay *)self)->next->actor, count, 0);
}

unsigned kernel(void) {
    for (unsigned i = 0; i < THREADS; i++) {
        ring[i].actor.handle = pass;
        ring[i].next = &ring[(i + 1) % THREADS];
    }

    post(&ring[0].actor, HOPS, 0);
    run();
}
