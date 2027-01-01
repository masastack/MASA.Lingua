# 部署

> [English](deployment.md) · [返回文档目录](README.md)

Lingua 服务端的生产部署清单。客户端 SDK 的部署见[接入指南](integration/README.md)。

## 要求

| 项 | 要求 | 说明 |
|---|---|---|
| 运行时 | .NET 10 | 服务端依赖闭包（`Server` / `Storage.*` / `AI`）单目标 net10 |
| 数据库 | PostgreSQL（唯一支持） | DCC 分支由公共配置 `$public.DefaultConfig` 的 `CONNECTIONSTRING` + `SUFFIX_IDENTITY` 经 `MasaStackConfig.GetConnectionString("lingua")` 生成；离线/测试用本地 `Lingua:Database:ConnectionString`（或 `ConnectionStrings:LinguaDb`） |
| 副本数 | **单实例** | 发布缓存、manifest 统计与 SSE 广播都是进程内状态；多副本会静默出错（见[架构](architecture.zh-CN.md#单实例约束)） |
| 发布产物目录 | `Lingua:BundleDirectory`（默认 `{ContentRoot}/App_Data/i18n`） | 只用于重启恢复，不对公网暴露（`/i18n/*` 永远走分发端点） |
| 管理后台认证 | SSO 强制登录 | `Auth:ClientId` + DCC（`DCC` 段，MasaStackConfig 自动解析 SSO 域名），任一缺失即启动失败；`Auth:Authority` 仅限测试/离线调试覆盖 |
| HTTPS | 管理后台必须 | 在 ingress 终止 TLS + `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` |

凭据与内网地址不入仓库：仓库内只保留一个 `appsettings.json`，其中只保留非敏感的 DCC 应用标识与端点默认值，不包含数据库连接串、DCC Redis 主机/端口/库号，也不包含 `RedisOptions:Password`、`ConfigObjectSecret`、`Secret`、`PublicSecret` 等密钥字段。DCC 引导配置直接复用线上平台标准 ConfigMap `masastack`（注入环境变量 `REDIS` 与 `DCC_SECRET`）；本地开发运行 `scripts/init-dev-secrets.ps1` 写入 .NET User Secrets，或手动 `dotnet user-secrets set ... --project src/MASA.Lingua.Server`。

## 配置来源（DCC）

- **DCC 分支**（未配置 `Auth:Authority` 时）：
  - **数据库连接串**：由 `MasaStackConfig.GetConnectionString("lingua")` 从 DCC 公共配置 `$public.DefaultConfig` 生成。`CONNECTIONSTRING` 必须为 PostgreSQL 模型（`DbType: "PostgreSql"`，含 `Server`/`Port`/`UserId`/`Password`），库名按 `SUFFIX_IDENTITY` 拼为 `lingua` 或 `lingua_<suffix>`（如 `lingua_staging`）。`CONNECTIONSTRING` 缺失、无法解析或结果为空会在启动期报错。
  - **AI 配置**：来自 DCC 项目配置对象 `AppSettings`（`DCC:AppId` 为 `lingua_server`，`DCC:ConfigObjects` 含 `AppSettings`；按 `Environment`/`Cluster` 发布），结构为 `{ "AI": { "Endpoint": "...", "ModelId": "...", ... } }`，启动时映射到宿主 `Lingua` 配置节。本地环境变量 `Lingua__AI__*` 或 User Secrets 可覆盖 AI 配置。
  - **DCC 引导配置直接读取平台标准 ConfigMap `masastack`**（必须作为环境变量注入 Deployment）：`REDIS` JSON（`RedisHost`/`RedisPort`/`RedisDb`/`RedisPassword`）用于构建 DCC Redis 连接，`DCC_SECRET` 用作 `ConfigObjectSecret` / `PublicSecret`。`Environment` 优先取 `MASA_ENVIRONMENT`、其次取 `ASPNETCORE_ENVIRONMENT`（与平台 SDK 默认解析一致），`Cluster` 默认 `Default`；Lingua 只保留 `DCC:ManageServiceAddress`、`DCC:AppId`、`DCC:ConfigObjects`、`DCC:RedisOptions:SyncTimeout` 等非敏感默认值，不再读取 `DCC__RedisOptions__*` / `DCC__ConfigObjectSecret`，只需额外配置 `ASPNETCORE_ENVIRONMENT`、`ASPNETCORE_FORWARDEDHEADERS_ENABLED` 等应用变量。
- **离线/测试分支**（设置 `Auth:Authority` 跳过 DCC）：数据库连接串来自环境变量/User Secrets 的 `Lingua__Database__ConnectionString`（或 `ConnectionStrings__LinguaDb`），AI 配置同样可用 `Lingua__AI__*` 覆盖。
- **发布顺序**：先在 DCC 确认目标环境的公共配置 `CONNECTIONSTRING`/`SUFFIX_IDENTITY` 并发布项目配置对象 `AppSettings`，同时确认 Deployment 已注入含 `REDIS` 与 `DCC_SECRET` 的 `masastack` ConfigMap，再部署/重启新镜像；否则 DCC 引导会启动失败。
- **凭据轮换**：移除仓库明文不会撤销已泄露凭据。需轮换历史中出现过的 PostgreSQL 与 DCC Redis 密码，并评估轮换 `ConfigObjectSecret`；PostgreSQL 新密码写入 DCC 公共配置 `CONNECTIONSTRING` 会影响使用同一公共配置的平台服务，请与平台/运维协调窗口，并确认 `SUFFIX_IDENTITY` 指向正确库。本地 `scripts/init-dev-secrets.ps1` 写入 User Secrets 的值仅用于离线调试/`dotnet ef` 设计时。

## 容器镜像

[Dockerfile](../src/MASA.Lingua.Server/Dockerfile) 面向生产：

- 非 root 运行，钉住 **UID 1000**（`appuser`），对齐运维挂卷属主惯例。
- `/data` 下内置可写目录（权限 `1777`，任意运行 UID 可写）：

| 路径 | 用途 | 持久化 |
|---|---|---|
| `/data/i18n` | 已发布产物（env `Lingua__BundleDirectory`） | 可丢弃——容器重建后从数据库快照补回 |
| `/data/dataprotection` | DataProtection 密钥环（认证 Cookie、OIDC 状态） | **必须挂卷**——不挂则容器重建后全员登出 |
| `/data/logs` | 文件日志 + 崩溃记录（`crash.log`） | 建议挂卷，重启后可回溯 |
| `/data/dumps` | 未处理异常的 minidump（`DOTNET_DbgMiniDump*`） | 建议挂卷 |

- 支持 `readOnlyRootFilesystem: true`：把上述路径挂成卷/`emptyDir`（K8s 用 `fsGroup` 处理卷属主）。
- 端口：**8080**（HTTP）与 8081（HTTPS），来自 `ASPNETCORE_HTTP_PORTS` / `ASPNETCORE_HTTPS_PORTS`。
- 上述路径分别由 `Lingua:BundleDirectory`、`DataProtection:KeysDirectory`（镜像内置 `/data/dataprotection`）、`Lingua:LogsDirectory`（镜像内置 `/data/logs`）配置。DataProtection 目录不可写时启动期 fail fast；卷内旧运行 UID 遗留的不可读密钥文件会被自动跳过并告警（`chown 1000:1000` 或删除即可），不影响登录。

## HTTPS 与转发头

管理后台 OIDC 的 correlation/nonce Cookie 带 `Secure` 标记——纯 HTTP 下浏览器拒收，**登录无法完成**。设置：

```yaml
env:
  - name: ASPNETCORE_FORWARDEDHEADERS_ENABLED
    value: "true"   # 让应用采纳 ingress 的 X-Forwarded-Proto
```

80→443 跳转由边缘（ingress-nginx 默认 `ssl-redirect: true`）完成。容器内发现不了 https 端口而需要兜底时，设 `ASPNETCORE_HTTPS_PORT=443`。

## 内存与韧性

镜像内置针对导入/发布内存尖峰调优的 GC 配置：

```dockerfile
ENV DOTNET_GCHeapHardLimitPercent=50   # 堆硬上限钉在 cgroup limit 的一半——宁可 GC 多跑，不做无痕死亡
ENV DOTNET_GCDynamicAdaptationMode=0   # DAC 启发式在尖峰式分配下反应滞后
```

未处理异常会在 `/data/dumps` 产 minidump、在 `/data/logs` 产 `crash.log`；文件日志按天滚动（保留 14 份、单份 50MB 上限），事故回放不随 Pod 重启丢失。

## AI 翻译（可选）

管理后台的「AI 补全」「AI 重新翻译」会调用 `Lingua:AI` 配置的 OpenAI 兼容 Chat Completions 端点（DCC 项目配置对象 `AppSettings` 的 `AI` 节，映射为 `Lingua:AI`，本地可用环境变量 `Lingua__AI__*` 覆盖）。调用失败一律带着模型、主机与原因显示出来，不写入任何译文，也不会用本地内容兜底。

| 配置项 | 默认值 | 说明 |
|---|---|---|
| `Endpoint` | `https://api.openai.com/v1` | 任意 OpenAI 兼容服务的根地址（vLLM、llama.cpp、Docker Model Runner、Ollama `/v1` 等） |
| `ModelId` | `hy-mt3-7b-mlx` | 以服务端 `/v1/models` 列出的名字为准；名字对不上是 404，界面会直接显示 |
| `MaxConcurrency` | `2` | 同时在途的模型请求数，整站共享。会把并发请求排队的本地服务请设为 `1`（排队时间也算进超时） |
| `RequestTimeoutSeconds` | `180` | 单次模型请求的网络超时 |
| `Temperature`、`TopP`、`MaxOutputTokens` | `0.7`、`0.6`、`2048` | 不配置时取 Hy-MT3 官方推荐值；配置了以配置为准 |
| `TopK` | 不发送 | 不是 OpenAI 标准字段：llama.cpp / vLLM / mlx-lm 认得，严格校验的服务（如 OpenAI 官方）会返回 400。只在配置时发送 |

### 专用翻译模型（Hy-MT3）

DCC 项目配置对象 `AppSettings` 内容（本地覆盖用 `Lingua__AI__Endpoint` 等环境变量）：

```json
{ "AI": { "Endpoint": "http://<host>:1234/v1", "ModelId": "hy-mt3-7b-mlx" } }
```

- 先在端点上部署该模型，并确认它出现在所配置端点自己的 `GET /v1/models` 里（主机和端口都要一致——同一台机器另一个端口上的模型不算）；在此之前所有 AI 操作都会以可见的 404 失败。
- 翻译固定走专用翻译模型的官方指令模板：每次请求只带一条词条、一个目标语种，按 [Hy-MT3 模型卡](https://huggingface.co/tencent/Hy-MT3-7B)里的 Default / Terminology / Personalization / Structured Data 2（背景信息）模板组织——上下文、占位符、HTML 标签、最大长度与术语规则写成编号的翻译任务，目标语言写全称（"Traditional Chinese"，而不是 `zh-TW`）。回复即译文（会剥掉 `<think>` 块与代码围栏）。违反阻断级规则的译文会重新生成一次，仍不合格就以「待复核」入库。
- 没有「通用对话模型 + JSON 批量」模式：专用翻译模型不遵循格式指令，多余的指令会被当成待翻译文本，因此提示词形态与模型类型绑定，不提供开关。
- 吞吐：一次操作会发出 `词条数 × 语种数` 次请求，同一时刻最多 `MaxConcurrency` 个——200 条词条补 3 个语种就是 600 次请求。只有服务端真的并行处理请求时才值得调大 `MaxConcurrency`。
- 模型卡对 7B 的采样建议是 `temperature 0.7、top_p 0.6、top_k 20、repetition_penalty 1.05`：前两项是默认值；服务端接受 `top_k` 时可把 `TopK` 设为 `20`；`repetition_penalty` 不是 OpenAI 字段，请在服务端按模型的默认生成参数配置。

## MCP（AI IDE 直连）

站点在 `/mcp` 暴露 MCP 端点（HTTP transport），让 AI IDE 直接建词条、查词条。工具：`list_entries`、`get_entry`、`upsert_entry`。

- 鉴权复用**项目写密钥**：客户端必须带 `X-Lingua-Key` 请求头，且每个工具都带 `project` 参数——缺密钥或密钥与项目不匹配一律拒绝，所以一把密钥只能操作它自己的项目。密钥在管理后台「接入密钥」面板查看或重置。
- IDE 配置示例：

```json
{
  "mcpServers": {
    "masa-lingua": {
      "url": "http://<host>:62641/mcp",
      "headers": { "X-Lingua-Key": "lingua_sk_<项目写密钥>" }
    }
  }
}
```

- `upsert_entry` 落库前先查键路径冲突，有冲突直接拒绝；它不改动任何已有译文。
- `/mcp` 排除在响应压缩之外（流式响应不能被缓冲）。

## 访问模型

- 机器**读**端点（`/i18n/*`、manifest、术语库、SSE）匿名且 CORS 全开（`Access-Control-Allow-Origin: *`，暴露 `ETag`）。请部署在受控网段；发布产物公开是设计决定。
- 公开 `/api/v1` 机器写端点（项目创建/删除、`import-json`、`export-zip`）已移除。人工写操作（创建项目、导入 JSON、编辑/发布、下载全语种 ZIP）统一走管理后台 SSO；`GET /admin/projects/{project}/export-zip` 受管理后台 SSO 策略保护。
- 缺词上报（`POST /api/v1/telemetry/missing-keys`）与 `/mcp` 工具使用数据库中的**项目写密钥**（`X-Lingua-Key`）；每个项目一把，在管理后台「接入密钥」面板查看/重置。
- 管理后台（`/`、`/glossary`、`/import-export`）强制 SSO 登录——与机器读端点/项目写密钥是不同体系。

## CI/CD 拓扑

- **GitHub** 是源仓库：PR CI（`pr_run_test_ci.yml`）、GitHub Release 触发 NuGet 发布（`package_push_nuget.org.yml`）。
- **GitLab** 只接收 `main` 的镜像（`mirror-gitlab.yml`，由 `main` 的推送触发、即 PR 合并后触发一次，普通分支推送不同步）并执行部署流水线（`.gitlab-ci.yml`）：镜像构建 → `push-sec` → `push-prd`，走 MASA Stack 的 ArgoCD 模板。
