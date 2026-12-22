#!/usr/bin/env bash
# Upstream's own tests, on upstream's CPU and on the port. Upstream's
# Verilator testbench (test/sim/tb_verilator) is built twice at each
# configuration upstream tests at: once as it is, and once with the port's
# two-port CPU in the place of upstream's, nothing else changed. Upstream's
# runner (test/sim/sw_testcases/runtests) then runs the programs upstream's
# test.yml lists for that configuration on both, and judges each as it
# does upstream: the program's exit code, and its output where the program
# says what to expect. A program's log has what it printed and how many
# cycles it ran, so the two logs of a program being the same file says the
# port took the same cycles to the same output.
#
# Then the RISC-V instruction tests upstream runs (its fork of riscv-tests,
# a submodule, fetched here), the same way on the same two testbenches.
#
# Then the benchmark programs of ../Warp11.Forth/reference/riscv, on the
# bench they are measured on there, with upstream's CPU and with the port's;
# and two of them on the same bench written in the DSL, in the Sim.
#
#   ./tests.sh <build directory>
#
# Needs Verilator, git, make, a C++ compiler, python3 with PyYAML (upstream's
# test.py needs the same), the .NET SDK (DOTNET names it if it is not
# ~/.dotnet/dotnet), and a RISC-V gcc: the one inside Vivado unless
# RISCV_PREFIX names another (the path up to and including the last dash).
#
# The compiler inside Vivado has no libraries built for the architecture
# strings upstream names. So the programs are compiled with upstream's
# -march and linked against the libraries of the nearest one it has
# (rv32imac for rv32ima with Zca), by a wrapper this writes; and it has none
# at all for RV32E, so default_rve's programs are not built here, and the
# table says so.
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
build=${1:?usage: tests.sh <build directory>}
dotnet=${DOTNET:-$HOME/.dotnet/dotnet}
prefix=${RISCV_PREFIX:-$HOME/tools/Xilinx/2025.2/gnu/riscv/lin/bin/riscv64-unknown-elf-}
commit=8af992930f71a69b0e06c38734c1094f41a05ca0
mkdir -p "$build"
build=$(cd "$build" && pwd)

if [ ! -d "$build/hazard3/.git" ]; then
    git init -q "$build/hazard3"
    git -C "$build/hazard3" remote add origin https://github.com/Wren6991/Hazard3.git
fi
if [ "$(git -C "$build/hazard3" rev-parse -q --verify HEAD || true)" != "$commit" ]; then
    git -C "$build/hazard3" fetch -q --depth 1 origin "$commit"
    git -C "$build/hazard3" checkout -q FETCH_HEAD
fi
hdl="$build/hazard3/hdl"
sim="$build/hazard3/test/sim"
tests="$build/tests"
mkdir -p "$tests"

"$dotnet" build "$here" -v quiet -nologo > "$tests/build.log" 2>&1 || { tail -30 "$tests/build.log"; exit 1; }
"$dotnet" run --no-build --project "$here" -- testbenches "$tests/ported"

# The compiler under the names upstream's Makefile calls, CROSS_PREFIX in
# front. gcc is given what the Makefile gives it: every source is compiled
# with the -march asked for, and the link is against the libraries of an
# architecture the compiler has them for.
mkdir -p "$tests/toolchain"
for tool in objcopy objdump; do
    printf '#!/usr/bin/env bash\nexec "%s" "$@"\n' "$prefix$tool" > "$tests/toolchain/riscv-$tool"
    chmod +x "$tests/toolchain/riscv-$tool"
done
cat > "$tests/toolchain/riscv-gcc" << WRAPPER
#!/usr/bin/env bash
set -euo pipefail
real="${prefix}gcc"
WRAPPER
cat >> "$tests/toolchain/riscv-gcc" << 'WRAPPER'
march=""
sources=()
compiling=()
linking=()
skip=""
for argument in "$@"; do
    if [ -n "$skip" ]; then
        linking+=("$argument")
        skip=""
        continue
    fi
    case $argument in
        -march=*) march=${argument#-march=} ;;
        *.c | *.S) sources+=("$argument") ;;
        -o | -T) linking+=("$argument"); skip=1 ;;
        -Wl,*) linking+=("$argument") ;;
        *) compiling+=("$argument"); linking+=("$argument") ;;
    esac
done
case $march in
    rv32e*) echo "no libraries for $march in this compiler" >&2; exit 1 ;;
    rv32ima_*zca*) libraries=rv32imac_zicsr_zifencei ;;
    *) libraries=$march ;;
