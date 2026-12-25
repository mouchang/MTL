using MutsumiLauncher.Services;

internal static class VersionOrderingTests
{
    internal static void Run(Action<string, Action> check)
    {
        check("修复版 1.1.5-fix.1 高于同核心正式版 1.1.5", () =>
        {
            if (Semver.Parse("1.1.5-fix.1").CompareTo(Semver.Parse("1.1.5")) <= 0)
                throw new InvalidOperationException("fix 修复版没有排在正式版之后。");
            if (Semver.Parse("1.1.5-fix.2").CompareTo(Semver.Parse("1.1.5-fix.1")) <= 0)
                throw new InvalidOperationException("fix 序号没有递增。");
            if (Semver.Parse("1.1.5-fix.1").CompareTo(Semver.Parse("1.1.6")) >= 0)
                throw new InvalidOperationException("fix 修复版不应超过下一版本。");
            if (Semver.Parse("1.1.5-beta.3").CompareTo(Semver.Parse("1.1.5")) >= 0)
                throw new InvalidOperationException("beta 应仍低于正式版。");
            UpdateTrust.ValidateVersion("1.1.5-fix.1");
        });
    }
}