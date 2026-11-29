using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ShiroBot.AiChatPlugin.Tools.Skills;

/// <summary>技能的一个环境变量。Hosts 是允许携带它的域名，"*.example.com" 匹配所有子域名（不含 example.com 本身）。</summary>
internal sealed record SkillEnvVar(string Name, string Value, IReadOnlyList<string> Hosts)
{
    public string Placeholder => SkillEnv.PlaceholderFor(Name);

    public bool Allows(Uri url)
    {
        var host = url.IdnHost.TrimEnd('.').ToLowerInvariant();
        return Hosts.Any(allowed => allowed.StartsWith("*.", StringComparison.Ordinal)
            ? host.EndsWith(allowed[1..], StringComparison.Ordinal) && host.Length > allowed.Length - 1
            : host == allowed);
    }
}

/// <summary>
/// 已启用技能的环境变量快照。模型只写 <c>{{env.NAME}}</c> 占位符，http_fetch 发请求前才替换成真实值，
/// 并且只发往该变量允许的 HTTPS 域名；返回给模型的内容会把真实值替换回占位符。真实值不进入提示词、对话历史和日志。
/// </summary>
internal sealed class SkillEnv
{
    public static readonly SkillEnv Empty = new(new Dictionary<string, IReadOnlyList<SkillEnvVar>>());
    private static readonly Regex Pattern = new(@"\{\{\s*env\.([A-Za-z_][A-Za-z0-9_]{0,63})\s*\}\}", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private readonly Dictionary<string, SkillEnvVar> _vars = new(StringComparer.Ordinal);
    private readonly IReadOnlyDictionary<string, IReadOnlyList<SkillEnvVar>> _bySkill;

    /// <summary>bySkill 的键是技能名称；变量名在所有技能之间唯一，由 SkillStore 保证。</summary>
    public SkillEnv(IReadOnlyDictionary<string, IReadOnlyList<SkillEnvVar>> bySkill)
    {
        _bySkill = bySkill;
        foreach (var variable in bySkill.Values.SelectMany(list => list)) _vars.TryAdd(variable.Name, variable);
    }

    public bool IsEmpty => _vars.Count == 0;
    public IReadOnlyList<SkillEnvVar> ForSkill(string skill) => _bySkill.GetValueOrDefault(skill) ?? [];
    public static string PlaceholderFor(string name) => "{{env." + name + "}}";
    public static bool HasPlaceholder(string? text) => text is not null && text.Contains("{{", StringComparison.Ordinal) && Pattern.IsMatch(text);

    /// <summary>URL 里的占位符只能出现在查询参数中：放在域名里会通过 DNS 泄露，放在路径里会进入日志和错误信息。</summary>
    public static bool OnlyInQuery(string url)
    {
        var query = url.IndexOf('?');
        var fragment = url.IndexOf('#');
        if (query < 0 || fragment >= 0 && fragment < query) return false;
        return Pattern.Matches(url).All(match => match.Index > query && (fragment < 0 || match.Index + match.Length <= fragment));
    }

    /// <summary>把占位符换成真实值，encode 负责按所在位置转义；用到的变量记进 used。未知变量抛出 ArgumentException。</summary>
    public string Substitute(string text, Func<string, string> encode, ISet<SkillEnvVar> used)
    {
        if (!text.Contains("{{", StringComparison.Ordinal)) return text;
        return Pattern.Replace(text, match =>
        {
            var name = match.Groups[1].Value;
            if (!_vars.TryGetValue(name, out var variable))
                throw new ArgumentException($"Unknown env placeholder {PlaceholderFor(name)}. Only placeholders listed by a loaded skill can be used.");
            used.Add(variable);
            return encode(variable.Value);
        });
    }

    /// <summary>
    /// 把返回内容里出现的真实值替换回占位符：原样、URL 编码、JSON 转义、HTML 实体等常见回显写法都算。
    /// 兜底再把密钥里最长的一段字母数字（至少 12 位）也替换掉，转义方式没覆盖到时也拿不到可用的主体。
    /// </summary>
    public string Redact(string text)
    {
        if (IsEmpty || string.IsNullOrEmpty(text)) return text;
        foreach (var variable in _vars.Values.OrderByDescending(item => item.Value.Length))
            foreach (var form in Forms(variable.Value))
                text = text.Replace(form, variable.Placeholder, StringComparison.OrdinalIgnoreCase);
        return text;
    }

    private static IEnumerable<string> Forms(string value)
    {
        var forms = new HashSet<string>(StringComparer.Ordinal)
        {
            value, Uri.EscapeDataString(value), System.Net.WebUtility.UrlEncode(value), System.Net.WebUtility.HtmlEncode(value),
            JsonEncodedText.Encode(value).ToString(), JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString(),
            value.Replace("/", "\\/", StringComparison.Ordinal)
        };
        var core = Regex.Matches(value, "[A-Za-z0-9_.-]{12,}", RegexOptions.None, TimeSpan.FromSeconds(1))
            .Select(match => match.Value).OrderByDescending(part => part.Length).FirstOrDefault();
        if (core is not null) forms.Add(core);
        return forms.Where(form => form.Length >= 4).OrderByDescending(form => form.Length);
    }

    /// <summary>下载到的文件里是否带有真实值；文件无法打码，带有时整个丢弃。</summary>
    public bool Leaks(ReadOnlySpan<byte> bytes)
    {
        foreach (var variable in _vars.Values)
            if (bytes.IndexOf(Encoding.UTF8.GetBytes(variable.Value)) >= 0) return true;
        return false;
    }
}
