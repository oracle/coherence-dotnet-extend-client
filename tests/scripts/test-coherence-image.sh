#!/usr/bin/env bash
# Copyright (c) 2026, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
set -euo pipefail

image=${1:?Coherence CE image reference required}
export DOCKER_CONFIG
DOCKER_CONFIG=$(mktemp -d)
container=

cleanup() {
    if [[ -n "$container" ]]; then
        if [[ $1 != 0 ]]; then
            docker logs --tail 100 "$container" >&2 || true
        fi
        docker rm -f "$container" >/dev/null || true
    fi
    rm -rf "$DOCKER_CONFIG"
}
trap 'cleanup "$?"' EXIT

if ! docker pull "$image"; then
    printf 'Could not pull Coherence CE image anonymously: %s\n' "$image" >&2
    exit 1
fi

# The 14.1.1 image's server-cache-config.xml fixes the proxy serializer to Java.
# Its bundled default cache configuration lets the proxy use POF.
cache_config=()
if [[ "$image" == *:14.1.1-0-* ]]; then
    cache_config=(-e COHERENCE_CACHECONFIG=coherence-cache-config.xml)
fi

container=$(docker run --pull never --detach --network host \
    "${cache_config[@]}" \
    -e COHERENCE_CLUSTER=coherence-dotnet-smoke \
    -e COHERENCE_LOCALHOST=127.0.0.1 \
    -e COHERENCE_WKA=127.0.0.1 \
    -e COHERENCE_MANAGEMENT=all \
    -e COHERENCE_SERIALIZER=pof "$image")

for ((attempt = 0; attempt < 90; attempt++)); do
    if [[ "$(docker inspect -f '{{.State.Running}}' "$container")" != true ]]; then
        break
    fi
    # Hardened releases can challenge unauthenticated management requests.
    if status=$(curl --silent --max-time 2 --output /dev/null --write-out '%{http_code}' \
        http://127.0.0.1:30000/management/coherence/cluster) &&
        [[ "$status" == 200 || "$status" == 401 ]] &&
        (: </dev/tcp/127.0.0.1/20000) 2>/dev/null; then
        for framework in net10.0 net11.0; do
            printf 'Testing classic and typed Extend on %s against %s\n' "$framework" "$image"
            timeout 30s dotnet run --project tests/Coherence.ExtendSmoke --configuration Release \
                --framework "$framework" --no-build
        done
        exit 0
    fi
    sleep 1
done

printf 'Coherence CE Extend proxy did not become ready: %s\n' "$image" >&2
exit 1
