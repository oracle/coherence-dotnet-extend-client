#!/usr/bin/env bash
# Copyright (c) 2027, Oracle and/or its affiliates.
# Licensed under the Universal Permissive License v 1.0 as shown at
# https://oss.oracle.com/licenses/upl.
exec python3 "$(dirname "$0")/test-grpc-cache.py" "$@"
