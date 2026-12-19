#!/usr/bin/env bash
# Puts a built app on a KV260 where the session looks for it: the app
# where the board's FPGA manager loads it from, and the build's seam where
# the forwarder reads it.
#   install-board-app.sh <address> <build directory> <seam>
# The app's name is the build's own (the .dtbo in its app directory); the
# seam is the name the session asks the forwarder for, the app's without
# its -axi: forth-minority-cores-group, forth-ants.
set -euo pipefail
address=$1
build=$2
seam=$3
app=$(basename "$build"/app/*.dtbo .dtbo)
ssh "ubuntu@$address" "mkdir -p /tmp/$app ~/warp11-driver/$seam"
scp "$build"/app/* "ubuntu@$address:/tmp/$app/"
scp "$build"/*_layout.rs "$build"/shell.json "ubuntu@$address:warp11-driver/$seam/"
ssh "ubuntu@$address" "sudo install -d -m 755 -o root -g root /lib/firmware/xilinx/$app && sudo install -m 644 -o root -g root /tmp/$app/* /lib/firmware/xilinx/$app/"
echo "installed $app, its seam in ~/warp11-driver/$seam"
