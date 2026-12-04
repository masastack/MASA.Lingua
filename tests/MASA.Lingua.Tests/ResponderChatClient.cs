using Microsoft.Extensions.AI;

namespace MASA.Lingua.Tests;

/// <summary>一次发给模型的请求：消息列表与选项（采样参数等）。</summary>
internal sealed record ChatRequest(IReadOnlyList<ChatMessage> Messages, ChatOptions? Options)
{
    /// <summary>所有消息文本按行拼接；只有一条用户消息时就是提示词本身。</summary>
    public string Prompt => string.Join("\n", Messages.Select(m => m.Text));
}

/// <summary>
/// 按提示词内容应答的假 <see cref="IChatClient"/>：并发请求的到达顺序不确定，用「提示词 → 回复」的函数代替按顺序的脚本
/// （按顺序的见 <see cref="ScriptedChatClient"/>）。responder 返回 string 当作模型回复，返回 Exception 则该次调用失败；线程安全。
/// </summary>
internal sealed class ResponderChatClient(Func<string, object> responder) : IChatClient
{
    private readonly Lock _gate = new();
    private readonly List<ChatRequest> _requests = [];

    /// <summary>已收到的请求（按到达顺序的快照）。</summary>
    public IReadOnlyList<ChatRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return [.. _requests];
            }
        }
    }

    public IReadOnlyList<string> Prompts => Requests.Select(r => r.Prompt).ToList();

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var request = new ChatRequest(messages.ToList(), options);
        lock (_gate)
        {
            _requests.Add(request);
        }

        var step = responder(request.Prompt);
        return step is Exception ex
            ? Task.FromException<ChatResponse>(ex)
            : Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, (string)step)));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
