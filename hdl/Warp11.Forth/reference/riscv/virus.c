// The model as a table of nodes swept twice a tick: every infected node's
// turn, then everyone's new state.
#include "virus.h"

struct node {
    uint32_t generator;
    uint8_t state;
    uint8_t next;
    uint8_t exposed;
};

static struct node nodes[NODES];

unsigned kernel(void) {
    unsigned infected = 0;

    for (unsigned i = 0; i < NODES; i++) {
        nodes[i].generator = starting_generator[i];
        nodes[i].state = starting_state[i];
        infected += nodes[i].state == INFECTED;
    }

    uint32_t history = 0;

    for (unsigned left = TICKS; left != 0; left--) {
        mark(infected);
        history = history * 31 + infected;

        for (unsigned i = 0; i < NODES; i++) {
            struct node *node = &nodes[i];
            node->next = node->state;
            if (node->state != INFECTED) continue;
            for (unsigned at = first_link[i]; at < first_link[i + 1]; at++)
                if (draw(&node->generator, 1000) < SPREAD_PER_MILLE) nodes[linked[at]].exposed = 1;
            node->next = checked(&node->generator);
        }

        infected = 0;
        for (unsigned i = 0; i < NODES; i++) {
            struct node *node = &nodes[i];
            node->state = node->state == SUSCEPTIBLE && node->exposed ? INFECTED : node->next;
            node->exposed = 0;
            infected += node->state == INFECTED;
        }
    }

    uint32_t sum = 0;
    for (unsigned i = 0; i < NODES; i++) sum += (i + 1) * nodes[i].state;
    return history ^ sum;
}
