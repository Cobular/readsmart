#!/usr/bin/env bash
# Checks a built image the way the cluster runs it: read-only, no privileges.
# Usage: scripts/smoke.sh <image>
set -euo pipefail

image="${1:?usage: smoke.sh <image>}"
name="readsmart-smoke-$$"
port=18080
trap 'docker rm -f "$name" >/dev/null 2>&1 || true' EXIT

# Made-up settings. Nothing here has to resolve: a caller with no token is refused before
# the app needs authentik's keys.
docker run -d --name "$name" --read-only --cap-drop ALL --security-opt no-new-privileges \
  --tmpfs /tmp --tmpfs /data:uid=1654,gid=1654 -p "127.0.0.1:$port:8080" \
  -e Readsmart__PublicUrl=https://readsmart.example.test \
  -e Readsmart__TokenKey="$(head -c 32 /dev/urandom | base64)" \
  -e Readsmart__Auth__Issuer=https://auth.example.test/ \
  -e Readsmart__Auth__MetadataAddress=https://auth.example.test/.well-known/openid-configuration \
  -e Readsmart__Auth__AllowedGroups__0=readers \
  -e Readsmart__Web__Authority=https://auth.example.test/ \
  -e Readsmart__Web__ClientId=web -e Readsmart__Web__ClientSecret=made-up \
  -e EMBED_THREADS=1 "$image" >/dev/null

fail() { echo "FAIL: $1" >&2; docker logs "$name" >&2; exit 1; }

for _ in $(seq 60); do
  curl -sf "localhost:$port/healthz" >/dev/null && break
  sleep 0.5
done
curl -sf "localhost:$port/healthz" >/dev/null || fail "never became healthy"

headers=$(curl -s -o /dev/null -D - -X POST "localhost:$port/mcp" -H 'Content-Type: application/json' -d '{}')
grep -q '^HTTP/1.1 401' <<<"$headers" || fail "/mcp without a token should be 401"
grep -qi 'scope="readsmart offline_access"' <<<"$headers" || fail "the 401 should name the scopes"
metadata=$(curl -sf "localhost:$port/.well-known/oauth-protected-resource/mcp")
grep -q '"https://readsmart.example.test/mcp"' <<<"$metadata" || fail "resource metadata"
curl -sf "localhost:$port/app.css" >/dev/null || fail "static files are missing"

# ONNX Runtime and the model are native code and data, which only a run can prove.
logs=$(docker logs "$name" 2>&1)
grep -q 'Embedding with bge-small-en-v1.5' <<<"$logs" || fail "the embedding model didn't load"

# With telemetry on, ONNX Runtime complains here that it can't save a device ID to the
# read-only disk.
if grep -qi 'telemetry' <<<"$logs"; then fail "ONNX Runtime's telemetry is on"; fi

# The logs must not hold what people search for, or a webhook's address.
curl -s -o /dev/null "localhost:$port/?q=private-words"
curl -s -o /dev/null -X POST "localhost:$port/webhooks/$(printf 'k%.0s' {1..48})" -d '{}'
logs=$(docker logs "$name" 2>&1)
if grep -qE 'private-words|kkkkkkkk' <<<"$logs"; then fail "a request's address was logged"; fi

# A missing setting has to stop the pod, not surface on the first request.
docker rm -f "$name" >/dev/null
docker run -d --name "$name" --read-only --tmpfs /tmp "$image" >/dev/null
state() { docker inspect -f '{{.State.Status}} {{.State.ExitCode}}' "$name"; }
for _ in $(seq 40); do
  [[ "$(state)" == exited* ]] && break
  sleep 0.5
done
[[ "$(state)" == "exited 1" ]] || fail "should exit when it has no settings"
echo "smoke test passed"
