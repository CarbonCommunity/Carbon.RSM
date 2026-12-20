#!/usr/bin/env bash
# Builds tests/UploaderHarness with Mono's compiler and runs it under Mono, the runtime a Rust
# server uses, against a throwaway InfluxDB 1.x with authentication on. Needs Docker only.
# Works from Linux and from Git Bash on Windows. Prints ALL PASS and exits 0 when every check passes.
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"
root="$(cd "$here/../.." && (pwd -W 2>/dev/null || pwd))"
mono_image="${MONO_IMAGE:-mono:6.12}"
influx_image="${INFLUX_IMAGE:-influxdb:1.13.2-alpine}"
name="rsm-harness-$$"

cleanup() {
  docker rm -f "$name-influx" >/dev/null 2>&1 || true
  docker network rm "$name" >/dev/null 2>&1 || true
}
trap cleanup EXIT

docker network create "$name" >/dev/null
docker run -d --name "$name-influx" --network "$name" \
  -e INFLUXDB_HTTP_AUTH_ENABLED=true \
  -e INFLUXDB_ADMIN_USER=admin -e INFLUXDB_ADMIN_PASSWORD=harnessadmin1 \
  -e INFLUXDB_DB=harness -e INFLUXDB_USER=writer -e INFLUXDB_USER_PASSWORD=harnesswriter1 \
  "$influx_image" >/dev/null

MSYS_NO_PATHCONV=1 docker run --rm --network "$name" -v "$root:/src:ro" "$mono_image" bash -c '
  set -e
  cd /tmp
  mono --version | head -1
  csc -nologo -warnaserror -out:harness.exe \
    /src/src/RustServerMetrics/InfluxWriter.cs \
    /src/src/RustServerMetrics/UploadQueue.cs \
    /src/tests/UploaderHarness/Harness.cs
  mono harness.exe "http://'"$name"'-influx:8086"
'
