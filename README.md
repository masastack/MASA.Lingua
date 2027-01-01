<div align="center">

# MASA.Lingua

**A lightweight i18n platform: manage translations centrally, ship them as static JSON bundles, and hot-update every client over SSE.**

[![License](https://img.shields.io/badge/license-Apache--2.0-blue)](LICENSE)
[![CI](https://github.com/masastack/MASA.Lingua/actions/workflows/pr_run_test_ci.yml/badge.svg)](https://github.com/masastack/MASA.Lingua/actions/workflows/pr_run_test_ci.yml)
[![NuGet](https://img.shields.io/nuget/v/MASA.Lingua.Core.svg)](https://www.nuget.org/packages/MASA.Lingua.Core/)
[![.NET](https://img.shields.io/badge/.NET-8.0%20%7C%2010.0-512BD4)](global.json)

[English](README.md) | [简体中文](README.zh-CN.md)

</div>

---

MASA.Lingua is a translation management platform plus a set of client SDKs. Editors work in a Blazor admin UI (with optional AI-assisted translation); clients — ASP.NET Core, Blazor, MAUI, and Vue 3 apps — consume published translation bundles through plain HTTP with strong ETags, and receive publish notifications over Server-Sent Events.

No runtime dependencies on the platform: after startup, clients read versioned static JSON from disk-level caching. If the Lingua server is briefly unavailable, your app keeps rendering the translations it already has.

## Features

- **Static bundles with strong ETags** — publishing produces immutable `{culture}.json` files served with `ETag` + `Cache-Control: no-cache`; unchanged requests get `304`. No stale caches, no extra publish-to-client latency.
- **Hot updates over SSE** — every publish event carries `projectCode`, per-culture ETags and `versionHash`; clients skip unchanged cultures and reconcile on a fixed idle interval even if an event is missed.
- **Layered fallback** — global shared namespaces (`common` / `errors`) merge with per-project namespaces; unpublished translations fall back to the source culture.
- **AI-assisted translation** — translation through [Microsoft.Extensions.AI](https://learn.microsoft.com/dotnet/ai/conceptual-overview) (any OpenAI-compatible endpoint, e.g. local Ollama) using the official prompt templates of dedicated translation models such as Hy-MT3 ([setup](docs/deployment.md#ai-translation-optional)), one request per entry × culture, with the entry's context injected as background information and deterministic validation before results are accepted.
- **Glossary enforcement** — mandatory terms are validated on entry and at publish time, with compliance reporting.
- **Deterministic publishing** — bundle bytes and ETags are reproducible: the same input always yields the same output, and a server restart restores published bundles byte-for-byte from database snapshots.
- **Missing-key telemetry** — server-side SDKs report missing keys back to the platform (authenticated with project write keys).
- **Multi-end SDKs** — `IStringLocalizer` for ASP.NET Core, `I18n.T` bridge for MASA Framework, `T()` for Masa.Blazor, hot-reloading localizer for .NET MAUI, and a Vue 3 adapter with a `lingua-sync` CLI for build-time pulls, imports and CI checks.

## How it works

```mermaid
flowchart LR
    Editor["Admin UI (Blazor, SSO)"] -->|"edit / import / AI translate"| DB[(PostgreSQL)]
    DB -->|"publish"| Compiler["BundleCompiler<br/>deterministic build + SHA-256 ETag"]
    Compiler --> Snapshot["Publish snapshot"]
    Snapshot --> Disk["Static {culture}.json"]
    Disk -->|"HTTP GET, ETag / 304"| Clients["ASP.NET Core / Blazor / MAUI / Vue"]
    Compiler -->|"publish event"| SSE["SSE stream"]
    SSE -->|"changed cultures"| Clients
    Clients -->|"missing keys (server SDKs)"| DB
```

## Packages

| Package | Target | Description |
|---|---|---|
| [`MASA.Lingua.Core`](https://www.nuget.org/packages/MASA.Lingua.Core/) | net8.0 / net10.0 | Domain model, bundle compiler, JSON converter, deterministic validation engine |
| [`MASA.Lingua.SDK.Abstractions`](https://www.nuget.org/packages/MASA.Lingua.SDK.Abstractions/) | net8.0 / net10.0 | Client contracts, frozen memory store, sync protocol |
| [`MASA.Lingua.SDK.AspNetCore`](https://www.nuget.org/packages/MASA.Lingua.SDK.AspNetCore/) | net8.0 / net10.0 | `IStringLocalizer` adapter backed by `{culture}.json`, SSE + polling hot reload |
| [`MASA.Lingua.SDK.MasaI18n`](https://www.nuget.org/packages/MASA.Lingua.SDK.MasaI18n/) | net8.0 / net10.0 | Bridge into MASA Framework `I18n.T` / `II18n<T>` |
| [`MASA.Lingua.SDK.MasaBlazor`](https://www.nuget.org/packages/MASA.Lingua.SDK.MasaBlazor/) | net8.0 / net10.0 | Masa.Blazor `T()` integration |
| [`MASA.Lingua.SDK.Maui`](https://www.nuget.org/packages/MASA.Lingua.SDK.Maui/) | net8.0 / net10.0 | Localizer for .NET MAUI / Blazor Hybrid / WPF clients |
| [`@lingua/vue`](packages/lingua-vue) | Node >= 18 | Vue 3 + vue-i18n adapter, plus the `lingua-sync` CLI (pull / check) |

The server itself (`MASA.Lingua.Server`, .NET 10) and the EF Core storage are not published as packages — deploy the Docker image instead.

## Quick start

> Full walkthrough: [docs/quickstart.md](docs/quickstart.md). The local steps below use the anonymous read-only machine API; the public project create/delete and import/export endpoints have been removed. Creating projects, importing JSON, editing and publishing happen in the admin UI (SSO login).

```bash
# 1. PostgreSQL (the only supported database)
docker run -d --name lingua-pg -e POSTGRES_PASSWORD=lingua -e POSTGRES_DB=lingua -p 5432:5432 postgres:16

# 2. Lingua server (dev run; Auth__Authority override skips the MASA Stack DCC/SSO lookup)
dotnet run --project src/MASA.Lingua.Server -- \
  Lingua__Database__ConnectionString="Server=localhost;Port=5432;User Id=postgres;Password=lingua;Database=lingua;" \
  Auth__Authority=https://sso.invalid \
  Auth__ClientId=local
```

A first-boot empty database is seeded and bootstrap-published with three demo projects (`auth-web-staging`, `auth-sso-staging`, `shop-vue`) you can read immediately:

```bash
# 3. Read published bundles and the manifest (anonymous read endpoints)
curl -i http://localhost:62641/i18n/shop-vue/en-US.json
curl http://localhost:62641/api/v1/projects/shop-vue/manifest
```

```csharp
// 4. Consume it from any ASP.NET Core app (net8.0 / net10.0)
builder.Services.AddLinguaLocalization(options =>
{
    options.ServerEndpoint = "http://localhost:62641";
    options.ProjectCode = "shop-vue";
});
```

Creating projects, importing JSON, editing/publishing and downloading all-cultures ZIPs all go through the SSO-protected admin UI (available once configured against MASA Stack/DCC) — see the [deployment guide](docs/deployment.md).

## Client integration matrix

| Client type | Package / tool | Hot update |
|---|---|---|
| ASP.NET Core (MVC / Minimal API / Razor Pages) | `MASA.Lingua.SDK.AspNetCore` | SSE + polling fallback, automatic |
| MASA Framework I18n (`I18n.T`) | `MASA.Lingua.SDK.MasaI18n` | Real-time after publish, zero call-site changes |
| Masa.Blazor frontend | `MASA.Lingua.SDK.MasaBlazor` | Shared store with SSE reconcile when co-hosted with MasaI18n |
| .NET MAUI / Blazor Hybrid / WPF | `MASA.Lingua.SDK.Maui` | Syncs at startup and on resume |
| Vue 3 + vue-i18n | `@lingua/vue` | SSE + polling, `startHotUpdate()` |
| Build time (CI checks, pulling published bundles) | `lingua-sync` CLI | — |

Per-client guides live in [docs/integration](docs/integration/README.md).

## Deployment notes

The server runs on .NET 10 + PostgreSQL as a **single instance** and requires HTTPS for the admin UI — see the [deployment checklist](docs/deployment.md) for requirements, volumes, and the access model.

## Documentation

- [Quick start](docs/quickstart.md) — from empty database to a translated, published, consumed string
- [Architecture](docs/architecture.md) — components and data flow
- [Deployment](docs/deployment.md) — production checklist: HTTPS, persistence, resource limits
- [Integration guides](docs/integration/README.md) — per-client SDK guides with verified examples

## Contributing

Contributions are welcome! See [CONTRIBUTING.md](CONTRIBUTING.md) for development setup and pull request guidelines. Please read our [Code of Conduct](CODE_OF_CONDUCT.md) and note the [security policy](SECURITY.md) for reporting vulnerabilities.

## License

This project is licensed under the [Apache License 2.0](LICENSE).
