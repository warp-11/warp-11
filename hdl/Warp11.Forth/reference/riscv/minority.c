// The game as one loop over the traders' records: no thread and no
// message in it.
#include "trader.h"

unsigned kernel(void) {
    uint32_t history = FIRST_HISTORY;

    for (unsigned left = ROUNDS; left != 0; left--) {
        unsigned ones = 0;
        for (unsigned i = 0; i < TRADERS; i++) ones += traders[i].choice;
        uint32_t minority = minority_of(ones);

        for (unsigned i = 0; i < TRADERS; i++) turn(&traders[i], says[i], history, minority);
        history = history_after(history, minority);
    }

    uint32_t sum = 0;
    for (unsigned i = 0; i < TRADERS; i++) sum += (i + 1) * traders[i].score;
    return sum * HISTORIES + history;
}
