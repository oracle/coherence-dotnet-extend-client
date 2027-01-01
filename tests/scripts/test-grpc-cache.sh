#!/usr/bin/env bash
# Copyright (c) 2027, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
set -euo pipefail
cd "$(dirname "$0")/../.."

work=$(mktemp -d)
server=
stop_server() {
    if [[ -n "$server" ]]; then
        kill "$server" 2>/dev/null || true
        wait "$server" 2>/dev/null || true
        server=
    fi
}
cleanup() {
    if [[ $? -ne 0 && -f "$work/server.log" ]]; then tail -80 "$work/server.log"; fi
    stop_server
    rm -rf "$work"
}
trap cleanup EXIT

# The shared resolver ends with the active YY.MM release and mainline.
versions=$(python3 tests/scripts/coherence-releases.py | python3 -c \
    'import sys,json; print(*(r["version"] for r in json.load(sys.stdin)[-2:]))')
for version in $versions; do
    echo "Testing CacheService on Coherence CE $version"
    mvn -B -ntp -U -s tests/test-server/.mvn/settings.xml -f tests/GrpcFixture/pom.xml \
        "-Dcoherence.version=$version" org.apache.maven.plugins:maven-dependency-plugin:3.9.0:build-classpath \
        "-Dmdep.outputFile=$work/$version.txt"
    classpath=$(cat "$work/$version.txt")
    out="$work/$version"
    mkdir -p "$out/v1" "$out/v2"
    for model in v1 v2; do
        javac -proc:none -cp "$classpath" -d "$out/$model" tests/PortableTypes/"$model"/*.java
        java -cp "$classpath" com.tangosol.io.pof.generator.PortableTypeGenerator "$out/$model"
    done
    java -cp "$classpath:$out/v1" tools/portable-type/GeneratePortableTypes.java "$out/Models.g.cs" Model sample.Parcel
    javac -proc:none -cp "$classpath:$out/v2" -d "$out/v2" tests/PortableTypes/Interop.java
    java -cp "$classpath:$out/v2" sample.Interop write "$out/java.pof"
    dotnet build tests/GrpcInterop -c Release -m:1 "-p:GeneratedModels=$out"

    java -Xmx512m -Djava.net.preferIPv4Stack=true -Dcoherence.localhost=127.0.0.1 -Dcoherence.wka=127.0.0.1 \
        -Dcoherence.cluster=DotNetGrpcFixture -Dcoherence.clusterport=18844 -Dcoherence.serializer=pof \
        -Dcoherence.grpc.enabled=true -Dcoherence.grpc.server.address=127.0.0.1 -Dcoherence.grpc.server.port=18846 \
        -Dcoherence.cacheconfig=grpc-cache-config.xml -Dcoherence.pof.config=grpc-pof-config.xml \
        -cp "tests/GrpcFixture:$out/v2:$classpath" com.tangosol.net.DefaultCacheServer \
        > "$work/server.log" 2>&1 &
    server=$!
    for ((attempt=0; attempt<90; ++attempt)); do
        kill -0 "$server"
        if grep -q 'GrpcAcceptor now listening.*18846' "$work/server.log"; then break; fi
        sleep 1
    done
    grep -q 'GrpcAcceptor now listening.*18846' "$work/server.log"
    for tfm in net10.0 net11.0; do
        dotnet "tests/GrpcInterop/bin/Release/$tfm/GrpcInterop.dll" "$out/java.pof" "$out/$tfm.pof"
        java -cp "$classpath:$out/v2" sample.Interop verify "$out/$tfm.pof"
    done
    stop_server
done
