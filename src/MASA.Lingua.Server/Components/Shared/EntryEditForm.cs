using MASA.Lingua.Core.Domain;

namespace MASA.Lingua.Server.Components.Shared;

/// <summary>
/// 「编辑词条」抽屉保存的内容，只含<b>改动过</b>的部分：
/// <see cref="Context"/> 为 null = 上下文没动（仓储以 null 表示「保持原值」）；空串 = 清空；
/// <see cref="Translations"/> 只含改过的语种（语种 → 新文本），没动的语种不在其中，也就不会被连带改写。
/// </summary>
public sealed record EntryEdit(string? Context, IReadOnlyDictionary<string, string> Translations);

/// <summary>
/// 「编辑词条」抽屉的表单状态：打开那一刻的<b>基线</b>（词条里已保存的文本）+ 用户正在敲的<b>当前值</b>。
/// 纯逻辑、不依赖 Blazor，抽屉组件只负责渲染它，规则（哪些算改动、怎样组装保存内容）在这里直接可测。
/// <para>
/// 基线之外还有「矩阵行里尚未保存的草稿」：用户在行内别的格子里敲到一半，再点含换行的格子进抽屉，草稿作为当前值带进来
/// （于是它们对基线而言就是改动，保存时一并落库；在抽屉里改回原样则等于放弃那条草稿）。
/// </para>
/// </summary>
internal sealed class EntryEditForm
{
    private readonly IReadOnlyList<string> _cultures;
    private readonly string _defaultCulture;
    private readonly Dictionary<string, string> _baseline = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _baselineContext;
    private string _context;

    public EntryEditForm(
        TranslationEntry entry,
        IReadOnlyList<string> cultures,
        string defaultCulture,
        IReadOnlyDictionary<string, string>? drafts)
    {
        _cultures = cultures;
        _defaultCulture = defaultCulture;

        foreach (var culture in cultures)
        {
            var saved = EntryTranslations.Text(entry, culture, defaultCulture);
            _baseline[culture] = saved;
            _values[culture] = drafts is not null && drafts.TryGetValue(culture, out var draft) ? draft : saved;
        }

        _baselineContext = entry.Context ?? string.Empty;
        _context = _baselineContext;
    }

    /// <summary>「上下文与约束」当前值（null 一律按空串处理：输入框被清空时组件可能传 null）。</summary>
    public string Context
    {
        get => _context;
        set => _context = value ?? string.Empty;
    }

    public bool ContextChanged => !string.Equals(_context, _baselineContext, StringComparison.Ordinal);

    public string ValueOf(string culture) => _values.TryGetValue(culture, out var value) ? value : string.Empty;

    public void Set(string culture, string? value) => _values[culture] = value ?? string.Empty;

    public bool IsChanged(string culture) =>
        _values.TryGetValue(culture, out var value)
        && _baseline.TryGetValue(culture, out var baseline)
        && !string.Equals(value, baseline, StringComparison.Ordinal);

    /// <summary>改动处数：改过的语种数 + 上下文是否改过。</summary>
    public int ChangedCount => _cultures.Count(IsChanged) + (ContextChanged ? 1 : 0);

    /// <summary>
    /// 组装要保存的内容。<see cref="Result.Edit"/> 为 null 且 <see cref="Result.Error"/> 为 null = 没有任何改动，无需落库。
    /// 源语言文案不能被清空：它是其余语种译文与 AI 翻译的依据，也是词条存在的前提。
    /// </summary>
    public Result Build()
    {
        var changed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var culture in _cultures)
        {
            if (!IsChanged(culture))
            {
                continue;
            }

            var text = _values[culture];
            if (EntryTranslations.IsSource(culture, _defaultCulture) && string.IsNullOrWhiteSpace(text))
            {
                return new Result(null, "源语言文案不能为空：它是其余语种译文与 AI 翻译的依据。");
            }

            changed[culture] = text;
        }

        var context = ContextChanged ? _context : null;
        return changed.Count == 0 && context is null
            ? new Result(null, null)
            : new Result(new EntryEdit(context, changed), null);
    }

    /// <summary><see cref="Build"/> 的结果：要保存的内容，或校验失败的原因，或二者皆空（没有改动）。</summary>
    public readonly record struct Result(EntryEdit? Edit, string? Error);
}
