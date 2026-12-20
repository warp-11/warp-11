// Threads and messages for one core, in software: what the layer round a
// Forth core does in hardware. A thread has a stack of its own and keeps
// the core until it waits; a message is two cells, taken from a pool every
// thread shares, as the Forth core's mailboxes are chains in a pool. A
// thread's name is one cell. A thread that ends is not given back.
//
// The program says how much there is before it includes this: THREAD_COUNT
// (the first thread, which the program starts as, is one of them),
// STACK_WORDS a thread, MESSAGE_COUNT.
#include <stdint.h>
#include "answer.h"

#define FRAME_WORDS 16
#define STALLED 0xDEADDEADu

typedef uint32_t name;

struct message {
    struct message *next;
    uint32_t first;
    uint32_t second;
};

struct thread {
    uint32_t *stack;
    struct thread *next;
    struct message *mail_first;
    struct message *mail_last;
    uint32_t waiting;
};

void switch_stacks(uint32_t **leaving, uint32_t *entering);
void thread_begin(void);

static struct thread threads[THREAD_COUNT];
static uint32_t stacks[THREAD_COUNT - 1][STACK_WORDS];
static struct message messages[MESSAGE_COUNT];
static struct message *free_message;
static unsigned messages_used;
static unsigned threads_used = 1;
static struct thread *current = &threads[0];
static struct thread *run_first;
static struct thread *run_last;

static name self(void) { return (name)current; }

static void make_runnable(struct thread *thread) {
    thread->next = 0;
    if (run_first) run_last->next = thread;
    else run_first = thread;
    run_last = thread;
}

static void run_another(void) {
    struct thread *leaving = current;
    struct thread *entering = run_first;
    if (!entering) answer(STALLED);
    run_first = entering->next;
    current = entering;
    if (entering != leaving) switch_stacks(&leaving->stack, entering->stack);
}

static void give_way(void) {
    make_runnable(current);
    run_another();
}

__attribute__((used, noreturn)) void thread_end(void) {
    run_another();
    for (;;) {}
}

static name spawn(void (*entry)(uint32_t, uint32_t), uint32_t first, uint32_t second) {
    struct thread *thread = &threads[threads_used];
    uint32_t *frame = stacks[threads_used - 1] + STACK_WORDS - FRAME_WORDS;
    threads_used++;
    frame[0] = (uint32_t)thread_begin;
    frame[1] = (uint32_t)entry;
    frame[2] = first;
    frame[3] = second;
    thread->stack = frame;
    make_runnable(thread);
    return (name)thread;
}

static void send(name to, uint32_t first, uint32_t second) {
    struct thread *thread = (struct thread *)to;
    struct message *message;

    for (;;) {
        if (free_message) {
            message = free_message;
            free_message = message->next;
            break;
        }
        if (messages_used < MESSAGE_COUNT) {
            message = &messages[messages_used++];
            break;
        }
        give_way();
    }

    message->next = 0;
    message->first = first;
    message->second = second;
    if (thread->mail_first) thread->mail_last->next = message;
    else thread->mail_first = message;
    thread->mail_last = message;

    if (thread->waiting) {
        thread->waiting = 0;
        make_runnable(thread);
    }
}

static void receive(uint32_t *first, uint32_t *second) {
    struct thread *thread = current;

    while (!thread->mail_first) {
        thread->waiting = 1;
        run_another();
    }

    struct message *message = thread->mail_first;
    thread->mail_first = message->next;
    *first = message->first;
    *second = message->second;
    message->next = free_message;
    free_message = message;
}
