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

    /// <summary>状态模板（支持 {song} {artist} {album} {sep}）；空 = 用 StatusFormatter.DefaultTemplate。</summary>
    public string Template { get; set; } = "";

    /// <summary>暂停时清掉状态（false 则暂停时仍显示歌名）。默认 true。</summary>
    public bool ClearOnPause { get; set; } = true;

    /// <summary>本账号在玩真实 Steam 游戏时暂停推送（不覆盖游戏状态）。默认 true。</summary>
    public bool PauseWhenRealGame { get; set; } = true;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string DirPath
    {
        get
        {
            var appData = Environment.GetFolderPath(
                OperatingSystem.IsWindows() ? Environment.SpecialFolder.LocalApplicationData
                                            : Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "ypm-steam-bridge");
        }
    }

    public static string FilePath => Path.Combine(DirPath, "config.json");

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