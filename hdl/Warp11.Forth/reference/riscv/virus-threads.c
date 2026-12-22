// The model with a thread a node and the same messages as the actors'
// form: the observer, which is the first thread, tells only the infected
// to take a turn, an infected node sends EXPOSE along the links its draws
// say to, and a tick is over when every turn and every EXPOSE has been
// answered.
#include "virus.h"

#define THREAD_COUNT (NODES + 1)
#define STACK_WORDS 128
#define MESSAGE_COUNT (4 * NODES)
#include "threads.h"

enum { TURN, EXPOSE, ASK };

static name names[NODES];

static void node(uint32_t boss, uint32_t index) {
    uint32_t generator = starting_generator[index];
    uint32_t state = starting_state[index];
    uint32_t turned = 0;

    for (;;) {
        uint32_t kind, tick;
        receive(&kind, &tick);

        if (kind == TURN) {
            uint32_t sent = 0;
            for (unsigned at = first_link[index]; at < first_link[index + 1]; at++) {
                if (draw(&generator, 1000) < SPREAD_PER_MILLE) {
                    send(names[linked[at]], EXPOSE, tick);
                    sent++;
                }
            }
            state = checked(&generator);
            turned = tick;
            send(boss, TURN, index << 16 | sent << 1 | (state == INFECTED));
        } else if (kind == EXPOSE) {
            uint32_t caught = state == SUSCEPTIBLE && turned != tick;
            if (caught) state = INFECTED;
            send(boss, EXPOSE, index << 16 | caught);
        } else {
            send(boss, ASK, (index + 1) * state);
        }
    }
}

unsigned kernel(void) {
    static uint16_t infected[NODES];
    static uint16_t next_infected[NODES];
    uint32_t count = 0;
    uint32_t history = 0;

    for (unsigned i = 0; i < NODES; i++) {
        names[i] = spawn(node, self(), i);
        if (starting_state[i] == INFECTED) infected[count++] = i;
    }

    for (uint32_t tick = 1; tick <= TICKS; tick++) {
        mark(count);
        history = history * 31 + count;
        for (unsigned i = 0; i < count; i++) send(names[infected[i]], TURN, tick);

        uint32_t turns_awaited = count;
        int32_t exposures_awaited = 0;
        uint32_t next_count = 0;

        while (turns_awaited != 0 || exposures_awaited != 0) {
            uint32_t kind, said;
            receive(&kind, &said);
            if (kind == TURN) {
                turns_awaited--;
                exposures_awaited += (said >> 1) & 0x7FFF;
            } else {
                exposures_awaited--;
            }
            if (said & 1) next_infected[next_count++] = said >> 16;
        }

        count = next_count;
        for (unsigned i = 0; i < count; i++) infected[i] = next_infected[i];
    }

    for (unsigned i = 0; i < NODES; i++) send(names[i], ASK, 0);
    uint32_t sum = 0;
    for (unsigned left = NODES; left != 0; left--) {
        uint32_t kind, said;
        receive(&kind, &said);
        sum += said;
    }
    return history ^ sum;
}