esac
objects=()
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
for source in "${sources[@]}"; do
    object="$work/$(basename "$source").o"
    "$real" -march="$march" "${compiling[@]}" -c "$source" -o "$object"
    objects+=("$object")
done
# This compiler's linker puts a build id at the start of the image unless
# told not to, where upstream's memory map has the reset vector.
"$real" -march="$libraries" -Wl,--build-id=none "${linking[@]}" "${objects[@]}"
WRAPPER
chmod +x "$tests/toolchain/riscv-gcc"

# What upstream's test.yml says to run: a line a configuration, with the
# -march its programs are compiled for and the programs. The two
# simulators upstream has at the default configuration run the same
# programs, and are one line here.
python3 -I - "$sim" > "$tests/simulators.txt" << 'PY'
import os, sys, yaml
sim = sys.argv[1]
everything = sorted(path[:-2] for path in os.listdir(os.path.join(sim, "sw_testcases")) if path.endswith(".c"))
seen = set()
for name, simulator in yaml.safe_load(open(os.path.join(sim, "test.yml")))["simulators"].items():
    label = simulator["make_args"].split("=")[1]
    if label in seen:
        continue
    seen.add(label)
    if "tests" in simulator:
        programs = sorted(simulator["tests"])
    else:
        programs = [program for program in everything if program not in simulator.get("excluded_tests", [])]
    print("\t".join([label, simulator["march"], " ".join(programs)]))
PY

# The files a .f names, as upstream's scripts/listfiles reads one: a file,
# another list, or a directory to look for includes in.
listed() {
    python3 -I - "$hdl" "$@" << 'PY'
import os, sys
hdl, wanted, start = sys.argv[1], sys.argv[2], sys.argv[3]
found = {"file": [], "include": []}
def read(path):
    for line in open(path):
        words = line.split()
        if len(words) != 2 or words[0] not in ("file", "list", "include"):
            continue
        target = os.path.normpath(os.path.join(os.path.dirname(path), words[1].replace("$HDL", hdl)))
        if words[0] == "list":
            read(target)
        elif target not in found[words[0]]:
            found[words[0]].append(target)
read(start)
print("\n".join(found[wanted]))
PY
}

mapfile -t everyFile < <(listed file "$sim/tb_common/hdl/tb.f")
mapfile -t coreFiles < <(listed file "$hdl/hazard3.f")

# One testbench: upstream's, or upstream's with every file of the core left
# out and the port's CPU, under upstream's name for it, put in.
simulator() {
    local side=$1 label=$2 files=() file
    if [ "$side" = upstream ]; then
        files=("${everyFile[@]}")
    else
        for file in "${everyFile[@]}"; do
            printf '%s\n' "${coreFiles[@]}" | grep -qxF "$file" || files+=("$file")
        done
        files+=("$tests/ported/$label/hazard3_cpu_2port.v" "$tests/ported/$label/ported.v")
    fi
    verilator --cc --exe --build -Wno-fatal --top-module tb --prefix Vtb -Mdir "$tests/sim-$side-$label" -o tb \
        "-DCONFIG_HEADER=\"config_$label.vh\"" -I"$hdl" -I"$sim/tb_common/hdl" \
        -CFLAGS "-O3 -std=c++14 -I$sim/tb_common/include" \
        "${files[@]}" "$sim/tb_verilator/tb.cpp" "$sim"/tb_common/*.cpp > "$tests/sim-$side-$label.log" 2>&1 ||
        { tail -20 "$tests/sim-$side-$label.log"; exit 1; }
}

while IFS=$'\t' read -r label _ _; do
    for side in upstream ported; do simulator "$side" "$label" & done
done < "$tests/simulators.txt"
wait

while IFS=$'\t' read -r label march programs; do
    for side in upstream ported; do
        (cd "$sim/sw_testcases" && rm -rf "tmp-$label-$side" &&
            CROSS_PREFIX="$tests/toolchain/riscv-" ./runtests "--tb=$tests/sim-$side-$label/tb" "--march=$march" \
                "--build-dir=$label-$side" --no-tb-build $programs) > "$tests/run-$label-$side.txt" 2>&1 &
    done
done < "$tests/simulators.txt"
wait

verdict() { sed -n "s/^$2 *.*\[\([A-Z ]*\)\].*/\1/p" "$1" | head -1; }

echo
echo "| configuration | programs | built here | pass on upstream's | pass on the port | same log, cycle for cycle | cycles in all |"
echo "|---|---:|---:|---:|---:|---:|---:|"
failed=0
while IFS=$'\t' read -r label march programs; do
    count=0 built=0 theirs=0 ours=0 same=0 cycles=0
    for program in $programs; do
        count=$((count + 1))
        upstreamLog="$sim/sw_testcases/tmp-$label-upstream/$program.log"
        portedLog="$sim/sw_testcases/tmp-$label-ported/$program.log"
        [ "$(verdict "$tests/run-$label-upstream.txt" "$program")" = "MK ERR" ] && continue
        built=$((built + 1))
        [ "$(verdict "$tests/run-$label-upstream.txt" "$program")" = PASSED ] && theirs=$((theirs + 1))
        if [ "$(verdict "$tests/run-$label-ported.txt" "$program")" = PASSED ]; then
            ours=$((ours + 1))
        else
            echo "$label: $program is $(verdict "$tests/run-$label-ported.txt" "$program") on the port" >&2
        fi
        if [ -s "$upstreamLog" ] && cmp -s "$upstreamLog" "$portedLog"; then
            same=$((same + 1))
            ran=$(sed -n 's/^Ran for \([0-9]*\) cycles/\1/p' "$portedLog" | tail -1)
            cycles=$((cycles + ${ran:-0}))
        else
            echo "$label: $program's log differs: $upstreamLog $portedLog" >&2
        fi
    done
    echo "| $label | $count | $built | $theirs | $ours | $same | $cycles |"
    [ "$ours" -eq "$theirs" ] && [ "$same" -eq "$built" ] || failed=1
    # Nothing built is a failure, except where it is known why.
    case $march in rv32e*) ;; *) [ "$built" -gt 0 ] || failed=1 ;; esac
