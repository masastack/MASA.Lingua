# Deployment

> [简体中文](deployment.zh-CN.md) · [Back to docs index](README.md)

Production checklist for deploying the Lingua server. Client SDK deployment is covered in the [integration guides](integration/README.md).

## Requirements

| Item | Requirement | Notes |
|---|---|---|
| Runtime | .NET 10 | server closure (`Server` / `Storage.*` / `AI`) targets net10 |
| Database | PostgreSQL (only) | DCC branch resolves it via `MasaStackConfig.GetConnectionString("lingua")` from `$public.DefaultConfig` `CONNECTIONSTRING` + `SUFFIX_IDENTITY`; offline/tests use local `Lingua:Database:ConnectionString` (or `ConnectionStrings:LinguaDb`) |
| Replicas | **single instance** | publish cache, manifest stats and SSE broadcast are in-process state; multi-replica deploys silently break (see [architecture](architecture.md#single-instance-constraint)) |
| Bundle directory | `Lingua:BundleDirectory` (default `{ContentRoot}/App_Data/i18n`) | restart-recovery mirror only, never exposed publicly (`/i18n/*` always goes through the distribution endpoints) |
| Admin auth | SSO login (mandatory) | `Auth:ClientId` + DCC (`DCC` section; MasaStackConfig resolves the SSO domain); startup fails otherwise. `Auth:Authority` overrides for tests/offline debugging only |
| HTTPS | required for the admin UI | terminate TLS at your ingress + `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` |

Secrets and internal addresses are never committed: the repository keeps a single `appsettings.json` with only non-sensitive DCC identifiers and endpoint defaults, and contains no database connection string, DCC Redis host/port/database, or secret fields (`RedisOptions:Password`, `ConfigObjectSecret`, `Secret`, `PublicSecret`). DCC bootstrap configuration reads the production platform ConfigMap `masastack` (injected as environment variables `REDIS` and `DCC_SECRET`); for local development run `scripts/init-dev-secrets.ps1` to populate .NET User Secrets (or `dotnet user-secrets set ... --project src/MASA.Lingua.Server`).

## Configuration sources (DCC)

- **DCC branch** (when `Auth:Authority` is not set):
  - **Database connection string**: resolved by `MasaStackConfig.GetConnectionString("lingua")` from DCC public configuration `$public.DefaultConfig`. `CONNECTIONSTRING` must be a PostgreSQL model (`DbType: "PostgreSql"`, with `Server`, `Port`, `UserId`, `Password`) and `SUFFIX_IDENTITY` selects the database name `lingua` or `lingua_<suffix>` (e.g. `lingua_staging`). Missing, unparseable or empty results fail at startup.
  - **AI configuration**: loaded from the DCC project configuration object `AppSettings` (app id is `lingua_server`, overridable via `DCC:AppId` / `DCC__AppId`; `DCC:ConfigObjects` includes `AppSettings`; published per `Environment`/`Cluster`), shaped as `{ "AI": { "Endpoint": "...", "ModelId": "...", ... } }` and mapped to the host `Lingua` configuration section at startup. Local `Lingua__AI__*` environment variables or User Secrets override AI settings.
  - **DCC bootstrap reads the platform ConfigMap `masastack` directly** (it must be injected into the Deployment as environment variables): the `REDIS` JSON (`RedisHost`/`RedisPort`/`RedisDb`/`RedisPassword`) builds the DCC Redis connection and `DCC_SECRET` is used as `ConfigObjectSecret` / `PublicSecret`. `Environment` reads `MASA_ENVIRONMENT` first and then `ASPNETCORE_ENVIRONMENT` (matching the platform SDK), and `Cluster` defaults to `Default`; Lingua only keeps non-sensitive defaults (`DCC:ManageServiceAddress`, `DCC:AppId`, `DCC:ConfigObjects`, `DCC:RedisOptions:SyncTimeout`) and no longer reads `DCC__RedisOptions__*` / `DCC__ConfigObjectSecret`; only application variables such as `ASPNETCORE_ENVIRONMENT` and `ASPNETCORE_FORWARDEDHEADERS_ENABLED` need to be added.
- **Offline/test branch** (`Auth:Authority` set, DCC skipped): database connection string comes from `Lingua__Database__ConnectionString` (or `ConnectionStrings__LinguaDb`), and AI settings can still be overridden via `Lingua__AI__*`.
- **Rollout order**: first verify/publish `CONNECTIONSTRING`/`SUFFIX_IDENTITY` and project object `AppSettings` in the target DCC environment, confirm the Deployment injects the `masastack` ConfigMap containing `REDIS` and `DCC_SECRET`, then deploy the new image. DCC bootstrap fails at startup if the platform ConfigMap is missing.
- **Credential rotation**: removing secrets from the repository does not revoke leaked values. Rotate the previously leaked PostgreSQL and DCC Redis passwords and evaluate rotating `ConfigObjectSecret`; update the PostgreSQL password in DCC public `CONNECTIONSTRING` (shared with other platform services, so coordinate the window and verify `SUFFIX_IDENTITY` selects the right database). Values written by `scripts/init-dev-secrets.ps1` are for offline debugging/`dotnet ef` design-time only.

## Container image

The [Dockerfile](../src/MASA.Lingua.Server/Dockerfile) is production-oriented:

- Runs as non-root, pinned to **UID 1000** (`appuser`) to match the common volume-ownership convention.
- Built-in writable directories under `/data` (mode `1777`, writable by any runtime UID):

| Path | Purpose | Persistence |
|---|---|---|
| `/data/i18n` | published bundles (env `Lingua__BundleDirectory`) | disposable — restored from DB snapshots on rebuild |
| `/data/dataprotection` | DataProtection key ring (auth cookies, OIDC state) | **must be a volume** — without it every container rebuild logs everyone out |
| `/data/logs` | file logs + crash records (`crash.log`) | volume recommended, survives restarts |
| `/data/dumps` | minidumps on unhandled exceptions (`DOTNET_DbgMiniDump*`) | volume recommended |

- `readOnlyRootFilesystem: true` is supported: mount the paths above as volumes/`emptyDir` (K8s: `fsGroup` helps with volume ownership).
- Ports: **8080** (HTTP) and 8081 (HTTPS), from `ASPNETCORE_HTTP_PORTS` / `ASPNETCORE_HTTPS_PORTS`.
- The paths are configured by `Lingua:BundleDirectory`, `DataProtection:KeysDirectory` (`/data/dataprotection` in the image) and `Lingua:LogsDirectory` (`/data/logs`). An unwritable DataProtection directory fails startup fast; unreadable key files left behind by a previous runtime UID are skipped with a warning (`chown 1000:1000` or delete them) and do not block login.

## HTTPS and forwarded headers

The admin UI's OIDC correlation/nonce cookies carry the `Secure` flag — over plain HTTP the browser rejects them and **login cannot complete**. Set:

```yaml
env:
  - name: ASPNETCORE_FORWARDEDHEADERS_ENABLED
    value: "true"   # adopt X-Forwarded-Proto from the ingress
```

The 80→443 redirect belongs at the edge (ingress-nginx defaults `ssl-redirect: true`). If the container cannot discover an https endpoint and you need a fallback, set `ASPNETCORE_HTTPS_PORT=443`.

## Memory and resilience

The image ships with GC settings tuned for the import/publish memory spikes:

```dockerfile
ENV DOTNET_GCHeapHardLimitPercent=50   # hard heap cap at half the cgroup limit — fail GC, not OOMKill
ENV DOTNET_GCDynamicAdaptationMode=0   # DAC heuristics lag behind spike-shaped allocation
```

Unhandled exceptions produce a minidump in `/data/dumps` and a `crash.log` in `/data/logs`; file logs roll daily (14 retained, 50 MB cap) so post-mortem analysis survives pod restarts.

## AI translation (optional)

The admin UI's "AI fill" / "AI re-translate" actions call an OpenAI-compatible Chat Completions endpoint configured under `Lingua:AI` (DCC project config object `AppSettings`, section `AI`, mapped to `Lingua:AI`; locally overridable via `Lingua__AI__*`). A failure is always shown with the model, host and reason; nothing is written and no local fallback text is generated.

| Setting | Default | Notes |
|---|---|---|
| `Endpoint` | `https://api.openai.com/v1` | Base URL of any OpenAI-compatible server (vLLM, llama.cpp, Docker Model Runner, Ollama `/v1`, …) |
| `ModelId` | `hy-mt3-7b-mlx` | Exactly as listed by the server's `/v1/models`; a wrong name is a `404` that the UI shows |
| `MaxConcurrency` | `2` | In-flight model requests, shared by the whole site. Use `1` for a local server that queues parallel requests (the queueing time counts against the timeout) |
| `RequestTimeoutSeconds` | `180` | Network timeout of one model request |
| `Temperature`, `TopP`, `MaxOutputTokens` | `0.7`, `0.6`, `2048` | Hy-MT3's recommended values when not configured; a configured value wins |
| `TopK` | not sent | Not an OpenAI field: llama.cpp / vLLM / mlx-lm accept it, strict servers (OpenAI itself) answer `400`. Sent only when set |

### Dedicated translation model (Hy-MT3)

DCC project config object `AppSettings` contents (or local overrides via `Lingua__AI__Endpoint` etc.):

```json
{ "AI": { "Endpoint": "http://<host>:1234/v1", "ModelId": "hy-mt3-7b-mlx" } }
```

- Deploy the model on the endpoint first and check that it appears in `GET /v1/models` of the very `Endpoint` you configured (same host *and* port — a model served on another port of the same machine does not count); until then every AI action fails with a visible `404`.
- Translation always uses a dedicated translation model's official instruction templates: each request carries one entry and one target language, formatted with the Default / Terminology / Personalization / Structured Data 2 (background information) templates from the [Hy-MT3 model card](https://huggingface.co/tencent/Hy-MT3-7B) — context, placeholders, HTML tags, max length and glossary rules become numbered translation tasks, and the language is named in full ("Traditional Chinese", not `zh-TW`). The reply *is* the translation (`<think>` blocks and code fences are stripped). A translation that breaks a blocking rule is regenerated once; if it still does, it is saved as "needs review".
- There is no "general chat model + JSON batches" mode: a dedicated translation model does not follow format instructions and treats extra instructions as text to translate, so the prompt shape is bound to the model type and has no switch.
- Throughput: a run makes `entries × cultures` requests, at most `MaxConcurrency` at a time — 200 entries into 3 cultures is 600 requests. Raise `MaxConcurrency` only if the server really runs requests in parallel.
- The model card's sampling advice for the 7B model is `temperature 0.7, top_p 0.6, top_k 20, repetition_penalty 1.05`. The first two are the defaults; set `TopK` to `20` if the server accepts it. `repetition_penalty` is not an OpenAI field — configure it on the serving side as the model's default generation parameter.

## MCP (AI IDE integration)

The site exposes an MCP endpoint at `/mcp` (HTTP transport) so an AI IDE can create and query entries directly. Tools: `list_entries`, `get_entry`, `upsert_entry`.

- Authentication reuses the **project write key**: the client must send the `X-Lingua-Key` header and every tool takes a `project` argument — a missing key or a key that belongs to another project is rejected, so a key can only operate on its own project. Get or reset the key in the admin UI's "接入密钥" panel.
- IDE configuration:

```json
{
  "mcpServers": {
    "masa-lingua": {
      "url": "http://<host>:62641/mcp",
      "headers": { "X-Lingua-Key": "lingua_sk_<project write key>" }
    }
  }
}
```

- `upsert_entry` checks key-path conflicts before writing and refuses on conflict; it never touches existing translations.
- `/mcp` is excluded from response compression (streamed responses must not be buffered).

## Access model

- Machine-facing **read** endpoints (`/i18n/*`, manifest, glossary, SSE) are anonymous and CORS-open (`Access-Control-Allow-Origin: *`, `ETag` exposed). Deploy on a trusted network; published bundles are public by design.
- The public `/api/v1` machine write endpoints (project create/delete, `import-json`, `export-zip`) have been removed. Manual writes (create project, import JSON, edit/publish, download all cultures ZIP) go through the SSO-protected admin UI; `GET /admin/projects/{project}/export-zip` is protected by the admin SSO policy.
- Missing-key telemetry (`POST /api/v1/telemetry/missing-keys`) and `/mcp` use the per-project **write key** stored in the database (`X-Lingua-Key`); view or reset it in the admin UI's "接入密钥" panel.
- The admin UI (`/`, `/glossary`, `/import-export`) requires SSO login — separate from the machine read endpoints and project write keys.

## CI/CD topology

- **GitHub** hosts the source of truth: PR CI (`pr_run_test_ci.yml`), NuGet publishing on GitHub Release (`package_push_nuget.org.yml`).
- **GitLab** receives a mirror of `main` only (`mirror-gitlab.yml`, triggered by pushes to `main` such as merged PRs; feature-branch pushes are not synced) and runs the deployment pipeline (`.gitlab-ci.yml`): image build → `push-sec` → `push-prd` via the MASA Stack ArgoCD templates.
