#!/usr/bin/env bash
# Plays the game on a KV260 from the build board.sh made and build.sh
# built, once for each number of rounds named: puts the app and the tool
# that reaches its registers on the board, loads the app, then sets the
# rounds, starts, waits for finished, and prints the cycles the design
# counted and whether the answer is the F# game's. Whatever app the board
# had loaded is unloaded.
#
#   ./board_run.sh <address> <board directory> <rounds>...
#
# Needs the board set up as hardware/board/README.md has it (ssh as
# ubuntu, sudo for xmutil, the uio rule), and the aarch64 musl target for
# cargo.
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
address=${1:?usage: board_run.sh <address> <board directory> <rounds>...}
board=$(cd "${2:?the board directory}" && pwd)
shift 2
dotnet=${DOTNET:-$HOME/.dotnet/dotnet}
runtime=$(cd "$here/../../../../runtime" && pwd)
app=$(basename "$board"/app/*.dtbo .dtbo)
there="warp11-driver/$app"
cores=$(ls "$board"/cores/image-*.mem | wc -l)

(cd "$runtime" && PATH="$HOME/.cargo/bin:$PATH" cargo build --quiet --release --target aarch64-unknown-linux-musl -p warp11-host --bin warp11_regs)
(cd "$here" && "$dotnet" fsi market.fsx "$board/shares" 501 "$cores" "$@") > "$board/expected.txt"

ssh "ubuntu@$address" "mkdir -p /tmp/$app ~/$there"
scp -q "$board"/app/* "ubuntu@$address:/tmp/$app/"
scp -q "$board"/*_layout.rs "$board"/shell.json "$runtime/target/aarch64-unknown-linux-musl/release/warp11_regs" "ubuntu@$address:$there/"
ssh "ubuntu@$address" "sudo install -d -m 755 -o root -g root /lib/firmware/xilinx/$app && sudo install -m 644 -o root -g root /tmp/$app/* /lib/firmware/xilinx/$app/ && (sudo xmutil unloadapp || true) && sudo xmutil loadapp $app"
sleep 2

registers() { ssh "ubuntu@$address" "~/$there/warp11_regs --board ~/$there $*"; }
valueOf() { awk -v name="$1" '$1 == name { print $3 }'; }

echo "| rounds | cycles | cycles a round | answer | undelivered |"
echo "|---:|---:|---:|---|---:|"
for rounds in "$@"; do
    registers --set "rounds=$rounds" --set start=1 > /dev/null
    until [ "$(registers --get finished | valueOf finished)" = 1 ]; do sleep 0.5; done
    read -r low high answer undelivered < <(registers --get cycles --get cycles_high --get answer --get undelivered | awk '{ printf "%s ", $3 } END { print "" }')
    cycles=$((high * 4294967296 + low))
    verdict=right
    [ "$answer" = "$(awk -v key="minority-501-$rounds" '$1 == key { print $2; exit }' "$board/expected.txt")" ] || verdict="WRONG: $answer"
    echo "| $rounds | $cycles | $((cycles / rounds)) | $verdict | $undelivered |"
done
