namespace YpmSteamBridge;

/// <summary>
/// 状态服务：持有最新一条播放状态，登录成功后 / 新状态到达时合成文本并推送到 Steam。
/// 推送去重（同文本不重发），并支持"暂停时清状态""真实游戏时暂停推送"。
/// </summary>
public sealed class StatusService
{
    private readonly SteamSession _session;
    private readonly Config _config;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private PlaybackState? _state;
    private string? _lastPushed;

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
        _ = PushAsync();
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
        if (dirty)
        {
            _config.Save();
            Logger.Info($"已更新配置: ClearOnPause={_config.ClearOnPause}, PauseWhenRealGame={_config.PauseWhenRealGame}");
        }
    }

    /// <summary>登录成功：把最近一次状态（若有）补推上去。</summary>
    public void OnLoginSucceeded() => _ = PushAsync();

    private string? Compose()
    {
        var state = _state;
        if (state is null || state.Track is null) return null;
        if (!state.Playing && _config.ClearOnPause) return null;
        return StatusFormatter.Compose(state, state.Format ?? _config.Template);
    }

    private async Task PushAsync()
    {
        if (!await _gate.WaitAsync(0).ConfigureAwait(false)) return; // 已经在推，跳过（新状态已写入 _state）
        try
        {
            if (!_session.IsLoggedOn) return;

            if (_config.PauseWhenRealGame && _session.IsRealGameActive)
            {
                await _session.SetStatusAsync(string.Empty).ConfigureAwait(false);
                _lastPushed = string.Empty;
                return;
            }

            var text = Compose() ?? string.Empty;
            if (text == _lastPushed) return;
            await _session.SetStatusAsync(text).ConfigureAwait(false);
            _lastPushed = text;
            Logger.Info(text.Length == 0 ? "状态已清除" : $"状态已更新: {text}");
        }
        catch (Exception ex)
        {
            Logger.Warn($"更新状态失败: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }
}