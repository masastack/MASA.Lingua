# Quick start

> [简体中文](quickstart.zh-CN.md) · [Back to docs index](README.md)

Go from an empty database to a published string consumed by a client — about 5 minutes. This walkthrough uses the anonymous **read-only** machine API; the public project create/delete, `import-json` and `export-zip` write endpoints have been removed. Creating, importing, editing and publishing happen in the SSO-protected admin UI.

## 1. Start PostgreSQL and the server

```bash
# PostgreSQL (the only supported database)
docker run -d --name lingua-pg \
  -e POSTGRES_PASSWORD=lingua -e POSTGRES_DB=lingua \
  -p 5432:5432 postgres:16
```

```bash
# Lingua server (dev run from the repo; requires the .NET 10 SDK)
dotnet run --project src/MASA.Lingua.Server -- \
  Lingua__Database__ConnectionString="Server=localhost;Port=5432;User Id=postgres;Password=lingua;Database=lingua;" \
  Auth__Authority=https://sso.invalid \
  Auth__ClientId=local
```

`Auth__Authority` skips the MASA Stack DCC/SSO lookup so the process can start without a MASA Stack deployment (admin UI login is unavailable behind this override; only the anonymous read endpoints below are used). See the [deployment guide](deployment.md) for a real MASA Stack/DCC setup.

The HTTP port comes from [launchSettings.json](../src/MASA.Lingua.Server/Properties/launchSettings.json): `http://localhost:62641`.

> A first-boot empty database is seeded and bootstrap-published with three demo projects (`auth-web-staging`, `auth-sso-staging`, `shop-vue`) ready to read immediately.

## 2. Read published bundles

```bash
curl -i http://localhost:62641/i18n/shop-vue/en-US.json
# HTTP 200 with a strong ETag; resend with If-None-Match to get 304

curl http://localhost:62641/api/v1/projects/shop-vue/manifest
# version fingerprint + published cultures + default culture

curl http://localhost:62641/api/v1/projects/shop-vue/glossary
# effective glossary (global + project)
```

`shop-vue` is the built-in demo project (supports `zh-CN` / `en-US` / `ja-JP`) with sample entries, placeholders and length constraints. Other read endpoints:

- `GET /api/v1/bundles/{project}/{culture}`: compatibility route for `/i18n/{project}/{culture}.json`, supports `?format=flat`
- `GET /api/v1/stream?project={project}`: SSE publish events (15s heartbeat)

## 3. Consume from a client

### ASP.NET Core (net8.0 / net10.0)

```bash
dotnet add package MASA.Lingua.SDK.AspNetCore
```

```csharp
builder.Services.AddLinguaLocalization(options =>
{
    options.ServerEndpoint = "http://localhost:62641";
    options.ProjectCode = "shop-vue";
});
```

Then use the standard `IStringLocalizer` (the sample key comes from the `order` namespace of `shop-vue`):

```csharp
L["order:submitBtn", new { count = 3 }]
```

`:` and `.` are interchangeable separators. The SDK syncs `{culture}.json` into memory and a local directory, hot-reloads on SSE publish events, and falls back to polling on a fixed interval.

### Vue 3 + vue-i18n

```bash
npm i @lingua/vue vue-i18n
```

```ts
import { createLingua, startHotUpdate } from '@lingua/vue';
// full setup: docs/integration/vue.md
```

### Other clients

| Client | Guide |
|---|---|
| MASA Framework `I18n.T` | [docs/integration/aspnetcore.md](integration/aspnetcore.md#masa-framework-i18n-桥接) |
| Masa.Blazor `T()` | [docs/integration/aspnetcore.md](integration/aspnetcore.md#masa-blazor-接入) |
| .NET MAUI / WPF | [docs/integration/maui.md](integration/maui.md) |
| CI checks / pulling published bundles (`lingua-sync pull` / `check`) | [docs/integration/cli.md](integration/cli.md) |

## 4. Create and edit (admin UI SSO)

Create projects, import JSON, edit entries, publish and download all-cultures ZIPs in the admin UI (`/`, `/import-export`, etc.; SSO login required). With a real MASA Stack, drop the `Auth__Authority` override, configure DCC public configuration (database connection string `CONNECTIONSTRING`) and the DCC project configuration object `AppSettings` (AI and project config) per the [deployment guide](deployment.md), register an OIDC client in MASA Auth, and open `https://<host>/`.

## Next steps

- [Architecture](architecture.md) — how bundles are compiled, published and delivered
- [Deployment](deployment.md) — production checklist (DCC configuration, HTTPS, persistence, single-instance constraint)
- [Integration guides](integration/README.md) — per-client SDK details with verified examples