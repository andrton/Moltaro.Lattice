#!/usr/bin/env bash
# product.sh <fault>: the tests of the product, without the probes, with one fault in the engine. Fault 0 is none.
set -uo pipefail
export LATTICE_FAULT=$1
cd src; : > ../seen.txt
for project in Moltaro.Lattice.Tests Moltaro.Lattice.Engine.Tests; do
  timeout --kill-after=30s 20m dotnet test --project $project --configuration Release --no-build --filter-namespace "*.Indexes*" --filter-not-namespace "*.Probes*" > out.txt 2>&1
  code=$?; sed -i 's/\x1b\[[0-9;]*m//g' out.txt
  grep -E '^ *(total|failed|succeeded|skipped): ' out.txt | tr -s ' \n' ' '; echo " exit $code $project"
  grep -E '^ *failed [A-Z]' out.txt | sed -E 's/^ *//; s/ \([0-9a-z ]*ms\)$//' | sort -u >> ../seen.txt
done
cut -c1-260 ../seen.txt | head -60
n=$(wc -l < ../seen.txt)
if [ "$1" = 0 ]; then echo "##### fault 0: $n tests failed"; [ "$n" = 0 ]; else echo "##### fault $1: noticed by $n tests"; [ "$n" -gt 0 ]; fi
