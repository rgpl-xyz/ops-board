# Dependency audit

A dated record of what the package advisories said about OpsBoard's dependencies, what that means for the application, and what was done. An advisory against a package is not the same as a flaw in the application: each one below says whether the affected code is reached. This document does not claim the application is free of vulnerabilities, only what these tools reported on that day.

## Audit of 2026-11-25

| | |
| --- | --- |
| Tools | .NET SDK 10.0.401 (`dotnet list package`), npm 11.19.1 on Node 24.22.1 |
| Sources | NuGet's and npm's advisory data as served to those tools on the day |
| Scope | every NuGet package, direct and transitive, of all six projects; every npm package in `apps/web/package-lock.json`, 544 in all |

```bash
dotnet list OpsBoard.sln package --vulnerable --include-transitive
dotnet list OpsBoard.sln package --deprecated
cd apps/web && npm audit --package-lock-only            # everything
cd apps/web && npm audit --package-lock-only --omit=dev # what ships to the browser
```

### .NET

No package with a known advisory, direct or transitive, in any of the six projects. That includes the packages added for the MCP server and for telemetry: `ModelContextProtocol.AspNetCore` 2.4.0, and `OpenTelemetry.Extensions.Hosting`, `OpenTelemetry.Instrumentation.AspNetCore` and `OpenTelemetry.Exporter.OpenTelemetryProtocol` at 1.21.0. Each declares the Apache-2.0 licence in its package metadata.

One deprecation: `xunit` 2.9.3 is marked legacy in favour of `xunit.v3`. It is used by the test projects only. Moving is a test-framework migration and was not done.

### npm, what ships to the browser

| Package | Installed | Advisories | Reached in OpsBoard | Remedy |
| --- | --- | --- | --- | --- |
| `@angular/router` (direct) | 22.1.6 | GHSA-62vg-58rm-qff7, denial of service from an unmatched empty-path outlet route, high; a second of the same kind through a link's query parameters, high, reported by the tool without its id in the output kept here; GHSA-ff3f-86qr-9cv3, denial of service in server-side rendering, high | The two router ones: yes, in the visitor's own browser. A crafted link could hang the tab of the person who opens it. No data is exposed and the server is not involved. The server-side one: no. OpsBoard does not render on a server | `@angular/router` 22.2.1 or later |
| `zod` (transitive) | 4.4.3 | GHSA-mrhx-c7xc-m3w5: memory exhaustion when validating oversized collections, high | Not established. `@angular/forms` names it as a companion package and the Angular CLI uses it; no application code imports it. Whether any of it reaches the built bundle was not checked | 4.6.6 or later, which the Angular update brings |

The fix is a framework update across all `@angular/*` packages. The router needs 22.2.1 or later; the tooling below needs more, since the affected range of `@angular/cli` runs to 22.2.2. Angular 22.3.0, the current release of that line on the day, is outside every affected range the tools listed. A plain in-range update of the lock file moved the CLI and left the framework behind, so it was reverted: this is a change of its own, made with the framework's update command and the whole frontend gate, and it was not made here. Until it is, the automated run stops on any other high or critical advisory in what ships, and names these two as recorded.

### npm, build and test tooling

Seventeen further packages carry advisories, most of them more than one. The tool rates three packages critical: `piscina` and `proxy-addr` for an advisory of their own, and `@angular/build` because it brings `piscina`. They are all in what builds and tests the frontend: `@angular/build` and `@angular/cli` and what they bring (`piscina`, `vite`, `undici`, `hono`, `body-parser`, `proxy-addr`, `source-map-js`, `fast-uri`, `ip-address`, `qs`, the MCP TypeScript SDK inside the Angular CLI), and `vitest`. None of this code is in the image that is served. The exposure is to a developer's machine or the automated run while they execute, for instance a development server reachable by someone else on the network. The Angular update and a `vitest` update are the remedy; whether they clear every one was not verified.

### Not covered by these tools

- **Container base images.** The API image builds with `mcr.microsoft.com/dotnet/sdk:10.0` and runs on `mcr.microsoft.com/dotnet/aspnet:10.0`; the web image builds with `node:24-alpine` and runs on `nginx:alpine`; the database is `postgres:17-alpine`. They are named by tag, not by digest, and were not scanned. A rebuild picks up whatever the tag points to that day.
- **GitHub Actions.** The secret-scan workflow pins its action by commit. The main workflow names `actions/checkout`, `setup-dotnet`, `setup-node` and `cache` by major-version tag (`v4`), which the publisher can move. Pinning them by commit, as the other workflow does, is the remedy; it was not done here.
- **Licences** beyond the packages added by this work.

## Audit of 2026-12-09

| | |
| --- | --- |
| Tools | npm 11.19.1 on Node 24.22.1 |
| Sources | npm's advisory data as served to that tool on the day |
| Scope | what ships to the browser in `apps/web/package-lock.json` (`--omit=dev`). NuGet and the build tooling were not audited again |

The automated run stopped on the first push of this branch: a third package in what ships had an advisory of high severity.

| Package | Installed | Advisories | Reached in OpsBoard | Remedy |
| --- | --- | --- | --- | --- |
| `ws` (transitive, through `@microsoft/signalr`, which asks for `^7.5.10`) | 7.5.13 | GHSA-37g9-w4hg-h9qr: memory exhaustion from unbounded automatic pong replies, high | No. SignalR's client loads `ws` only when it runs under Node, through a `require` the bundler does not follow; in the browser it uses the browser's own WebSocket. The built application was the same byte for byte with 7.5.13 and with 7.5.14 | 7.5.14, inside SignalR's range. Done: it is the lock file's only change |

With that change the automated run's npm step reports only the two packages recorded on 2026-11-25, and nothing else of high or critical severity in what ships.

## What the automated run now does

- Stops on a NuGet advisory of high or critical severity, direct or transitive, and stops if the audit did not read every project, so a feed that cannot be reached does not pass as a clean result.
- Stops on an npm advisory of high or critical severity in what ships to the browser, except in the two packages recorded above, which it names and lets through until the Angular update lands.

## Open, in order

1. Update Angular to 22.3.0 or later with the framework's update command, on its own branch, through the whole frontend gate. Then empty the list of recorded packages in the npm step.
2. Pin the main workflow's actions by commit.
3. Pin the base images by digest, and decide how they are refreshed.
4. Move the tests to `xunit.v3`.
