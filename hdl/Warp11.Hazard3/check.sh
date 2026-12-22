#!/usr/bin/env bash
# The port held to upstream's Hazard3. Upstream is fetched into the build
# directory at the commit the port was made from. Each ported module is then
# held to upstream's at each setting Checks.fs lists. One with no state is
# proven equal by yosys, for every input. One with state is proven by
# induction (two copies whose registers are equal stay equal, whatever the
# inputs, with reset released), and is run beside upstream's in Verilator on
# the same shaped random inputs, reset now and then, every output compared
# on every cycle. The configurations are held to upstream's own
# configuration files first, parameter by parameter.
#
#   ./check.sh <build directory> [only checks whose name has this in it]
#
# Needs yosys, Verilator, git, python3 and the .NET SDK (DOTNET names it if it is not
# ~/.dotnet/dotnet).
set -euo pipefail

here=$(cd "$(dirname "$0")" && pwd)
build=${1:?usage: check.sh <build directory> [only checks whose name has this in it]}
only=${2:-}
dotnet=${DOTNET:-$HOME/.dotnet/dotnet}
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
upstream="$build/hazard3/hdl"

"$dotnet" build "$here" -v quiet -nologo > "$build/build.log" 2>&1 || { tail -30 "$build/build.log"; exit 1; }
run() { "$dotnet" run --no-build --project "$here" -- "$@"; }

run configurations > "$build/configurations.txt"
python3 -I - "$build/configurations.txt" "$build/hazard3/test/sim/tb_common/hdl" << 'PY'
import re, sys
ours = {}
for line in open(sys.argv[1]):
    label, parameter, value = line.split(None, 2)
    ours.setdefault(label, {})[parameter] = value.strip()
def number(text):
    sized = re.fullmatch(r"\d+'h([0-9a-fA-F]+)", text)
    return int(sized.group(1), 16) if sized else int(text)
wrong = 0
for label in ["default", "late_mul", "default_rve", "pmpfull", "min", "min_debug"]:
    held = 0
    for line in open("%s/config_%s.vh" % (sys.argv[2], label)):
        found = re.match(r"localparam (\w+)\s*=\s*([^;{]+);", line)
        if not found:
            continue
        parameter, theirs = found.group(1), found.group(2).strip()
        if number(ours[label][parameter]) != number(theirs):
            print("configuration %s: %s is %s here and %s upstream" % (label, parameter, ours[label][parameter], theirs))
            wrong += 1
        held += 1
    print("configuration %s: %d parameters as upstream has them" % (label, held))
sys.exit(1 if wrong else 0)
PY

rm -rf "$build/checks"
mkdir -p "$build/checks"
run checks "$build/checks" "$upstream"

# One check, in its own directory: its result and how long it took are left
# there as files, since the checks run side by side.
one() {
    local name=$1 how=$2 dir="$build/checks/$1" began result
    began=$(date +%s.%N)
    case $how in
        ports)
            # Verilator's lint of upstream's module given the port's ports:
            # anything it says about the wrapper is a port missing, unknown
            # or of another width. A port with no state has no clock or
            # reset to give, and that much is allowed it.
            verilator --lint-only -Wall -Wno-fatal -I"$upstream" -y "$upstream" -y "$upstream/arith" \
                --top-module gold "$dir/gold.v" > "$dir/ports.log" 2>&1 || true
            said=$(grep -E '^%(Warning|Error)[^:]*: [^ ]*gold\.v:' "$dir/ports.log" | grep -vE "PINMISSING.*'(clk|rst_n)'" || true)
            if [ -n "$said" ]; then
                result="DIFFER: $dir/ports.log"
            elif grep -qE "PINMISSING.*'(clk|rst_n)'" "$dir/ports.log"; then
                result="upstream's, less clk and rst_n"
            else
                result="upstream's"
            fi
            ;;
        proof | induction)
            # A proof that has not finished in half an hour is not going to:
            # it wants signals paired on the way (Checks.fs, `renamed`).
            result=equal
            status=0
            (cd "$dir" && timeout 1800 yosys -q -l equiv.log equiv.ys > /dev/null 2>&1) || status=$?
            if [ "$status" -eq 124 ]; then
                result="NOT FINISHED in half an hour: $dir/equiv.log"
            elif ! grep -qs 'Equivalence successfully proven' "$dir/equiv.log"; then
                result="NOT PROVEN: $dir/equiv.log"
            fi
            ;;
        lock-step*)
            (cd "$dir" && verilator --binary -Wno-fatal --x-assign 0 --x-initial 0 \
                -I"$upstream" -y "$upstream" -y "$upstream/arith" --top-module lockstep --Mdir obj -o lockstep \
                lockstep.v ported.v > build.log 2>&1 && obj/lockstep > run.log 2>&1) || true
            if grep -qs '^LOCKSTEP PASS' "$dir/run.log"; then
                result="no difference in $(sed -n 's/^LOCKSTEP PASS \([0-9]*\) cycles/\1/p' "$dir/run.log") cycles"
            elif [ -s "$dir/run.log" ]; then
                result="DIFFERS: $dir/run.log"
            else
                result="DID NOT BUILD: $dir/build.log"
            fi
            ;;
    esac
    echo "$result" > "$dir/result.${how%%,*}"
    awk -v began="$began" -v ended="$(date +%s.%N)" 'BEGIN { printf "%.1f\n", ended - began }' > "$dir/seconds.${how%%,*}"
}
export -f one
export build upstream

awk -F'\t' -v only="$only" 'index($1, only) { print $1 "\t" $4 }' "$build/checks/checks.txt" |
    xargs -P "$(nproc)" -d '\n' -n 1 bash -c 'one "${0%%$'"'"'\t'"'"'*}" "${0#*$'"'"'\t'"'"'}"'

echo
echo "| module | setting | how | result | seconds |"
echo "|---|---|---|---|---:|"
failed=0
while IFS=$'\t' read -r name module label how; do
    case $name in *"$only"*) ;; *) continue ;; esac
    result=$(cat "$build/checks/$name/result.${how%%,*}" 2> /dev/null || echo "DID NOT RUN")
    case $result in equal | "no difference"* | "upstream's"*) ;; *) failed=$((failed + 1)) ;; esac
    echo "| $module | $label | $how | $result | $(cat "$build/checks/$name/seconds.${how%%,*}" 2> /dev/null || echo -) |"
done < "$build/checks/checks.txt"

[ "$failed" -eq 0 ] || { echo; echo "$failed failed"; exit 1; }
