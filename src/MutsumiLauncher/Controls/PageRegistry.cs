using System.Windows.Controls;

namespace MutsumiLauncher.Controls;

/// <summary>按需创建并缓存页面；未访问的页面不创建控件、计时器或扫描任务。</summary>
internal sealed class PageRegistry
{
    private readonly Dictionary<string, Func<UserControl>> _factories = new(StringComparer.Ordinal);
    private readonly Dictionary<string, UserControl> _pages = new(StringComparer.Ordinal);
    internal int Count => _factories.Count;
    internal IEnumerable<KeyValuePair<string, UserControl>> Created => _pages;
    internal void Register(string key, Func<UserControl> factory) => _factories.Add(key, factory);
    internal bool TryGetValue(string key, out UserControl? page) => _pages.TryGetValue(key, out page);
    internal bool TryCreate(string key, out UserControl? page)
    {
        if (_pages.TryGetValue(key, out page)) return true;
        if (!_factories.TryGetValue(key, out var factory)) return false;
        page = factory();
        _pages.Add(key, page);
        return true;
    }
}
