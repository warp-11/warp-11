#!/usr/bin/env bash
# The game on so many Hazard3 cores as a build directory for the KV260,
# the cores the port of Hazard3 to the DSL (hdl/Warp11.Hazard3). Where
# board.sh has a module stand for the cores and puts Verilog in its place,
# board_ported.fsx writes the whole design, each core's program in its
# memory, and nothing is done to what it writes. The whole top is then run
# in Verilator through its registers, for 20 rounds and again for 120
# without loading it again, and each answer is held to the F# game's.
#
#   ./board_ported.sh <the directory run.sh built in> <cores> <board directory>
#   then, with Vivado's settings64.sh sourced:  <board directory>/build.sh
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
build=$(cd "${1:?usage: board_ported.sh <the directory run.sh built in> <cores> <board directory>}" && pwd)
cores=${2:?how many cores}
board=${3:?the board directory}
dotnet=${DOTNET:-$HOME/.dotnet/dotnet}

mkdir -p "$board"
board=$(cd "$board" && pwd)
"$dotnet" build "$here/../../../Warp11.Hazard3" -v quiet -nologo > "$board/dotnet.log" 2>&1 || { tail -30 "$board/dotnet.log"; exit 1; }
(cd "$here" && "$dotnet" fsi board_ported.fsx "$cores" "$build/minority-cores-$cores" "$board") > "$board/registers.txt"
top=$(awk '$1 == "top" { print $2 }' "$board/registers.txt")

# The images that are in the design's memories, beside it: board_run.sh
# counts the cores by them.
mkdir -p "$board/cores"
cp "$build/minority-cores-$cores"/image-*.mem "$board/cores/"

awk '$1 == "register" { printf "#define REGISTER_%s %s\n", toupper($2), $3 }' "$board/registers.txt" > "$board/registers.h"
verilator --cc --exe --build -O3 --x-assign fast --x-initial fast -Wno-fatal --prefix Vbench --top-module "$top" \
    -Mdir "$board/check" -CFLAGS "-O3 -I$board" -o sim "$board/$top.v" "$here/board_check.cpp" > "$board/check.log" 2>&1 ||
    { tail -20 "$board/check.log"; exit 1; }

answerOf() { awk -v key="$1" '$1 == key { print $2; exit }' "$build/expected.txt"; }

echo "| rounds | cycles the design counted | answer | undelivered |"
echo "|---:|---:|---|---:|"
"$board/check/sim" 20 120 | while read -r rounds cycles answer undelivered; do
    verdict=right
    [ "$answer" = "$(answerOf "minority-501-$rounds")" ] || verdict="WRONG: $answer"
    echo "| $rounds | $cycles | $verdict | $undelivered |"
done
