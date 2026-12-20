#!/usr/bin/env bash
# The Forth benchmarks' programs in C on two RISC-V soft cores, in
# Verilator. One thread: recursive fib 34, the BYTE sieve ten times, the 32
# by 24 Mandelbrot and the Minority Game's 101 traders for 100 rounds as one
# loop. Threads and messages in software: the ring of threads and the same
# game, each once with a stack a thread (threads.h) and once with an actor
# a function called for each message (actors.h). Each core
# is on a memory that answers as a block RAM does, and the count is cycles
# from reset to the program's answer, which is held to the answer the F#
# models give. Each core is built twice: RV32I, and RV32IM with a
# single-cycle multiplier. `fib-calls` is fib with the compiler kept from
# unrolling the recursion, so every call the source makes is made. A ring
# is run for 1,000 hops and for 101,000, and the difference is the hops'
# own cost, whatever making the ring took.
#
# Several cores: the game with 501 traders over 16 and over 32 Hazard3
# cores, a core's traders its own loop, the cores joined by a port each on
# the library's ring (network.fsx, hazard3_cores.v, bench_cluster.v). A
# core has 16 KB of memory and a program of its own with its share of the
# market, an image a core in minority-cores-<cores>/. It is run for 20
# rounds and for 120, and the difference is the rounds' own cost.
#
#   ./run.sh <build directory>
#
# Needs Verilator, git, python3, Warp11.Forth built (for the market and the
# expected answers), and a RISC-V gcc with rv32i and rv32im libraries: the
# one inside Vivado unless RISCV_GCC names another. The cores are fetched
# into the build directory at the commits below.
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
build=${1:?usage: run.sh <build directory>}
compiler=${RISCV_GCC:-$HOME/tools/Xilinx/2025.2/gnu/riscv/lin/bin/riscv64-unknown-elf-gcc}
dotnet=${DOTNET:-$HOME/.dotnet/dotnet}
mkdir -p "$build"
build=$(cd "$build" && pwd)

fetch() {
    if [ ! -d "$build/$1/.git" ]; then
        git init -q "$build/$1"
        git -C "$build/$1" remote add origin "$2"
    fi
    git -C "$build/$1" fetch -q --depth 1 origin "$3"
    git -C "$build/$1" checkout -q FETCH_HEAD
}

fetch hazard3 https://github.com/Wren6991/Hazard3.git 8af992930f71a69b0e06c38734c1094f41a05ca0
fetch picorv32 https://github.com/YosysHQ/picorv32.git ef203c2b0a3fb793280f5114941416c425c5b461

clusters="16 32"
rounds=20
moreRounds=100

clusterWords=4096

(cd "$here" && "$dotnet" fsi market.fsx "$build/market.h" 101 1 100) > "$build/expected.txt"
for cores in $clusters; do
    (cd "$here" && "$dotnet" fsi market.fsx "$build/shares-$cores" 501 "$cores" $rounds $((rounds + moreRounds))) >> "$build/expected.txt"
done

answerOf() { awk -v key="$1" '$1 == key { print $2; exit }' "$build/expected.txt"; }

expected() {
    case $1 in
        fib | fib-calls) echo 5702887 ;;
        sieve) echo 1899 ;;
        ring-*) echo 1 ;;
        minority*) answerOf minority-101-100 ;;
        *) answerOf "$1" ;;
    esac
}

rings="ring-threads-16 ring-threads-503 ring-actors-16 ring-actors-503"
kernels="fib fib-calls sieve mandelbrot minority minority-threads minority-actors"
for ring in $rings; do kernels="$kernels $ring $ring-long"; done
longer=100000

# The source a program is compiled from, and the flags that make it that
# program.
recipe() {
    case $1 in
        fib-calls) echo "fib -fno-inline -fno-optimize-sibling-calls" ;;
        ring-*-long) recipe "${1%-long}" | sed "s/-DHOPS=1000/-DHOPS=$((1000 + longer))/" ;;
        ring-threads-*) echo "ring-threads -DTHREADS=${1##*-} -DHOPS=1000" ;;
        ring-actors-*) echo "ring-actors -DTHREADS=${1##*-} -DHOPS=1000" ;;
        *) echo "$1" ;;
    esac
}

