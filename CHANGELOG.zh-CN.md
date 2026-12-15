# 更新日志

MASA.Lingua 的所有显著变更记录于此。格式遵循 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/)，版本遵循 [SemVer](https://semver.org/)。

[English](CHANGELOG.md)

## [Unreleased]

### 新增

- 可选的共享写密钥 `Lingua:Distribution:WriteApiKey`（环境变量 `Lingua__Distribution__WriteApiKey`）。配置后，写类端点——`POST` / `DELETE /api/v1/projects/{project}`、`import-json`、`export-zip`——必须携带匹配的 `X-Lingua-Key` 请求头（缺失 `401`、不匹配 `403`，常量时间比较）。留空或全是空白（默认）保持原来的匿名行为。读端点与缺词上报不受影响；它与「每个项目一把」的项目写密钥是两套密钥。请使用足够长的随机值并通过环境变量注入，不要写进会提交的 `appsettings`。
- `lingua-sync push --key <密钥>` / `LINGUA_WRITE_KEY` 携带共享写密钥。CLI 刻意不从 `lingua.config.json` 读取；遇到 `401` / `403` 时报错会提示如何提供或修正。
- `GET /admin/projects/{project}/export-zip`：管理后台的「下载全语种 ZIP」按钮改指向这里。它受管理后台的 SSO 策略保护（匿名请求 302 到 `/login`）——浏览器导航发不了 `X-Lingua-Key`，否则一配置 `WriteApiKey` 管理员反而下载不了。脚本仍可用 `/api/v1/.../export-zip`。
- `StaticBundlePublisher.DeleteProjectAsync`：一次调用完成「删项目 + 清理发布状态」，删除端点改用它，两步不会再各自漂移。
- `LinguaCultureFiles.IsSafeCultureName`（`MASA.Lingua.SDK.Abstractions`）：语种名作为文件名的统一安全规则，MAUI 与 ASP.NET Core SDK 共用。
- `LinguaLocalizer`（`MASA.Lingua.SDK.Maui`）可选接收 `ILogger<LinguaLocalizer>`（`AddLinguaMaui` 自动从容器取），每次同步失败记一条 Warning。
- 键路径冲突现在在**产生的当下**就会被发现，而不只是发布时才拦：根 key 与同名命名空间撞车（`Confirm` 对 `Confirm.*`）时，缺词上报会跳过（写进去就会破坏嵌套产物），管理后台「新增词条」对话框会提示，`import-json` 会在响应里用 `pathConflictCount` / `pathConflicts` 报告（只列本次导入新引入的冲突）。新增 `IEntryCatalog.FindKeyPathConflictsAsync`（默认实现返回空）、`KeyPathIndex`、`JsonImportResult.PathConflicts` / `PathConflictCount`。
- 发布检查新增不阻断的 `Warnings`，在管理后台展示：被发布策略放行的键路径冲突。
- `LinguaKeys`（`MASA.Lingua.Core`）：命名空间编码与词条 Key 的唯一比较规则（`OrdinalIgnoreCase`；比较器、供数据库查询用的 `Fold`）。`import-json` 会把上传文件内仅大小写不同的重复词条用 `caseDuplicateCount` / `caseDuplicates`（`JsonImportResult.CaseDuplicates` / `CaseDuplicateCount`）报告，`lingua-sync push` 会打印出来。
- 快照内容格式升到 v2，同时保存每个语种的嵌套**与**扁平产物（`SnapshotContentCodec.Pack` / `UnpackBundles`、`BundleCompiler.FromPublishedBytes(project, culture, nested, flat)`）；发布目录在 `{culture}.json` 旁多一个 `{culture}.flat.json`。旧版本写下的快照与目录仍可读取，见「修复」。
- **创建 / 导入时直接指定默认语种。** `POST /api/v1/projects/{project}?defaultCulture=` 用该语种作为源文案语种创建新项目（它排在项目语种列表首位），`import-json?defaultCulture=` 则给还没有任何词条的已有项目设定它。两者在值已经一致时都是空操作；项目已有词条或默认语种不同返回 `409`（带当前 `defaultCulture`，不写入任何数据）；语种代码不合法返回 `400`。管理后台遵循同一规则：创建横幅与导入页都有默认语种选择（项目有了词条后只读）；导入页还支持**一次选多个文件**（语种按文件名识别、可手动改），并先导入默认语种的文件。`lingua-sync push --default-culture`（或 `lingua.config.json` 的 `defaultCulture`）随第一个文件提交，并把默认语种的文件排在最前。新增 `DefaultCultureConflictException`（`LinguaValidationException` 的子类）、`ProjectOverview.HasEntries`，以及 `JsonImportResult.DefaultCulture` / `DefaultCultureChanged` / `SourceFilled` / `SourceUnknownEntries`（`import-json` 响应同样返回，`push` 会打印）。
- **AI 翻译支持专用翻译模型（Hy-MT3）。** 新增 `Lingua:AI:PromptMode`：`Chat`（默认，即此前的行为）或 `Translation`。`Translation` 模式一条词条 × 一个语种发一次请求，只使用模型官方的提示模板——Default、必须译为的术语走 Terminology、上下文 / 占位符 / HTML 标签 / 最大长度与其余术语规则走 Personalization——目标语言写全称（新增 `AiLanguageNames.For`：`zh-TW` / `zh-HK` / `Hant` 为 "Traditional Chinese"，模型卡列出的 102 种语言都用模型卡的叫法）。回复即译文（会剥掉 `<think>` 块与代码围栏，被截断的思考块不会被当成译文）；违反阻断级规则的译文会重新生成一次。此模式下 `BatchSize` 不起作用，超时提示改为指向 `RequestTimeoutSeconds` / `MaxConcurrency`。新增采样选项 `Temperature`、`TopP`、`TopK`、`MaxOutputTokens`，只在配置时才发送；`Translation` 模式默认取 Hy-MT3 推荐的 `0.7` / `0.6` / `2048`。`TopK` 没有默认值，因为它不是 OpenAI 字段——`Microsoft.Extensions.AI` 不映射 `ChatOptions.TopK`，这里通过 OpenAI SDK 的原生选项把它补进请求体。`DeterministicTranslationValidator.ExtractHtmlTags` 改为公开。详见[部署指南](docs/deployment.zh-CN.md#ai-翻译可选)。
- **多行译文在侧栏抽屉里编辑。** 含换行的译文在矩阵格子里是只读的（单行输入框会把换行压扁）；点击这个格子或在其中按 Enter，会打开侧栏抽屉，集中编辑各语种译文（支持多行）与词条上下文；只保存改过的部分——一个事务、状态为已审核；这一行其它格子里未保存的草稿会带进抽屉。单行译文仍直接在格子里改，没有单独的行尾「编辑」按钮。
- `MasaParameterGuardTests`：`.razor` 里给 Masa.Blazor 组件传了它没有的参数时测试失败（Blazor 会把它静默渲染成 HTML 属性，不报任何错）。
- **AI IDE 直连建词条（MCP）。** 站点新增 `/mcp` 端点（`ModelContextProtocol.AspNetCore`，HTTP transport），暴露三个工具：`list_entries`（按命名空间 / 关键字查词条）、`get_entry`（查单条）、`upsert_entry`（创建或更新词条的源文案、上下文说明与最大长度，不动已有译文）。鉴权复用项目写密钥 `X-Lingua-Key`：每个工具都带 `project` 参数，缺密钥或密钥与项目不匹配一律拒绝，因此一把密钥只能操作它自己的项目（密钥的权限范围因此从「只能上报缺词」扩大到「创建 / 更新词条」）。`upsert_entry` 落库前先查键路径冲突，有冲突直接拒绝并返回冲突描述。新增 `IEntryCatalog.QueryEntriesAsync`（过滤在数据库里完成的轻量查询，最多 200 条）与 `EntryQueryResult` / `EntryTranslationResult`。非 Development 下 `/mcp` 排除在响应压缩之外（流式响应不能被缓冲）。
- **词条上下文说明改用官方「背景信息」模板。** 只有上下文、没有其他约束时，提示词逐字使用 Hy-MT3 模型卡的 Structured Data 2 模板（`[Background Information]` + 翻译指令 + `[Source Text]`）；与术语 / 占位符 / 长度等约束并存时仍走 Personalization，但上下文任务措辞对齐官方（`Take the following background information into consideration: …`）。此前用的是自造句式 `Take the following context into account`。
- **上下文说明的写法与分工。** 上下文写成给 AI 的补充说明（如「本条中的『应用』是动词」或「动词（应用规则）」）；不要写目标语言的译法——实测写「必须译为 Apply」会把该词原样灌进所有语种。上下文只是给 AI 的提示、**不保证译文**，固定译法请用术语库（按语种分别配置标准译法 / 禁用译法，并有校验与发布门禁）。修改上下文后 AI 译文会打回待复核。

### 变更

- **AI 翻译不再区分「通用对话模型 / 专用翻译模型」两种提示词模式。** 移除 `Lingua:AI:PromptMode` 与 `Lingua:AI:BatchSize`（上面「新增」里关于 `PromptMode` 的历史条目作废）：翻译固定走专用翻译模型的官方指令模板，一条词条 × 一个语种一次请求。原因是专用翻译模型不遵循格式指令——配置漏掉 `PromptMode` 时它会把「返回 JSON」当成待翻译文本，且没有任何保护。采样参数 `Temperature` / `TopP` / `MaxOutputTokens` 不配置时取 Hy-MT3 推荐的 `0.7` / `0.6` / `2048`；`TopK` 仍只在配置时发送。失去的能力：多条批量（请求数从 `ceil(词条数/BatchSize) × 语种数` 变为 `词条数 × 语种数`）、JSON 容错解析与「模型漏返 N 条」统计、修复时附带校验问题清单。
- **上下文说明变更会让 AI 译文失效。** 改上下文后，该词条非源语种里状态为「AI 已译」的译文全部置为「待复核」并写明「上下文说明已变更，请重新确认译文」；人工已审核的译文不动。AI 批量写回不再修改上下文，只声明本次译文是基于哪个上下文生成的（`TranslationUpsertBatchItem.ContextUsed`）——翻译期间上下文被改过时，本次译文只能进「待复核」，管理员的新上下文不会被覆盖回旧值。
- **命名空间编码与词条 Key 现在全链路忽略大小写。** `Confirm` 与 `confirm` 是同一个命名空间 / Key。此前它们是两个不同的东西，各客户端的处理还不一致：MasaBlazor 的 I18n 缓存会把它们合并，.NET SDK 却把它们当成两个。现在由同一条规则（`LinguaKeys`，`OrdinalIgnoreCase`）统一管住：存储唯一性、新增 / 删除 / 导入 / 缺词上报的查找、共享命名空间继承、发布合并（项目层按忽略大小写的身份覆盖共享层）、冲突检测，以及所有 SDK 的取词（`LinguaFrozenMemoryStore`、`IStringLocalizer`、MAUI `LinguaLocalizer`、MasaI18n 桥）。用不同大小写写入已存在的词条是「更新」；库里保留词条首次创建时的写法，发布产物也用它。
- **升级须知：** 迁移 `CaseInsensitiveKeyUniqueness` 会把三条唯一索引换成 `lower(...)` 表达式索引。若库里已经有仅大小写不同的命名空间或 Key，迁移会中止并报错列出它们（每类最多 20 组），不会修改任何数据——请合并或删除重复项后再启动站点。此前靠大小写区分而合法的 Key 不再允许。局限：项目编码不变；vue-i18n 等 JS 运行时按大小写敏感取词，Vue 应用需使用发布产物里的写法；`lower()` 对非 ASCII 字母的处理取决于数据库区域设置。
- 站点每次启动都会执行 EF Core 迁移（此前就有，写法改为参照 MASA.Auth 的 `MigrateDbContextAsync`）：新增 `MigrateLinguaDatabaseAsync`——先查询待执行的迁移，没有就只记一条「已是最新」，有就把待执行的迁移名写进日志再执行；失败时记 Critical 并原样抛出，站点不会在旧表结构上继续启动。迁移在后台服务与端点就绪之前完成；EF Core / Npgsql 的数据库级咨询锁让多副本同时启动也是安全的。`InitializeLinguaDatabaseAsync`（迁移 + 空库种子数据）行为不变。
- 嵌套 JSON、扁平 JSON 与冲突检测统一使用同一条路径规则（`JsonBundleConverter.ToPathSegments`），门禁报告的冲突与产物实际行为完全一致。命名空间 / Key 的各段会 Trim、丢弃空段；路径最终为空的词条被跳过，不再产出 `""` 键。`import-json` 对读入的 Key 做同样的规范化。
- 草稿与线上版本的差异比较、manifest 的 `entryCount` 改为基于扁平产物（.NET SDK 实际下载的那一份）：只存在于键路径冲突扁平侧的改动也能在差异里看到；`entryCount` 统计的是已发布词条数，而不是查找别名数。
- `MASA.Lingua.SDK.AspNetCore`：manifest 没有 `flatUrl` 时，同步服务默认下载扁平产物（`LinguaProtocol.FlatBundlePath`）；缺词上报会 Trim。

- `MASA.Lingua.SDK.AspNetCore`：同步服务补上本地 `{culture}.json` 的对账——语种文件被删后不再带 `If-None-Match`，304 不会让磁盘永远补不回来（MAUI 客户端早已如此）；已被平台移除的语种不再算「缺文件」。manifest / SSE 事件里的语种名不是安全文件名时会被跳过并记 Warning，`SyncCultureFileAsync` 对不安全的语种名抛 `ArgumentException`，写盘重试的等待也不再占着线程池线程。
- `MASA.Lingua.SDK.Maui`：`LastSyncError` 改为在同步闸门内记录，并发同步后它始终对应最后完成的那一次（迟到的失败不会再覆盖后面成功的结果）；失败同时写入日志器。
- `.github/dependabot.yml` 只对 `Microsoft.Extensions.Http`、`Microsoft.Extensions.Localization.Abstractions`、`Microsoft.Extensions.Hosting.Abstractions` 忽略主版本升级，不再屏蔽整个 `Microsoft.Extensions.*`，`Microsoft.Extensions.AI*` 照常收到升级 PR。
- `MASA.Lingua.SDK.Maui`：`TrySyncAsync` / `InitializeAsync` 在联网同步失败时一律不抛异常，仅调用方自己取消仍会抛出。此前只吞 `HttpRequestException` 与超时，登录页 HTML、磁盘写满、地址写错等失败会一路抛进应用启动路径。失败原因记录在新增的 `LinguaLocalizer.LastSyncError`（下一次同步成功后清空）；`SyncAsync` 仍照常抛出，同时记录。
- `MASA.Lingua.SDK.Maui`：语种包改为**先校验内容、再原子写缓存目录、最后才更新内存**，两个失败方向都不会让应用与磁盘分叉：「200 但内容不是合法 JSON」的响应不会再覆盖好缓存；内容合法但写盘失败（磁盘满、权限、被占用）时，内存里的词条与 ETag 也不会被推进，不会出现「本次会话是新文案、重启后又回到旧缓存」。两种情况旧缓存、内存词条与 ETag 都保持原样，下次同步重试。`Seed` 采用同样的顺序。
- `MASA.Lingua.SDK.Maui`：`AddLinguaMaui` 在注册期校验配置——缺 `ProjectCode`、或非空的 `ServerEndpoint` 不是 `http(s)` 绝对地址时抛 `InvalidOperationException`（留空仍是合法的纯离线 / 仅 Seed 模式）。命名 `HttpClient`（`LinguaClient`）新增 30 秒单次请求超时（`LinguaMauiExtensions.DefaultRequestTimeout`），应用可用自己的 `ConfigureHttpClient` 覆盖。
- `MASA.Lingua.SDK.Maui`：`Seed` 先规范化语种名（`zh-cn` → `zh-CN`）再决定缓存文件名，避免 Android（文件系统区分大小写）与 iOS（默认不区分）的缓存内容分叉。
- `MASA.Lingua.SDK.Maui` 与 `MASA.Lingua.SDK.MasaBlazor` 的 `net8.0` 目标改为依赖 `Microsoft.Extensions.*` 8.0.x（`Http` 8.0.1、`Localization.Abstractions` 8.0.34、`Hosting.Abstractions` 8.0.1），不再是 10.0.14，.NET 8 应用不会被迫升级整套 `Microsoft.Extensions.*`；`net10.0` 目标不变。Dependabot 已配置忽略这三个包的主版本升级。
- **升级须知（自定义存储 / 测试替身）：** `IProjectCatalog.CreateProjectAsync`、`IProjectCatalog.CreateProjectIfAbsentAsync` 与 `IEntryCatalog.ImportJsonBundleAsync` 在取消令牌之前新增可选参数 `defaultCulture`，**自定义实现需要补上这个参数**。调用方源码兼容，除非曾把令牌按位置参数传在原来的位置（请改成 `ct: ct`）。`LinguaValidationException` 不再是 `sealed`，`ProjectOverview` 新增 `HasEntries` 属性。
- 管理后台修改项目默认语种时，确认提示现在会说明：已有词条的源文案**不会**随之迁移。
- 管理后台词条矩阵：最右列的列名由「AI 翻译」改为「操作」（它同时承载补全、重新翻译与删除）；行内动作改为紧凑按钮——「AI 补全」是图标加待补数量、只在有缺失时出现，「AI 重新翻译」与「删除」是常驻的图标按钮、不再收在「⋯」菜单里。重新翻译的悬停说明会点名将被覆盖的已审核译文；覆盖已审核译文、删除之前的确认不变。
- **升级提示：** 仓库内 `appsettings.json` 的 AI 配置已改为 `hy-mt3-7b-mlx` + `Translation` 模式。请先在所配置的端点上部署该模型，或用 `Lingua__AI__Endpoint` / `Lingua__AI__ModelId` / `Lingua__AI__PromptMode` 覆盖（通用对话模型用 `Chat`）。模型必须出现在该端点自己的 `/v1/models` 里，在另一个端口上的不算——在此之前 AI 操作会以可见的 404 失败。
- 管理后台按钮改为三个层级，只靠 Masa 参数表达（皮肤包通过 `--m-theme-*` 即可换色）：实心主色给每个区域唯一的主操作（发布、保存、新增术语），描边给常用操作（运行检查、AI 补全、新增词条、刷新、下载），文字按钮给低调操作（取消、撤销、编辑、删除）。此前约 20 个按钮写的是 `Variant="Text"`——Masa.Blazor 1.x 没有这个参数，它们全都渲染成默认的灰色实心按钮。
- 语种完成度面板默认折叠成一行摘要（标题、规模、颜色图例、最近发布），按需展开，把首屏留给词条矩阵。`.lingua-metrics*` 样式已删除，`app-structure.css` 变短了。
- 译文格静止时是虚线边框（悬停转实线、聚焦实线 + 主色），工具栏也写明了怎么改（点击 · Enter 保存 · Esc 撤销）。含换行的译文显示为只读（换行以 ⏎ 表示），点击或按 Enter 在抽屉里编辑——单行输入框会把换行压扁。
- **词条矩阵每一行等高（44px），悬停、聚焦、编辑都不再改变行高。** 行高一变，下面所有行连同正要点的输入框都会跟着挪，鼠标一扫过表格整张表就在抖。词条列固定为两行：键名与共享 / 自动上报标签（单行不换行，窄屏下标签不会折到第二行），以及「上下文与约束 + 长度上限」（16px 的灰色小字：已填的内容常驻显示，悬停整行或键盘聚焦才显出虚线框与占位符，只换颜色、不换尺寸；触摸屏上常驻显出）。未保存格子的「保存 / 撤销」原先是输入框下面多出的一条按钮栏（一次编辑让这一行凭空高出约 32px，下面的行都被推下去），现在是叠在输入框右端的两个图标按钮；悬停说明里写着 Enter / Esc，「将覆盖已审核译文」的提示也移进了保存按钮的悬停说明，保存图标不因此改色。长度上限由 chip 改成灰色小字。代价是静止时每行比自然高度略高（用来放下词条列的两行）；唯一仍随内容变高的是带校验备注或待复核标记的格子——那是内容，不是交互效果。`MatrixRowHeightCssTests` 钉住规则的形状：悬停 / 聚焦规则只许改外观、不许改尺寸；行高是固定的 px 值；键名行不换行；`.cell-tools` 脱离文档流。
- 词条矩阵的操作列收窄：「AI 补全」为图标加待补数量，「AI 重新翻译」「删除」为两个 28px 图标按钮，取代原先近 200px 的三个中文文字按钮——那一列曾经把最宽的译文列挤窄一截。图标含义由 `aria-label`（带词条名）与悬停说明给出。
- AI 状态弹层写明当前模式，`Translation` 模式下说明词条是逐条翻译的。
- 窄屏与对齐的细节：展开的语种完成度里，语种名一列定宽，各语种的堆叠条起点对齐；窄于 `sm` 断点时每条堆叠条整条换行，而不是被挤成一小截。顶栏在手机宽度下把 AI 入口收成纯图标（无障碍名称仍以可见的「AI · 模型名」开头）并隐藏用户名，项目 / 应用选择器因此保有可用的宽度。
- 顶栏的项目、应用切换器支持输入搜索：点开后直接键入就能收窄列表，不必在几十项里翻（不区分大小写，只匹配看得见的名称）；↑↓ 高亮后 Enter 或 Tab 选中，点选照常可用。底层是 `MAutocomplete`，外面包了一层小组件 `SearchSelect`：Masa 的单选会把「删光输入框文字」当成「删掉当前选中项」，以前会因此把项目清成空、应用切换器消失、页面却还停在旧应用上。现在清空输入框会被忽略，没选新项就离开则把当前选中项的文字写回去。
- 词条矩阵上方的命名空间筛选也支持输入搜索。命名空间来自导入 JSON 的顶层分组，没有数量上限，一个项目里常有几十个，键入几个字就能收窄（与顶栏切换器一致：不区分大小写，只匹配看得见的名称；↑↓ 高亮后 Enter 或 Tab 选中）；「全部命名空间」「（项目根）」仍固定在最前。实现是在 `SearchSelect` 外薄包一层 `NamespaceSelect`。其余的普通下拉（每页条数、发布内容模式、项目自己支持的几种语种）选项始终很少，有意保持原样；语种选择本来就能搜索。
- `Microsoft.Extensions.AI` 与 `Microsoft.Extensions.AI.OpenAI` 升到 11.0.0（大版本）。它们的依赖要求几个公共库用 11.0.0 版本（`Microsoft.Extensions.Caching.Abstractions`、`Microsoft.Extensions.DependencyInjection.Abstractions`、`Microsoft.Extensions.Logging.Abstractions`、`Microsoft.Extensions.Primitives`、`System.Diagnostics.DiagnosticSource`、`System.Numerics.Tensors`），服务端因此会在 .NET 10 共享框架旁带上这些 11.0.0 程序集。客户端 SDK 的 `net8.0` 目标不受影响。

### 修复

- **发布被门禁拦下时，词条矩阵页曾把错误提示渲染成绿色的成功样式。** 该页的 `catch (PublishBlockedException)` 用普通提示赋值，而这会主动清掉错误样式，于是「发布被门禁拦截」看起来像发布成功了。现在走错误样式，并就地列出拦截原因与逐条明细（`词条Key · 语种 · 规则 · 说明`，含「在矩阵中定位」），不必再去另一个页面翻。检查报告新增「只看会阻断发布的」筛选，口径与门禁共用 `PublishChecker.IsBlocking` / `IsLiveTranslation`——只算即将上线的译文，按项目发布策略判定；页头的「阻断问题 N」仍统计当前范围内全部译文（含草稿 / 待复核，也含术语违规），两者数量本来就不同。「导入与发布」的阻断明细加了「到词条矩阵处理这 N 处」（落地即 `?blocking=1` 的筛选视图）。
- **导入顺序不再影响结果：先导入其它语种、后导入默认语种，不会再把之前导入的译文全部标成「待复核」。** 先导入非默认语种时词条的源文案是空的；之后导入默认语种，旧逻辑把「空 → 有值」当成源文案**变更**，于是这些译文被统统标成过期。现在补齐一个原先未知的源文案，只会重置已存的源文案哈希基线（状态不动），并补做之前因源文案未知而延后的校验（占位符 / 长度 / 术语，计入 `flaggedIssues`）；只有改写一个**已知**的源文案才会把译文标成过期。在词条矩阵 / API 里编辑源文案（`UpsertEntryAsync`）与批量写入走同一规则。已被旧逻辑标成待复核的译文仍保持待复核，直到有人复核。
- **同名的根 Key 与命名空间（例如 Key `Confirm` + 命名空间 `Confirm`）在服务重启、回滚或磁盘恢复之后，客户端取不到它的译文。** 这几条恢复路径都是用嵌套 JSON 重建扁平产物，而嵌套里一个路径只能是值*或*对象，根 Key 因此从扁平产物里消失、ETag 也跟着变。现在两种产物都会持久化（快照 v2、`{culture}.flat.json`）并按字节原样还原，ETag 与之前一致。旧版本写下的快照会在启动时用草稿重编译做一次对账——但只有重编译结果的版本指纹与当初发布的完全一致才会采用，否则按原样还原旧内容并记 Warning。
- `MASA.Lingua.SDK.AspNetCore`：强类型 `IStringLocalizer<T>` 能为 `IStringLocalizer<Confirm>` 找到命名空间 `Confirm`（命名空间与 Key 的匹配忽略大小写）；缺词仍按小写的类型名前缀上报。
- `MASA.Lingua.SDK.MasaBlazor`：若服务端仍下发仅大小写不同的 Key（旧版本服务端），它们在不区分大小写的 I18n 缓存里会合并成一条；现在会记一条 Warning，而不是悄悄发生。
- 损坏的 `{culture}.flat.json` 不再让启动失败：忽略它（记 Warning），由嵌套文件重建扁平产物。
- `DELETE /api/v1/projects/{project}` 现在会一并清理发布器里该项目的状态：内存包缓存、manifest 统计、SSE 补发记录与 `App_Data/i18n/{code}` 目录。此前删除后缓存仍在，`/i18n/{code}/{culture}.json` 对已删项目照样返回 200；同名重建的项目在没发布之前就会读到上一个项目的文案。
- 磁盘文件只在数据库确认项目发布过（`LastPublishedAt`）时才被采信。从未发布过的项目不再对外提供、也不再在启动时恢复孤儿 `{culture}.json`，因此会正常执行引导发布，草稿差异也不再拿陈旧内容当对比基线。发布时还会删除不属于线上版本的 `{culture}.json` 残留文件。
- `POST /api/v1/projects/{project}`：两个调用方并发创建同一个新项目时，只有真正插入这一行的一方返回 `created: true` 与写密钥，另一方返回 `created: false` 且不带密钥。新增 `IProjectCatalog.CreateProjectIfAbsentAsync`，告诉调用方这一行是不是本次调用创建的。
- 编码早于校验规则的遗留项目，请求语言包 / manifest 时返回 404 而不是 500；修改这类项目的语种也不再被发布目录校验卡住。
- 缺词上报把上报语种写进词条的上下文说明（草稿译文仍只建在项目默认语种上：上报的 defaultText 是源语言文案，不是译文）。
- `If-None-Match` 处理改为只去掉恰好一个 `W/` 前缀，不再用 `TrimStart` 吃掉标签开头任意个 `W` 或 `/`。
- 并发的冷路径请求不会再在项目被删除期间把包缓存重新填回去（清理纪元会让清理开始之前启动的恢复作废）。原子写失败（发布器与 MAUI 缓存）不再残留 `.tmp` 文件。
- 管理后台：为校验不通过的项目编码（或其它任何失败）创建本地配置时，改为 toast 提示（意外异常另记日志），不再以未处理异常的形式冒出来。
- 管理后台导航：侧栏里当前所在页面一直没有高亮——`MListItem` 传的是 `Active=`，Masa.Blazor 1.x 没有这个参数（应为 `IsActive`）。图标按钮改为真正的 `aria-label`（此前的 `AriaLabel=` 渲染成毫无意义的 `arialabel` 属性），文本框上一个从未生效的 `Immediate=` 也一并删除。
- **管理后台里的语义颜色一直没有生效。** Masa.Blazor 会把组件的 `Color` 原样放进 class 名，而 `MApp` 注入的主题样式表只定义了小写的类（`.primary`、`.error`、`.warning`、`.success`、`.info`、`.primary--text` ……）。应用里所有 `Color="Primary"` / `"Error"` / `"Warning"` / `"Success"` / `"Info"` 都是首字母大写，对不上任何选择器：主按钮仍是灰色，单元格与检查报告里的严重级别 chip 没有颜色，语种完成度的图例与堆叠条也没有颜色。现已全部改成小写，颜色随皮肤通过 `--m-theme-*` 变化。新增守卫测试 `Theme_Color_Names_Passed_To_Masa_Components_Should_Be_Lowercase`：出现首字母大写的主题色名即失败。
- **词条矩阵、术语库、导入与发布三个页面的「正在加载…」提示贴在页面左边缘。** 那次把内联样式换成 Masa 工具类的整理，把这段提示三份手写拷贝里的 `justify-center` 一并丢了，上下留白与转圈尺寸也被缩小，于是项目数据加载期间，页面只在左上角有一个小转圈和一行字，旁边一片空白。现在恢复为居中的转圈 + 文字（22px 转圈、`py-16`），并且三个页面共用一个 `LoadingHint` 组件，不再各留一份会各自走样的拷贝。`LoadingHintTests` 钉住组件的样式类；页面的加载分支不再使用它时测试失败。
- **系统开启「减少动态效果」时，Masa 的加载指示全都会冻住。** `app-structure.css` 里全局的 reduced-motion 兜底只把动画时长压到 0.01 ms，却没有限制播放次数，于是无限循环的动画永远「在播」，却停在页面加载那一刻的某一帧：转圈变成一段静止的弧线、不确定态进度条停在半路、骨架屏的流光卡在半途（每次打开卡住的帧还不一样）。现在动画压成只播一次的瞬时过渡；转圈与进度条（`MProgressCircular` / `MProgressLinear`）不在这条规则里，因为它们是「正在加载」的唯一信号。过渡仍和以前一样压成瞬时；没有开这个系统设置的用户不受任何影响。`ReducedMotionCssTests` 钉住这条规则的形状。

### 安全

- 凡是创建项目的地方都校验项目编码——HTTP 端点、仓储层、发布器（`LinguaProjectCodes`）：只允许 ASCII 字母、数字、`-`、`_`，长度 1–64，不做 Trim。编码会成为发布产物目录名（`App_Data/i18n/{code}`），此前匿名调用方可以创建出「发布产物写到 `i18n` 目录之外」的项目（路径穿越）。发布器对校验上线前已入库的项目保留防御性检查。
- MAUI 与 ASP.NET Core SDK 里会变成本地文件名的语种名，限定为字母、数字、`-`、`_`（最长 35 字符），畸形或被篡改的 manifest 无法把文件写到本地缓存目录之外。
- 随仓库发布的 `appsettings*.json` 里的数据库连接串与 DCC Redis 密码已移除（改由环境变量或 user-secrets 提供，见接入指南）。**更早的提交里出现过的凭据仍留在 git 历史中——请轮换。**

### 文档

- 接入指南 README、MAUI 指南与中英文架构文档补充 Key / 命名空间重复规则：什么算冲突（`Confirm` Key + `Confirm.*` 命名空间；命名空间 `Confirm` 下的 Key `Confirm` 不算），如何检测与拦截，为什么 .NET SDK 读的是扁平产物，命名空间与 Key 忽略大小写的规则，以及快照 v2 / `{culture}.flat.json` 的目录布局。
- 接入指南、CLI 指南、架构文档与快速开始：补充共享写密钥（强度建议、`lingua-sync push --key` / `LINGUA_WRITE_KEY`、401 / 403 排错）、SSO 管理后台导出路由、项目编码规则，以及 ASP.NET Core 同步的对账行为。更正 MAUI 测试条数（README 与 `maui.md` 此前不一致，现统一为 27）。
- MAUI 接入指南：补充线程契约（变更通知在调用同步方法的上下文里触发，SDK 刻意不使用 `ConfigureAwait(false)`，有回归测试守着）、`LastSyncError`、注册期校验与超时、启动路径不要 `await InitializeAsync`、应用需自行持久化用户选择的语种，以及一条未经验证的 iOS `CFBundleLocalizations` 提示；「没有验证」清单同步扩充。
- 部署指南（中英文）：新增「AI 翻译（可选）」一节——`Lingua:AI` 全部配置项、Hy-MT3 配置示例、吞吐（`词条数 × 语种数` 次请求）与采样参数说明（`repetition_penalty` 要在服务端设置）；架构文档的项目表补充两种提示词模式。
- UI 工具类指南：补充按钮层级、「Masa 不存在的参数会被静默渲染成 HTML 属性」这个坑、传给 `Color` 的主题色名必须小写的规则（以及 `*--text` / `.primary` 这些类从哪来），和对应的守卫测试。

## [0.0.1-preview.2]

`0.0.1-preview.1` 的包推送之后落地的打包修复（nuget.org 上的 `0.0.1-preview.1` 包由最初的发布 tag 构建，不含本节变更）。

### 新增

- 发布门禁新增键路径冲突检测（`KEY_PATH_CONFLICT`）：项目根裸 key 与同名命名空间共存（或完整路径重复）时，嵌套发布 JSON 会丢失其中一侧文案。新增策略开关 `BlockOnKeyPathConflicts`（默认开启）；按扁平格式取词的项目可以关闭本检查。门禁摘要最多逐条列出 5 处冲突，超出部分汇总。
- 发布清单：每个语种新增可选 `flatUrl` 字段，指向扁平格式产物（`?format=flat`）。

### 修复

- 包 ETag / 版本指纹改为同时覆盖嵌套与扁平两种字节：键路径冲突词条的文案只存在于扁平文件中，此前修改译值时指纹（与客户端 ETag）纹丝不动，客户端永远收不到更新。
- .NET SDK 包（`AspNetCore` / `MasaBlazor` / `Maui`）下载语言包时优先使用扁平格式（清单 `flatUrl`；SSE 触发的同步用 `?format=flat` 拼接），服务端未提供时回退嵌套地址。

## [0.0.1-preview.1]

MASA.Lingua 首个公开预览版，以 Apache License 2.0 开源。

### 新增

- Blazor 管理后台：词条矩阵、命名空间与语种管理、术语与导入导出工具。
- 确定性包编译器，产出嵌套/扁平 `{culture}.json` 与基于 SHA-256 的 ETag；发布产物跨服务重启按字节还原。
- 分发端点：强 ETag / `Cache-Control: no-cache` / 304 语义；SSE 发布流支持 `Last-Event-ID` 补发。
- 全局共享命名空间（`common` / `errors`）与项目命名空间分层合并、按层回退。
- 导入端点（`import-json`），支持 `publish=true` 立即发布，请求上限 10MB。
- 经 Microsoft.Extensions.AI 的 AI 批量翻译（任意 OpenAI 兼容端点），结果先过确定性校验。
- 术语强制：在词条编辑与发布两个关口校验，并给出合规报告。
- 发布门禁策略，明确输出 `publishBlockedReason`。
- 存储仅支持 PostgreSQL，提供独立 EF 迁移包（`MASA.Lingua.Storage.Migrations.PostgreSql`）。
- 缺词上报：要求携带项目写密钥（`X-Lingua-Key`）；仅服务端 SDK 支持上报。
- `lingua-sync` CLI（`pull` / `push` / `check`）：构建期拉取产物、批量导入与 CI 检查；npm 上的 `@lingua/vue` Vue 3 适配器。
- 共用同一版本号的 6 个 NuGet 包：
  - `MASA.Lingua.Core`——轻量 i18n 核心领域、包编译器、JSON 转换器与确定性校验引擎。
  - `MASA.Lingua.SDK.Abstractions`——SDK 客户端抽象。
  - `MASA.Lingua.SDK.AspNetCore`——ASP.NET Core `IStringLocalizer` 适配器：本地 `{culture}.json` 缓存、FrozenDictionary 查询、文件监听与 ETag/SSE 热更新（轮询兜底）。
  - `MASA.Lingua.SDK.MasaI18n`——MASA Framework I18n（`II18n` / `I18n.T`）桥接；同步产物写入 `{LocalJsonDirectory}/.lingua-cache/`，随包发布的 `{culture}.json` 保持原样、作为冻结兜底。
  - `MASA.Lingua.SDK.MasaBlazor`——Blazor（Server/Wasm）+ Masa.Blazor 语言资源适配器：宿主注册了共享 store 时走合并与热更新，否则启动时拉取发布产物；静态 `wwwroot/i18n` JSON 始终作为离线兜底。
  - `MASA.Lingua.SDK.Maui`——.NET MAUI / Blazor Hybrid / WPF 客户端 Localizer，启动与回到前台时同步；不依赖 MAUI workload，任意 .NET 8/10 客户端应用均可引用。
