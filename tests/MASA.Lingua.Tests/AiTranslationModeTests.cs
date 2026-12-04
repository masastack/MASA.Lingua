using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text;
using System.Text.Json;
using MASA.Lingua.AI;
using MASA.Lingua.AI.Services;
using MASA.Lingua.Core.Abstractions;
using MASA.Lingua.Core.Domain;
using MASA.Lingua.Core.Validation;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OpenAI;
using OpenAI.Chat;
using Xunit;

namespace MASA.Lingua.Tests;

/// <summary>
/// <see cref="AiPromptMode.Translation"/>（专用翻译模型，如 Hy-MT3）的行为约定：
/// 逐条请求、只发官方模板、回复即译文、校验失败按同一套约束修复一次、采样参数随请求发出。
/// 提示词文本逐字断言：它是对照模型官方文档的契约，改一个字都可能改变模型的行为。
/// </summary>
public sealed class AiTranslationModeTests
{
    private const string Model = "hy-mt3-7b-mlx";
    private const string Endpoint = "http://10.0.0.5:12434/v1";

    // 官方「Default Translation」模板里 {target_lang} 之前 / 之后的固定文字
    private const string DefaultEnglish =
        "Translate the following text into English. Note that you should only output the translated result without any additional explanation:\n\n";

    private const string DefaultJapanese =
        "Translate the following text into Japanese. Note that you should only output the translated result without any additional explanation:\n\n";

    private const string OnlyOutputTask = "Only output the translated result without any additional explanation.";

    private static AiTranslationService Create(IChatClient client, Action<LinguaAiOptions>? configure = null)
    {
        // 串行（MaxConcurrency = 1）让请求顺序确定，可以逐条断言；并发由 AiTranslationServiceTests 里的专门用例覆盖
        var options = new LinguaAiOptions
        {
            ModelId = Model,
            Endpoint = Endpoint,
            PromptMode = AiPromptMode.Translation,
            MaxConcurrency = 1
        };
        configure?.Invoke(options);

        return new AiTranslationService(
            new DeterministicTranslationValidator(),
            NullLogger<AiTranslationService>.Instance,
            client,
            Options.Create(options));
    }

    private static AiTranslationRequestItem Item(string key, string source, string? context = null, int? maxLength = null) =>
        new(Guid.NewGuid(), "ns", key, source, context, maxLength);

    private static GlossaryTerm Term(string source, string? en = null, bool doNotTranslate = false, params string[] forbiddenEn)
    {
        var term = new GlossaryTerm { SourceTerm = source, DoNotTranslate = doNotTranslate };
        if (en is not null)
        {
            term.TargetTranslations["en-US"] = en;
        }

        if (forbiddenEn.Length > 0)
        {
            term.ForbiddenTranslations["en-US"] = [.. forbiddenEn];
        }

        return term;
    }

    /// <summary>回复里回显源文案：提示词的最后一段（Default / Terminology 模板）就是源文案。</summary>
    private static string EchoSource(string prompt) => $"T({prompt[(prompt.LastIndexOf("\n\n", StringComparison.Ordinal) + 2)..]})";

    // ------------------------------------------------------------------
    // 请求形态：逐条、单条用户消息、官方模板
    // ------------------------------------------------------------------

    [Fact]
    public async Task Each_Entry_And_Culture_Gets_Its_Own_Single_User_Message_Regardless_Of_BatchSize()
    {
        var items = new[] { Item("save", "保存"), Item("cancel", "取消") };
        var client = new ResponderChatClient(EchoSource);
        var service = Create(client, o => o.BatchSize = 20);

        var results = await service.TranslateBatchAsync("p", "zh-CN", ["en-US", "ja-JP"], items, []);

        // 2 词条 × 2 语种 = 4 次请求；BatchSize = 20 在此模式下不起作用
        Assert.Equal(
            new[] { DefaultEnglish + "保存", DefaultEnglish + "取消", DefaultJapanese + "保存", DefaultJapanese + "取消" },
            client.Prompts);

        // 官方模板只有一条用户消息：不带系统提示词，也不要求 JSON
        Assert.All(client.Requests, request =>
        {
            var message = Assert.Single(request.Messages);
            Assert.Equal(ChatRole.User, message.Role);
        });

        Assert.Equal(new[] { "en-US", "en-US", "ja-JP", "ja-JP" }, results.Select(r => r.TargetCulture));
        Assert.Equal(new[] { "T(保存)", "T(取消)", "T(保存)", "T(取消)" }, results.Select(r => r.TranslatedText));
        Assert.Equal(
            items.Concat(items).Select(i => i.EntryId),
            results.Select(r => r.EntryId));
        Assert.All(results, r => Assert.Empty(r.ValidationIssues));
    }

