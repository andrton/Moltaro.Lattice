#!/usr/bin/env bash
# reloads.sh <rounds>: the new classes, and the forced probes where they are, beside busy loops when there is more than one round
set -uo pipefail
cd "$(dirname "$0")/src"; mkdir -p out
dll=Moltaro.Lattice.Engine.Tests/bin/Release/net10.0/Moltaro.Lattice.Engine.Tests.dll
ns=Moltaro.Lattice.Engine.Tests.Engine; cut=$((SECONDS + 440)); busy=()
if [ $1 -gt 1 ]; then for _ in $(seq $((2 * $(nproc)))); do while [ $SECONDS -lt $cut ]; do :; done & busy+=($!); done; fi
loop() { for round in $(seq $2); do [ $SECONDS -lt $((cut - 20)) ] || break; timeout --kill-after=5s $((cut + 40 - SECONDS))s dotnet $dll -class "$ns.$1" > out/${1##*.}-$round.log 2>&1; echo "EXIT $?" >> out/${1##*.}-$round.log; done; }
names="Positions.PositionClockWakeTests Replication.Reloading.PositionWaitsOverAReloadTests Persistence.Failures.NotConfirming.RotationBesideTheSenderTests Positions.WakeWithoutAChangeProbe Persistence.Failures.NotConfirming.RotationBesideTheSenderProbe"
loops=(); for n in $names; do loop $n $1 & loops+=($!); done; wait "${loops[@]}"; [ ${#busy[@]} -gt 0 ] && kill "${busy[@]}" 2>/dev/null
for n in $names; do cat out/${n##*.}-*.log | grep -o "Total: [0-9]*\(, Errors: [0-9]*, Failed: [0-9]*, Skipped: [0-9]*\)\?" | tr -d ',' | awk -v n=${n##*.} '{t+=$2;e+=$4;f+=$6;s+=$8; if($6+$4>0)r++} END{print "SUM",n,"rounds",NR,"red",r+0,"tests",t+0,"errors",e+0,"failed",f+0,"skipped",s+0}'; done
echo "processors $(nproc), exits: $(grep -h '^EXIT' out/*.log | sort | uniq -c | tr '\n' ' ')"
grep -h -A2 "\[FAIL\]" out/*.log | cut -c1-420 | head -60
exit 0
