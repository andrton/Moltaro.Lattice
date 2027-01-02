#!/usr/bin/env bash
# run.sh <class under CollectionMembers> [NAME=value ...]: one class of the breaker's probes, its whole output kept.
set -uo pipefail
class=$1; shift
for pair in "$@"; do export "$pair"; echo "$pair"; done
cd src
started=$SECONDS
filter=(--filter-class "Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.$class")
[ -n "${ONLY:-}" ] && filter=(--filter-method "Moltaro.Lattice.Engine.Tests.Engine.Indexes.CollectionMembers.$class.$ONLY")
timeout --kill-after=30s 40m dotnet test --project Moltaro.Lattice.Engine.Tests --configuration "${CONFIGURATION:-Release}" --no-build --output detailed \
  "${filter[@]}" 2>&1 | sed 's/\x1b\[[0-9;]*m//g'
code=${PIPESTATUS[0]}
echo "##### $((SECONDS - started)) s exit $code $class $*"
exit $code
