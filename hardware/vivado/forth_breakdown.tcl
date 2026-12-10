# forth_breakdown.tcl — where a Warp 11 Forth core's LUTs and flip-flops go.
#
#   vivado -mode batch -nojournal -nolog -source forth_breakdown.tcl -tclargs <top> <file.v> [part]
#
# Synthesises <top> out of context and counts the leaf cells of each module
# by the first word of their names. The core is one module, and a cell is
# named after the signal it drives, so the first word is the part of the
# core it belongs to (`send_…`, `mail_…`, `debug_…`). Synthesis shares logic
# between parts, so the split is a guide and the totals are the measurement.
set top [lindex $argv 0]
set src [lindex $argv 1]
set part [expr {[llength $argv] > 2 ? [lindex $argv 2] : "xck26-sfvc784-2LV-c"}]
read_verilog $src
synth_design -top $top -part $part -mode out_of_context
create_clock -name clk -period 3.0 [get_ports clk]
puts "BREAKDOWN top $top"
puts "BREAKDOWN slack_at_3ns [get_property SLACK [get_timing_paths -setup -max_paths 1 -nworst 1]]"
array set count {}
foreach cell [get_cells -hierarchical -filter {IS_PRIMITIVE}] {
    set ref [get_property REF_NAME $cell]
    set kind other
    if {[string match LUT* $ref]} { set kind lut }
    if {[string match FD* $ref]} { set kind flop }
    if {[string match RAMB* $ref]} { set kind block }
    if {[string match RAM*M* $ref] || [string match RAM*X* $ref] || [string match SRL* $ref]} { set kind lutram }
    if {[string match CARRY* $ref]} { set kind carry }
    if {[string match DSP* $ref]} { set kind dsp }
    if {$kind eq "other"} { continue }
    set parent [get_property PARENT $cell]
    set module [expr {$parent eq "" ? $top : [get_property ORIG_REF_NAME $parent]}]
    if {$module eq ""} { set module [get_property REF_NAME $parent] }
    set leaf [lindex [split $cell /] end]
    regexp {^([A-Za-z0-9]+)} $leaf -> word
    set key "$module $word $kind"
    if {![info exists count($key)]} { set count($key) 0 }
    incr count($key)
}
foreach key [lsort [array names count]] { puts "BREAKDOWN cell $key $count($key)" }
report_utilization
