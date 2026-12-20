// The game with an actor a record and no stack of its own: the same
// messages as the thread form, a trader's turn taken in the function
// called for the round's message, the observer keeping where the game is
// in its record between one message and the next.
#include "trader.h"

#define QUEUE_LENGTH 256
#include "actors.h"

#define FIRST_CHOICE 0xFFFFFFFEu
#define ASK_SCORE 0xFFFFFFFFu

struct player {
    struct actor actor;
    uint32_t index;
};

static struct {
    struct actor actor;
    uint32_t history;
    uint32_t ones;
    uint32_t awaited;
    uint32_t rounds_left;
    uint32_t collecting;
    uint32_t sum;
} observer;

static struct player players[TRADERS];

static void tell_all(uint32_t first, uint32_t second) {
    for (unsigned i = 0; i < TRADERS; i++) post(&players[i].actor, first, second);
    observer.awaited = TRADERS;
}

static void trade(struct actor *self, uint32_t history, uint32_t minority) {
    uint32_t index = ((struct player *)self)->index;
    struct trader *trader = &traders[index];

    if (history == ASK_SCORE) {
        post(&observer.actor, index, trader->score);
    } else {
        if (history != FIRST_CHOICE) turn(trader, says[index], history, minority);
        post(&observer.actor, trader->choice, 0);
    }
}

static void observe(struct actor *self, uint32_t first, uint32_t second) {
    (void)self;

    if (observer.collecting) {
        observer.sum += (first + 1) * second;
        if (--observer.awaited == 0) answer(observer.sum * HISTORIES + observer.history);
        return;
    }

    observer.ones += first;
    if (--observer.awaited != 0) return;

    if (observer.rounds_left == 0) {
        observer.collecting = 1;
        tell_all(ASK_SCORE, 0);
    } else {
        uint32_t minority = minority_of(observer.ones);
        tell_all(observer.history, minority);
        observer.history = history_after(observer.history, minority);
        observer.ones = 0;
        observer.rounds_left--;
    }
}

unsigned kernel(void) {
    observer.actor.handle = observe;
    observer.history = FIRST_HISTORY;
    observer.rounds_left = ROUNDS;

    for (unsigned i = 0; i < TRADERS; i++) {
        players[i].actor.handle = trade;
        players[i].index = i;
    }

    tell_all(FIRST_CHOICE, 0);
    run();
}
