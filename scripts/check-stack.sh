#!/bin/sh
# Proves a running container stack answers through the web proxy as the seeded
# demo user, not merely that its processes are alive.
#
# Usage: scripts/check-stack.sh [base-url]   (default http://localhost:8080)
set -u

base="${1:-http://localhost:${WEB_PORT:-8080}}"
# The seeded demo user that Demo:UserId names in the API's appsettings.json.
demo_user="${DEMO_USER_ID:-10000000-0000-4000-8000-000000030001}"

fail() {
  echo "check-stack: FAIL: $1" >&2
  exit 1
}

# Prints the response body, then the status code on its own last line.
fetch() {
  curl -s --max-time 10 -w '\n%{http_code}' "$base$1"
}

status_of() { printf '%s\n' "$1" | tail -n 1; }
body_of() { printf '%s\n' "$1" | sed '$d'; }

response=$(fetch /api/health)
code=$(status_of "$response")
[ "$code" = 200 ] || fail "GET /api/health through the proxy returned $code, expected 200"
echo "check-stack: ok: /api/health through the proxy"

response=$(fetch /api/current-user)
code=$(status_of "$response")
[ "$code" = 200 ] || fail "GET /api/current-user returned $code, expected 200 as the demo user"
body_of "$response" | grep -q "\"userId\":\"$demo_user\"" ||
  fail "GET /api/current-user did not identify the seeded demo user $demo_user"
echo "check-stack: ok: /api/current-user is the seeded demo user"

response=$(fetch /)
code=$(status_of "$response")
[ "$code" = 200 ] || fail "GET / returned $code, expected 200"
body_of "$response" | grep -q '<app-root' || fail "GET / did not serve the application shell"
echo "check-stack: ok: / serves the application shell"

response=$(fetch /robots.txt)
code=$(status_of "$response")
[ "$code" = 200 ] || fail "GET /robots.txt returned $code, expected 200"
body_of "$response" | grep -q '^Sitemap: ' || fail "GET /robots.txt did not name the sitemap"
echo "check-stack: ok: /robots.txt names the sitemap"

response=$(fetch /sitemap.xml)
code=$(status_of "$response")
[ "$code" = 200 ] || fail "GET /sitemap.xml returned $code, expected 200"
body_of "$response" | grep -q '<urlset' || fail "GET /sitemap.xml did not serve the sitemap"
echo "check-stack: ok: /sitemap.xml lists the pages"

response=$(fetch /no-such-file.txt)
code=$(status_of "$response")
[ "$code" = 404 ] || fail "GET /no-such-file.txt returned $code, expected 404 rather than the app"
echo "check-stack: ok: a missing file is a 404"

# The realtime hub through the proxy: the handshake, then the WebSocket upgrade
# that the proxy has to pass on.
response=$(curl -s --max-time 10 -X POST -w '\n%{http_code}' "$base/hubs/incidents/negotiate?negotiateVersion=1")
code=$(status_of "$response")
[ "$code" = 200 ] || fail "POST /hubs/incidents/negotiate returned $code, expected 200"
connection=$(body_of "$response" | sed -n 's/.*"connectionToken":"\([^"]*\)".*/\1/p')
[ -n "$connection" ] || fail "the hub handshake gave no connection token"
# The handshake wants sixteen random bytes from the client; they are made here.
nonce=$(head -c 16 /dev/urandom | base64)
# An upgraded connection stays open, so the request is ended once its status is in.
code=$(curl -s -o /dev/null --max-time 3 -w '%{http_code}' \
  -H 'Connection: Upgrade' -H 'Upgrade: websocket' -H 'Sec-WebSocket-Version: 13' \
  -H "Sec-WebSocket-Key: $nonce" "$base/hubs/incidents?id=$connection")
[ "$code" = 101 ] || fail "the WebSocket upgrade on /hubs/incidents returned $code, expected 101"
echo "check-stack: ok: the realtime hub upgrades to a WebSocket through the proxy"

echo "check-stack: passed against $base"
