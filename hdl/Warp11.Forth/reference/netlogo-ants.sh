#!/bin/bash
# NetLogo's own Ants, headless. `bench`: 2,000 ticks to warm up, the model
# set up again, and 1,000 ticks whose seconds `timer` reports, three times
# over. `piles`: forty runs to the last piece of food, with what is left in
# each pile every tick, for the ants in F# to be set beside.
#
#   netlogo-ants.sh "<NetLogo directory>" <table.csv> bench|piles
#
# Runs `java` from the path with the options NetLogo's headless script
# gives it.
set -euo pipefail
netlogo=$1
table=$2
experiment=$3
here=$(cd "$(dirname "$0")" && pwd)

java -XX:MaxRAMPercentage=50 -Dfile.encoding=UTF-8 \
    -Dnetlogo.extensions.dir="$netlogo/extensions" -Dnetlogo.models.dir="$netlogo/models" \
    --add-exports=java.base/java.lang=ALL-UNNAMED --add-exports=java.desktop/sun.awt=ALL-UNNAMED \
    --add-exports=java.desktop/sun.java2d=ALL-UNNAMED \
    -classpath "$netlogo/lib/app/netlogo-7.0.3.jar" org.nlogo.headless.Main \
    --model "$netlogo/models/Sample Models/Biology/Ants.nlogox" \
    --setup-file "$here/netlogo-ants.xml" --experiment "$experiment" --table "$table" --threads 1
