# One core alone, out of context for the KV260's part: synthesised, placed
# and routed at a 3.0 ns target with nothing allowed for what is outside
# it. area.sh runs it for the four builds run.sh simulates.
#
#   vivado -mode batch -source area.tcl -tclargs <top> <report directory> <include directory or -> <generics, comma separated> <clock ports, comma separated> <verilog>...
set top      [lindex $argv 0]
set reports  [lindex $argv 1]
set include  [lindex $argv 2]
set generics [lindex $argv 3]
set clocks   [lindex $argv 4]
set period   3.0

foreach source [lrange $argv 5 end] { read_verilog $source }
set synthesise [list synth_design -top $top -part xck26-sfvc784-2LV-c -mode out_of_context]
if {$include ne "-"} { lappend synthesise -include_dirs $include }
foreach generic [split $generics ","] { lappend synthesise -generic $generic }
eval $synthesise

set clockPorts [get_ports [split $clocks ","]]
create_clock -name clk -period $period $clockPorts
set inputs [get_ports -filter {DIRECTION == IN}]
foreach port $clockPorts { set inputs [lsearch -all -inline -not -exact $inputs $port] }
set_input_delay  0 -clock clk $inputs
set_output_delay 0 -clock clk [all_outputs]

opt_design
place_design
route_design

set slack [get_property SLACK [get_timing_paths -setup -max_paths 1 -nworst 1]]
report_utilization -file $reports/utilization.rpt
puts [format "AREA %s slack %.3f reached %.1f MHz" $top $slack [expr {1000.0 / ($period - $slack)}]]
