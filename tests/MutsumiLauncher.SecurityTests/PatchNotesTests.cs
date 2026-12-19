using MutsumiLauncher.Services;

internal static class PatchNotesTests
{
    internal static void Run(Action<string, Action> check)
    {
        check("官方更新公告目录解析", () =>
        {
            const string json = """{"entries":[{"id":"a","title":"Minecraft: Java Edition 26.4.1","version":"26.4.1","type":"release","date":"2026-12-17T14:36:40.000Z","shortText":"x","contentPath":"javaPatchNotes/26-4-1.json"},{"id":"b","version":"","contentPath":""}]}""";
            var list = PatchNotesService.ParseIndex(json);
            if (list.Count != 1 || list[0].Version != "26.4.1" || !list[0].IsRelease
                || list[0].ToString() != "26.4.1 · 正式版")
                throw new InvalidOperationException("公告目录解析不正确");
        });

        check("官方更新公告 HTML 转块（不闭合标签也能处理）", () =>
        {
            const string html = "<p>Intro<p>Happy &amp; mining<h1>Changes</h1><ul><li>Fixed a <code>bug</code> <li>Added <a href=https://example.com>x</a></ul>";
            var blocks = PatchNoteHtml.ToBlocks(html);
            var kinds = string.Join(",", blocks.Select(b => b.Kind));
            if (kinds != "p,p,h1,li,li" || blocks[0].Text != "Intro" || blocks[1].Text != "Happy & mining"
                || blocks[3].Text != "Fixed a bug" || blocks[4].Text != "Added x")
                throw new InvalidOperationException("HTML 转块结果不正确：" + kinds);
        });
    }
}