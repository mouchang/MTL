namespace MutsumiLauncher.Services;

public sealed record CurseForgeMod(int Id, string Name, string Slug, string Summary, string? IconUrl, string Author, long Downloads, DateTimeOffset Updated);
public sealed record CurseForgeDependency(int ModId, int RelationType);
public sealed record CurseForgeFile(int Id, string FileName, string DisplayName, string DownloadUrl, string? Sha1, long Length,
    string ReleaseType, DateTimeOffset FileDate, IReadOnlyList<string> GameVersions, IReadOnlyList<string> Loaders, IReadOnlyList<CurseForgeDependency> Dependencies);
public sealed record CurseForgeModDetail(int Id, string Name, string Summary, string? IconUrl, string Author, long Downloads, DateTimeOffset Updated, string WebsiteUrl);
public sealed record CurseForgeSearchResult(IReadOnlyList<CurseForgeMod> Mods, long Total);
public sealed record CurseForgeFingerprintMatch(int ModId, int FileId, string FileName, string DisplayName, uint Fingerprint);
