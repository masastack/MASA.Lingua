# 部署

> [English](deployment.md) · [返回文档目录](README.md)

Lingua 服务端的生产部署清单。客户端 SDK 的部署见[接入指南](integration/README.md)。

## 要求

| 项 | 要求 | 说明 |
|---|---|---|
| 运行时 | .NET 10 | 服务端依赖闭包（`Server` / `Storage.*` / `AI`）单目标 net10 |
| 数据库 | PostgreSQL（唯一支持） | 连接串来自 `Lingua:Database:ConnectionString`（或 `ConnectionStrings:LinguaDb`） |
| 副本数 | **单实例** | 发布缓存、manifest 统计与 SSE 广播都是进程内状态；多副本会静默出错（见[架构](architecture.zh-CN.md#单实例约束)） |
| 发布产物目录 | `Lingua:BundleDirectory`（默认 `{ContentRoot}/App_Data/i18n`） | 只用于重启恢复，不对公网暴露（`/i18n/*` 永远走分发端点） |
| 管理后台认证 | SSO 强制登录 | `Auth:ClientId` + DCC（`DCC` 段，MasaStackConfig 自动解析 SSO 域名），任一缺失即启动失败；`Auth:Authority` 仅限测试/离线调试覆盖 |
| HTTPS | 管理后台必须 | 在 ingress 终止 TLS + `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` |

凭据不入仓库：仓库内各 appsettings 的数据库连接串与 DCC Redis 密码一律留空，部署时用环境变量注入（`Lingua__Database__ConnectionString`、`DCC__RedisOptions__Password`），本地开发用 `dotnet user-secrets` 提供。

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

管理后台的「AI 补全」「AI 重新翻译」会调用 `Lingua:AI` 配置的 OpenAI 兼容 Chat Completions 端点（环境变量 `Lingua__AI__*`）。调用失败一律带着模型、主机与原因显示出来，不写入任何译文，也不会用本地内容兜底。

| 配置项 | 默认值 | 说明 |
|---|---|---|
| `Endpoint` | `https://api.openai.com/v1` | 任意 OpenAI 兼容服务的根地址（vLLM、llama.cpp、Docker Model Runner、Ollama `/v1` 等） |
| `ModelId` | `gpt-4o-mini` | 以服务端 `/v1/models` 列出的名字为准；名字对不上是 404，界面会直接显示 |
| `PromptMode` | `Chat` | `Chat`：通用对话模型，词条按 JSON 批量发送。`Translation`：专用翻译模型（如 Hy-MT3），一条词条 × 一个语种一次请求，使用模型官方提示模板 |
| `BatchSize` | `20` | `Chat` 模式每次请求携带的词条数；`Translation` 模式不起作用 |
| `MaxConcurrency` | `2` | 同时在途的模型请求数，整站共享。会把并发请求排队的本地服务请设为 `1`（排队时间也算进超时） |
| `RequestTimeoutSeconds` | `180` | 单次模型请求的网络超时 |
| `Temperature`、`TopP`、`MaxOutputTokens` | 不发送（`Translation` 模式：`0.7`、`0.6`、`2048`） | 配置了或由 `Translation` 默认值提供时才随请求发送 |
| `TopK` | 不发送 | 不是 OpenAI 标准字段：llama.cpp / vLLM / mlx-lm 认得，严格校验的服务（如 OpenAI 官方）会返回 400。只在配置时发送 |

### 专用翻译模型（Hy-MT3）

```json
{ "Lingua": { "AI": { "Endpoint": "http://<host>:1234/v1", "ModelId": "hy-mt3-7b-mlx", "PromptMode": "Translation" } } }
```

- 先在端点上部署该模型，并确认它出现在所配置端点自己的 `GET /v1/models` 里（主机和端口都要一致——同一台机器另一个端口上的模型不算）；在此之前所有 AI 操作都会以可见的 404 失败。
- `Translation` 模式下每次请求只带一条词条、一个目标语种，按 [Hy-MT3 模型卡](https://huggingface.co/tencent/Hy-MT3-7B)里的 Default / Terminology / Personalization 模板组织：上下文、占位符、HTML 标签、最大长度与术语规则写成编号的翻译任务，目标语言写全称（"Traditional Chinese"，而不是 `zh-TW`）。回复即译文（会剥掉 `<think>` 块与代码围栏）。违反阻断级规则的译文会重新生成一次，仍不合格就以「待复核」入库。
- 吞吐：一次操作会发出 `词条数 × 语种数` 次请求，同一时刻最多 `MaxConcurrency` 个——200 条词条补 3 个语种就是 600 次请求。只有服务端真的并行处理请求时才值得调大 `MaxConcurrency`。
- 模型卡对 7B 的采样建议是 `temperature 0.7、top_p 0.6、top_k 20、repetition_penalty 1.05`：前两项是 `Translation` 模式的默认值；服务端接受 `top_k` 时可把 `TopK` 设为 `20`；`repetition_penalty` 不是 OpenAI 字段，请在服务端按模型的默认生成参数配置。

## 访问模型

- 机器**读**端点（`/i18n/*`、manifest、术语库、SSE）匿名且 CORS 全开（`Access-Control-Allow-Origin: *`，暴露 `ETag`）。请部署在受控网段；发布产物公开是设计决定。
- **写**端点独立控制：项目创建/删除与导入靠网段管控（端口不要对公网开放），缺词上报要求项目写密钥、是唯一带鉴权的机器端点。
- 管理后台（`/`、`/glossary`、`/import-export`）强制 SSO 登录——与机器端点是两套体系。

## CI/CD 拓扑

- **GitHub** 是源仓库：PR CI（`pr_run_test_ci.yml`）、GitHub Release 触发 NuGet 发布（`package_push_nuget.org.yml`）。
- **GitLab** 只接收 `main` 的镜像（`mirror-gitlab.yml`，由 `main` 的推送触发、即 PR 合并后触发一次，普通分支推送不同步）并执行部署流水线（`.gitlab-ci.yml`）：镜像构建 → `push-sec` → `push-prd`，走 MASA Stack 的 ArgoCD 模板。
