#!/usr/bin/env bash
# Copyright (c) 2027, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
set -euo pipefail
cd "$(dirname "$0")/../.."

cpjar=$(cat tests/test-server/target/fixture-classpath.txt)
out=$(mktemp -d)
trap 'rm -rf "$out"' EXIT
for v in v1 v2; do
    mkdir -p "$out/$v"
    javac -proc:none -cp "$cpjar" -d "$out/$v" tests/PortableTypes/$v/*.java
    if [[ $v == v1 ]]; then
        if java -cp "$cpjar:$out/$v" tools/portable-type/GeneratePortableTypes.java \
            "$out/invalid.cs" Model.Invalid sample.Parcel 2>"$out/rejected.log"; then
            echo 'Unexpectedly accepted an uninstrumented class' >&2
            exit 1
        fi
        grep -q 'Expected an instrumented @PortableType' "$out/rejected.log"
    fi
    java -cp "$cpjar" com.tangosol.io.pof.generator.PortableTypeGenerator "$out/$v"
    java -cp "$cpjar:$out/$v" tools/portable-type/GeneratePortableTypes.java "$out/$v.g.cs" Model.$v sample.Parcel
done
javac -proc:none -cp "$cpjar:$out/v2" -d "$out/v2" tests/PortableTypes/Interop.java
java -cp "$cpjar:$out/v2" sample.Interop write "$out/java.pof"
dotnet build tests/PortableTypes -c Release -m:1 -p:GeneratedModels="$out"
for tfm in net10.0 net11.0; do
    dotnet "tests/PortableTypes/bin/Release/$tfm/PortableTypes.dll" "$out/java.pof" "$out/$tfm.pof" \
        tests/Coherence.Tests/Resources/s4hc-typed-scoped.xml
    java -cp "$cpjar:$out/v2" sample.Interop verify "$out/$tfm.pof"
done
