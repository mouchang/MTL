using System.Collections.ObjectModel;
using System.Windows.Media;
using MutsumiLauncher.Services;

namespace MutsumiLauncher.ViewModels;

public sealed class DependencyChip
{
    public required string ProjectId { get; init; }
    public required string Name { get; init; }
    public required string Tooltip { get; init; }
}

public sealed class ModrinthFileRow
{
    public required ModrinthVersion Version { get; init; }
    public required ModrinthFile File { get; init; }
    public ObservableCollection<DependencyChip> Dependencies { get; } = [];
    public string Title => Version.Name;
    public IReadOnlyList<string> ProjectLoaders { get; init; } = [];
    public string ProjectType { get; init; } = "mod";

    private string? EffectiveLoader
    {
        get
        {
            var loader = Version.Loaders.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(loader)) return loader.Trim().ToLowerInvariant();
            var project = ProjectLoaders.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(project)) return project.ToLowerInvariant();
            var name = Version.Name.ToLowerInvariant();
            if (name.Contains("neoforge")) return "neoforge";
            if (name.Contains("forge")) return "forge";
            if (name.Contains("fabric")) return "fabric";
            if (name.Contains("quilt")) return "quilt";
            return null;
        }
    }

    public string LoaderInitial => EffectiveLoader switch
    {
        "fabric" => "F", "forge" => "Fg", "neoforge" => "N", "quilt" => "Q",
        _ => ProjectType == "modpack" ? "包" : "?",
    };

    // 所有行共享冻结画刷，绑定重读时不再反复创建相同对象。
    private static readonly IReadOnlyDictionary<string, Brush> LoaderBrushes = new Dictionary<string, Brush>
    {
        ["fabric"] = Frozen(0x4E, 0x9E, 0x72), ["forge"] = Frozen(0xC9, 0x7B, 0x4A),
        ["neoforge"] = Frozen(0x6F, 0xA8, 0xDC), ["quilt"] = Frozen(0x9B, 0x7B, 0xC9),
        [""] = Frozen(0x8F, 0x9E, 0x94),
    };
    public Brush LoaderBrush => LoaderBrushes.TryGetValue(EffectiveLoader ?? "", out var brush) ? brush : LoaderBrushes[""];
    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b)); brush.Freeze(); return brush;
    }

    public string Subtitle
    {
        get
        {
            var loaders = string.Join(" / ", Version.Loaders.Select(Capitalize));
            var type = Version.VersionType switch { "beta" => " · 测试版", "alpha" => " · 内测版", _ => string.Empty };
            return $"{loaders} · {File.Filename}{type}";
        }
    }
    private static string Capitalize(string value) => string.IsNullOrEmpty(value) ? value : char.ToUpperInvariant(value[0]) + value[1..];
}
