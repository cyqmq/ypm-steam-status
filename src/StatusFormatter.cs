using System.Text;
using System.Text.RegularExpressions;

namespace YpmSteamBridge;

/// <summary>状态文本合成：单趟模板替换 + 控制字符清洗 + 按 UTF-8 字节截断（Steam 上限 128 字节）。</summary>
public static class StatusFormatter
{
    public const int MaxStatusBytes = 128;
    public const string DefaultTemplate = "正在听：{song} - {artist}";

    private static readonly Regex Placeholder = new(@"\{[^{}\r\n]+\}", RegexOptions.Compiled);

    /// <summary>返回要显示的状态文本；返回 null 表示"无内容可显示"（调用方应清除状态）。</summary>
    public static string? Compose(PlaybackState state, string? template)
    {
        if (state.Track is not { } track || string.IsNullOrWhiteSpace(track.Name)) return null;
        var tpl = string.IsNullOrWhiteSpace(template) ? DefaultTemplate : template;
        return Normalize(Expand(tpl, track, state.Lyric));
    }

    private static string Expand(string template, TrackInfo track, string? lyric)
    {
        // 单趟扫描：替换进去的文本不会被再次当作模板解释（防止歌名恰好是 {song} 之类）。
        return Placeholder.Replace(template, m => m.Value switch
        {
            "{song}" => track.Name,
            "{artist}" => track.Artist,
            "{album}" => track.Album,
            "{lyric}" => lyric ?? "",
            "{sep}" => " · ",
            _ => string.Empty, // 不认识的占位符展开为空
        }).Trim();
    }

    /// <summary>清洗控制字符、压缩连续空白，再按 UTF-8 字节截断到 Steam 上限。</summary>
    public static string Normalize(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var sb = new StringBuilder(text.Length);
        var lastSpace = false;
        foreach (var ch in text)
        {
            var c = char.IsControl(ch) ? ' ' : ch;
            if (c == ' ' && lastSpace) continue;
            sb.Append(c);
            lastSpace = c == ' ';
        }
        return TruncateUtf8(sb.ToString().Trim(), MaxStatusBytes);
    }

    private static string TruncateUtf8(string str, int maxBytes)
    {
        if (string.IsNullOrEmpty(str)) return str;
        if (Encoding.UTF8.GetByteCount(str) <= maxBytes) return str;

        var bytes = 0;
        var chars = 0;
        foreach (var rune in str.EnumerateRunes())
        {
            var len = rune.Utf8SequenceLength;
            if (bytes + len > maxBytes) break;
            bytes += len;
            chars += rune.Utf16SequenceLength;
        }
        return str[..chars];
    }
}