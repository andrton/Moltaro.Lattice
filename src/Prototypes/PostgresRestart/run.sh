#!/usr/bin/env bash
set +x
set -euo pipefail

if (( $# < 2 || $# > 3 )); then
    echo "Usage: $0 <count> <batchSize> [concurrency for batchSize 1]" >&2
    exit 2
fi

dll="$(cd "$(dirname "$0")" && pwd)/bin/Release/net10.0/PostgresRestart.dll"
[[ -f "$dll" ]] || { echo "Build PostgresRestart in Release first." >&2; exit 1; }
work=$(mktemp -d /tmp/lattice-restart.XXXXXXXX)
cleanup() {
    local pid
    for pid in $(jobs -pr); do
        kill -TERM "$pid" 2>/dev/null || true
    done
    wait || true
    if [[ -s "$work/container.id" ]]; then
        timeout -k 5s 45s docker rm -fv "$(<"$work/container.id")" >/dev/null
    fi
    rm -rf -- "$work"
}
trap cleanup EXIT
trap 'exit 130' INT TERM
cd "$work"

unset LATTICE_SAMPLE_POSTGRES POSTGRES_PASSWORD password connection
password=$(python3 -c 'import secrets; print(secrets.token_hex(24))')
POSTGRES_PASSWORD="$password" timeout -k 5s 5m docker run -d --cidfile "$work/container.id" \
    -p 127.0.0.1::5432 -e POSTGRES_PASSWORD postgres:18 >/dev/null
container=$(<container.id)

connect() {
    local endpoint
    # The temporary server used to initialize the catalog listens only on a Unix socket.
    timeout -k 5s 90s docker exec "$container" bash -c \
        'until pg_isready -q -h 127.0.0.1 -U postgres; do sleep 0.2; done'
    endpoint=$(timeout -k 5s 10s docker port "$container" 5432/tcp)
    connection="Host=127.0.0.1;Port=${endpoint##*:};Username=postgres;Password=$password;Database=postgres"
}

connect
port=$(python3 -c 'import socket
with socket.socket() as sock:
    sock.bind(("127.0.0.1", 0))
    print(sock.getsockname()[1])')
args=(lattice_restart "$port" "$@")
node=(timeout -k 10s 30m dotnet "$dll")

LATTICE_SAMPLE_POSTGRES="$connection" "${node[@]}" seed "${args[@]}" &
wait "$!"
echo "Restarting PostgreSQL after seed exit"
timeout -k 5s 60s docker restart -t 25 "$container" >/dev/null
connect

LATTICE_SAMPLE_POSTGRES="$connection" "${node[@]}" master "${args[@]}" &
master=$!
deadline=$((SECONDS + 330))
until [[ -f master.ready ]]; do
    if ! kill -0 "$master" 2>/dev/null || (( SECONDS >= deadline )); then
        echo "Master failed to reach Ready" >&2
        exit 1
    fi
    sleep 0.05
done

"${node[@]}" child1 "${args[@]}" &
child1=$!
"${node[@]}" child2 "${args[@]}" &
child2=$!
wait "$child1"
wait "$child2"
wait "$master"

LATTICE_SAMPLE_POSTGRES="$connection" "${node[@]}" verify "${args[@]}" &
wait "$!"