    [Fact]
    public async Task The_Source_Culture_Is_Never_A_Target()
    {
        var client = new ResponderChatClient(EchoSource);
        var service = Create(client);

        var results = await service.TranslateBatchAsync("p", "zh-CN", ["zh-CN", "en-US"], [Item("save", "保存")], []);

        Assert.Single(client.Requests);
        Assert.Equal("en-US", Assert.Single(results).TargetCulture);
    }

    [Fact]
    public async Task Traditional_Chinese_Targets_Are_Named_In_Full_Not_By_Culture_Code()
    {
        var client = new ResponderChatClient(EchoSource);
        var service = Create(client);

        await service.TranslateBatchAsync("p", "en-US", ["zh-TW", "zh-CN"], [Item("save", "Save")], []);

        Assert.Equal(
            new[]
            {
                "Translate the following text into Traditional Chinese. Note that you should only output the translated result without any additional explanation:\n\nSave",
                "Translate the following text into Chinese. Note that you should only output the translated result without any additional explanation:\n\nSave"
            },
            client.Prompts);
    }

    // ------------------------------------------------------------------
    // 约束 → Personalization 任务清单
    // ------------------------------------------------------------------

    [Fact]
    public async Task Context_Placeholders_And_MaxLength_Become_A_Numbered_Task_List()
    {
        var item = Item("selected", "已选择 {count} 项，共 {total} 项", context: "表格底部的选中数量提示", maxLength: 30);
        var client = new ResponderChatClient(_ => "Selected {count} of {total}");

        var result = Assert.Single(await Create(client).TranslateBatchAsync("p", "zh-CN", ["en-US"], [item], []));

        Assert.Equal(
            "[Source Text]\n已选择 {count} 项，共 {total} 项\n\n" +
            "[Translation Tasks]\n" +
            "1. Take the following context into account: 表格底部的选中数量提示\n" +
            "2. Keep these placeholders exactly as written, without translating or changing them: {count}, {total}.\n" +
            "3. The translation must not be longer than 30 characters.\n" +
            $"4. {OnlyOutputTask}\n" +
            "5. Translate the [Source Text] into English.",
            Assert.Single(client.Prompts));

        Assert.Equal("Selected {count} of {total}", result.TranslatedText);
        Assert.Empty(result.ValidationIssues);
    }

    [Fact]
    public async Task Html_Tags_Are_Listed_In_Source_Order()
    {
        var item = Item("click", "点击<b>保存</b>按钮");
        var client = new ResponderChatClient(_ => "Click <b>Save</b>");

        var result = Assert.Single(await Create(client).TranslateBatchAsync("p", "zh-CN", ["en-US"], [item], []));

        Assert.Equal(
            "[Source Text]\n点击<b>保存</b>按钮\n\n" +
            "[Translation Tasks]\n" +
            "1. Keep these HTML tags exactly as written and in the same order: <b>, </b>.\n" +
            $"2. {OnlyOutputTask}\n" +
            "3. Translate the [Source Text] into English.",
            Assert.Single(client.Prompts));
        Assert.Empty(result.ValidationIssues);
    }

    [Fact]
    public async Task Multiline_Source_Text_Is_Sent_Verbatim()
    {
        var item = Item("tip", "第一行\n第二行");
        var client = new ResponderChatClient(_ => "Line one\nLine two");

        var result = Assert.Single(await Create(client).TranslateBatchAsync("p", "zh-CN", ["en-US"], [item], []));

        Assert.Equal(DefaultEnglish + "第一行\n第二行", Assert.Single(client.Prompts));
        Assert.Equal("Line one\nLine two", result.TranslatedText);
    }

    // ------------------------------------------------------------------
    // 术语：只有「必须译为」走官方 Terminology 模板，其余并入任务清单
    // ------------------------------------------------------------------

