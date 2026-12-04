namespace MASA.Lingua.AI;

/// <summary>
/// 提示词与调用方式。通用对话模型和专用翻译模型不能共用一种提示：
/// 前者要靠长指令约束输出格式，后者只认训练时用过的翻译模板，多余的指令（例如「返回 JSON」）反而会被当成待翻译文本。
/// </summary>
public enum AiPromptMode
{
    /// <summary>
    /// 通用对话模型（GPT / Qwen / DeepSeek 等）：英文指令 + 一块词条（<see cref="LinguaAiOptions.BatchSize"/> 条）一次请求，
    /// 要求模型回「词条 id → 译文」的 JSON。
    /// </summary>
    Chat = 0,

    /// <summary>
    /// 专用翻译模型（如腾讯混元 Hy-MT3）：一条词条 × 一个目标语种一次请求，只发模型官方的翻译提示模板，回复即译文。
    /// 占位符 / 长度 / 术语 / 上下文等约束按官方「Terminology / Personalization」模板写进任务清单。
    /// 此模式下 <see cref="LinguaAiOptions.BatchSize"/> 不再起作用（固定逐条请求），整体并发由 <see cref="LinguaAiOptions.MaxConcurrency"/> 控制。
    /// </summary>
    Translation = 1
}

public sealed class LinguaAiOptions
{
    public const string SectionName = "Lingua:AI";

    /// <summary>单次请求默认最多携带的词条数。</summary>
    public const int DefaultBatchSize = 20;

    /// <summary>
    /// <see cref="AiPromptMode.Translation"/> 模式下未显式配置采样参数时采用的默认值：
    /// Hy-MT3 官方对 1.8B / 7B 的推荐推理参数（temperature 0.7、top_p 0.6）。
    /// </summary>
    public const float TranslationDefaultTemperature = 0.7f;

    /// <inheritdoc cref="TranslationDefaultTemperature"/>
    public const float TranslationDefaultTopP = 0.6f;

    /// <summary>
    /// <see cref="AiPromptMode.Translation"/> 模式下默认的单次输出上限（token）。界面文案远用不到这么多，
    /// 上限是给小模型偶发的重复生成（一直写到上限才停）兜底，避免一条译文占满整个请求超时。
    /// </summary>
    public const int TranslationDefaultMaxOutputTokens = 2048;

    /// <summary>
    /// OpenAI 兼容（Chat Completions）服务的 Endpoint，例如 https://api.openai.com/v1、https://api.deepseek.com/v1，
    /// 或本地 Ollama：http://localhost:11434/v1
    /// </summary>
    public string Endpoint { get; set; } = "https://api.openai.com/v1";

    /// <summary>
    /// 模型名称（如 gpt-4o-mini、deepseek-chat、qwen-plus、hy-mt3-7b-mlx；本地服务以其 /v1/models 里列出的名字为准）。
    /// 名字对不上时服务会返回 404，界面会直接显示该错误。
    /// </summary>
    public string ModelId { get; set; } = "gpt-4o-mini";

    /// <summary>
    /// 提示词模式：通用对话模型用 <see cref="AiPromptMode.Chat"/>（默认，保持既有部署行为不变），
    /// 专用翻译模型（Hy-MT3 等）用 <see cref="AiPromptMode.Translation"/>。
    /// </summary>
    public AiPromptMode PromptMode { get; set; } = AiPromptMode.Chat;

    /// <summary>
    /// 单次请求最多携带的词条数（每个目标语种按此分块请求）。本地大模型较慢时调小，可避免单次请求超时。
    /// 仅 <see cref="AiPromptMode.Chat"/> 模式使用；<see cref="AiPromptMode.Translation"/> 模式固定逐条请求。
    /// </summary>
    public int BatchSize { get; set; } = DefaultBatchSize;

    /// <summary>默认同时在途的模型请求数。</summary>
    public const int DefaultMaxConcurrency = 2;

    /// <summary>
    /// 同时在途的模型请求数上限（整个站点共享，含多个管理员同时操作）。批量补全按「语种 × 块」拆成多个请求，
    /// 有限并发可以把耗时压到接近 1/N；设为 1 即完全串行。
    /// 本地单卡模型（如默认并行度为 1 的 Ollama）会把并发请求排队、排队时间也算进请求超时：此时请保持 1，或同时调小 BatchSize。
    /// 云端 API 遇到 429（限流）时请调小。
    /// </summary>
    public int MaxConcurrency { get; set; } = DefaultMaxConcurrency;

    /// <summary>
    /// 单次模型请求的网络超时（秒）。显式配置以覆盖 SDK 的默认 100 秒：模型端「黑洞」（连接挂起不响应）时，
    /// 没有超时管理员就要干等 100 秒才看到失败；本地大模型批量翻译又可能很慢，因此默认放宽到 180 秒，可按部署调。
    /// </summary>
    public int RequestTimeoutSeconds { get; set; } = 180;

    /// <summary>
    /// 采样温度。不配置时：<see cref="AiPromptMode.Chat"/> 模式不发送（沿用服务端默认），
    /// <see cref="AiPromptMode.Translation"/> 模式取 <see cref="TranslationDefaultTemperature"/>。
    /// </summary>
    public float? Temperature { get; set; }

    /// <summary>
    /// 核采样 top_p。不配置时：<see cref="AiPromptMode.Chat"/> 模式不发送，
    /// <see cref="AiPromptMode.Translation"/> 模式取 <see cref="TranslationDefaultTopP"/>。
    /// </summary>
    public float? TopP { get; set; }

    /// <summary>
    /// top_k。<b>非 OpenAI 标准字段</b>，只有 llama.cpp / vLLM / mlx-lm 等自建服务认得，严格校验参数的服务（如 OpenAI 官方）会直接 400，
    /// 因此没有默认值，只在显式配置时才随请求发送。Hy-MT3 官方推荐 20。
    /// </summary>
    public int? TopK { get; set; }

    /// <summary>
    /// 单次输出上限（token）。不配置时：<see cref="AiPromptMode.Chat"/> 模式不发送，
    /// <see cref="AiPromptMode.Translation"/> 模式取 <see cref="TranslationDefaultMaxOutputTokens"/>。
    /// </summary>
    public int? MaxOutputTokens { get; set; }
}
