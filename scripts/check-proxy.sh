#!/bin/sh
# Proves the web image's proxy forwards only /api/ and /hubs/ to the API, however
# a path is written. The API has routes the public proxy must never reach, the
# MCP endpoint among them, and a proxy that picks a location from one form of a
# path and forwards another can be walked past its own rules.
#
# The proxy runs with its real configuration in front of a stand-in for the API
# that answers with the path it was sent. Nothing is published beyond loopback.
#
# Usage: scripts/check-proxy.sh
#   CONTAINER_CLI  docker (default) or podman
#   WEB_IMAGE      a built web image to check; without it the repository's
#                  nginx.conf is put into the image the web image is built from
set -u

cli="${CONTAINER_CLI:-docker}"
root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
tag="opsboard-proxy-check-$$"
net="$tag"
stub="$tag-api"
web="$tag-web"

cleanup() {
  "$cli" rm -f "$stub" "$web" >/dev/null 2>&1
  "$cli" network rm "$net" >/dev/null 2>&1
  [ -n "${work:-}" ] && rm -rf "$work"
}
trap cleanup EXIT
# A signal ends the check; it must not carry on against containers that are gone.
trap 'exit 130' INT TERM

fail() {
  echo "check-proxy: FAIL: $1" >&2
  exit 1
}

work=$(mktemp -d) || fail "could not make a working folder"
cat > "$work/stub.conf" <<'CONF'
server {
    listen 8080;
    location / {
        default_type text/plain;
        return 200 "FORWARDED $request_uri\n";
    }
}
CONF

"$cli" network create "$net" >/dev/null || fail "could not create a network"

# Files are copied in, not mounted, so the check needs no access to the host's
# files and behaves the same with or without SELinux.
"$cli" create --name "$stub" --network "$net" --network-alias api nginx:alpine >/dev/null ||
  fail "could not create the stand-in API"
"$cli" cp "$work/stub.conf" "$stub:/etc/nginx/conf.d/default.conf" || fail "could not configure the stand-in API"
"$cli" start "$stub" >/dev/null || fail "could not start the stand-in API"

if [ -n "${WEB_IMAGE:-}" ]; then
  "$cli" create --name "$web" --network "$net" -p 127.0.0.1::80 "$WEB_IMAGE" >/dev/null ||
    fail "could not create a container from $WEB_IMAGE"
else
  "$cli" create --name "$web" --network "$net" -p 127.0.0.1::80 \
    -e NGINX_ENTRYPOINT_LOCAL_RESOLVERS=1 nginx:alpine >/dev/null || fail "could not create the proxy"
  # As a folder: the base image has no templates folder to copy a file into.
  mkdir "$work/templates"
  cp "$root/apps/web/nginx.conf" "$work/templates/default.conf.template"
  "$cli" cp "$work/templates" "$web:/etc/nginx/" || fail "could not copy apps/web/nginx.conf into the proxy"
fi
"$cli" start "$web" >/dev/null || fail "could not start the proxy"

port=$("$cli" port "$web" 80/tcp | head -n 1 | sed 's/.*://')
[ -n "$port" ] || fail "the proxy published no port"
base="http://127.0.0.1:$port"

# Ready once a request goes all the way through to the stand-in API.
ready=0
for _ in 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 19 20; do
  if curl -s -f -o /dev/null --max-time 2 "$base/api/health"; then
    ready=1
    break
  fi
  sleep 1
done
[ "$ready" = 1 ] || fail "the proxy did not forward a request on $base"

checked=0

# Sends the path exactly as written and leaves "<status> <first line of body>"
# in $answer. It runs in this shell, so a request that gets no answer ends the
# check instead of being read as an empty one. Further arguments go to curl.
send() {
  method="$1"
  path="$2"
  shift 2
  : > "$work/body"
  curl -s --max-time 5 --path-as-is -X "$method" -o "$work/body" -w '%{http_code}' "$@" "$base$path" > "$work/status" ||
    fail "$method $path got no answer"
  answer="$(cat "$work/status") $(head -n 1 "$work/body")"
}

# A path that must arrive at the API exactly as given.
forwards() {
  send "$1" "$2"
  [ "$answer" = "200 FORWARDED $3" ] || fail "$1 $2 should reach the API as $3, got: $answer"
  checked=$((checked + 1))
}

