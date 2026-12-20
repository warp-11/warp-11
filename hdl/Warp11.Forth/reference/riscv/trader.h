// The Minority Game's trader and its turn, as `turn` in Minority.fs has
// it, and the market market.fsx wrote.
#include <stdint.h>

#define STRATEGIES 5
#define HISTORIES 64
#define STRIDE 0x9E3779B9u

struct trader {
    uint32_t scores[STRATEGIES];
    uint32_t score;
    uint32_t choice;
    uint32_t chosen;
    uint32_t generator;
};

#include "market.h"

static uint32_t scramble(uint32_t word) {
    uint32_t a = word ^ (word >> 16);
    uint32_t b = a * 0x7FEB352Du;
    uint32_t c = b ^ (b >> 15);
    uint32_t d = c * 0x846CA68Bu;
    return d ^ (d >> 16);
}

static uint32_t scale(uint32_t word, uint32_t below) { return (uint32_t)(((uint64_t)word * below) >> 32); }

static uint32_t history_after(uint32_t history, uint32_t minority) { return ((history << 1) + minority) & (HISTORIES - 1); }

static uint32_t minority_of(uint32_t ones) { return TRADERS - ones > (TRADERS - 1) / 2 ? 1 : 0; }

static void turn(struct trader *trader, const uint8_t says[STRATEGIES][HISTORIES], uint32_t history, uint32_t minority) {
    for (unsigned strategy = 0; strategy < STRATEGIES; strategy++)
        if (says[strategy][history] == minority) trader->scores[strategy]++;

    int32_t best = -1;
    uint32_t ties = 0;
    uint32_t chosen = trader->chosen;
    uint32_t generator = trader->generator;

    for (unsigned strategy = 0; strategy < STRATEGIES; strategy++) {
        int32_t score = (int32_t)trader->scores[strategy];
        if (score > best) {
            best = score;
            ties = 1;
            chosen = strategy;
        } else if (score == best) {
            generator += STRIDE;
            ties++;
            if (scale(scramble(generator), ties) == 0) chosen = strategy;
        }
    }

    if (trader->choice == minority) trader->score++;
    trader->chosen = chosen;
    trader->choice = says[chosen][history_after(history, minority)];
    trader->generator = generator;
}
