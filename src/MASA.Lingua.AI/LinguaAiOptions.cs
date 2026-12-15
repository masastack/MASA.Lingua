namespace MASA.Lingua.AI;

/// <summary>
/// AI 翻译配置。翻译固定走专用翻译模型（如腾讯混元 Hy-MT3）的官方指令模板：
/// 这类模型按固定模板训练、没有默认系统提示词，也不遵循「只返回 JSON」之类的格式指令，
/// 多余的指令（例如要求回 JSON）反而会被当成待翻译文本——所以不再提供「通用对话模型 + JSON 批量」那种提示词模式，
/// 提示词形态与模型类型绑定，一条词条 × 一个目标语种一次请求。
/// </summary>
public sealed class LinguaAiOptions
{
    public const string SectionName = "Lingua:AI";

    /// <summary>
    /// 未显式配置采样参数时采用的默认温度：Hy-MT3 官方对 1.8B / 7B 的推荐推理参数（temperature 0.7、top_p 0.6）。
    /// </summary>
    public const float DefaultTemperature = 0.7f;

    /// <inheritdoc cref="DefaultTemperature"/>
    public const float DefaultTopP = 0.6f;

    /// <summary>
    /// 默认的单次输出上限（token）。界面文案远用不到这么多，
    /// 上限是给小模型偶发的重复生成（一直写到上限才停）兜底，避免一条译文占满整个请求超时。
    /// </summary>
    public const int DefaultMaxOutputTokens = 2048;

    /// <summary>
    /// OpenAI 兼容（Chat Completions）服务的 Endpoint，例如本地 mlx-lm / llama.cpp / vLLM 服务，
    /// 或 https://api.deepseek.com/v1、http://localhost:11434/v1
    /// </summary>
    public string Endpoint { get; set; } = "https://api.openai.com/v1";

    /// <summary>
    /// 模型名称（如 hy-mt3-7b-mlx；本地服务以其 /v1/models 里列出的名字为准）。
    /// 名字对不上时服务会返回 404，界面会直接显示该错误。
    /// </summary>
    public string ModelId { get; set; } = "hy-mt3-7b-mlx";

    /// <summary>默认同时在途的模型请求数。</summary>
    public const int DefaultMaxConcurrency = 2;

    /// <summary>
    /// 同时在途的模型请求数上限（整个站点共享，含多个管理员同时操作）。批量补全按「语种 × 词条」拆成多个请求，
    /// 有限并发可以把耗时压到接近 1/N；设为 1 即完全串行。
    /// 本地单卡模型（如默认并行度为 1 的推理服务）会把并发请求排队、排队时间也算进请求超时：此时请保持 1。
    /// 云端 API 遇到 429（限流）时请调小。
    /// </summary>
    public int MaxConcurrency { get; set; } = DefaultMaxConcurrency;

    /// <summary>
    /// 单次模型请求的网络超时（秒）。显式配置以覆盖 SDK 的默认 100 秒：模型端「黑洞」（连接挂起不响应）时，
    /// 没有超时管理员就要干等 100 秒才看到失败；本地大模型批量翻译又可能很慢，因此默认放宽到 180 秒，可按部署调。
    /// </summary>
    public int RequestTimeoutSeconds { get; set; } = 180;

    /// <summary>采样温度。不配置时取 <see cref="DefaultTemperature"/>。</summary>
    public float? Temperature { get; set; }

    /// <summary>核采样 top_p。不配置时取 <see cref="DefaultTopP"/>。</summary>
    public float? TopP { get; set; }

    /// <summary>
    /// top_k。<b>非 OpenAI 标准字段</b>，只有 llama.cpp / vLLM / mlx-lm 等自建服务认得，严格校验参数的服务（如 OpenAI 官方）会直接 400，
    /// 因此没有默认值，只在显式配置时才随请求发送。Hy-MT3 官方推荐 20。
    /// </summary>
    public int? TopK { get; set; }

    /// <summary>单次输出上限（token）。不配置时取 <see cref="DefaultMaxOutputTokens"/>。</summary>
    public int? MaxOutputTokens { get; set; }
}
