// A core's port onto the network (network.fsx): a message is where it
// goes and two cells. A cell is written only when the port has room and
// read only when one is waiting, so the core waits here for either.
#include <stdint.h>

#define NETWORK_PORT ((volatile uint32_t *)0x40000000u)
#define NODE_SHIFT 24
#define CELL_WAITING 1u
#define ROOM_TO_WRITE 4u

static __attribute__((unused)) uint32_t this_node(void) { return NETWORK_PORT[0]; }

static void write_cell(unsigned word, uint32_t cell) {
    while (!(NETWORK_PORT[1] & ROOM_TO_WRITE)) {}
    NETWORK_PORT[word] = cell;
}

static uint32_t read_cell(void) {
    while (!(NETWORK_PORT[1] & CELL_WAITING)) {}
    return NETWORK_PORT[2];
}

static __attribute__((unused)) void send_to(uint32_t node, uint32_t first, uint32_t second) {
    write_cell(0, node << NODE_SHIFT);
    write_cell(0, first);
    write_cell(1, second);
}

static void receive_cells(uint32_t *first, uint32_t *second) {
    read_cell();
    *first = read_cell();
    *second = read_cell();
}

// For a program that is sent to at any time: whether a message is waiting,
// and a send that takes what arrives while it waits for room, so that two
// cores sending to each other cannot both stand still. The program says
// what is done with a message that arrives (ARRIVED, before this is
// included).
#ifdef ARRIVED
static void ARRIVED(uint32_t first, uint32_t second);

static void take_arrivals(void) {
    while (NETWORK_PORT[1] & CELL_WAITING) {
        uint32_t first, second;
        receive_cells(&first, &second);
        ARRIVED(first, second);
    }
}

static void write_cell_taking(unsigned word, uint32_t cell) {
    while (!(NETWORK_PORT[1] & ROOM_TO_WRITE)) take_arrivals();
    NETWORK_PORT[word] = cell;
}

static void send_taking(uint32_t node, uint32_t first, uint32_t second) {
    write_cell_taking(0, node << NODE_SHIFT);
    write_cell_taking(0, first);
    write_cell_taking(1, second);
}
#endif
