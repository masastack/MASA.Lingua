# 快速开始

> [English](quickstart.md) · [返回文档目录](README.md)

从空库到读取一条已发布、已被客户端消费的译文——大约 5 分钟。本文走匿名**只读**机器 API；公开的项目创建/删除、`import-json`、`export-zip` 写端点已移除，实际创建、导入、编辑与发布在管理后台（SSO 登录）完成。

## 1. 启动 PostgreSQL 与服务端

```bash
# PostgreSQL（唯一支持的数据库）
docker run -d --name lingua-pg \
  -e POSTGRES_PASSWORD=lingua -e POSTGRES_DB=lingua \
  -p 5432:5432 postgres:16
```

```bash
# Lingua 服务端（仓库内本地运行；需要 .NET 10 SDK）
dotnet run --project src/MASA.Lingua.Server -- \
  Lingua__Database__ConnectionString="Server=localhost;Port=5432;User Id=postgres;Password=lingua;Database=lingua;" \
  Auth__Authority=https://sso.invalid \
  Auth__ClientId=local
```

`Auth__Authority` 覆盖会跳过 MASA Stack 的 DCC/SSO 解析，进程可以在没有 MASA Stack 部署的环境启动（管理后台登录不可用，下面只使用匿名读端点）。真实 MASA Stack/DCC 部署见 [部署文档](deployment.zh-CN.md)。

HTTP 端口来自 [launchSettings.json](../src/MASA.Lingua.Server/Properties/launchSettings.json)：`http://localhost:62641`。

> 空库首次启动会自动播种并引导发布三个示例项目（`auth-web-staging`、`auth-sso-staging`、`shop-vue`），可以直接读取。

## 2. 读取已发布的语言包

```bash
curl -i http://localhost:62641/i18n/shop-vue/en-US.json
# HTTP 200，带强 ETag；用返回的 ETag 重发 If-None-Match 得到 304

curl http://localhost:62641/api/v1/projects/shop-vue/manifest
# 版本指纹 + 已发布语种 + 默认语种

curl http://localhost:62641/api/v1/projects/shop-vue/glossary
# 生效术语库（全局 + 项目）
```

`shop-vue` 是内置示例项目（支持 `zh-CN` / `en-US` / `ja-JP`），带词条矩阵示例、占位符与长度约束。其余读端点：

- `GET /api/v1/bundles/{project}/{culture}`：与 `/i18n/{project}/{culture}.json` 相同的兼容路径，支持 `?format=flat`
- `GET /api/v1/stream?project={project}`：SSE 发布事件通知（15s 心跳）

## 3. 客户端消费

### ASP.NET Core（net8.0 / net10.0）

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

然后按标准 `IStringLocalizer` 写法取词（示例 key 来自 `shop-vue` 的 `order` 命名空间）：

```csharp
L["order:submitBtn", new { count = 3 }]
```

`:` 与 `.` 分隔符等价。SDK 把 `{culture}.json` 同步进内存与本地目录，SSE 发布事件触发热更新，另有固定间隔轮询兜底。

### Vue 3 + vue-i18n

```bash
npm i @lingua/vue vue-i18n
```

```ts
import { createLingua, startHotUpdate } from '@lingua/vue';
// 完整初始化见：docs/integration/vue.md
```

### 其他客户端

| 客户端 | 指南 |
|---|---|
| MASA Framework `I18n.T` | [docs/integration/aspnetcore.md](integration/aspnetcore.md#masa-framework-i18n-桥接) |
| Masa.Blazor `T()` | [docs/integration/aspnetcore.md](integration/aspnetcore.md#masa-blazor-接入) |
| .NET MAUI / WPF | [docs/integration/maui.md](integration/maui.md) |
| CI 检查 / 拉取发布产物（`lingua-sync pull` / `check`） | [docs/integration/cli.md](integration/cli.md) |

## 4. 创建与编辑（管理后台 SSO）

创建项目、导入 JSON、编辑词条、发布与下载全语种 ZIP 都在管理后台（`/`、`/import-export` 等，强制 SSO 登录）完成。接入真实 MASA Stack 时去掉 `Auth__Authority` 覆盖，按 [部署文档](deployment.zh-CN.md) 配置 DCC 公共配置（数据库连接串 `CONNECTIONSTRING`）与 DCC 项目配置对象 `AppSettings`（AI 与项目配置），在 MASA Auth 注册 OIDC 客户端后打开 `https://<host>/`。

## 下一步

- [架构](architecture.zh-CN.md)——产物如何编译、发布与分发
- [部署](deployment.zh-CN.md)——生产清单（DCC 配置、HTTPS、持久化、单实例约束）
- [接入指南](integration/README.md)——各端 SDK 细节与经过验证的示例