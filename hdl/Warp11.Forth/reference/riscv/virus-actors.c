// The model with an actor a node and messages only where something
// happens. The observer keeps the list of who is infected and each tick
// tells only those to take a turn. An infected node sends EXPOSE along
// each link its draw says to, takes its check, and tells the observer how
// many it sent and whether it is infected still; a node that is exposed
// says whether that infected it. A tick is over when every turn is
// answered and every EXPOSE is. An actor here is a record and a function
// called for each message to it.
#include "virus.h"

#define QUEUE_LENGTH 1024
#include "actors.h"

enum { TURN, EXPOSE, ASK, TURNED, EXPOSED, STATE };

struct member {
    struct actor actor;
    uint32_t generator;
    uint32_t state;
    uint32_t turned;
};

static struct {
    struct actor actor;
    uint32_t tick;
    uint32_t history;
    uint32_t turns_awaited;
    int32_t exposures_awaited;
    uint32_t count;
    uint32_t next_count;
    uint32_t sum;
    uint16_t infected[NODES];
    uint16_t next_infected[NODES];
} observer;

static struct member members[NODES];

static void node(struct actor *self, uint32_t kind, uint32_t tick) {
    struct member *member = (struct member *)self;
    uint32_t index = member - members;

    if (kind == TURN) {
        uint32_t sent = 0;
        for (unsigned at = first_link[index]; at < first_link[index + 1]; at++) {
            if (draw(&member->generator, 1000) < SPREAD_PER_MILLE) {
                post(&members[linked[at]].actor, EXPOSE, tick);
                sent++;
            }
        }
        member->state = checked(&member->generator);
        member->turned = tick;
        post(&observer.actor, TURNED, index << 16 | sent << 1 | (member->state == INFECTED));
    } else if (kind == EXPOSE) {
        uint32_t caught = member->state == SUSCEPTIBLE && member->turned != tick;
        if (caught) member->state = INFECTED;
        post(&observer.actor, EXPOSED, index << 16 | caught);
    } else {
        post(&observer.actor, STATE, (index + 1) * member->state);
    }
}

static void begin_tick(void) {
    if (observer.tick == TICKS) {
        observer.turns_awaited = NODES;
        for (unsigned i = 0; i < NODES; i++) post(&members[i].actor, ASK, 0);
        return;
    }

    observer.tick++;
    mark(observer.count);
    observer.history = observer.history * 31 + observer.count;
    observer.turns_awaited = observer.count;
    observer.next_count = 0;
    for (unsigned i = 0; i < observer.count; i++) post(&members[observer.infected[i]].actor, TURN, observer.tick);
    if (observer.count == 0) post(&observer.actor, TURNED, 0);
}

static void observe(struct actor *self, uint32_t kind, uint32_t said) {
    (void)self;

    if (kind == STATE) {
        observer.sum += said;
        if (--observer.turns_awaited == 0) answer(observer.history ^ observer.sum);
        return;
    }

    if (kind == TURNED) {
        if (observer.count != 0) {
            observer.turns_awaited--;
            observer.exposures_awaited += (said >> 1) & 0x7FFF;
            if (said & 1) observer.next_infected[observer.next_count++] = said >> 16;
        }
    } else {
        observer.exposures_awaited--;
        if (said & 1) observer.next_infected[observer.next_count++] = said >> 16;
    }

    if (observer.turns_awaited == 0 && observer.exposures_awaited == 0) {
        observer.count = observer.next_count;
        for (unsigned i = 0; i < observer.count; i++) observer.infected[i] = observer.next_infected[i];
        begin_tick();
    }
}

unsigned kernel(void) {
    observer.actor.handle = observe;

    for (unsigned i = 0; i < NODES; i++) {
        members[i].actor.handle = node;
        members[i].generator = starting_generator[i];
        members[i].state = starting_state[i];
        if (starting_state[i] == INFECTED) observer.infected[observer.count++] = i;
    }

    begin_tick();
    run();
}
