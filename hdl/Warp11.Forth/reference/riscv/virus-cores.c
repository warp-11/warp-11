// Virus on a Network over several cores, a core's nodes its own table
// with a list of who is infected. A draw that reaches a node on another
// core is a message to that core. Core 0 is the observer as well and
// keeps the ticks in step: it tells every core the tick; each takes its
// infected nodes' turns and says how many messages it sent and how many
// of its nodes were infected; then core 0 asks every core how many
// messages it has taken, again until as many were taken as were sent, and
// only then begins the next tick, at which each core settles the one
// before. A message says the tick it is of, and one that arrives before
// its core has begun that tick is kept until it has.
#include "virus.h"

#define ARRIVED arrived
#include "network.h"

enum { TICK, EXPOSE, DONE, CLOSE, CLOSED, FINISH, FINISHED };

struct node {
    uint32_t generator;
    uint8_t state;
    uint8_t next;
    uint8_t exposed;
};

struct said {
    uint32_t kind;
    uint32_t value;
};

#define SAID_MOST 64

static struct node nodes[NODES_EACH];
static uint16_t lists[2][NODES_EACH];
static uint16_t reached[NODES_EACH];
static uint16_t early[NODES_EACH];
static uint16_t *infected = lists[0];
static uint16_t *staying = lists[1];
static struct said waiting[SAID_MOST];
static unsigned said_taken, said_arrived;
static uint32_t tick, count, reaches, earlies, sent, taken, taken_early;

static void reach(uint32_t at) {
    struct node *node = &nodes[at];
    if (node->state == SUSCEPTIBLE && !node->exposed) {
        node->exposed = 1;
        reached[reaches++] = at;
    }
}

static void arrived(uint32_t kind, uint32_t value) {
    if (kind != EXPOSE) {
        struct said *place = &waiting[said_arrived++ % SAID_MOST];
        place->kind = kind;
        place->value = value;
    } else if (value >> 16 == tick) {
        taken++;
        reach(value & 0xFFFF);
    } else {
        taken_early++;
        early[earlies++] = value & 0xFFFF;
    }
}

static struct said next_said(void) {
    while (said_taken == said_arrived) take_arrivals();
    return waiting[said_taken++ % SAID_MOST];
}

static void settle(void) {
    unsigned stays = 0;

    for (unsigned k = 0; k < count; k++) {
        struct node *node = &nodes[infected[k]];
        node->state = node->next;
        if (node->state == INFECTED) staying[stays++] = infected[k];
    }

    for (unsigned k = 0; k < reaches; k++) {
        struct node *node = &nodes[reached[k]];
        node->state = INFECTED;
        node->exposed = 0;
        staying[stays++] = reached[k];
    }

    uint16_t *swap = infected;
    infected = staying;
    staying = swap;
    count = stays;
    reaches = 0;
}

// A tick on this core: the one before settled, what came early for this
// one taken, and every infected node's turn.
static void take_tick(uint32_t now) {
    if (now != 1) settle();
    tick = now;
    taken = taken_early;
    taken_early = 0;
    for (unsigned k = 0; k < earlies; k++) reach(early[k]);
    earlies = 0;
    sent = 0;

    for (unsigned k = 0; k < count; k++) {
        unsigned i = infected[k];
        struct node *node = &nodes[i];
        for (unsigned at = first_link[i]; at < first_link[i + 1]; at++) {
            if (draw(&node->generator, 1000) < SPREAD_PER_MILLE) {
                unsigned other = linked[at];
                if (other / NODES_EACH == NODE) {
                    reach(other % NODES_EACH);
                } else {
                    send_taking(other / NODES_EACH, EXPOSE, tick << 16 | other % NODES_EACH);
                    sent++;
                }
            }
        }
        node->next = checked(&node->generator);
        take_arrivals();
    }
}

static uint32_t states(void) {
    settle();
    uint32_t sum = 0;
    for (unsigned i = 0; i < NODES_EACH; i++) sum += (NODE * NODES_EACH + i + 1) * nodes[i].state;
    return sum;
}

static void tell_all(uint32_t kind, uint32_t value) {
    for (unsigned node = 1; node < CORES; node++) send_taking(node, kind, value);
}

unsigned kernel(void) {
    for (unsigned i = 0; i < NODES_EACH; i++) {
        nodes[i].generator = starting_generator[i];
        nodes[i].state = starting_state[i];
        if (nodes[i].state == INFECTED) infected[count++] = i;
    }

    while (NODE != 0) {
        struct said said = next_said();
        if (said.kind == TICK) {
            take_tick(said.value);
            send_taking(0, DONE, count << 16 | sent);
        } else if (said.kind == CLOSE) {
            send_taking(0, CLOSED, taken);
        } else {
            send_taking(0, FINISHED, states());
        }
    }

    uint32_t history = 0;

    for (uint32_t now = 1; now <= TICKS; now++) {
        tell_all(TICK, now);
        take_tick(now);
        uint32_t all_sent = sent;
        uint32_t all_infected = count;

        for (unsigned left = CORES - 1; left != 0; left--) {
            struct said said = next_said();
            all_sent += said.value & 0xFFFF;
            all_infected += said.value >> 16;
        }

        mark(all_infected);
        history = history * 31 + all_infected;

        for (;;) {
            tell_all(CLOSE, 0);
            uint32_t all_taken = 0;
            for (unsigned left = CORES - 1; left != 0; left--) all_taken += next_said().value;
            if (all_taken + taken == all_sent) break;
        }
    }

    tell_all(FINISH, 0);
    uint32_t sum = states();
    for (unsigned left = CORES - 1; left != 0; left--) sum += next_said().value;
    return history ^ sum;
}
