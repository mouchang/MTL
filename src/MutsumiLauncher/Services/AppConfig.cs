using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MutsumiLauncher.Services;

/// <summary>启动器配置（数据目录下的 config.json；敏感字段使用当前 Windows 用户 DPAPI）。</summary>
public sealed class AppConfig
{
    public string PlayerName { get; set; } = string.Empty;

    public string SelectedVersion { get; set; } = string.Empty;

    public string JavaPath { get; set; } = string.Empty;

    /// <summary>手动配置时使用的内存（MB）；是否生效由 <see cref="MemoryAuto"/> 决定。</summary>
    public int MemoryMb { get; set; } = 4096;

    /// <summary>内存是否由「自动配置」决定（按物理内存的一半）。</summary>
    public bool MemoryAuto { get; set; } = true;

    /// <summary>实际分配的内存量（MB）：自动模式取 <see cref="SystemMemory.AutoMb"/>。</summary>
    [JsonIgnore]
    public int EffectiveMemoryMb => MemoryAuto || MemoryMb <= 0 ? SystemMemory.AutoMb : MemoryMb;

    public bool VersionIsolation { get; set; } = true;

    public List<Account> Accounts { get; set; } = [];

    public string SelectedAccount { get; set; } = string.Empty;

    /// <summary>
    /// 微软登录用的 clientId（也可用环境变量 MTL_MS_CLIENT_ID）。
    /// 默认是 MTL 在 Azure 上注册、已通过 Mojang AppID 审核的应用；需要换成自己的应用时改这里。
    /// </summary>
    public string MicrosoftClientId { get; set; } = "15263b9d-c342-48cb-8a6e-8c6ca4bfb433";

    /// <summary>Modrinth Personal Access Token（也可用环境变量 MTL_MODRINTH_TOKEN）。</summary>
    [JsonConverter(typeof(ProtectedSecretConverter))]
    public string ModrinthToken { get; set; } = string.Empty;

    /// <summary>
    /// Modrinth API 反代基址（默认走 mtl-modrinth-api Worker，末尾不带 /v2）。
    /// 留空则直连 api.modrinth.com。
    /// </summary>
    public string ModrinthProxy { get; set; } = "https://mtl.dpdns.org/md";

    /// <summary>
    /// CurseForge 反代地址（默认走 mtl-curseforge Worker）。
    /// 官方 Key 存在 Cloudflare 的 secret 里，客户端拿不到；留空则直接用社区镜像。
    /// </summary>
    public string CurseForgeProxy { get; set; } = "https://mtl.dpdns.org/cf/v1";

    /// <summary>游戏目录（版本 / 库 / 资源）。留空 = 安装目录下的 game\。</summary>
    public string GameRoot { get; set; } = string.Empty;

    /// <summary>目录布局版本：1 = 旧的扁平结构，2 = .minecraft 子目录。</summary>
    public int LayoutVersion { get; set; } = 1;

    /// <summary>引用模式登记的外部 .minecraft（只引用、不复制）。</summary>
    public List<ExternalRoot> ExternalRoots { get; set; } = [];

    /// <summary>更新检查仓库（owner/repo）。</summary>
    public string UpdateRepo { get; set; } = "mouchang/MTL";

    /// <summary>可选的更新代理（Cloudflare Worker），为空时直连 GitHub API。</summary>
    public string UpdateProxy { get; set; } = "https://releases.mtl.dpdns.org/gh";

    /// <summary>原版文件下载源：auto（默认，测速择优）/ mirror（BMCLAPI）/ official。</summary>
    public string VanillaMirror { get; set; } = "auto";

    /// <summary>版本清单（正式版/预览版列表）下载源，与文件下载分开设置。</summary>
    public string VanillaListMirror { get; set; } = "auto";

    /// <summary>社区下载源：mcim（默认，国内加速）或 official。</summary>
    public string ModMirror { get; set; } = "auto";

    /// <summary>主题：light（默认）/ dark / custom。</summary>
    public string ThemeMode { get; set; } = "light";

    /// <summary>自定义主题的主色（#AARRGGBB）。</summary>

    /// <summary>自定义主题的底色：light / dark。</summary>
    public string ThemeBase { get; set; } = "light";

