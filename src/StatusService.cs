namespace YpmSteamBridge;

/// <summary>
/// 状态服务：持有最新一条播放状态，登录成功后 / 新状态到达时合成文本并推送到 Steam。
/// 推送去重（同文本不重发）+ 节流合并（最短间隔内只发最新文本，保证不会丢最后一次）+
/// "暂停时清状态""真实游戏时暂停推送"。
/// </summary>
public sealed class StatusService
{
    /// <summary>两次真实推送的最小间隔。歌词模式下歌词行变化很频繁，避免向 Steam 高频请求。</summary>
    private static readonly TimeSpan MinPushInterval = TimeSpan.FromMilliseconds(1500);

    private readonly SteamSession _session;
    private readonly Config _config;
    private readonly object _pushLock = new();
    private PlaybackState? _state;
    private string? _lastPushed;
    private string? _pendingText;   // 待推送的最新文本
    private bool _pumpRunning;      // 是否已有一个推送循环在跑
    private DateTime _lastPushUtc = DateTime.MinValue;

    public StatusService(SteamSession session, Config config)
    {
        _session = session;
        _config = config;
    }

    /// <summary>插件送来新状态。</summary>
    public void Apply(PlaybackState state)
    {
        ApplySettings(state);
        _state = state;
        RequestPush();
    }

    /// <summary>把插件随状态带来的设置项落盘（只在有变化时写，避免频繁 IO）。</summary>
    private void ApplySettings(PlaybackState state)
    {
        var dirty = false;
        if (state.ClearOnPause is { } clear && clear != _config.ClearOnPause)
        {
            _config.ClearOnPause = clear;
            dirty = true;
        }
        if (state.PauseWhenRealGame is { } pause && pause != _config.PauseWhenRealGame)
        {
            _config.PauseWhenRealGame = pause;
            dirty = true;
        }
        if (state.UpdateMode is { } mode && mode != _config.UpdateMode && (mode is "direct" or "clearSet"))
        {
            _config.UpdateMode = mode;
            dirty = true;
        }
        if (dirty)
        {
            _config.Save();
            Logger.Info($"已更新配置: ClearOnPause={_config.ClearOnPause}, PauseWhenRealGame={_config.PauseWhenRealGame}, UpdateMode={_config.UpdateMode}");
        }
    }

    /// <summary>登录成功：把最近一次状态（若有）补推上去。</summary>
    public void OnLoginSucceeded() => RequestPush();

    private string? Compose()
    {
        var state = _state;
        if (state is null || state.Track is null) return null;
        if (!state.Playing && _config.ClearOnPause) return null;
        return StatusFormatter.Compose(state, state.Format ?? _config.Template);
    }

    /// <summary>
    /// 请求一次推送：算出最新文本，交给"泵"按最小间隔发出。
    /// 并发调用只会合并成一次实际推送（总是最新文本），不会排队阻塞调用方。
    /// </summary>
    private void RequestPush()
    {
        if (!_session.IsLoggedOn) return;

        // 在玩真实 Steam 游戏：完全不碰状态。这里不能发"清空"消息——那会把真实游戏的
        // "正在玩"状态也一并清掉（与「不覆盖其游戏状态」的语义正好相反）。
        // 游戏结束由 RealGameStateChanged(false) 触发补推音乐状态。
        if (_config.PauseWhenRealGame && _session.IsRealGameActive) return;

        string text = Compose() ?? string.Empty;
        if (text == _lastPushed) return;

        bool needPump;
        lock (_pushLock)
        {
            _pendingText = text;
            needPump = !_pumpRunning;
            if (needPump) _pumpRunning = true;
        }
        if (needPump) _ = PumpAsync();
    }

    /// <summary>
    /// 推送循环：每次取"最新"待推文本，遵守最小间隔，直到没有新的为止。
    /// 间隔内累积的更新会被合并掉（只发最后一条），因此末次变更不会被丢弃。
    /// </summary>
    private async Task PumpAsync()
    {
        try
        {
            while (true)
            {
                string? pending;
                lock (_pushLock)
                {
                    pending = _pendingText;
                    _pendingText = null;
                }
                if (pending is null)
                {
                    lock (_pushLock) _pumpRunning = false;
                    return;
                }
                var text = pending;

                var wait = MinPushInterval - (DateTime.UtcNow - _lastPushUtc);
                if (wait > TimeSpan.Zero) await Task.Delay(wait).ConfigureAwait(false);

                // 等待期间若又来了更新，先重排队，保证发的是最新文本
                lock (_pushLock)
                {
                    if (_pendingText is not null) continue;
                }
                if (text == _lastPushed) continue;

                _session.UpdateMode = _config.UpdateMode;
                await _session.SetStatusAsync(text);
                _lastPushed = text;
                _lastPushUtc = DateTime.UtcNow;
                Logger.Info(text.Length == 0 ? "状态已清除" : $"状态已更新: {text}");
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"更新状态失败: {ex.Message}");
            lock (_pushLock)
            {
                _pendingText = null;
                _pumpRunning = false;
            }
        }
    }
}
