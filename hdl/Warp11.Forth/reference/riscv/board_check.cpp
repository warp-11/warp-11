// The board's whole top in the simulator, driven as the host drives it,
// through its AXI-Lite registers: for each number of rounds named, set the
// rounds, start, wait for finished, and print the rounds, the cycles the
// design counted and the answer. More than one number tries starting again
// without the design being loaded again.
//   sim <rounds>...       (from the directory the cores' images are in)
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <memory>
#include "verilated.h"
#include "Vbench.h"
#include "registers.h"

static std::unique_ptr<Vbench> top;

static void tick() {
    top->s_axi_aclk = 0;
    top->eval();
    top->s_axi_aclk = 1;
    top->eval();
}

static void write_register(uint32_t offset, uint32_t value) {
    top->s_axi_awaddr = offset;
    top->s_axi_wdata = value;
    top->s_axi_wstrb = 0xF;
    top->s_axi_awvalid = 1;
    top->s_axi_wvalid = 1;
    top->s_axi_bready = 1;
    top->eval();
    while (!(top->s_axi_awready && top->s_axi_wready)) tick();
    tick();
    top->s_axi_awvalid = 0;
    top->s_axi_wvalid = 0;
    top->eval();
    while (!top->s_axi_bvalid) tick();
    tick();
}

static uint32_t read_register(uint32_t offset) {
    top->s_axi_araddr = offset;
    top->s_axi_arvalid = 1;
    top->s_axi_rready = 1;
    top->eval();
    while (!top->s_axi_arready) tick();
    tick();
    top->s_axi_arvalid = 0;
    top->eval();
    while (!top->s_axi_rvalid) tick();
    uint32_t value = top->s_axi_rdata;
    tick();
    return value;
}

int main(int argc, char **argv) {
    Verilated::commandArgs(argc, argv);
    top = std::make_unique<Vbench>();

    top->s_axi_aresetn = 0;
    for (int cycle = 0; cycle < 8; cycle++) tick();
    top->s_axi_aresetn = 1;
    for (int cycle = 0; cycle < 8; cycle++) tick();

    for (int at = 1; at < argc; at++) {
        if (argv[at][0] == '+') continue;
        uint32_t rounds = (uint32_t)std::strtoul(argv[at], nullptr, 10);
        write_register(REGISTER_ROUNDS, rounds);
        write_register(REGISTER_START, 1);

        uint64_t waited = 0;
        while (!read_register(REGISTER_FINISHED)) {
            for (int cycle = 0; cycle < 1000; cycle++) tick();
            waited += 1000;
            if (waited > 4000000000ull) {
                std::printf("%u no answer\n", rounds);
                top.reset();
                return 1;
            }
        }

        uint64_t cycles = ((uint64_t)read_register(REGISTER_CYCLES_HIGH) << 32) | read_register(REGISTER_CYCLES);
        std::printf("%u %llu %u %u\n", rounds, (unsigned long long)cycles, read_register(REGISTER_ANSWER),
                    read_register(REGISTER_UNDELIVERED));
    }

    top.reset();
    return 0;
}
