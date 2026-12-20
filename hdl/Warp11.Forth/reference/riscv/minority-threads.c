// The game as the Forth program plays it on one core: a thread a trader
// and the observer, which is the first thread. The observer spawns each
// trader and takes its name and first choice, then each round tells every
// trader the history and the minority and gathers their choices; at the
// end it asks every trader its score.
#include "trader.h"

#define THREAD_COUNT (TRADERS + 1)
#define STACK_WORDS 128
#define MESSAGE_COUNT (2 * TRADERS)
#include "threads.h"

#define ASK_SCORE 0xFFFFFFFFu

static name names[TRADERS];

static void trade(uint32_t boss, uint32_t index) {
    struct trader *trader = &traders[index];
    send(boss, self(), trader->choice);

    for (;;) {
        uint32_t history, minority;
        receive(&history, &minority);
        if (history == ASK_SCORE) {
            send(boss, index, trader->score);
        } else {
            turn(trader, says[index], history, minority);
            send(boss, trader->choice, 0);
        }
    }
}

static uint32_t gather(void) {
    uint32_t ones = 0;
    for (unsigned left = TRADERS; left != 0; left--) {
        uint32_t choice, unused;
        receive(&choice, &unused);
        ones += choice;
    }
    return ones;
}

static void tell_all(uint32_t first, uint32_t second) {
    for (unsigned i = 0; i < TRADERS; i++) send(names[i], first, second);
}

unsigned kernel(void) {
    uint32_t history = FIRST_HISTORY;
    uint32_t ones = 0;

    for (unsigned i = 0; i < TRADERS; i++) {
        uint32_t choice;
        spawn(trade, self(), i);
        receive(&names[i], &choice);
        ones += choice;
    }

    for (unsigned left = ROUNDS; left != 0; left--) {
        uint32_t minority = minority_of(ones);
        tell_all(history, minority);
        history = history_after(history, minority);
        ones = gather();
    }

    tell_all(ASK_SCORE, 0);
    uint32_t sum = 0;
    for (unsigned left = TRADERS; left != 0; left--) {
        uint32_t index, score;
        receive(&index, &score);
        sum += (index + 1) * score;
    }
    return sum * HISTORIES + history;
}
