using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace YpmSteamBridge;

/// <summary>桥接程序配置，存于 %LocalAppData%\ypm-steam-bridge\config.json（Windows）/ ~/.config/ypm-steam-bridge（其他）。</summary>
public sealed class Config
{
    /// <summary>与插件 PIPE_NAME、host.ipc 通道名一致。</summary>
    public const string ChannelName = "ypm-steam-bridge";

    /// <summary>回环 HTTP 端口：插件 POST 状态到这里（与 plugin/index.js 的 HTTP 一致）。</summary>
    public const int HttpPort = 47824;
    public const string HttpPrefix = "http://127.0.0.1:47824/";

    public string SteamUsername { get; set; } = "";

    /// <summary>DPAPI(CurrentUser) 加密后的 Steam 刷新令牌（Base64）。非 Windows 平台为明文 Base64。</summary>
    public string EncryptedRefreshToken { get; set; } = "";

    /// <summary>状态模板（支持 {song} {artist} {album} {lyric} {sep} {paused}）；空 = 用 StatusFormatter.DefaultTemplate。</summary>
    public string Template { get; set; } = "";

    /// <summary>暂停时清掉状态（false 则暂停时仍显示歌名）。默认 true。</summary>
    public bool ClearOnPause { get; set; } = true;

    /// <summary>本账号在玩真实 Steam 游戏时暂停推送（不覆盖游戏状态）。默认 true。</summary>
    public bool PauseWhenRealGame { get; set; } = true;

    /// <summary>状态更新方式：direct = 直接发（MuSync 模型，无空白）；clearSet = 先清场再发（ASF 模型，有短暂"在线"空白但文字必定刷新）。默认 direct。</summary>
    public string UpdateMode { get; set; } = "direct";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly string DefaultDirPath = Path.Combine(
        Environment.GetFolderPath(
            OperatingSystem.IsWindows() ? Environment.SpecialFolder.LocalApplicationData
                                        : Environment.SpecialFolder.ApplicationData),
        "ypm-steam-bridge");

    /// <summary>
    /// 配置目录。插件模式经 --data-dir 指向「插件数据目录/桥接」——卸载插件时 YesPlayMusic 会删除整个
    /// 插件数据目录，登录令牌随之自动清除，不会残留。独立运行（--login / 手动）用旧默认路径。
    /// </summary>
    public static string DirPath { get; private set; } = DefaultDirPath;

    public static string FilePath => Path.Combine(DirPath, "config.json");

    /// <summary>由 Program 在解析 --data-dir 后调用；必须在 Load() 之前。</summary>
    public static void SetDataDir(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path)) DirPath = path;
    }

    public static Config Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Config>(File.ReadAllText(FilePath), Json) ?? new Config();
        }
        catch (Exception ex)
        {
            Logger.Warn($"配置文件读取失败，使用默认配置: {ex.Message}");
        }

        // 迁移：旧版本把配置放在 %LocalAppData%\ypm-steam-bridge。首次以插件数据目录运行且旧文件存在时，
        // 把它搬过去并删除旧位置，确保之后卸载插件时不会残留登录令牌（这是"自动解决"的一部分）。
        if (!string.Equals(DirPath, DefaultDirPath, StringComparison.OrdinalIgnoreCase))
        {
            var legacyPath = Path.Combine(DefaultDirPath, "config.json");
            if (File.Exists(legacyPath))
            {
                try
                {
                    Directory.CreateDirectory(DirPath);
                    File.Copy(legacyPath, FilePath, overwrite: true);
                    Logger.Info("已把登录会话迁移到插件数据目录（旧位置已清除）");
                    try { Directory.Delete(DefaultDirPath, recursive: true); } catch { /* 忽略 */ }
                    var migrated = JsonSerializer.Deserialize<Config>(File.ReadAllText(FilePath), Json);
                    if (migrated is not null) return migrated;
                }
                catch (Exception ex)
                {
                    Logger.Warn($"迁移配置文件失败: {ex.Message}");
                }
            }
        }

        return new Config();
    }

    public void Save()
    {
        Directory.CreateDirectory(DirPath);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
    }

    // ── 刷新令牌加解密 ──

    public void SetRefreshToken(string token)
    {
        var data = Encoding.UTF8.GetBytes(token);
        if (OperatingSystem.IsWindows())
        {
            EncryptedRefreshToken = Convert.ToBase64String(
                ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser));
        }
        else
        {
            Logger.Warn("当前平台没有 DPAPI，刷新令牌以明文保存（请自行保证文件权限）");
            EncryptedRefreshToken = Convert.ToBase64String(data);
        }
    }

    public string? GetRefreshToken()
    {
        if (string.IsNullOrEmpty(EncryptedRefreshToken)) return null;
        try
        {
            var data = Convert.FromBase64String(EncryptedRefreshToken);
            if (OperatingSystem.IsWindows())
                data = ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(data);
        }
        catch (Exception ex)
        {
            Logger.Warn($"刷新令牌解密失败（可能需要重新登录）: {ex.Message}");
            return null;
        }
    }

    /// <summary>清除保存的会话（账号 + 令牌），供界面"退出登录"使用。</summary>
    public void ClearSession()
    {
        SteamUsername = "";
        EncryptedRefreshToken = "";
        Save();
    }
}