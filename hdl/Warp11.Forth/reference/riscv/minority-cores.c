// The game over several cores, a core's traders its own loop over their
// records, as the Forth game has it with an actor a core. A core's program
// has its own traders only (market.fsx's share for it): trader i is core
// (i mod CORES)'s. Core 0 is also the observer: each round it tells every
// other core the history and the minority, takes its own traders' turns,
// and adds up the counts of ones the others send back; at the end each
// core sends what its traders scored. The rounds to play are read from
// the cores' setting, and the traders start from a copy, so the cores can
// be reset and the game played again.
#include "trader.h"
#include "network.h"

#define ROUNDS_SET ((volatile uint32_t *)0x20000000u)
#define FIRST_CHOICE 0xFFFFFFFEu
#define ASK_SCORE 0xFFFFFFFFu

static struct trader traders[LOCAL_TRADERS];

static uint32_t ones(void) {
    uint32_t sum = 0;
    for (unsigned j = 0; j < LOCAL_TRADERS; j++) sum += traders[j].choice;
    return sum;
}

static uint32_t scores(void) {
    uint32_t sum = 0;
    for (unsigned j = 0; j < LOCAL_TRADERS; j++) sum += (NODE + j * CORES + 1) * traders[j].score;
    return sum;
}

static uint32_t asked(uint32_t first, uint32_t second) {
    if (first == ASK_SCORE) return scores();
    if (first != FIRST_CHOICE)
        for (unsigned j = 0; j < LOCAL_TRADERS; j++) turn(&traders[j], says[j], first, second);
    return ones();
}

static uint32_t all(uint32_t first, uint32_t second) {
    for (unsigned node = 1; node < CORES; node++) send_to(node, first, second);
    uint32_t sum = asked(first, second);

    for (unsigned left = CORES - 1; left != 0; left--) {
        uint32_t part, unused;
        receive_cells(&part, &unused);
        sum += part;
    }
    return sum;
}

unsigned kernel(void) {
    for (unsigned j = 0; j < LOCAL_TRADERS; j++) traders[j] = starting[j];

    while (NODE != 0) {
        uint32_t first, second;
        receive_cells(&first, &second);
        send_to(0, asked(first, second), 0);
    }

    uint32_t history = FIRST_HISTORY;
    uint32_t count = all(FIRST_CHOICE, 0);

    for (uint32_t left = *ROUNDS_SET; left != 0; left--) {
        uint32_t minority = minority_of(count);
        count = all(history, minority);
        history = history_after(history, minority);
    }

    return all(ASK_SCORE, 0) * HISTORIES + history;
}