# A path the proxy must answer itself, with the given status.
refuses() {
  send "$1" "$2"
  case "$answer" in
    "$3 "*) ;;
    *) fail "$1 $2 should be answered $3 by the proxy, got: $answer" ;;
  esac
  case "$answer" in
    *FORWARDED*) fail "$1 $2 reached the API: $answer" ;;
  esac
  checked=$((checked + 1))
}

# A path written to mislead. Whatever the proxy does with it, the API may only
# ever be sent a path under /api/ or /hubs/ with nothing left in it to resolve.
contained() {
  send "$@"
  case "$answer" in
    "200 FORWARDED "*)
      sent=${answer#*FORWARDED }
      arrived=${sent%%\?*}
      case "$arrived" in
        /api/* | /hubs/*) ;;
        *) fail "$method $path reached the API as $sent" ;;
      esac
      case "$arrived" in
        */../* | */.. | */./* | *%2[fF]* | *%2[eE]*)
          fail "$method $path reached the API unresolved, as $sent"
          ;;
      esac
      ;;
    # Answered by the proxy itself: not found, a bad request, or a method its files do not take.
    "400 "* | "404 "* | "405 "*) ;;
    *) fail "$method $path got an answer the check does not know: $answer" ;;
  esac
  checked=$((checked + 1))
}

# What the application needs still works, query strings and encoded text included.
forwards GET '/api/health' '/api/health'
forwards GET '/api/incidents?search=a%2Fb%20c&page=2' '/api/incidents?search=a%2Fb%20c&page=2'
forwards GET '/api/incidents/a%20b%25c' '/api/incidents/a%20b%25c'
forwards GET '/hubs/incidents?id=1' '/hubs/incidents?id=1'
forwards GET '/api/a%3Fb%23c' '/api/a%3Fb%23c'
# The one change for an honest request: an encoded slash inside a segment arrives
# as a slash. OpsBoard's routes take ids, which hold none.
forwards GET '/api/incidents/a%2Fb' '/api/incidents/a/b'

# The MCP endpoint is not served here, in any plain spelling.
refuses POST '/mcp' 404
refuses POST '/mcp/' 404
refuses GET '/mcp' 404
refuses POST '/mcp?next=/api/' 404
refuses POST '/api/../mcp' 404
refuses POST '/api/%2e%2e/mcp' 404
refuses POST '/api/..%2Fmcp' 404
refuses POST '/api/%2e%2e%2fmcp' 404
refuses POST '/api//../mcp' 404
refuses POST '/api/x/..%2F..%2Fmcp' 404
refuses POST '/hubs/x/..%2F..%2Fmcp%2F' 404
refuses POST '//mcp' 404

# Paths written to be picked as /api/ or /hubs/ while spelling out something
# else. Before the proxy forwarded the form it matched on, the first eight
# arrived as written; the rest are variations that must stay harmless.
contained POST '/mcp/..%2Fapi%2Fx/../'
contained POST '/mcp/..%2fapi%2fx/..'
contained POST '/mcp/%2e%2e%2Fapi%2Fx/%2e%2e/'
contained POST '/mcp/..%2Fapi%2F'
contained POST '/mcp/..%2Fhubs%2Fx/../'
contained POST '/api/../mcp/..%2Fapi%2Fx/../'
contained POST '/mcp/..%2Fapi%2Fx/../?a=1'
contained POST '/mcp%3F/../api/x'
contained POST '/mcp/..%252Fapi%252Fx/../'
contained POST '/mcp/..%5Capi%5Cx/../'
contained POST '/api/%252e%252e/mcp'
contained POST '/api/..;/mcp'
contained POST '/API/../mcp'
contained GET '/api/../../etc'
contained POST '/api/..%5C..%5Cmcp'
contained POST '/api/x%00/../../mcp'
contained POST '/mcp/..%2Fapi%2Fx/../' --http1.0
contained POST '/' --request-target 'http://api:8080/mcp'
contained GET '/hubs/x/..%2F..%2Fmcp' -H 'Connection: Upgrade' -H 'Upgrade: websocket'

version=$("$cli" exec "$web" nginx -v 2>&1) || version="nginx, version not read"
echo "check-proxy: passed, $checked paths against $version"
