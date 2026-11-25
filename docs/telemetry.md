# Telemetry

OpsBoard can describe what it is doing to a telemetry backend: which requests arrived, which MCP tools were called and how they ended, and what each call to a model provider cost in time and tokens. Three things are easy to run together and are kept apart here:

| | What it is | State in OpsBoard |
| --- | --- | --- |
| Instrumentation | the code that measures | always present; costs next to nothing while nobody listens |
| Export | sending what is measured somewhere | off, and absent from the process, unless an endpoint is configured |
| A monitoring environment | a backend, dashboards, alerts | not part of this repository. None is deployed, and no dashboard exists |

## What is recorded

Traces:

| Span | When | Attributes |
| --- | --- | --- |
| HTTP server span | every request | method, route template, status, scheme and protocol version |
| `tools/call <tool>` | every MCP tool call | the tool, the client's configured name, the outcome |
| `chat` | every call to a model provider | provider name, model configured, model that answered (at most 128 characters), input and output tokens, and on failure the outcome. One span covers the call and its single retry |

The instrumentation for requests records more than that by default: the User-Agent header, the host a caller named, the path as typed with any id in it, and the query string. A processor removes those before a span is exported, and any trace state a caller sent with them. What remains says which route was hit, not what was typed. A path that matches no route leaves only its method and status.

Metrics:

| Instrument | Tags | Says |
| --- | --- | --- |
| `http.server.request.duration` and the other ASP.NET Core instruments, the rate limiter's among them | route, method, status; policy and result | request rate, latency and errors; requests a client's allowance turned away |
| `opsboard.mcp.tool_calls`, `opsboard.mcp.tool_duration` | `tool`, `client`, `outcome` | which agent calls which tool, how long it takes, how it ends: `ok`, `timeout`, `cancelled`, `validation_failed`, `unavailable`, `protocol_error`, and the other error codes. A tool name the server does not define is recorded as `(unrecognized)`, whatever the caller wrote |
| `opsboard.mcp.refusals` | `status`: `401` or `429` | requests without a valid token, and when the allowance for refusing them in full ran out |
| `opsboard.inference.calls`, `opsboard.inference.duration` | `provider`, `model`, `outcome` | provider calls by how they ended: `ok`, `rate_limited`, `unavailable`, `timed_out`, `invalid_response`, `failed` for anything unexpected, and `cancelled`, which covers both a caller who went away and the application's own deadline for the whole request |
| `opsboard.assistant.*` | `provider`, `model`, `outcome`, `direction` | briefs and questions by outcome, tokens, estimated cost, as described in [AI assistance](ai-assistance.md) |

Every tag takes one of a small, fixed set of values: a route template, a tool the server itself defines, a client name from configuration, the provider and model that are configured, an outcome. None is taken from what a caller sends or from what a provider answers, so the number of series does not grow with traffic. The provider's name is the configured display name, or the provider's host name when none is configured, which is then visible in the operator's own backend.

A caller's trace headers are not believed. A request cannot choose the trace its spans join, and cannot mark itself as not to be traced.

## What is never recorded

- A token, in any form, or any other request header.
- The arguments of a tool call, or what the tool returned.
- The instructions and data sent to a model, or its reply.
- The text of an incident, a service or an update, or anyone's name.
- The message of a failure. A failure is recorded as one fixed word.

This is tested, not only intended. A test starts the application with export on, pointed at a stand-in backend inside the test that keeps every byte it receives. It makes a tool call, a refused call, a call to a tool that does not exist, a request without a valid token, web requests with text in the query, the path and the User-Agent, a request carrying trace headers of its own, and an AI brief. It then reads everything that left the process and asserts that the spans and instruments above are there, that only traces and metrics were sent, and that the token, its hash, the wrong token, everything the caller typed, the caller's trace id, the incident's id and the incident's title are not.

That test covers export over HTTP with the stand-in model provider. It does not cover the gRPC protocol, a request that fails with an unhandled error, or a real provider's client.

## Turning export on

| Setting | Purpose |
| --- | --- |
| `Telemetry__Otlp__Endpoint` | where to send, as an absolute `http` or `https` URL; unset means no export |
| `Telemetry__Otlp__Protocol` | `http/protobuf` (the default) or `grpc` |
| `Telemetry__ServiceName` | the service name reported; default `opsboard-api` |

A mistake in these settings stops the API at start-up and names the setting, without repeating its value. Over HTTP each signal is sent to its own path under the endpoint, `/v1/traces` and `/v1/metrics`. A backend that needs a key is given one through the exporter's own `OTEL_EXPORTER_OTLP_HEADERS` environment variable, from a secret store. The service version reported is the commit the image was built from.

Plain `http` is for a collector on the same host or the same private network. Telemetry, and any key sent with it, crosses anything wider only over `https`.

The exporter is the standard OpenTelemetry one and also reads the standard `OTEL_` environment variables, which can change where it sends and how. Treat them as part of this configuration, and set none that the deployment does not mean.

The application does not depend on the backend. With the endpoint unreachable it answers exactly as before. What is waiting to be sent sits in a queue of fixed length and is dropped when the queue is full.

Any OTLP backend will do. The test described above is the reproducible check that export works; it asserts and prints nothing to look at:

```bash
dotnet test tests/OpsBoard.IntegrationTests --filter "FullyQualifiedName~TelemetryTests"
```

## Limits

- Logs are not exported, on purpose: they hold failure messages and SQL. Each of the two signals has an exporter of its own, because the shorthand that configures all signals at once ships logs as well. Logs go where the host sends console output, and a failure's log line carries the same trace id as its problem response and its span.
- Outgoing HTTP calls are not instrumented on their own. A provider call is covered by its `chat` span, which deliberately holds no URL.
- The MCP SDK's own spans are not exported, since they would carry more of a message than is recorded here on purpose.
- Every request is traced. A deployment with real traffic would sample, which is a setting of the backend's collector or of the SDK's standard environment variables.
- The attribute names on the `chat` and `tools/call` spans follow OpenTelemetry's conventions for generative AI and MCP, which are still marked as in development and may change.
- No dashboards, alerts or service objectives are defined. What to watch first, once there is a backend: the rate of `opsboard.mcp.refusals` with status `429`, tool calls ending in `timeout` or `internal_error`, and provider calls ending in anything but `ok`.
- The agent evaluation's real-model run calls the provider through the same recorded path, so its provider calls and tool calls are visible when export is on. The evaluation itself adds no telemetry of its own; its result file is its record.
