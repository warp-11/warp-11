#!/usr/bin/env bash
# The game on so many Hazard3 cores as a build directory for the KV260.
# board.fsx writes the directory for a design that has the host's
# registers, the network, and a module that only stands where the cores
# go; this takes that module out of the Verilog, puts hazard3_cores in its
# place, and adds the cores' sources and their memory images to what
# Vivado is given. Then the whole top is run in Verilator through its
# registers, for 20 rounds and again for 120 without loading it again, and
# each answer is held to the F# game's.
#
#   ./board.sh <the directory run.sh built in> <cores> <board directory>
#   then, with Vivado's settings64.sh sourced:  <board directory>/build.sh
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
build=$(cd "${1:?usage: board.sh <the directory run.sh built in> <cores> <board directory>}" && pwd)
cores=${2:?how many cores}
board=${3:?the board directory}
dotnet=${DOTNET:-$HOME/.dotnet/dotnet}
words=4096

mkdir -p "$board"
board=$(cd "$board" && pwd)
(cd "$here" && "$dotnet" fsi board.fsx "$cores" "$board") > "$board/registers.txt"
top=$(awk '$1 == "top" { print $2 }' "$board/registers.txt")

# The stand-in out, and a module of its name and ports that is the cores.
grep -q '^module Hazard3Cluster ' "$board/$top.v"
awk '/^module Hazard3Cluster / { skipping = 1 } !skipping { print } skipping && /^endmodule/ { skipping = 0 }' \
    "$board/$top.v" > "$board/$top.v.without"
mv "$board/$top.v.without" "$board/$top.v"
! grep -q '^module Hazard3Cluster ' "$board/$top.v"

mkdir -p "$board/cores/hazard3/arith"
cat > "$board/cores/Hazard3Cluster.v" << VERILOG
// Written by board.sh: the cores, where board.fsx's stand-in was.
module Hazard3Cluster (
    input  wire                     clk,
    input  wire                     rst,
    input  wire                     run,
    input  wire [31:0]              setting,
    input  wire [$((32 * cores - 1)):0] from_port,
    output wire [$((2 * cores - 1)):0]  select,
    output wire [$((cores - 1)):0]      write,
    output wire [$((cores - 1)):0]      read,
    output wire [$((32 * cores - 1)):0] written,
    output wire                     answered,
    output wire [31:0]              answer
);
    hazard3_cores #(.CORES($cores), .WORDS($words)) cores (
        .clk(clk), .rst(rst), .run(run), .setting(setting), .from_port(from_port),
        .select(select), .write(write), .read(read), .written(written),
        .answered(answered), .answer(answer)
    );
endmodule
VERILOG

cp "$here/hazard3_cores.v" "$here/core_memory.v" "$board/cores/"
cp "$build"/hazard3/hdl/*.vh "$board/cores/hazard3/"
sources=""
for file in $(sed -n "s|^file ||p" "$build/hazard3/hdl/hazard3.f"); do
    cp "$build/hazard3/hdl/$file" "$board/cores/hazard3/$file"
    sources="$sources $board/cores/hazard3/$file"
done
cp "$build/minority-cores-$cores"/image-*.mem "$board/cores/"

# Vivado is given the cores' sources and images after the design's own.
python3 -I - "$board/build.tcl" "$top" << 'PY'
import sys
path, top = sys.argv[1], sys.argv[2]
text = open(path).read()
mark = 'add_files -norecurse -fileset sources_1 [file normalize "${origin_dir}/%s.v"]\n' % top
assert text.count(mark) == 1, "build.tcl does not add the design's Verilog where it did"
more = '''add_files -norecurse -fileset sources_1 [concat [glob "${origin_dir}/cores/*.v"] [glob "${origin_dir}/cores/hazard3/*.v"] [glob "${origin_dir}/cores/hazard3/arith/*.v"] [glob "${origin_dir}/cores/hazard3/*.vh"] [glob "${origin_dir}/cores/*.mem"]]
set_property include_dirs [list "${origin_dir}/cores/hazard3"] [get_filesets sources_1]
set_property verilog_define {SYNTHESIS} [get_filesets sources_1]
'''
open(path, "w").write(text.replace(mark, mark + more))
PY

awk '$1 == "register" { printf "#define REGISTER_%s %s\n", toupper($2), $3 }' "$board/registers.txt" > "$board/registers.h"
verilator --cc --exe --build -O3 --x-assign fast --x-initial fast -Wno-fatal --prefix Vbench --top-module "$top" \
    -Mdir "$board/check" -CFLAGS "-O3 -I$board" -o sim \
    "$board/$top.v" "$board/cores/Hazard3Cluster.v" "$board/cores/hazard3_cores.v" "$board/cores/core_memory.v" \
    "-I$board/cores/hazard3" $sources "$here/board_check.cpp" > "$board/check.log" 2>&1 ||
    { tail -20 "$board/check.log"; exit 1; }

answerOf() { awk -v key="$1" '$1 == key { print $2; exit }' "$build/expected.txt"; }

echo "| rounds | cycles the design counted | answer | undelivered |"
echo "|---:|---:|---|---:|"
(cd "$board/cores" && "$board/check/sim" 20 120) | while read -r rounds cycles answer undelivered; do
    verdict=right
    [ "$answer" = "$(answerOf "minority-501-$rounds")" ] || verdict="WRONG: $answer"
    echo "| $rounds | $cycles | $verdict | $undelivered |"
done
