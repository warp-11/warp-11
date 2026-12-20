#!/usr/bin/env bash
# The area and clock of the four core builds run.sh simulates, each core
# alone, placed and routed out of context for the KV260's part, and of
# what joins several cores (the ports and the ring, RiscvNetwork) for each
# number of cores run.sh emitted it for. The cores' parameters are the
# ones bench_hazard3.v and bench_picorv32.v give.
#
#   ./area.sh <build directory>       (the one run.sh fetched the cores into)
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
build=$(cd "${1:?usage: area.sh <build directory>}" && pwd)
vivado=${VIVADO:-$HOME/tools/Xilinx/2025.2/Vivado/bin/vivado}

hazard3="$build/hazard3/hdl"
hazard3Sources=$(sed -n "s|^file |$hazard3/|p" "$hazard3/hazard3.f" | tr '\n' ' ')
hazard3Base="EXTENSION_A=0,EXTENSION_C=0,CSR_M_MANDATORY=0,CSR_M_TRAP=0,BRANCH_PREDICTOR=1"
picorv32Base="ENABLE_COUNTERS=1'b0,ENABLE_COUNTERS64=1'b0,CATCH_MISALIGN=1'b0,CATCH_ILLINSN=1'b0"

area() {
    local name=$1 top=$2 include=$3 generics=$4 clocks=$5
    shift 5
    mkdir -p "$build/area-$name"
    (cd "$build/area-$name" && "$vivado" -mode batch -nojournal -log vivado.log -source "$here/area.tcl" \
        -tclargs "$top" "$build/area-$name" "$include" "$generics" "$clocks" "$@" > /dev/null)
}

area hazard3-rv32i hazard3_cpu_2port "$hazard3" "$hazard3Base,EXTENSION_M=0" clk,clk_always_on $hazard3Sources &
area hazard3-rv32im hazard3_cpu_2port "$hazard3" "$hazard3Base,EXTENSION_M=1,MUL_FAST=1,MULH_FAST=1" clk,clk_always_on $hazard3Sources &
area picorv32-rv32i picorv32 - "$picorv32Base" clk "$build/picorv32/picorv32.v" &
area picorv32-rv32im picorv32 - "$picorv32Base,ENABLE_FAST_MUL=1'b1,ENABLE_DIV=1'b1,BARREL_SHIFTER=1'b1" clk "$build/picorv32/picorv32.v" &
wait

names="hazard3-rv32i hazard3-rv32im picorv32-rv32i picorv32-rv32im"
for network in "$build"/RiscvNetwork*.v; do
    [ -e "$network" ] || continue
    cores=${network##*RiscvNetwork}
    area "network-${cores%.v}" RiscvNetwork - "" clk "$network" &
    names="$names network-${cores%.v}"
done
wait

echo "| core | build | LUTs | flip-flops | block RAM tiles | DSPs | clock reached |"
echo "|---|---|---:|---:|---:|---:|---:|"
for name in $names; do
    report="$build/area-$name/utilization.rpt"
    count() { awk -F'|' -v label="$1" '{ gsub(/^ +| +$/, "", $2) } $2 == label { gsub(/ /, "", $3); print $3; exit }' "$report"; }
    reached=$(grep -a '^AREA ' "$build/area-$name/vivado.log" | tail -1 | awk '{ print $6, $7 }')
    echo "| ${name%-*} | ${name##*-} | $(count 'CLB LUTs') | $(count 'CLB Registers') | $(count 'Block RAM Tile') | $(count 'DSPs') | $reached |"
done
