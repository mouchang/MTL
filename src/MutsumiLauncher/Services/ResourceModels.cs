namespace MutsumiLauncher.Services;

/// <summary>跨平台模型转换及深拷贝边界；缓存不向页面或安装流程暴露共享可变对象。</summary>
internal static class ResourceModels
{
    internal static ResourceHit Copy(ResourceHit hit) => new(new()
    {
        ProjectId = hit.Hit.ProjectId, Slug = hit.Hit.Slug, Title = hit.Hit.Title, Description = hit.Hit.Description,
        Author = hit.Hit.Author, Downloads = hit.Hit.Downloads, IconUrl = hit.Hit.IconUrl, Categories = [.. hit.Hit.Categories],
        ProjectType = hit.Hit.ProjectType, DateModified = hit.Hit.DateModified,
    }, hit.Platform, hit.Updated);

    internal static ModrinthProject Copy(ModrinthProject project) => new()
    {
        Id = project.Id, Slug = project.Slug, Title = project.Title, Description = project.Description, Body = project.Body,
        Categories = [.. project.Categories], Loaders = [.. project.Loaders], GameVersions = [.. project.GameVersions],
        Downloads = project.Downloads, IconUrl = project.IconUrl, Updated = project.Updated,
        SourceUrl = project.SourceUrl, ProjectType = project.ProjectType,
    };

    internal static ModrinthVersion Copy(ModrinthVersion version) => new()
    {
        Id = version.Id, Name = version.Name, VersionNumber = version.VersionNumber, ProjectId = version.ProjectId,
        GameVersions = [.. version.GameVersions], Loaders = [.. version.Loaders], VersionType = version.VersionType,
        DatePublished = version.DatePublished, Downloads = version.Downloads,
        Files = version.Files.Select(file => new ModrinthFile
        {
            Url = file.Url, Filename = file.Filename, Primary = file.Primary, Size = file.Size,
            Hashes = file.Hashes is null ? null : new() { Sha1 = file.Hashes.Sha1, Sha512 = file.Hashes.Sha512 },
        }).ToList(),
        Dependencies = version.Dependencies.Select(dependency => new ModrinthDependency
        {
            ProjectId = dependency.ProjectId, VersionId = dependency.VersionId,
            FileName = dependency.FileName, DependencyType = dependency.DependencyType,
        }).ToList(),
    };

    internal static ResourceHit Hit(CurseForgeMod mod, string projectType) => new(new()
    {
        ProjectId = mod.Id.ToString(), Slug = mod.Slug, Title = mod.Name, Description = mod.Summary,
        Author = mod.Author, Downloads = mod.Downloads, IconUrl = mod.IconUrl, ProjectType = projectType,
    }, ResourcePlatform.CurseForge, mod.Updated);

    internal static ModrinthProject Project(CurseForgeMod mod, string projectType) => new()
    {
        Id = mod.Id.ToString(), Slug = mod.Slug, Title = mod.Name, Description = mod.Summary,
        IconUrl = mod.IconUrl, Downloads = mod.Downloads, Updated = mod.Updated, ProjectType = projectType,
    };

    internal static ModrinthProject Project(CurseForgeModDetail detail, string projectType) => new()
    {
        Id = detail.Id.ToString(), Slug = detail.WebsiteUrl.TrimEnd('/').Split('/').LastOrDefault() ?? detail.Id.ToString(),
        Title = detail.Name, Description = detail.Summary, IconUrl = detail.IconUrl, Downloads = detail.Downloads,
        Updated = detail.Updated, ProjectType = projectType, SourceUrl = detail.WebsiteUrl,
    };

    internal static ModrinthVersion Version(CurseForgeFile file) => new()
    {
        Id = file.Id.ToString(), Name = file.DisplayName, VersionNumber = file.DisplayName,
        GameVersions = [.. file.GameVersions], Loaders = [.. file.Loaders], VersionType = file.ReleaseType, DatePublished = file.FileDate,
        Files = [new() { Url = file.DownloadUrl, Filename = file.FileName, Primary = true, Size = file.Length, Hashes = new() { Sha1 = file.Sha1 } }],
        Dependencies = file.Dependencies.Where(dependency => dependency.RelationType is 2 or 3)
            // 同一项目重复声明时 required 优先，不能因 optional 先出现就漏装必需依赖。
            .GroupBy(dependency => dependency.ModId).Select(group => new ModrinthDependency
            {
                ProjectId = group.Key.ToString(), DependencyType = group.Any(dependency => dependency.RelationType == 3) ? "required" : "optional",
            }).ToList(),
    };
}
