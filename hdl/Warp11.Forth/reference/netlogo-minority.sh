#!/bin/bash
# NetLogo's own Minority Game, headless, timed: for each population 2,000
# ticks to warm up and then 10,000 ticks whose seconds `timer` reports,
# three times over. What `docs/forth-architecture/abm.html` sets beside
# the same game on Forth cores.
#
#   netlogo-minority.sh "<NetLogo directory>" <table.csv>
#
# Runs `java` from the path with the options NetLogo's headless script
# gives it.
set -euo pipefail
netlogo=$1
table=$2
here=$(cd "$(dirname "$0")" && pwd)

java -XX:MaxRAMPercentage=50 -Dfile.encoding=UTF-8 \
    -Dnetlogo.extensions.dir="$netlogo/extensions" -Dnetlogo.models.dir="$netlogo/models" \
    --add-exports=java.base/java.lang=ALL-UNNAMED --add-exports=java.desktop/sun.awt=ALL-UNNAMED \
    --add-exports=java.desktop/sun.java2d=ALL-UNNAMED \
    -classpath "$netlogo/lib/app/netlogo-7.0.3.jar" org.nlogo.headless.Main \
    --model "$netlogo/models/Sample Models/Social Science/Minority Game.nlogox" \
    --setup-file "$here/netlogo-minority.xml" --experiment bench --table "$table" --threads 1
