#!/usr/bin/env bash
# reloads.sh <part>: the two methods that failed, again and again beside the rest of the engine tests
set -uo pipefail
cd "$(dirname "$0")/src"; mkdir -p out
dll=Moltaro.Lattice.Engine.Tests/bin/Release/net10.0/Moltaro.Lattice.Engine.Tests.dll
ns=Moltaro.Lattice.Engine.Tests.Engine
start=$SECONDS; last=$((start + 385)); cut=$((start + 480))
timeout --kill-after=5s 440s dotnet $dll > out/whole.log 2>&1 &
loop() { # <name> <method> : whole processes, none begun after the last moment, each with the time a stuck wait needs to fail
  local round=0
  while [ $SECONDS -lt $last ]; do
    round=$((round + 1)); export LATTICE_BREAKER_SEED=$(($3 * 100000 + $4 * 10000 + round * 20))
    timeout --kill-after=5s $((cut - SECONDS))s dotnet $dll -method "$ns.$2" > out/$1-$round.log 2>&1; echo "EXIT $?" >> out/$1-$round.log
  done
}
export LATTICE_BREAKER_RUNS=20 LATTICE_TOLD_ROUNDS=100
reads=Replication.Reloading.Breaker.ReloadsUnderWritesProbes.Reads_go_forward_and_every_write_runs_as_its_caller_was_told_while_every_loss_is_a_load
told=Persistence.Failures.NotConfirming.SettledFirstTests.The_first_new_write_of_a_child_is_taken_once_the_standby_is_back_although_it_was_away_longer_than_ids_last
loop reads-1 $reads $1 1 & loop reads-2 $reads $1 2 & loop told $told $1 3 &
wait
sum() { cat out/$1-*.log | grep -o "Total: [0-9]*, Errors: [0-9]*, Failed: [0-9]*" | tr -d ',' | awk -v n=$1 '{t+=$2;e+=$4;f+=$6} END{print "SUM",n,"processes",NR,"total",t+0,"errors",e+0,"failed",f+0}'; }
sum reads; sum told
echo "NOT ENDED $(grep -L 'Total:' out/reads-*.log out/told-*.log | wc -l), exits: $(grep -h '^EXIT' out/*.log | sort | uniq -c | tr '\n' ' ')"
echo "WHOLE ended: $(grep -c 'Total:' out/whole.log)"
grep -A3 "\[FAIL\]" out/*.log | cut -c1-500 | head -60
exit 0