# A program linked and written out a word a line: the path it goes to
# without an ending, then what the compiler is given.
image() {
    local out=$1
    shift
    "$compiler" -O2 -mabi=ilp32 -static -nostartfiles -Wall -Wextra -Wl,--build-id=none -Wl,--no-warn-rwx-segments \
        -T "$here/link.ld" "$@" -o "$out.elf"
    "${compiler%gcc}objcopy" -O binary "$out.elf" "$out.bin"
    python3 -I -c '
import struct, sys
image = open(sys.argv[1], "rb").read()
image += bytes(-len(image) % 4)
words = struct.unpack("<%dI" % (len(image) // 4), image)
open(sys.argv[2], "w").write("".join("%08x\n" % word for word in words))
' "$out.bin" "$out.hex"
}

compile() {
    local kernel=$1 architecture=$2 source flags
    read -r source flags <<< "$(recipe "$kernel")"
    local switching=""
    grep -q '"threads.h"' "$here/$source.c" && switching="$here/switch.S"
    image "$build/$kernel-$architecture" $flags -march="$architecture" -I "$build" "$here/start.S" $switching "$here/$source.c"
}

# The game's program for each of so many cores, where hazard3_cores looks
# for them. A core's memory is clusterWords, and the program is to leave a
# kilobyte of it for its stack.
images() {
    local cores=$1 game="$build/minority-cores-$1" node out total
    mkdir -p "$game"
    for ((node = 0; node < cores; node++)); do
        out=$(printf "%s/image-%02d" "$game" "$node")
        image "$out" -march=rv32im -Wl,--defsym=ram_top=$((4 * clusterWords)) -I "$build/shares-$cores/core-$node" \
            "$here/start.S" "$here/minority-cores.c"
        mv "$out.hex" "$out.mem"
        read -r _ _ _ total _ < <("${compiler%gcc}size" "$out.elf" | tail -1)
        if [ $((total + 1024)) -gt $((4 * clusterWords)) ]; then
            echo "core $node's program is $total bytes, too much for a memory of $((4 * clusterWords))" >&2
            exit 1
        fi
    done
}

for architecture in rv32i rv32im; do
    for kernel in $kernels; do compile "$kernel" "$architecture"; done
done

hazard3Sources="$here/core_memory.v -I$build/hazard3/hdl $(sed -n "s|^file |$build/hazard3/hdl/|p" "$build/hazard3/hdl/hazard3.f" | tr '\n' ' ')"

simulator() {
    local core=$1 architecture=$2 multiply=0 sources="$build/picorv32/picorv32.v"
    [ "$architecture" = rv32im ] && multiply=1
    [ "$core" = hazard3 ] && sources=$hazard3Sources
    verilator --cc --exe --build -O3 --x-assign fast --x-initial fast -Wno-fatal --prefix Vbench \
        --top-module "bench_$core" -GMULTIPLY=$multiply -Mdir "$build/sim-$core-$architecture" -CFLAGS -O3 -o sim \
        "$here/bench_$core.v" $sources "$here/main.cpp" > "$build/sim-$core-$architecture.log" 2>&1 ||
        { tail -20 "$build/sim-$core-$architecture.log"; exit 1; }
}

cluster() {
    local cores=$1
    (cd "$here" && "$dotnet" fsi network.fsx "$cores" "$build/RiscvNetwork$cores.v")
    verilator --cc --exe --build -O3 --x-assign fast --x-initial fast -Wno-fatal --prefix Vbench \
        --top-module bench_cluster -GCORES=$cores -Mdir "$build/sim-cluster-$cores" -CFLAGS -O3 -o sim \
        "$here/bench_cluster.v" "$here/hazard3_cores.v" "$build/RiscvNetwork$cores.v" $hazard3Sources "$here/main.cpp" > "$build/sim-cluster-$cores.log" 2>&1 ||
        { tail -20 "$build/sim-cluster-$cores.log"; exit 1; }
}

for core in hazard3 picorv32; do
    for architecture in rv32i rv32im; do simulator "$core" "$architecture" & done
done
for cores in $clusters; do
    images "$cores"
    cluster "$cores" &
done
wait

for core in hazard3 picorv32; do
    for architecture in rv32i rv32im; do
        for kernel in $kernels; do
            "$build/sim-$core-$architecture/sim" "+program=$build/$kernel-$architecture.hex" \
                > "$build/result-$core-$architecture-$kernel" &
        done
    done
done
for cores in $clusters; do
    (cd "$build/minority-cores-$cores" && "$build/sim-cluster-$cores/sim" +rounds=$rounds) > "$build/result-minority-cores-$cores" &
    (cd "$build/minority-cores-$cores" && "$build/sim-cluster-$cores/sim" +rounds=$((rounds + moreRounds))) > "$build/result-minority-cores-$cores-long" &
done
wait

echo "| core | build | program | cycles | instructions | cycles an instruction | answer |"
echo "|---|---|---|---:|---:|---:|---|"
for core in hazard3 picorv32; do
    for architecture in rv32i rv32im; do
        for kernel in $kernels; do
            read -r cycles _ answer < "$build/result-$core-$architecture-$kernel"
            read -r _ instructions _ < "$build/result-picorv32-$architecture-$kernel"
            verdict=right
            [ "$answer" = "$(expected "$kernel")" ] || verdict="WRONG: $answer, not $(expected "$kernel")"
            each=$(awk -v cycles="$cycles" -v instructions="$instructions" 'BEGIN { printf "%.2f", cycles / instructions }')
            echo "| $core | $architecture | $kernel | $cycles | $instructions | $each | $verdict |"
        done
    done
done

echo
echo "| core | build | ring | cycles a hop | instructions a hop |"
echo "|---|---|---|---:|---:|"
for core in hazard3 picorv32; do
    for architecture in rv32i rv32im; do
        for ring in $rings; do
            read -r short _ _ < "$build/result-$core-$architecture-$ring"
            read -r long _ _ < "$build/result-$core-$architecture-$ring-long"
            read -r _ few _ < "$build/result-picorv32-$architecture-$ring"
            read -r _ many _ < "$build/result-picorv32-$architecture-$ring-long"
            awk -v core="$core" -v architecture="$architecture" -v ring="$ring" -v cycles=$((long - short)) \
                -v instructions=$((many - few)) -v hops="$longer" \
                'BEGIN { printf "| %s | %s | %s | %.1f | %.1f |\n", core, architecture, ring, cycles / hops, instructions / hops }'
        done
    done
done

echo
echo "| Hazard3 cores | cycles, $rounds rounds | cycles, $((rounds + moreRounds)) rounds | cycles a round | answers |"
echo "|---:|---:|---:|---:|---|"
for cores in $clusters; do
    read -r short _ first < "$build/result-minority-cores-$cores"
    read -r long _ second < "$build/result-minority-cores-$cores-long"
    verdict=right
    [ "$first" = "$(answerOf "minority-501-$rounds")" ] && [ "$second" = "$(answerOf "minority-501-$((rounds + moreRounds))")" ] ||
        verdict="WRONG: $first and $second"
    echo "| $cores | $short | $long | $(((long - short) / moreRounds)) | $verdict |"
done
