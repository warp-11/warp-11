// The model as a table of nodes with a list of who is infected: a tick
// touches the infected and whoever their draws reach, and nobody else. No
// thread and no message.
#include "virus.h"

struct node {
    uint32_t generator;
    uint8_t state;
    uint8_t next;
    uint8_t exposed;
};

static struct node nodes[NODES];
static uint16_t lists[2][NODES];
static uint16_t reached[NODES];

unsigned kernel(void) {
    uint16_t *infected = lists[0];
    uint16_t *staying = lists[1];
    unsigned count = 0;

    for (unsigned i = 0; i < NODES; i++) {
        nodes[i].generator = starting_generator[i];
        nodes[i].state = starting_state[i];
        if (nodes[i].state == INFECTED) infected[count++] = i;
    }

    uint32_t history = 0;

    for (unsigned left = TICKS; left != 0; left--) {
        mark(count);
        history = history * 31 + count;
        unsigned reaches = 0;
        unsigned stays = 0;

        for (unsigned k = 0; k < count; k++) {
            unsigned i = infected[k];
            struct node *node = &nodes[i];
            for (unsigned at = first_link[i]; at < first_link[i + 1]; at++) {
                if (draw(&node->generator, 1000) < SPREAD_PER_MILLE) {
                    struct node *other = &nodes[linked[at]];
                    if (other->state == SUSCEPTIBLE && !other->exposed) {
                        other->exposed = 1;
                        reached[reaches++] = linked[at];
                    }
                }
            }
            node->next = checked(&node->generator);
        }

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
    }

    uint32_t sum = 0;
    for (unsigned i = 0; i < NODES; i++) sum += (i + 1) * nodes[i].state;
    return history ^ sum;
}
