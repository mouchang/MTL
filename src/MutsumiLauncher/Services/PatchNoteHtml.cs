using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace MutsumiLauncher.Services;

/// <summary>一个排版块：h1/h2/h3/h4、段落 p、列表项 li、引用 quote。</summary>
public sealed record PatchNoteBlock(string Kind, string Text);

/// <summary>
/// 把 Mojang 公告正文的简化 HTML 转成排版块。
/// 官方 HTML 很不规范（<p>、<li> 常常不闭合、属性不加引号），所以不用 XML 解析，
/// 只认块级标签，内联标签（a / code / strong / em / span）直接丢掉只保留文字。
/// </summary>
public static partial class PatchNoteHtml
{
    public static List<PatchNoteBlock> ToBlocks(string html)
    {
        var blocks = new List<PatchNoteBlock>();
        var text = new StringBuilder();
        var kind = "p";

        void Flush()
        {
            if (text.Length == 0) return;
            var value = Regex.Replace(WebUtility.HtmlDecode(text.ToString()), @"\s+", " ").Trim();
            text.Clear();
            if (value.Length > 0) blocks.Add(new PatchNoteBlock(kind, value));
        }

        foreach (Match match in Token().Matches(html))
        {
            var token = match.Value;
            if (token[0] != '<')
            {
                text.Append(token);
                continue;
            }

            var tag = TagName().Match(token);
            if (!tag.Success) continue;
            var name = tag.Groups[1].Value.ToLowerInvariant();
            var closing = token.StartsWith("</", StringComparison.Ordinal);

            switch (name)
            {
                case "br":
                    Flush();
                    continue;
                case "img":
                    continue;
                case "li":
                    Flush();
                    if (!closing) kind = "li";
                    continue;
                case "p":
                    Flush();
                    if (!closing) kind = "p";
                    continue;
                case "blockquote":
                    Flush();
                    if (!closing) kind = "quote";
                    continue;
                case "h1" or "h2" or "h3" or "h4" or "h5":
                    Flush();
                    if (!closing) kind = name == "h5" ? "h4" : name;
                    continue;
                case "ul" or "ol":
                    Flush();
                    continue;
            }
        }

        Flush();
        return blocks;
    }

    [GeneratedRegex("<[^>]+>|[^<]+")]
    private static partial Regex Token();

    [GeneratedRegex(@"^</?([a-zA-Z0-9]+)")]
    private static partial Regex TagName();
}