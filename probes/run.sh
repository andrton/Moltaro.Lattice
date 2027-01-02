#!/usr/bin/env bash
# run.sh <project> <class below it> [NAME=value ...]: one class of the breaker's probes, its whole output kept.
set -uo pipefail
project=$1; class=$2; shift 2
for pair in "$@"; do export "$pair"; echo "$pair"; done
cd src
started=$SECONDS
filter=(--filter-class "$project.$class"); [ -n "${ONLY:-}" ] && filter=(--filter-method "$project.$class.$ONLY")
timeout --kill-after=30s 40m dotnet test --project "$project" --configuration Release --no-build --output detailed "${filter[@]}" 2>&1 | sed 's/\x1b\[[0-9;]*m//g'
code=${PIPESTATUS[0]}
echo "##### $((SECONDS - started)) s exit $code $class $*"
exit $code