    [Fact]
    public async Task Required_Terms_Alone_Use_The_Official_Terminology_Template_And_Only_For_Entries_That_Hit()
    {
        var items = new[] { Item("goto", "进入工作台"), Item("save", "保存") };
        var glossary = new List<GlossaryTerm> { Term("工作台", en: "Workspace") };
        var client = new ResponderChatClient(prompt => prompt.Contains("工作台") ? "Go to Workspace" : "Save");

        var results = await Create(client).TranslateBatchAsync("p", "zh-CN", ["en-US"], items, glossary);

        Assert.Equal(
            new[]
            {
                "Reference the following translations:\n工作台 translates to Workspace\n\n" +
                "Translate the following text into English. Note that you must ONLY output the translated result without any additional explanation:\n\n" +
                "进入工作台",
                DefaultEnglish + "保存" // 没命中术语的词条不带任何术语
            },
            client.Prompts);
        Assert.All(results, r => Assert.Empty(r.ValidationIssues));
    }

    [Fact]
    public async Task A_Term_Without_A_Rule_For_The_Target_Culture_Does_Not_Change_The_Prompt()
    {
        var item = Item("goto", "进入工作台");
        var glossary = new List<GlossaryTerm> { Term("工作台", en: "Workspace") }; // 只有 en-US 的标准译法
        var client = new ResponderChatClient(_ => "ワークスペースへ");

        await Create(client).TranslateBatchAsync("p", "zh-CN", ["ja-JP"], [item], glossary);

        Assert.Equal(DefaultJapanese + "进入工作台", Assert.Single(client.Prompts));
    }

    [Fact]
    public async Task Keep_Required_And_Forbidden_Terms_Join_The_Task_List_In_A_Fixed_Order()
    {
        var item = Item("goto", "在 Lingua 里进入工作台");
        var glossary = new List<GlossaryTerm>
        {
            Term("工作台", en: "Workspace", forbiddenEn: ["Dashboard", "Console"]),
            Term("Lingua", doNotTranslate: true)
        };
        var client = new ResponderChatClient(_ => "Go to the Workspace in Lingua");

        var result = Assert.Single(await Create(client).TranslateBatchAsync("p", "zh-CN", ["en-US"], [item], glossary));

        Assert.Equal(
            "[Source Text]\n在 Lingua 里进入工作台\n\n" +
            "[Translation Tasks]\n" +
            "1. Do not translate \"Lingua\"; keep it exactly as \"Lingua\".\n" +
            "2. Translate \"工作台\" as \"Workspace\".\n" +
            "3. Never translate \"工作台\" as \"Dashboard\", \"Console\".\n" +
            $"4. {OnlyOutputTask}\n" +
            "5. Translate the [Source Text] into English.",
            Assert.Single(client.Prompts));
        Assert.Empty(result.ValidationIssues);
    }

    [Fact]
    public void Every_Kind_Of_Constraint_Is_Listed_Context_First_And_Repair_Note_Last()
    {
        var item = Item("goto", "在 Lingua 里进入工作台，共 {count} 项", context: "导航提示", maxLength: 40);
        var glossary = new List<GlossaryTerm>
        {
            Term("Lingua", doNotTranslate: true),
            Term("工作台", en: "Workspace", forbiddenEn: ["Dashboard"])
        };

        var prompt = TranslationModelPrompts.Build("en-US", item, glossary, previousTranslation: "Go to Dashboard");

        Assert.Equal(
            "[Source Text]\n在 Lingua 里进入工作台，共 {count} 项\n\n" +
            "[Translation Tasks]\n" +
            "1. Take the following context into account: 导航提示\n" +
            "2. Do not translate \"Lingua\"; keep it exactly as \"Lingua\".\n" +
            "3. Translate \"工作台\" as \"Workspace\".\n" +
            "4. Never translate \"工作台\" as \"Dashboard\".\n" +
            "5. Keep these placeholders exactly as written, without translating or changing them: {count}.\n" +
            "6. The translation must not be longer than 40 characters.\n" +
            "7. A previous translation, \"Go to Dashboard\", broke the requirements above. Write a corrected translation.\n" +
            $"8. {OnlyOutputTask}\n" +
            "9. Translate the [Source Text] into English.",
            prompt);
    }

