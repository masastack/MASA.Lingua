# lingua-sync 命令行

> English summary: `lingua-sync` is a zero-dependency Node 18+ CLI shipped with `@lingua/vue` — `pull` (build-time fallback bundles), `push` (bulk import) and `check` (CI completeness/placeholder/glossary checks). Chinese reference below.

随 `@lingua/vue` 一起提供（`packages/lingua-vue/bin/lingua-sync.mjs`），Node ≥ 18，**不依赖 Vue**
（构建期拉兜底包与前端框架无关）。三个命令：

| 命令 | 作用 |
|---|---|
| `pull` | 把线上**已发布**版本拉到本地目录，写 `lingua.lock.json`（构建期兜底包） |
| `push` | 把存量的 `{culture}.json` 导入平台（**只写草稿**，除非 `--publish`） |
| `check` | 完成度 / 占位符一致性 / 源码 key 扫描 / 术语遵循检查（CI 用，不需要服务端也能跑一半） |

## 运行

安装了 `@lingua/vue` 之后直接跑（CLI 随包发布，`bin` 指向 `lingua-sync.mjs`）：

```bash
npx lingua-sync pull
npx lingua-sync check --remote
```

也可以装成开发依赖并写进 npm scripts：

```jsonc
// package.json
"devDependencies": { "@lingua/vue": "^0.0.1-preview.1" },
"scripts": {
  "i18n:pull": "lingua-sync pull",
  "i18n:check": "lingua-sync check"
}
```

在 Lingua 仓库内开发时可直连源码跑：`node packages/lingua-vue/bin/lingua-sync.mjs <命令>`。

不带子命令、只给 `--endpoint` / `--project` 时按旧用法当作 `pull`。

## 配置

优先级：**命令行参数 > 环境变量 > `lingua.config.json` > 默认值**。

> 一个例外：`cultures` 的解析顺序是 `--cultures` > 配置文件 > `LINGUA_CULTURES`
> （`lib/cli.mjs` 的 `resolveConfig`），环境变量优先级低于配置文件，与其余键相反。

```jsonc
// lingua.config.json（放项目根目录）
{
  "endpoint": "https://lingua.example.com",
  "project": "shop-vue",
  "cultures": ["zh-CN", "en-US", "ja-JP"],   // 可选：只处理这些语种
  "out": "src/locales",                       // 可选：本地语言包目录
  "src": "src",                               // 可选：check 扫描的源码目录
  "defaultCulture": "zh-CN",                  // 可选：项目的默认语种（源文案语种）：check 的基准语种；push 时随第一个文件提交，缺省取 manifest / lingua.lock.json
  "dynamicKeyPrefixes": ["order.status."]     // 可选：动态拼接 key 的前缀白名单
}
```

