// A core's port onto the network (network.fsx): a message is where it
// goes and two cells. A cell is written only when the port has room and
// read only when one is waiting, so the core waits here for either.
#include <stdint.h>

#define NETWORK_PORT ((volatile uint32_t *)0x40000000u)
#define NODE_SHIFT 24
#define CELL_WAITING 1u
#define ROOM_TO_WRITE 4u

static uint32_t this_node(void) { return NETWORK_PORT[0]; }

static void write_cell(unsigned word, uint32_t cell) {
    while (!(NETWORK_PORT[1] & ROOM_TO_WRITE)) {}
    NETWORK_PORT[word] = cell;
}

static uint32_t read_cell(void) {
    while (!(NETWORK_PORT[1] & CELL_WAITING)) {}
    return NETWORK_PORT[2];
}

static void send_to(uint32_t node, uint32_t first, uint32_t second) {
    write_cell(0, node << NODE_SHIFT);
    write_cell(0, first);
    write_cell(1, second);
}

static void receive_cells(uint32_t *first, uint32_t *second) {
    read_cell();
    *first = read_cell();
    *second = read_cell();
}
