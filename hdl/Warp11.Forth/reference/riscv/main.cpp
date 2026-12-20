// Clocks a bench until its program answers; prints the cycles since reset
// was let go, the instructions the core said it completed, and the answer.
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <memory>
#include "verilated.h"
#include "Vbench.h"

int main(int argc, char **argv) {
    Verilated::commandArgs(argc, argv);
    auto bench = std::make_unique<Vbench>();
    const uint64_t limit = 4000000000ull;

    bench->reset = 1;
    for (int edge = 0; edge < 8; edge++) {
        bench->clk = edge & 1;
        bench->eval();
    }
    bench->reset = 0;

    uint64_t cycles = 0;
    uint64_t instructions = 0;
    while (!bench->finished && cycles < limit) {
        bench->clk = 0;
        bench->eval();
        bench->clk = 1;
        bench->eval();
        cycles++;
        instructions += bench->retired;
    }

    if (!bench->finished) {
        std::printf("no answer after %llu cycles\n", (unsigned long long)cycles);
        return 1;
    }
    std::printf("%llu %llu %u\n", (unsigned long long)cycles, (unsigned long long)instructions, (unsigned)bench->answer);
    return 0;
}
