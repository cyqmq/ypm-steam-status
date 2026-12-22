namespace YpmSteamBridge;

/// <summary>插件发来的播放状态（newline-delimited JSON 的一行）。字段与 plugin/index.js 的 toState() 对齐。</summary>
public sealed class PlaybackState
{
    public string Type { get; set; } = "status";
    public bool Playing { get; set; }
    public TrackInfo? Track { get; set; }
    public long PositionMs { get; set; }

    /// <summary>插件设置里的模板（可为空）；为空时用 config.json 的 Template。</summary>
    public string? Format { get; set; }

    /// <summary>插件设置：暂停时清掉状态；null=不改配置（旧插件/手动 POST）。</summary>
    public bool? ClearOnPause { get; set; }

    /// <summary>插件设置：玩真实 Steam 游戏时暂停推送；null=不改配置。</summary>
    public bool? PauseWhenRealGame { get; set; }

    /// <summary>插件设置：状态更新方式（"direct" / "clearSet"）；null=不改配置。</summary>
    public string? UpdateMode { get; set; }

    /// <summary>当前歌词行（插件在歌词模式下算好发来）；为空/未启用时为 null。</summary>
    public string? Lyric { get; set; }
}

public sealed class TrackInfo
{
    public string Name { get; set; } = "";
    public string Artist { get; set; } = "";
    public string Album { get; set; } = "";
    public long DurationMs { get; set; }
}