| 参数 | 环境变量 | 说明 |
|---|---|---|
| `--endpoint` | `LINGUA_ENDPOINT` | 服务地址（不配默认 `http://localhost:5000`） |
| `--project` | `LINGUA_PROJECT` | 项目编码 |
| `--cultures a,b` | `LINGUA_CULTURES` | 只处理这些语种（逗号分隔，也可在配置文件里写成数组） |
| `--default-culture` | — | 项目默认语种（词条源文案的语种）。`check`：完成度的基准语种，缺省按 manifest（`--remote`）或 `lingua.lock.json` 的 `defaultCulture` 推断；`push`：随第一个文件提交给服务端并把该语种的文件排最前，见 [push](#push导入存量语言包) |
| `--key <密钥>` | `LINGUA_WRITE_KEY` | 写密钥，仅 `push` 用：服务端配置了 `Lingua:Distribution:WriteApiKey` 时必填，见 [push](#push导入存量语言包)。**不会**从 `lingua.config.json` 读取 |
| `--out <dir>` | — | 本地语言包目录，默认 `src/locales` |
| `--src <dir>` | — | `check` 扫描的源码目录，默认 `src` |
| `--config <file>` | — | 配置文件，默认 `./lingua.config.json` |

退出码：`0` 成功；`1` 失败（请求出错，或 `check` 未通过）。

## pull：拉取线上已发布版本

```bash
lingua-sync pull
# [lingua-sync] 已写入 src\locales\zh-CN.json（10 条）
# [lingua-sync] 已写入 src\locales\en-US.json（10 条）
# [lingua-sync] 已写入 src\locales\ja-JP.json（10 条）
# [lingua-sync] 完成：版本 33d9032d2836860d，lock 已写入 src\locales\lingua.lock.json
```

- 拉取平台**已发布**的全部语种（`--cultures` 可限定），写到 `--out` 目录，同时写 `lingua.lock.json`
  记录版本指纹、manifest ETag 与各语种 ETag。
- 第二次 `pull` 会带 `If-None-Match`：manifest 304 且 local 文件齐全时直接输出「已是最新版本」并返回，
  不再逐语种请求。
- 用途：作为 Vue 的 `staticBundles`（见 [vue.md](vue.md)）、Blazor Wasm 的 `wwwroot/i18n/` 兜底、或 .NET 项目的 `i18n/` 离线初始包。
- 构建流水线里先 `pull` 再打包，这样产物里的文案和发布版本对应，且平台临时不可用时应用仍能显示。
- 需要「与线上完全一致的快照」时用 `pull`，**不要**用 `GET …/export-zip`——后者导出的是数据库当前编辑状态（含未发布草稿）。

## push：导入存量语言包

```bash
lingua-sync push --dir src/locales      # 只写草稿
lingua-sync push --dir src/locales --default-ns ''   # 顶层扁平 key 归入项目根（发布成 JSON 根级裸 key）
lingua-sync push --dir src/locales --publish         # 导入后立即发布（受发布门禁约束）
lingua-sync push --dir src/locales --default-culture en-US   # 同时指定默认语种（项目还没有词条时才能定）
```

- **目标项目必须已经在平台里存在**，`push` 不会创建项目（对不存在的项目服务端返回 404；脚本化接入可先调
  `POST /api/v1/projects/{项目}?defaultCulture=…` 幂等创建，见 [README](README.md)）。
- 服务端**默认**不对导入设密钥，此时 `push` 不需要任何凭据（项目写密钥只用于服务端 SDK 的缺词上报），能否推送取决于服务端是否可达。
  如果服务端配置了共享写密钥 `Lingua:Distribution:WriteApiKey`（见 [README 的访问策略](README.md)），`push` 必须带上它：

  ```bash
  # 推荐：环境变量（CI 里放进 secret），不会出现在进程列表 / shell 历史里
  LINGUA_WRITE_KEY=... lingua-sync push --dir src/locales
  # 或命令行参数（本机临时使用）
  lingua-sync push --dir src/locales --key ...
  ```

  没带返回 `HTTP 401`、密钥不对返回 `HTTP 403`，报错信息里会提示怎么补。密钥只来自 `--key` / `LINGUA_WRITE_KEY`，
  **不要**写进会提交到仓库的 `lingua.config.json`（CLI 也不会读那里）。这把共享密钥不是项目的写密钥，两者不通用。
- 顶层扁平 key 的归属命名空间由 `--default-ns` 决定，**默认 `common`**。平铺错误码这类要发布成
  JSON 根级裸 key 的词条，必须显式传 `--default-ns ''`（留空 = 项目根）——放进 `common` 会发布成嵌套对象，平铺 key 永远命不中。
- **默认语种与导入顺序**：配置了 `--default-culture`（或配置文件的 `defaultCulture`）时，`push` 会把它的文件**排在最前**，
  其余按文件名字母序，并且只在**第一个**请求里带上 `defaultCulture`。项目还没有词条就直接定为该默认语种；与项目现有默认语种相同是空操作；
  项目已有词条且不一致 → `HTTP 409`，**本次不写入任何数据**，报错里会写明服务端当前的默认语种。没配置就不带这个参数，沿用服务端现有默认语种
  （新建项目是 `zh-CN`），文件按字母序。目录里没有默认语种的文件时 `push` 会先提示一次。
- **导入顺序不影响结果**：先导入非默认语种、后补默认语种，已导入的译文不会被标成待复核（服务端只在补齐源文案时对齐基线）。
  日志里会看到「为 N 条词条补齐了源文案」；全部导完后若仍有词条没有默认语种的源文案，会提示一次，补导入对应文件即可。
- `--publish` 只在导入顺序的**最后一个**文件上生效（多语种时前面几个文件只导入）。
- 导入请求体上限 10MB（单个语种文件超限服务端返回 413），超大文件请拆分。
- 导入一律按「已审核」入库；占位符 / 长度 / HTML / 术语校验只做统计提示（导入结果里的 `flaggedIssues` 条数），
  `--publish` 时发布门禁拦截就只导入不发布，并输出 `publishBlockedReason`。
- 导入一个平台还没有的语种文件，会自动把这个语种加到项目的语种里（`LinguaCultures.Resolve` 校验，`en-us` / `zh_CN`
  这类写法会规范回已有代码，不会凭空造语种）。

## check：完成度与一致性检查

```bash
lingua-sync check                      # 检查本地 src/locales（先 pull 过）
lingua-sync check --remote             # 直接检查线上版本，不落盘
lingua-sync check --min-coverage 95    # 任一非默认语种完成度低于 95% 即失败
lingua-sync check --strict             # 有警告也算失败
```

做的事：

1. **完成度**：以默认语种为基准，统计每个语种缺了多少条。
2. **占位符一致性**：`{name}` / `{0}` / `{count, plural, …}` / `%s` 在译文里必须与源文案一致，不一致是**错误**。
3. **源码 key 扫描**（`--no-scan` 关闭）：扫 `src` 下 `.vue/.ts/.tsx/.js/.jsx/.mjs/.cjs/.cs/.razor/.cshtml`，
   识别 `$t('…')`、`t("…")`、`i18n.global.t(…)`、`L["…"]`、`Localizer["…"]` 等写法。
   代码里用到但默认语种里没有 → **错误**；默认语种里有但代码没引用 → 警告。
   模板字符串 `` `order.${status}` ``、拼接 `'order.' + x`、`$"order.{x}"` 会退化成前缀，避免误报；
   变量传 key（`t(keyVar)`）识别不到，用 `dynamicKeyPrefixes` 配前缀白名单。
4. **术语检查**：配了项目时默认会拉 `GET /api/v1/projects/{code}/glossary` 做检查（禁止翻译 / 标准译法 / 可接受变体 /
   禁用译法，与发布门禁同一套判定），违规算**错误**。连不上服务时跳过并提示；`--glossary` 强制检查（拉取失败即报错），
   `--no-glossary` 关闭。

输出形如：

```
[lingua-sync] 默认语种 zh-CN，共 3 个语种，扫描 42 个源文件，用到 87 个字面量 key
  en-US    完成度 100.0%  (101/101)  术语遵循 100% (12/12)
  ja-JP    完成度  98.0%  (99/101)  术语遵循  92% (11/12)
  警告 ja-JP 缺少 2 条译文（完成度 98.0%）：RoleNotExist、UserNotExist
[lingua-sync] 检查通过（1 个警告）。
```

## 验证过什么

对本地 Lingua 服务、在一个含 `src/App.vue` 的目录下实际运行：

- `pull` 写出三个语种文件和 `lingua.lock.json`；再次 `pull` 因 manifest 304 直接返回「已是最新版本」；
- `push` 导入成功并写库，`--default-ns ''` 的平铺 key 发布在 JSON 根级；
- `check` 在本地文件与 `--remote` 两种模式下都能给出完成度与 key 扫描结果。

`packages/lingua-vue/test/` 下有 `analyze.test.mjs` 与 `glossary.test.mjs` 覆盖检查逻辑的纯函数部分
（`node --test`）。**没有验证**：CI 里接真实仓库跑 `check` 的完整流水线。
