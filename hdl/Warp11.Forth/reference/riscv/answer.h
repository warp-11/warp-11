#ifndef ANSWER_H
#define ANSWER_H
#include <stdint.h>

static __attribute__((noreturn, unused)) void answer(uint32_t value) {
    *(volatile uint32_t *)0x80000000u = value;
    for (;;) {}
}
#endif
