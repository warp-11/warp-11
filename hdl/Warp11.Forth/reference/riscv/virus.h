// Virus on a Network: what a node is and what an infected node's turn
// draws, the same in every form of the program. virus.fsx has the rule and
// writes the network (network-of-nodes.h in the build directory).
#include "draws.h"
#include "answer.h"
#include "network-of-nodes.h"

#define SUSCEPTIBLE 0
#define INFECTED 1
#define RESISTANT 2

static uint32_t draw(uint32_t *generator, uint32_t below) {
    *generator += STRIDE;
    return scale(scramble(*generator), below);
}

// What an infected node is after its check: infected still, or recovered
// to susceptible or resistant.
static uint32_t checked(uint32_t *generator) {
    if (draw(generator, 100) >= RECOVER_PERCENT) return INFECTED;
    return draw(generator, 100) < RESIST_PERCENT ? RESISTANT : SUSCEPTIBLE;
}

// Tells the bench how many are infected as a tick starts, for the cycles
// each tick took.
static void mark(uint32_t value) { *(volatile uint32_t *)0x80000004u = value; }