    // ------------------------------------------------------------------
    // 回复整理
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("  Save \n", "Save")]
    [InlineData("<think>placeholders like {x} must stay\nthinking…</think>\nSave", "Save")]
    [InlineData("```\nSave\n```", "Save")]
    [InlineData("```text\nSave\n```", "Save")]
    [InlineData("<think>…</think>\n```\nSave\n```", "Save")]
    public async Task Replies_Are_Cleaned_Into_Plain_Translations(string reply, string expected)
    {
        var client = new ResponderChatClient(_ => reply);

        var result = Assert.Single(await Create(client).TranslateBatchAsync("p", "zh-CN", ["en-US"], [Item("save", "保存")], []));

        Assert.Equal(expected, result.TranslatedText);
    }

    [Fact]
    public async Task A_Truncated_Reasoning_Block_Is_Not_Mistaken_For_A_Translation()
    {
        // 推理模型被输出上限截断：只有 <think> 开头、没有结尾，剩下的全是思考过程
        var client = new ResponderChatClient(_ => "<think>The user wants a translation of 保存, which means");

        var ex = await Assert.ThrowsAsync<AiTranslationException>(() =>
            Create(client).TranslateBatchAsync("p", "zh-CN", ["en-US"], [Item("save", "保存")], []));

        Assert.Contains("空内容", ex.Message);
        Assert.Empty(ex.PartialResults);
    }

    [Fact]
    public async Task A_Fenced_Source_Keeps_Its_Fence_In_The_Translation()
    {
        const string fenced = "```\nls -la\n```";
        var client = new ResponderChatClient(_ => fenced);

        var result = Assert.Single(await Create(client).TranslateBatchAsync("p", "zh-CN", ["en-US"], [Item("cmd", fenced)], []));

        Assert.Equal(fenced, result.TranslatedText);
    }

    // ------------------------------------------------------------------
    // 校验与修复（一次）
    // ------------------------------------------------------------------

    [Fact]
    public async Task Missing_Placeholder_Is_Repaired_Once_With_The_Previous_Translation_In_The_Task_List()
    {
        var item = Item("count", "保存 {count} 项");
        var replies = new Queue<string>(["Save items", "Save {count} items"]);
        var client = new ResponderChatClient(_ => replies.Dequeue());

        var result = Assert.Single(await Create(client).TranslateBatchAsync("p", "zh-CN", ["en-US"], [item], []));

        Assert.Equal(2, client.Requests.Count);
        Assert.Equal(
            "[Source Text]\n保存 {count} 项\n\n" +
            "[Translation Tasks]\n" +
            "1. Keep these placeholders exactly as written, without translating or changing them: {count}.\n" +
            "2. A previous translation, \"Save items\", broke the requirements above. Write a corrected translation.\n" +
            $"3. {OnlyOutputTask}\n" +
            "4. Translate the [Source Text] into English.",
            client.Prompts[1]);

        Assert.Equal("Save {count} items", result.TranslatedText);
        Assert.DoesNotContain(result.ValidationIssues, i => i.IsBlocking);
    }

    [Fact]
    public async Task Glossary_Violation_Is_Repaired_Through_The_Task_List_Not_The_Terminology_Template()
    {
        var item = Item("goto", "进入工作台");
        var glossary = new List<GlossaryTerm> { Term("工作台", en: "Workspace") };
        var replies = new Queue<string>(["Go to Dashboard", "Go to Workspace"]);
        var client = new ResponderChatClient(_ => replies.Dequeue());

        var result = Assert.Single(await Create(client).TranslateBatchAsync("p", "zh-CN", ["en-US"], [item], glossary));

        Assert.Equal(
            "[Source Text]\n进入工作台\n\n" +
            "[Translation Tasks]\n" +
            "1. Translate \"工作台\" as \"Workspace\".\n" +
            "2. A previous translation, \"Go to Dashboard\", broke the requirements above. Write a corrected translation.\n" +
            $"3. {OnlyOutputTask}\n" +
            "4. Translate the [Source Text] into English.",
            client.Prompts[1]);
        Assert.Equal("Go to Workspace", result.TranslatedText);
        Assert.Empty(result.ValidationIssues);
    }

    [Fact]
    public async Task A_Repair_That_Is_No_Better_Keeps_The_Original_Flagged_And_Does_Not_Retry_Again()
    {
        var item = Item("count", "保存 {count} 项");
        var replies = new Queue<string>(["Save items", "Save things"]);
        var client = new ResponderChatClient(_ => replies.Dequeue());

        var result = Assert.Single(await Create(client).TranslateBatchAsync("p", "zh-CN", ["en-US"], [item], []));

        Assert.Equal(2, client.Requests.Count);
        Assert.Equal("Save items", result.TranslatedText);
        Assert.Contains(result.ValidationIssues, i => i.IsBlocking && i.RuleCode == "PLACEHOLDER_MISSING");
    }

    [Fact]
    public async Task A_Failed_Repair_Request_Keeps_The_Original_Translation_Flagged_Instead_Of_Throwing()
    {
        var item = Item("count", "保存 {count} 项");
        var steps = new Queue<object>(["Save items", new HttpRequestException("repair endpoint down")]);
        var client = new ResponderChatClient(_ => steps.Dequeue());

        var result = Assert.Single(await Create(client).TranslateBatchAsync("p", "zh-CN", ["en-US"], [item], []));

        Assert.Equal("Save items", result.TranslatedText);
        Assert.Contains(result.ValidationIssues, i => i.IsBlocking);
        Assert.Equal(2, client.Requests.Count);
    }

    [Fact]
    public async Task An_Empty_Repair_Reply_Keeps_The_Original_Translation()
    {
        var item = Item("count", "保存 {count} 项");
        var replies = new Queue<string>(["Save items", "   "]);
        var client = new ResponderChatClient(_ => replies.Dequeue());

        var result = Assert.Single(await Create(client).TranslateBatchAsync("p", "zh-CN", ["en-US"], [item], []));

        Assert.Equal("Save items", result.TranslatedText);
        Assert.Contains(result.ValidationIssues, i => i.IsBlocking);
    }

    // ------------------------------------------------------------------
    // 失败：照常可见，并给出对本模式有用的提示
    // ------------------------------------------------------------------

    [Fact]
    public async Task A_Failure_Stops_The_Run_And_Keeps_Completed_Entries_As_Partial_Results()
    {
        var items = Enumerable.Range(0, 3).Select(i => Item($"k{i}", $"文案{i}")).ToArray();
        var client = new ResponderChatClient(prompt =>
            prompt.EndsWith("文案1", StringComparison.Ordinal) ? new HttpRequestException("503 service busy") : "T");

        var ex = await Assert.ThrowsAsync<AiTranslationException>(() =>
            Create(client).TranslateBatchAsync("p", "zh-CN", ["en-US"], items, []));

        Assert.Contains("503 service busy", ex.Message);
        Assert.Contains($"{Model} @ 10.0.0.5:12434", ex.Message);
        Assert.Equal(new[] { items[0].EntryId }, ex.PartialResults.Select(r => r.EntryId));
        Assert.Equal(2, client.Requests.Count); // 第三条不再发起
    }

    [Fact]
    public async Task An_Empty_Reply_Fails_With_A_Hint_About_PromptMode()
    {
        var client = new ResponderChatClient(_ => "  \n");

        var ex = await Assert.ThrowsAsync<AiTranslationException>(() =>
            Create(client).TranslateBatchAsync("p", "zh-CN", ["en-US"], [Item("save", "保存")], []));

        Assert.Contains("空内容", ex.Message);
        Assert.Contains("Lingua:AI:PromptMode", ex.Message);
        Assert.Contains(Model, ex.Message);
        Assert.Empty(ex.PartialResults);
    }

    [Fact]
    public async Task A_Timeout_Points_At_RequestTimeoutSeconds_And_MaxConcurrency_Not_BatchSize()
    {
        var client = new ResponderChatClient(_ => new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"));

        var ex = await Assert.ThrowsAsync<AiTranslationException>(() =>
            Create(client).TranslateBatchAsync("p", "zh-CN", ["en-US"], [Item("save", "保存")], []));

        Assert.Contains("超时", ex.Message);
        Assert.Contains("Lingua:AI:RequestTimeoutSeconds", ex.Message);
        Assert.Contains("Lingua:AI:MaxConcurrency", ex.Message);
        Assert.DoesNotContain("BatchSize", ex.Message); // 此模式逐条请求，BatchSize 与超时无关
    }

    // ------------------------------------------------------------------
    // 采样参数
    // ------------------------------------------------------------------

    [Fact]
    public async Task Translation_Mode_Sends_The_Official_Sampling_Defaults_Without_TopK()
    {
        var client = new ResponderChatClient(_ => "T");

        await Create(client).TranslateBatchAsync("p", "zh-CN", ["en-US"], [Item("save", "保存")], []);

        var options = Assert.Single(client.Requests).Options;
        Assert.NotNull(options);
        Assert.Equal(0.7f, options.Temperature);
        Assert.Equal(0.6f, options.TopP);
        Assert.Equal(2048, options.MaxOutputTokens);
        Assert.Null(options.TopK);
        Assert.Null(options.RawRepresentationFactory); // top_k 不是 OpenAI 标准字段：没配置就不发
    }

    [Fact]
    public async Task Configured_Sampling_Values_Override_The_Defaults_And_TopK_Rides_On_The_Raw_Options()
    {
        var client = new ResponderChatClient(_ => "T");
        var service = Create(client, o =>
        {
            o.Temperature = 0.2f;
            o.TopP = 0.9f;
            o.TopK = 20;
            o.MaxOutputTokens = 512;
        });

        await service.TranslateBatchAsync("p", "zh-CN", ["en-US"], [Item("save", "保存")], []);

        var options = Assert.Single(client.Requests).Options;
        Assert.NotNull(options);
        Assert.Equal(0.2f, options.Temperature);
        Assert.Equal(0.9f, options.TopP);
        Assert.Equal(512, options.MaxOutputTokens);
        Assert.NotNull(options.RawRepresentationFactory);
        Assert.IsType<ChatCompletionOptions>(options.RawRepresentationFactory(client));
    }

    [Fact]
    public async Task Chat_Mode_Sends_No_Options_Unless_They_Are_Configured()
    {
        var item = Item("save", "保存");
        var reply = "{\"" + item.EntryId + "\":\"Save\"}";

        var plain = new ResponderChatClient(_ => reply);
        await Create(plain, o => o.PromptMode = AiPromptMode.Chat).TranslateBatchAsync("p", "zh-CN", ["en-US"], [item], []);
        Assert.Null(Assert.Single(plain.Requests).Options);

        var tuned = new ResponderChatClient(_ => reply);
        await Create(tuned, o =>
        {
            o.PromptMode = AiPromptMode.Chat;
            o.Temperature = 0.1f;
        }).TranslateBatchAsync("p", "zh-CN", ["en-US"], [item], []);

        var options = Assert.Single(tuned.Requests).Options;
        Assert.NotNull(options);
        Assert.Equal(0.1f, options.Temperature);
        Assert.Null(options.TopP);
        Assert.Null(options.MaxOutputTokens);
    }

    /// <summary>
    /// 端到端：用真实的 OpenAI SDK + MEAI 适配器，把请求落在假 HTTP 通道上，直接看请求体。
    /// 要证明两件事：采样参数确实写进了请求体，以及 MEAI 本身不会映射的 top_k 通过 Raw 选项补进去了。
    /// </summary>
    [Fact]
    public async Task Sampling_Parameters_Including_TopK_Reach_The_Request_Body()
    {
        var handler = new CapturingHandler(reply: "Save");
        using var http = new HttpClient(handler);
        var openAi = new OpenAIClient(new ApiKeyCredential("test-key"), new OpenAIClientOptions
        {
            Endpoint = new Uri(Endpoint),
            Transport = new HttpClientPipelineTransport(http)
        });
        var service = Create(openAi.GetChatClient(Model).AsIChatClient(), o => o.TopK = 20);

        var result = Assert.Single(await service.TranslateBatchAsync("p", "zh-CN", ["en-US"], [Item("save", "保存")], []));

        Assert.Equal("Save", result.TranslatedText);
        Assert.Equal("/v1/chat/completions", Assert.Single(handler.Paths));

        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        var root = body.RootElement;
        Assert.Equal(Model, root.GetProperty("model").GetString());
        Assert.Equal(0.7, root.GetProperty("temperature").GetDouble(), 3);
        Assert.Equal(0.6, root.GetProperty("top_p").GetDouble(), 3);
        Assert.Equal(20, root.GetProperty("top_k").GetInt32());
        Assert.Equal(2048, root.GetProperty("max_completion_tokens").GetInt32());

        // 官方模板：一条用户消息，没有系统消息
        var message = Assert.Single(root.GetProperty("messages").EnumerateArray());
        Assert.Equal("user", message.GetProperty("role").GetString());
        Assert.Equal(DefaultEnglish + "保存", MessageText(message.GetProperty("content")));
    }

    [Fact]
    public async Task Without_TopK_The_Request_Body_Has_No_TopK_Field()
    {
        var handler = new CapturingHandler(reply: "Save");
        using var http = new HttpClient(handler);
        var openAi = new OpenAIClient(new ApiKeyCredential("test-key"), new OpenAIClientOptions
        {
            Endpoint = new Uri(Endpoint),
            Transport = new HttpClientPipelineTransport(http)
        });
        var service = Create(openAi.GetChatClient(Model).AsIChatClient());

        await service.TranslateBatchAsync("p", "zh-CN", ["en-US"], [Item("save", "保存")], []);

        using var body = JsonDocument.Parse(Assert.Single(handler.Bodies));
        Assert.False(body.RootElement.TryGetProperty("top_k", out _));
        Assert.True(body.RootElement.TryGetProperty("top_p", out _));
    }

    /// <summary>content 可能是字符串，也可能是 [{type:"text",text:"…"}] 分段数组（取决于 SDK 版本），统一取出文本。</summary>
    private static string MessageText(JsonElement content) =>
        content.ValueKind == JsonValueKind.String
            ? content.GetString()!
            : string.Concat(content.EnumerateArray().Select(part => part.GetProperty("text").GetString()));

    private sealed class CapturingHandler(string reply) : HttpMessageHandler
    {
        private readonly List<string> _bodies = [];
        private readonly List<string> _paths = [];

        public IReadOnlyList<string> Bodies
        {
            get
            {
                lock (_bodies)
                {
                    return [.. _bodies];
                }
            }
        }

        public IReadOnlyList<string> Paths
        {
            get
            {
                lock (_bodies)
                {
                    return [.. _paths];
                }
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (_bodies)
            {
                _bodies.Add(body);
                _paths.Add(request.RequestUri!.AbsolutePath);
            }

            var json = JsonSerializer.Serialize(new
            {
                id = "chatcmpl-test",
                @object = "chat.completion",
                created = 1700000000,
                model = Model,
                choices = new[]
                {
                    new { index = 0, message = new { role = "assistant", content = reply }, finish_reason = "stop" }
                },
                usage = new { prompt_tokens = 5, completion_tokens = 1, total_tokens = 6 }
            });

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }

    // ------------------------------------------------------------------
    // 配置绑定
    // ------------------------------------------------------------------

    private static ServiceProvider BuildAiServices(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLinguaAi(configuration);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void PromptMode_Defaults_To_Chat_So_Existing_Deployments_Keep_Their_Behaviour()
    {
        using var provider = BuildAiServices(new() { ["Lingua:AI:Endpoint"] = Endpoint });

        var options = provider.GetRequiredService<IOptions<LinguaAiOptions>>().Value;

        Assert.Equal(AiPromptMode.Chat, options.PromptMode);
        Assert.Null(options.Temperature);
        Assert.Null(options.TopP);
        Assert.Null(options.TopK);
        Assert.Null(options.MaxOutputTokens);
    }

    [Fact]
    public void Translation_Mode_And_Sampling_Options_Bind_From_Configuration()
    {
        using var provider = BuildAiServices(new()
        {
            ["Lingua:AI:Endpoint"] = Endpoint,
            ["Lingua:AI:ModelId"] = Model,
            ["Lingua:AI:PromptMode"] = "Translation",
            ["Lingua:AI:Temperature"] = "0.3",
            ["Lingua:AI:TopP"] = "0.8",
            ["Lingua:AI:TopK"] = "20",
            ["Lingua:AI:MaxOutputTokens"] = "1024"
        });

        var options = provider.GetRequiredService<IOptions<LinguaAiOptions>>().Value;

        Assert.Equal(AiPromptMode.Translation, options.PromptMode);
        Assert.Equal(0.3f, options.Temperature);
        Assert.Equal(0.8f, options.TopP);
        Assert.Equal(20, options.TopK);
        Assert.Equal(1024, options.MaxOutputTokens);
        Assert.IsType<AiTranslationService>(provider.GetRequiredService<IAiTranslationService>());
    }
}
