// Random draws as the F# models and the Forth units make them: a
// generator moves on by STRIDE and is scrambled, and a draw below a bound
// is the high half of the scrambled word times the bound.
#include <stdint.h>

#define STRIDE 0x9E3779B9u

static uint32_t scramble(uint32_t word) {
    uint32_t a = word ^ (word >> 16);
    uint32_t b = a * 0x7FEB352Du;
    uint32_t c = b ^ (b >> 15);
    uint32_t d = c * 0x846CA68Bu;
    return d ^ (d >> 16);
}

static uint32_t scale(uint32_t word, uint32_t below) { return (uint32_t)(((uint64_t)word * below) >> 32); }
