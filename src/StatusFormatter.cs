using System.Text;
using System.Text.RegularExpressions;

namespace YpmSteamBridge;

/// <summary>
/// 状态文本合成：单趟模板替换 + 控制字符清洗 + 超长时按"可省"顺序丢弃次要部分（歌词→专辑→歌手，
/// 始终保住歌名），最后才按 UTF-8 字节截断（Steam 上限 128 字节）。
/// </summary>
public static class StatusFormatter
{
    public const int MaxStatusBytes = 128;
    public const string DefaultTemplate = "正在听：{song} - {artist}{paused}";

    private static readonly Regex Placeholder = new(@"\{[^{}\r\n]+\}", RegexOptions.Compiled);

    /// <summary>超长时依次尝试丢弃的可省占位符（前一个不够再丢下一个；歌名永不丢弃）。</summary>
    private static readonly string[][] DropLevels =
    {
        Array.Empty<string>(),
        new[] { "{lyric}" },
        new[] { "{lyric}", "{album}" },
        new[] { "{lyric}", "{album}", "{artist}" },
    };

    /// <summary>丢弃占位符后，剥离残留在头尾的分隔符（- · | / 、 ， 及其周围空白）。</summary>
    private static readonly Regex SeparatorRun = new(@"^[\s\-–—·|/、，,]+|[\s\-–—·|/、，,]+$", RegexOptions.Compiled);

    /// <summary>返回要显示的状态文本；返回 null 表示"无内容可显示"（调用方应清除状态）。</summary>
    public static string? Compose(PlaybackState state, string? template)
    {
        if (state.Track is not { } track || string.IsNullOrWhiteSpace(track.Name)) return null;
        var tpl = string.IsNullOrWhiteSpace(template) ? DefaultTemplate : template;

        // 逐级丢弃可省部分；某级放得下就直接返回。若连歌名都放不下，最后一级会走 Normalize 硬截断。
        foreach (var drop in DropLevels)
        {
            var text = Cleanse(Expand(tpl, track, state.Lyric, state.Playing, drop));
            if (Encoding.UTF8.GetByteCount(text) <= MaxStatusBytes) return text;
        }
        return Normalize(Expand(tpl, track, state.Lyric, state.Playing, DropLevels[^1]));
    }

    private static string Expand(string template, TrackInfo track, string? lyric, bool playing, string[] drop)
    {
        var hasPaused = template.Contains("{paused}", StringComparison.Ordinal);
        // 单趟扫描：替换进去的文本不会被再次当作模板解释（防止歌名恰好是 {song} 之类）。
        // {paused} 单独处理：始终作为后缀追加，避免分隔符清理破坏其位置。
        var text = Placeholder.Replace(template, m => m.Value switch
        {
            "{song}" => track.Name,
            "{artist}" => drop.Contains("{artist}") ? "" : track.Artist,
            "{album}" => drop.Contains("{album}") ? "" : track.Album,
            "{lyric}" => drop.Contains("{lyric}") ? "" : (lyric ?? ""),
            "{sep}" => " · ",
            _ => string.Empty, // 不认识的占位符（含 {paused}，稍后单独追加）展开为空
        }).Trim();

        // {lyric} 等占位符可能展开为空（超长丢弃，或插件判定无意义歌词后发空）。此时模板里
        // 可能残留「· 歌名」「歌名 - 」之类的头尾分隔符，统一清掉。
        text = SeparatorRun.Replace(text, string.Empty);
        if (hasPaused && !playing) text += " (Paused)";
        return text;
    }

    /// <summary>清洗控制字符、压缩连续空白、去掉首尾空白（不截断）。</summary>
    public static string Cleanse(string text)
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
        return sb.ToString().Trim();
    }

    /// <summary>清洗后按 UTF-8 字节截断到 Steam 上限。</summary>
    public static string Normalize(string text)
    {
        return TruncateUtf8(Cleanse(text), MaxStatusBytes);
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
