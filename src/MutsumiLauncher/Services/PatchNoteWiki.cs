using System.Text.RegularExpressions;

namespace MutsumiLauncher.Services;

/// <summary>把中文 Minecraft Wiki 的 TextExtracts 纯文本（== 标题 == + 空行分段）转成和官方公告一样的排版块。</summary>
public static partial class PatchNoteWiki
{
    private static readonly HashSet<string> SkippedSections =
        ["视频", "注释", "参考", "导航", "外部链接", "参见", "另见"];

    public static List<PatchNoteBlock> ToBlocks(string extract)
    {
        var blocks = new List<PatchNoteBlock>();
        var paragraph = new List<string>();
        var skipSection = false;

        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;
            var text = string.Join("\n", paragraph);
            var single = paragraph.Count == 1;
            var looksLikeHeading = single && text.Length <= 28 && !EndsSentence(text);
            blocks.Add(new PatchNoteBlock(looksLikeHeading ? "h4" : "p", text));
            paragraph.Clear();
        }

        foreach (var raw in extract.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                FlushParagraph();
                continue;
            }

            var heading = Heading().Match(line);
            if (heading.Success)
            {
                FlushParagraph();
                var level = heading.Groups[1].Value.Length;
                var title = heading.Groups[2].Value.Trim();
                if (level <= 3) skipSection = SkippedSections.Contains(title);
                if (skipSection) continue;

                blocks.Add(new PatchNoteBlock(level <= 2 ? "h1" : level == 3 ? "h2" : level == 4 ? "h3" : "h4", title));
                continue;
            }

            if (!skipSection) paragraph.Add(line);
        }

        FlushParagraph();
        return blocks;
    }

    private static bool EndsSentence(string value)
        => value.Length > 0 && "。！？：:!?.".Contains(value[^1]);

    [GeneratedRegex(@"^(={2,6})\s*(.*?)\s*\1$")]
    private static partial Regex Heading();
}
