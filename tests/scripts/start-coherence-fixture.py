# Copyright (c) 2026, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
"""Start the two Extend test servers on a GitHub-hosted runner."""

import os
from pathlib import Path
import socket
import subprocess
import time

FIXTURE = Path(__file__).resolve().parents[1] / "test-server"
SECOND_PROXY_PORTS = {
    "port": 12345,
    "port1": 3001,
    "port5": 3002,
    "port4": 3003,
    "port2": 3004,
    "port11": 3005,
    "port12": 3006,
    "port7": 3007,
    "port9": 3008,
    "port8": 3009,
}


def wait_for_proxy(process, port, log):
    deadline = time.monotonic() + 90
    while process.poll() is None and time.monotonic() < deadline:
        try:
            with socket.create_connection(("127.0.0.1", port), timeout=1):
                return
        except OSError:
            time.sleep(1)
    raise RuntimeError(f"Coherence proxy on port {port} did not start. See {log}.")


def main():
    dependencies = (FIXTURE / "target/fixture-classpath.txt").read_text(encoding="utf-8").strip()
    classpath = os.pathsep.join(("target/classes", dependencies))
    java = [
        "java",
        "-Djava.net.preferIPv4Stack=true",
        "-Dcoherence.localhost=127.0.0.1",
        "-Dcoherence.wka=127.0.0.1",
        "-Dcoherence.cluster=DotNetTest",
        "-cp",
        classpath,
    ]
    second_proxy = [
        f"-Dtangosol.coherence.proxy.{name}={port}" for name, port in SECOND_PROXY_PORTS.items()
    ]
    servers = (
        ("DefaultCacheServer.log", [], (9099, 9800)),
        ("DefaultCacheServer2.log", ["-Dcoherence.management=all", *second_proxy], (12345, 3009)),
    )
    children = []
    try:
        for log, options, ready_ports in servers:
            with (FIXTURE / log).open("wb") as output:
                process = subprocess.Popen(
                    [*java, *options, "com.tangosol.net.DefaultCacheServer"],
                    cwd=FIXTURE,
                    stdin=subprocess.DEVNULL,
                    stdout=output,
                    stderr=subprocess.STDOUT,
                )
            children.append(process)
            for port in ready_ports:
                wait_for_proxy(process, port, log)
                print(f"Coherence proxy on port {port} is ready.", flush=True)
    except BaseException:
        for process in children:
            if process.poll() is None:
                process.terminate()
            process.wait()
        raise


if __name__ == "__main__":
    main()