    /// <summary>自定义主题里逐项改过的颜色（键 → #AARRGGBB），未改的项留空。</summary>
    public Dictionary<string, string> ThemeCustomColors { get; set; } = [];

    /// <summary>（已废弃）内置代理开关，仅为兼容旧配置保留，不再生效。</summary>
    public bool BuiltInProxyEnabled { get; set; } = true;

    /// <summary>（已废弃）内置代理节点，仅为兼容旧配置保留。</summary>
    public string BuiltInProxyNode { get; set; } = "美国|BGP②|X0.2";

    /// <summary>设备标识，首次运行生成，用于订阅网关白名单。</summary>
    public string DeviceId { get; set; } = "";

    /// <summary>是否已经做过首次启动的代理自检（只做一次）。</summary>
    public bool ProxySelfTestDone { get; set; }

    /// <summary>首次启动的公告页（代理内核提示 + 免责申明）是否已经看过。</summary>
    public bool AnnouncementShown { get; set; }

    /// <summary>网络代理：auto（默认，有可用系统代理就用）/ direct / system / custom。</summary>
    public string NetworkMode { get; set; } = "auto";

    /// <summary>用户是否手动选过代理模式；没选过时允许自动迁移到 auto。</summary>
    public bool NetworkModeChosen { get; set; }

    public string ProxyHost { get; set; } = "127.0.0.1";

    public int ProxyPort { get; set; } = 7890;


    private static readonly string ConfigPath = Path.Combine(AppPaths.DataRoot, "config.json");
    internal static string? PendingDataRoot { get; set; }
    internal static object PersistenceGate => SaveGate;

    private static AppConfig? _current;
    private static readonly object SaveGate = new();

    public static AppConfig Current => _current ??= Load();

    public static AppConfig Load()
    {
        var config = ConfigurationStore.Load<AppConfig>(ConfigPath, Validate, ConfirmRecovery);
        if (!config.NetworkModeChosen && config.NetworkMode.Equals("direct", StringComparison.OrdinalIgnoreCase))
            config.NetworkMode = "auto";
        config.Save();
        return config;
    }

    internal static Func<string, bool>? ConfirmRecovery { get; set; }

    internal static void Validate(AppConfig config)
    {
        // JSON 可以显式把非空属性设为 null；拒绝而不是在后续初始化中崩溃/覆写。
        foreach (var property in typeof(AppConfig).GetProperties().Where(p => p.CanWrite && !p.PropertyType.IsValueType))
            if (property.GetValue(config) is null) throw new InvalidDataException("配置字段不能为空：" + property.Name);
        if (config.Accounts.Any(a => a is null || a.Name is null || a.Type is null || a.Uuid is null
            || a.AccessToken is null || a.RefreshToken is null || a.ExpiresAt is null))
            throw new InvalidDataException("账号配置不完整。");
    }

    public void Save()
    {
        if (!TrySave(out var error)) throw new ConfigurationPersistenceException("配置未保存：" + error);
    }

    public bool TrySave(out string? error)
    {
        lock (SaveGate)
        {
            try
            {
                // 先序列化：DPAPI 失败时不修改旧配置，绝不回退为明文。
                Validate(this);
                var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
                WriteSnapshot(ConfigPath, PendingDataRoot is null ? null : Path.Combine(PendingDataRoot, "config.json"), json);
                error = null;
                return true;
            }
            catch (Exception ex)
            {
                AppLog.Error(ex, "save config");
                error = ex.Message;
                return false;
            }
        }
    }

    internal static void WriteSnapshot(string activePath, string? pendingPath, string json)
    {
        // 待生效配置同步失败时不得返回成功；旧配置写入失败则回滚待生效快照。
        var previous = pendingPath is not null && File.Exists(pendingPath) ? File.ReadAllText(pendingPath) : null;
        if (pendingPath is not null) AtomicFile.WriteText(pendingPath, json);
        try { AtomicFile.WriteText(activePath, json); }
        catch
        {
            if (pendingPath is not null)
            {
                if (previous is not null) AtomicFile.WriteText(pendingPath, previous);
                else File.Delete(pendingPath);
            }
            throw;
        }
        ConfigurationStore.Snapshot(activePath, json);
        if (pendingPath is not null) ConfigurationStore.Snapshot(pendingPath, json);
    }
}