done < "$tests/simulators.txt"
# The RISC-V instruction tests, as upstream's run-isa-tests.sh runs them:
# the user-level I, C, M and A sets and the machine-level set, each program
# for ten thousand cycles at most on the default configuration, its exit
# code the testbench's.
git -C "$build/hazard3" submodule update -q --init --recursive --depth 1 test/sim/riscv-tests/riscv-tests
isa="$sim/riscv-tests/riscv-tests/isa"
make -C "$isa" XLEN=32 clean > /dev/null 2>&1
make -C "$isa" -j"$(nproc)" XLEN=32 SKIP_V=1 RISCV_PREFIX="$prefix" \
    RISCV_GCC_OPTS="-static -mcmodel=medany -fvisibility=hidden -nostdlib -nostartfiles -Wl,--build-id=none" \
    rv32ui rv32uc rv32um rv32ua rv32mi > "$tests/isa-build.log" 2>&1 || { tail -20 "$tests/isa-build.log"; exit 1; }

count=0 theirs=0 ours=0 same=0 cycles=0
for program in "$isa"/*-p-*.bin; do
    count=$((count + 1))
    for side in upstream ported; do
        echo "exit $("$tests/sim-$side-default/tb" --bin "$program" --cycles 10000 --cpuret > "$program.$side.out" 2>&1; echo $?)" >> "$program.$side.out"
    done
    grep -qx 'exit 0' "$program.upstream.out" && theirs=$((theirs + 1))
    if grep -qx 'exit 0' "$program.ported.out"; then
        ours=$((ours + 1))
    else
        echo "$(basename "$program") fails on the port: $program.ported.out" >&2
    fi
    if cmp -s "$program.upstream.out" "$program.ported.out"; then
        same=$((same + 1))
        ran=$(sed -n 's/^Ran for \([0-9]*\) cycles/\1/p' "$program.ported.out" | tail -1)
        cycles=$((cycles + ${ran:-0}))
    else
        echo "$(basename "$program")'s output differs: $program.upstream.out $program.ported.out" >&2
    fi
done
echo
echo "| instruction tests | programs | pass on upstream's | pass on the port | same output, cycle for cycle | cycles in all |"
echo "|---|---:|---:|---:|---:|---:|"
echo "| rv32ui, rv32uc, rv32um, rv32ua, rv32mi at default | $count | $theirs | $ours | $same | $cycles |"
[ "$count" -gt 0 ] && [ "$ours" -eq "$theirs" ] && [ "$same" -eq "$count" ] || failed=1

# The benchmark programs of ../Warp11.Forth/reference/riscv, on the bench
# they are measured on there (bench_hazard3.v: the CPU on a memory that
# answers as a block RAM does), with upstream's CPU and with the port's.
# The count is cycles from reset to the program's answer.
reference="$here/../Warp11.Forth/reference/riscv"
kernels="fib fib-calls sieve mandelbrot"

for architecture in rv32i rv32im; do
    for kernel in $kernels; do
        source=$kernel flags=""
        [ "$kernel" = fib-calls ] && source=fib flags="-fno-inline -fno-optimize-sibling-calls"
        out="$tests/$kernel-$architecture"
        "${prefix}gcc" -O2 -mabi=ilp32 -static -nostartfiles -Wall -Wextra -Wl,--build-id=none -Wl,--no-warn-rwx-segments \
            -T "$reference/link.ld" $flags -march="$architecture" "$reference/start.S" "$reference/$source.c" -o "$out.elf"
        "${prefix}objcopy" -O binary "$out.elf" "$out.bin"
        python3 -I -c '
import struct, sys
image = open(sys.argv[1], "rb").read()
image += bytes(-len(image) % 4)
words = struct.unpack("<%dI" % (len(image) // 4), image)
open(sys.argv[2], "w").write("".join("%08x\n" % word for word in words))
' "$out.bin" "$out.hex"
    done
done

bench() {
    local side=$1 architecture=$2 multiply=0 files
    [ "$architecture" = rv32im ] && multiply=1
    if [ "$side" = upstream ]; then
        files=("${coreFiles[@]}")
    else
        files=("$tests/ported/bench_$architecture/hazard3_cpu_2port.v" "$tests/ported/bench_$architecture/ported.v")
    fi
    verilator --cc --exe --build -O3 --x-assign fast --x-initial fast -Wno-fatal --prefix Vbench \
        --top-module bench_hazard3 -GMULTIPLY=$multiply -Mdir "$tests/bench-$side-$architecture" -CFLAGS -O3 -o sim \
        -I"$hdl" "$reference/bench_hazard3.v" "$reference/core_memory.v" "${files[@]}" "$reference/main.cpp" \
        > "$tests/bench-$side-$architecture.log" 2>&1 || { tail -20 "$tests/bench-$side-$architecture.log"; exit 1; }
}

for architecture in rv32i rv32im; do
    for side in upstream ported; do bench "$side" "$architecture" & done
done
wait

for architecture in rv32i rv32im; do
    for side in upstream ported; do
        for kernel in $kernels; do
            "$tests/bench-$side-$architecture/sim" "+program=$tests/$kernel-$architecture.hex" \
                > "$tests/result-$side-$architecture-$kernel" &
        done
    done
done
wait

# And in the Sim: the same bench written in the DSL (Bench.fs) with the
# port's CPU on it, a program at each build. The Sim runs some forty
# thousand cycles a second, so these are the two short ones.
inSim="rv32i:sieve rv32im:mandelbrot"
for run in $inSim; do
    architecture=${run%%:*} kernel=${run##*:}
    "$dotnet" run --no-build --project "$here" -- run "bench_$architecture" "$tests/$kernel-$architecture.hex" \
        > "$tests/result-sim-$architecture-$kernel" 2>&1 &
done
wait

echo
echo "| build | program | cycles on upstream's | cycles on the port | answer on upstream's | answer on the port |"
echo "|---|---|---:|---:|---:|---:|"
for architecture in rv32i rv32im; do
    for kernel in $kernels; do
        read -r theirCycles _ theirAnswer < "$tests/result-upstream-$architecture-$kernel"
        read -r ourCycles _ ourAnswer < "$tests/result-ported-$architecture-$kernel"
        echo "| $architecture | $kernel | $theirCycles | $ourCycles | $theirAnswer | $ourAnswer |"
        [ "$theirCycles" = "$ourCycles" ] && [ "$theirAnswer" = "$ourAnswer" ] || failed=1
    done
done

echo
echo "| build | program | cycles on upstream's, in Verilator | cycles on the port, in the Sim | answer in the Sim | the Sim's cycles a second |"
echo "|---|---|---:|---:|---:|---:|"
for run in $inSim; do
    architecture=${run%%:*} kernel=${run##*:}
    read -r theirCycles _ theirAnswer < "$tests/result-upstream-$architecture-$kernel"
    read -r simCycles _ _ simAnswer _ _ rate _ < <(tr -d ',' < "$tests/result-sim-$architecture-$kernel")
    echo "| $architecture | $kernel | $theirCycles | $simCycles | $simAnswer | $rate |"
    [ "$theirCycles" = "$simCycles" ] && [ "$theirAnswer" = "$simAnswer" ] || failed=1
done
exit $failed
