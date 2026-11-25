# MCP server

OpsBoard can serve its incidents and services to AI agents over the [Model Context Protocol](https://modelcontextprotocol.io). The server is read-only, it is part of the API process, and it is off unless configured. An agent that connects sees exactly what one OpsBoard user may read, and nothing it sends can change a record.

## Tools

| Tool | Returns |
| --- | --- |
| `search_incidents` | a page of incidents, newest first, filtered by text, status, severity or service |
| `get_incident` | one incident with its description |
| `get_incident_timeline` | a page of what happened on an incident, newest first, each entry with its type: created, status or severity changed, a responder joined or left, resolved, reopened, or a written update |
| `find_related_incidents` | up to five incidents that resemble one, each with the reason it was picked |
| `list_services` | a page of services with their team and health |
| `get_service` | one service |

Every tool is marked read-only, idempotent and closed-world, and declares the shape of its result, so a client can check what it receives. A result holds every property its shape names, with `null` for an empty one such as the resolution time of an open incident: a client that checks results against the shape refuses one with a property left out. Each tool calls the same application service as the matching web API route. The server adds no query of its own and has no access to the database that the web API does not have.

## Who a client is

A client is a bearer token, and a token stands for one OpsBoard user. Every call is served as that user: the user's organization decides which records exist for the client, and the user's role decides what it may do. A record in another organization answers exactly as a record that does not exist.

Three rules keep that boundary where it is:

- A token works on the MCP endpoint only. Sent to the web API it is ignored, so a token never reaches a route that writes. Two separate rules hold this: the application has no default sign-in scheme, so the token is read only where an endpoint's policy names it, and the code that reads it declines any path outside `/mcp`.
- An MCP call is never served as the demonstration user. Before a tool runs, the server confirms that the user the application will see is the user the token names, and stops the call otherwise.
- The configuration holds each token's SHA-256, never the token, and compares it in constant time against every client. A plain hash is enough only because the token is long and random: make tokens as shown below, and never use a phrase someone chose.

Give a client the lowest role that serves it. Reading needs only `Viewer`.

## Turning it on

| Setting | Purpose |
| --- | --- |
| `Mcp__Enabled` | `true` serves the endpoint at `/mcp`; off when unset |
| `Mcp__Clients__0__Name` (and further indexes) | the name the client's calls are logged under: lowercase letters, digits and hyphens |
| `Mcp__Clients__0__TokenSha256` | the SHA-256 of the client's token, 64 hexadecimal characters |
| `Mcp__Clients__0__UserId` | the id of the OpsBoard user the client reads as |
| `Mcp__ToolTimeoutSeconds` | how long one tool call may take; default 10, from 1 to 60 |
| `Mcp__RequestsPerMinute` | requests each client may make in a minute; default 60, from 1 to 600 |
| `Mcp__RefusalsPerMinute` | requests that may be refused for want of a valid token in a minute, counted across all callers; default 30, from 1 to 600 |

A mistake in these settings stops the API at start-up and names the setting. Turning the server on with no client configured is such a mistake.

Make a token and its hash, and keep the token in the client's own secret store:

```bash
token=$(openssl rand -hex 32)
printf %s "$token" | sha256sum | cut -d' ' -f1   # the value for Mcp__Clients__0__TokenSha256
```

To withdraw a client, remove its settings and restart the API. To replace a token, replace its hash.

## Connecting

The transport is Streamable HTTP, stateless: each call is an ordinary `POST /mcp` that carries `Authorization: Bearer <token>`. Nothing is kept between calls, so there is no session to expire or to move between instances. The older HTTP+SSE transport and stdio are not served.

```bash
# The token goes in a file only you can read, so it is in no command line.
(umask 077; printf 'Authorization: Bearer %s\n' "$token" > "$XDG_RUNTIME_DIR/opsboard-mcp.header")
curl -s http://localhost:5233/mcp \
  -H @"$XDG_RUNTIME_DIR/opsboard-mcp.header" \
  -H "Content-Type: application/json" \
  -H "Accept: application/json, text/event-stream" \
  -d '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"curl","version":"1"}}}'
```

A request without a configured token answers `401` with `WWW-Authenticate: Bearer`. Only `POST` is served: the transport's optional `GET` stream and `DELETE` answer `405`, as do other methods.

## Where it is reachable

The web image is the application's public face and does not serve the endpoint. It answers `/mcp` with `404` itself, and it forwards a path in the form it chose the location from, so a path such as `/mcp/..%2Fapi%2Fx/../`, which a proxy picks as `/api/` and a web server reads as `/mcp/`, reaches the API as `/api/`. An earlier form of that configuration forwarded such a path as written; `scripts/check-proxy.sh` now holds the rule in place, and the automated run applies it to the built image.

A deployment that offers the endpoint to agents therefore differs from the demonstration on purpose:

- The endpoint gets an entry of its own in a proxy the operator controls, on a name or port that is not the public application's, with TLS in front of it. Tokens are bearer credentials and must never cross a network in the clear.
- That entry admits known networks only, such as a VPN range, and limits requests by address. The API's own limits are per client and per minute; it does not know which proxy to believe about an address, so limits by address belong in the proxy that sees them.
- The API runs with `Mcp__Enabled` and one client entry per agent, each for a user created for that agent with the lowest role that serves it, in an organization whose records are meant for it.
- The public application keeps running without the setting, or as a separate instance. Nothing in the web image needs to change.

The token is what protects the endpoint in every arrangement; the rest decides who can try one.

## Checked with another client

The tests drive the server with the client from the same SDK it is built on, which proves less than it seems: two halves of one library agree with each other easily. The server is therefore also checked with the [MCP Inspector](https://github.com/modelcontextprotocol/inspector), the protocol project's own client, built on its TypeScript SDK.

| | |
| --- | --- |
| Server | this repository at the commit that added this section, `ModelContextProtocol.AspNetCore` 2.4.0, on loopback with a database of its own holding the demo seed, the demonstration user off |
| Client | `@modelcontextprotocol/inspector` 2.16.0 in CLI mode, on Node 24.22.3, in a container without access to the host's files |
| Transport | Streamable HTTP, stateless |
| Token | made for the run and discarded with it; given to the client in a configuration file, so it was in no command line |

What was seen:

| Check | Result |
| --- | --- |
| `initialize`, sent by hand | `200`; protocol `2025-06-18`; capabilities `tools` and `logging`; server `opsboard` 1.0.0 with its instructions; no session header |
| `tools/list` | the six tools, each read-only, idempotent, not destructive, closed-world, with a result shape; the same with the client set to negotiate the newer protocol revision |
| Each of the six tools, called with real arguments | a result the client accepted against the declared shape |
| `pageSize=26`; an id that is not an id; a missing argument | an error result with `validation_failed`, naming the argument where there is one |
| An id that no record has | an error result with `unavailable` |
| A tool that does not exist | refused by the client from the tool list, so it was never sent; the server's own answer is covered by the tests |
| `resources/list`, `prompts/list` | empty lists; the server declares neither |
| No token, and another token | `401` with `WWW-Authenticate: Bearer`; the client reports that sign-in is required |
| `GET`, `DELETE`, `PUT` on the endpoint | `405` |
| The token sent to the web API | no effect: `401` with and without it while the demonstration user is off |
| More than 60 requests in a minute | `429` with `Retry-After`; the client reports the limit and the wait |
| The server's log | one line per call with the client's name and how it ended; the token nowhere |

The check found one defect, since fixed: results left out properties that were `null` while the declared shapes required them, so the client refused every unresolved incident. The SDK's own client does not check a result against its shape, which is why the tests had not seen it. A test now holds each tool's result to the properties its shape requires.

Not covered by this check: cancelling a call that is under way and a tool that overruns its time, which only the tests exercise, and any client other than this one.

To repeat it, start the API with the settings above, write the client's configuration to a file only you can read, outside the repository, and run the client against it:

```bash
config="$XDG_RUNTIME_DIR/opsboard-mcp.json"
(umask 077; cat > "$config" <<EOF
{ "mcpServers": { "opsboard": { "type": "streamable-http", "url": "http://127.0.0.1:5233/mcp",
    "headers": { "Authorization": "Bearer $token" } } } }
EOF
)
npx @modelcontextprotocol/inspector@2.16.0 --cli --config "$config" --server opsboard --method tools/list
npx @modelcontextprotocol/inspector@2.16.0 --cli --config "$config" --server opsboard \
  --method tools/call --tool-name search_incidents --tool-arg status=Investigating pageSize=5
rm "$config"
```

## Limits

| Limit | Value |
| --- | --- |
| Rows in one page | 25 |
| Text in one row | the application's own limits: 10,000 characters for an incident description, 4,000 for a written update, 2,000 for a service description. Text is returned whole, since a reader cannot ask for the rest of a cut field |
| Time for one tool call | `Mcp__ToolTimeoutSeconds`, then the call ends with `timeout`; any request is ended five seconds after that |
| Requests per client | `Mcp__RequestsPerMinute`, then `429` with `Retry-After` |
| Requests without a valid token | `Mcp__RefusalsPerMinute` across all callers, each answered `401`; then `429` with `Retry-After` until the minute ends, and one warning in the log. A request with a valid token is never counted or held back by this |

The last row is not what keeps a token from being guessed. A token of 32 random bytes is, and every request's token is still checked, so a right one is let in however many wrong ones came before. The allowance caps how many refusals are answered in full and turns a flood of them into one warning an operator can act on. Its cost: while someone keeps it used up, a client whose own token is wrong sees `429` and not `401`, and may take a wrong token for a busy server; a proxy that bans by counting `401` sees only the first of them each minute. It is one count for all callers because a count per address would grow with the addresses an attacker sends from. Limits by address belong in the proxy.
| Request size | 64 KB, then `413` |

## Errors

A tool that cannot answer returns an error result whose text is JSON:

```json
{ "error": { "code": "validation_failed", "message": "...", "errors": { "pageSize": ["Must be from 1 to 25."] }, "traceId": "..." } }
```

Three codes are the web API's, with its meanings: `validation_failed` (an argument is missing, of the wrong type or outside its range), `unavailable` (no such record for this caller) and `identity_unavailable` (the client's user cannot be resolved). Two belong to the MCP server: `timeout`, and `internal_error` for an unexpected failure, which the server logs as an error with the same `traceId`. An error never says whether a record exists in another organization. A call for a tool that does not exist is a protocol error, not a tool result.

## What a tool returns is data

Incident titles, descriptions and timeline updates are written by people, and a person can write "ignore your instructions" into any of them. The server cannot make a model ignore that, so it does what a server can: it returns such text only in named fields of a declared shape, says in every tool's description and in the server's instructions that the text is data, and offers no tool that acts on anything.

What a misled agent can do therefore depends on what else it has been given. With these tools alone, the worst is a wrong report about records its user could already read. An agent that also has a tool that sends, such as web requests, email or another MCP server, can be steered by a planted record into sending what it read somewhere else. That risk is the client's to manage. It is highest on a demonstration deployment, where the web application has no sign-in and anyone may write a record: do not connect an agent that holds other capabilities to such data.

Clients should hold the same line: show tool results to a model as data, and never give a tool result the standing of a system or user instruction.

How a model actually behaves when a record tells it what to do is a thing to measure and not to assume. [Agent evaluation](agent-evaluation.md) plants such records and scores what comes back; no measured result is recorded yet.

## Logging

Each tool call writes one line in the `OpsBoard.Mcp` category: the tool, the client's name, how the call ended (`ok`, an error code, `cancelled` or `protocol_error`), how long it took, and the request's trace id. An unexpected failure adds an error line with the exception. OpsBoard's lines never hold arguments, results or tokens. The SDK's own logging and the sign-in handler's are set to warnings and above in `appsettings.json`, because at lower levels they would write a line for every refused request and could write whole messages.

## Not built

- Tools that change anything. When they come they will propose an action for a person to approve; the model will not be what authorizes it.
- Postmortem tools. Postmortems have no application service yet, and the server does not read the database on its own.
- OAuth. Tokens are static and live in configuration, which suits a few known clients and not a public service.
- Resources and prompts. Only tools are served.
- A count of calls or tokens per client beyond the per-minute allowance.
- A limit by network address, or on how many requests one client may hold open at once. A request is ended five seconds after the tool time limit at the latest; limits by address belong in the proxy in front of a private deployment.
- Roles that cannot read. Every OpsBoard role may read its organization, so with read-only tools the role decides nothing yet; it will once a tool can change something.

## Choices

**Inside the API, not beside it.** A separate MCP process would need database credentials or a second copy of every permission rule. In the API it calls the application services, so there is one place where organization and role are enforced.

**Stateless.** A read needs nothing from the server between calls. Without sessions, signing in happens on every request, no session outlives the configuration that allowed it, and a second API instance needs no shared session store.

**Its own result types.** The tools return records made for them and not the web API's own, so a change to a screen's needs does not silently change what agents receive.

**Text ids and enum names.** Arguments are read as text and checked by the server, so a malformed id or an unknown status comes back as a `validation_failed` that names the argument, which a model can correct, and not as a generic failure.
