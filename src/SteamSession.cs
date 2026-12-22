using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.Internal;

namespace YpmSteamBridge;

/// <summary>
/// Steam 会话：连接、登录（刷新令牌 / 账号密码 + Steam Guard）、断线重连，
/// 以及"正在玩 XX"状态文字的实时推送。
/// 状态推送手法与 MuSync 一致：发送 CMsgClientGamesPlayed，用 Shortcut 类型 GameID + game_extra_info 承载任意文字。
/// </summary>
public sealed class SteamSession : IDisposable
{
    private const string DeviceName = "ypm-steam-bridge";
    private const int MaxCmRetries = 4;
    private const int LogOnWaitPolls = 60;          // 60 × 500ms = 30 秒
    private const int ReconnectStartSeconds = 5;
    private const int ReconnectMaxSeconds = 60;

    private readonly uint _loginId = (uint)(Environment.TickCount64 % 900_000 + 1_000);
    private readonly ManualResetEventSlim _connected = new(false);
    private readonly SemaphoreSlim _loginGate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly object _guardLock = new();
    private readonly object _qrLock = new();

    private SteamClient? _client;
    private CallbackManager? _callbacks;
    private SteamUser? _user;
    private SteamFriends? _friends;
    private ProtocolTypes _protocol = ProtocolTypes.WebSocket; // 走 443/WebSocket；纯 TCP(27017) 在部分网络被墙，WS 可穿
    private volatile bool _isRunning;
    private volatile bool _reconnectRunning;
    private TaskCompletionSource<string>? _guardTcs;
    private SteamUser.LogOnDetails? _lastLogOn;
    private EResult? _lastResult;
    private int _cmRetries;
    private string _username = "";
    private string _currentStatus = string.Empty;
    private SteamID? _selfId;
    private QrLoginSnapshot _qr = QrLoginSnapshot.Idle;
    private QrAuthSession? _qrSession;
    private CancellationTokenSource? _qrCts;

    public bool IsConnected => _client?.IsConnected ?? false;
    public bool IsLoggedOn { get; private set; }

    /// <summary>状态更新方式：direct = 直接发（MuSync 模型，无空白）；clearSet = 先清场再发（ASF 模型，有短暂空白但文字必定刷新）。</summary>
    public string UpdateMode { get; set; } = "direct";

    /// <summary>正在用保存的令牌自动登录（启动时或断线重连后）。这段时间 <see cref="IsLoggedOn"/>
    /// 可能还是 false，调用方不应据此断定"未登录"；HTTP /login/status 会把本状态报给插件，
    /// 让插件继续等登录结果，而不是立即采信 loggedIn=false。</summary>
    public bool IsLoggingIn { get; set; }

    /// <summary>本账号正在玩"真实 Steam 游戏"（此时不应覆盖它的游戏状态）。</summary>
    public bool IsRealGameActive { get; private set; }
    public string? LoginError { get; private set; }

    /// <summary>本次登录拿到的刷新令牌（供调用方保存）。</summary>
    public string? LastRefreshToken { get; private set; }

    /// <summary>扫码登录时从 Steam 拿到的账号名（免密码登录时无法从别处得到）。</summary>
    public string? LastAccountName { get; private set; }

    /// <summary>供断线重连自动重登使用的刷新令牌（由调用方在登录成功后设置）。</summary>
    public string? RefreshTokenForReconnect { get; set; }

    /// <summary>登录成功（含断线重连后的令牌重登）。用于触发状态重推。</summary>
    public event Action? LoginSucceeded;

    /// <summary>需要 Steam Guard：true = 手机令牌，false = 邮箱验证码。</summary>
    public event Action<bool>? GuardRequired;

    /// <summary>扫码登录：拿到（或轮换出）新的二维码链接时触发，参数是二维码内容（ChallengeURL）。</summary>
    public event Action<string>? QrChallengeAvailable;

    /// <summary>后台扫码登录流程结束（无论成败）。用于触发令牌落盘。</summary>
    public event Action? QrLoginCompleted;

    /// <summary>真实 Steam 游戏进入/退出（true=进入游戏，false=退出）。用于游戏结束后恢复状态推送。</summary>
    public event Action<bool>? RealGameStateChanged;

    /// <summary>当前账号名（登录后非空）。</summary>
    public string? CurrentUsername => string.IsNullOrEmpty(_username) ? null : _username;

    /// <summary>后台扫码登录的可轮询快照（供 HTTP /login/status 返回）。</summary>
    public QrLoginSnapshot QrLogin
    {
        get { lock (_qrLock) return _qr; }
    }

    public void Start()
    {
        if (_isRunning) return;
        _isRunning = true;
        InitializeClient();
        _ = Task.Run(() => CallbackLoop(_cts.Token), _cts.Token);
        _client?.Connect();
    }

    private void InitializeClient()
    {
        try
        {
            _client?.Disconnect();
        }
        catch
        {
            // 忽略
        }

        var config = SteamConfiguration.Create(b => b.WithProtocolTypes(_protocol));
        _client = new SteamClient(config);
        _callbacks = new CallbackManager(_client);
        _user = _client.GetHandler<SteamUser>();
        _friends = _client.GetHandler<SteamFriends>();

        _callbacks.Subscribe<SteamClient.ConnectedCallback>(OnConnected);
        _callbacks.Subscribe<SteamClient.DisconnectedCallback>(OnDisconnected);
        _callbacks.Subscribe<SteamUser.LoggedOnCallback>(OnLoggedOn);
        _callbacks.Subscribe<SteamUser.LoggedOffCallback>(OnLoggedOff);
        _callbacks.Subscribe<SteamFriends.PersonaStateCallback>(OnPersonaState);
        _connected.Reset();
    }

    // ── 连接与登录 ──

    public async Task<bool> LoginWithTokenAsync(string username, string refreshToken)
    {
        _username = username;
        if (!await _loginGate.WaitAsync(0).ConfigureAwait(false))
        {
            LoginError = "已有登录流程在进行";
            return false;
        }
        IsLoggingIn = true; // 覆盖启动自动登录与断线重连自动重登两条路径
        try
        {
            return await LoginCoreAsync(token: refreshToken, password: null).ConfigureAwait(false);
        }
        finally
        {
            IsLoggingIn = false; // 令牌登录结束（成败都算），/login/status 恢复报告真实状态
            _loginGate.Release();
        }
    }

    public async Task<bool> LoginWithPasswordAsync(string username, string password)
    {
        _username = username;
        if (!await _loginGate.WaitAsync(0).ConfigureAwait(false))
        {
            LoginError = "已有登录流程在进行";
            return false;
        }
        try
        {
            return await LoginCoreAsync(token: null, password: password).ConfigureAwait(false);
        }
        finally
        {
            _loginGate.Release();
        }
    }

    /// <summary>
    /// 手机扫码登录：Steam 生成二维码（ChallengeURL），用户用 Steam 手机 App 扫码确认。
    /// 免输密码、也免输验证码；二维码会定期轮换，轮换时通过 <see cref="QrChallengeAvailable"/> 再次触发。
    /// </summary>
    public async Task<bool> LoginWithQrAsync()
    {
        if (!await _loginGate.WaitAsync(0).ConfigureAwait(false))
        {
            LoginError = "已有登录流程在进行";
            return false;
        }
        try
        {
            if (_user is null)
            {
                LoginError = "Steam 连接尚未初始化";
                return false;
            }
            if (!await WaitForConnectionAsync().ConfigureAwait(false))
            {
                LoginError = "无法连接到 Steam 服务器";
                return false;
            }

            QrAuthSession qr;
            try
            {
                qr = await _client!.Authentication.BeginAuthSessionViaQRAsync(new AuthSessionDetails
                {
                    // 注意：不要设置 PlatformType=MobileApp —— 那会把刷新令牌限定为手机平台，
                    // 之后 SteamClient 用该令牌 LogOn 会被 Steam 以 InvalidPassword 拒绝。
                    // 官方 001_AuthenticationWithQrCode sample 也是不带 PlatformType。
                    DeviceFriendlyName = DeviceName,
                    IsPersistentSession = true,
                }).ConfigureAwait(false);
            }
            catch (AuthenticationException ex)
            {
                LoginError = ex.Message;
                return false;
            }

            // 二维码会被 Steam 轮换：一变就重渲染
            qr.ChallengeURLChanged += () =>
            {
                try
                {
                    QrChallengeAvailable?.Invoke(qr.ChallengeURL);
                }
                catch (Exception ex)
                {
                    Logger.Warn($"二维码重渲染失败: {ex.Message}");
                }
            };
            QrChallengeAvailable?.Invoke(qr.ChallengeURL);

            AuthPollResult result;
            try
            {
                result = await qr.PollingWaitForResultAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (AuthenticationException ex)
            {
                LoginError = ex.Message;
                return false;
            }

            LastRefreshToken = result.RefreshToken;
            LastAccountName = result.AccountName;
            _username = result.AccountName ?? _username;

            var logOn = new SteamUser.LogOnDetails
            {
                Username = _username,
                AccessToken = result.RefreshToken,
                LoginID = _loginId,
                ShouldRememberPassword = true,
                MachineName = DeviceName,
            };
            _cmRetries = 0;
            LoginError = null;
            _lastLogOn = logOn;
            _user.LogOn(logOn);
            return await WaitForLogOnAsync(logOn, LogOnWaitPolls).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LoginError = ex.Message;
            return false;
        }
        finally
        {
            _loginGate.Release();
        }
    }

    private async Task<bool> LoginCoreAsync(string? token, string? password)
    {
        if (_user is null)
        {
            LoginError = "Steam 连接尚未初始化";
            return false;
        }
        // 启动/重连的令牌登录：给更长的连接窗口（内部会补发 Connect），慢网络/端点切换更可能成功。
        if (!await WaitForConnectionAsync(30000).ConfigureAwait(false))
        {
            LoginError = "无法连接到 Steam 服务器";
            return false;
        }

        SteamUser.LogOnDetails logOn;
        if (token is not null)
        {
            logOn = new SteamUser.LogOnDetails
            {
                Username = _username,
                AccessToken = token,
                LoginID = _loginId,
                ShouldRememberPassword = true,
                MachineName = DeviceName,
            };
        }
        else
        {
            try
            {
                var auth = await _client!.Authentication.BeginAuthSessionViaCredentialsAsync(
                    new AuthSessionDetails
                    {
                        Username = _username,
                        Password = password,
                        IsPersistentSession = true,
                        Authenticator = new GuardAuthenticator(this),
                        DeviceFriendlyName = DeviceName,
                    }).ConfigureAwait(false);
                var result = await auth.PollingWaitForResultAsync().ConfigureAwait(false);
                LastRefreshToken = result.RefreshToken;
                logOn = new SteamUser.LogOnDetails
                {
                    Username = _username,
                    AccessToken = result.RefreshToken,
                    LoginID = _loginId,
                    ShouldRememberPassword = true,
                    MachineName = DeviceName,
                };
            }
            catch (AuthenticationException ex)
            {
                LoginError = ex.Message;
                return false;
            }
        }

        _cmRetries = 0;
        LoginError = null;
        _lastLogOn = logOn;
        _user.LogOn(logOn);
        return await WaitForLogOnAsync(logOn, LogOnWaitPolls).ConfigureAwait(false);
    }

    private async Task<bool> WaitForLogOnAsync(SteamUser.LogOnDetails logOn, int polls)
    {
        for (var i = 0; i < polls; i++)
        {
            await Task.Delay(500).ConfigureAwait(false);
            if (IsLoggedOn) return true;
            if (LoginError is not null)
            {
                if (_lastResult == EResult.TryAnotherCM)
                {
                    // 换节点重试已在回调里发起，继续等它的结果
                    LoginError = null;
                    continue;
                }
                return false;
            }
            if (!IsConnected) return false;
        }
        LoginError = "登录超时";
        return false;
    }

    // ── 后台扫码登录（插件从界面触发：开始会话 → 返回二维码 → 后台轮询直到扫码完成） ──

    /// <summary>
    /// 开始一次后台扫码登录：连上 Steam、向它要一个登录二维码，立即返回挑战链接；
    /// 之后的轮询、登录取令牌都在后台进行，状态通过 <see cref="QrLogin"/> 读取。
    /// </summary>
    public async Task<(bool ok, string? challengeUrl, string? error)> StartQrLoginAsync()
    {
        CancellationTokenSource myCts;
        lock (_qrLock)
        {
            _qrCts?.Cancel();
            _qrCts = new CancellationTokenSource();
            myCts = _qrCts;
        }
        SetQr("connecting", null, null);

        if (_user is null)
        {
            SetQr("error", null, "Steam 连接尚未初始化");
            return (false, null, "Steam 连接尚未初始化");
        }
        if (!await WaitForConnectionAsync().ConfigureAwait(false))
        {
            SetQr("error", null, "无法连接到 Steam 服务器");
            return (false, null, "无法连接到 Steam 服务器");
        }

        QrAuthSession qr;
        try
        {
            qr = await _client!.Authentication.BeginAuthSessionViaQRAsync(new AuthSessionDetails
            {
                // 注意：不要设置 PlatformType=MobileApp —— 那会把刷新令牌限定为手机平台，
                // 之后 SteamClient 用该令牌 LogOn 会被 Steam 以 InvalidPassword 拒绝。
                // 官方 001_AuthenticationWithQrCode sample 也是不带 PlatformType。
                DeviceFriendlyName = DeviceName,
                IsPersistentSession = true,
            }).ConfigureAwait(false);
        }
        catch (AuthenticationException ex)
        {
            SetQr("error", null, ex.Message);
            return (false, null, ex.Message);
        }
        catch (Exception ex)
        {
            SetQr("error", null, ex.Message);
            return (false, null, ex.Message);
        }

        lock (_qrLock) _qrSession = qr;
        qr.ChallengeURLChanged += () =>
        {
            if (ReferenceEquals(myCts, _qrCts)) SetQr("waiting", qr.ChallengeURL, null);
        };
        SetQr("waiting", qr.ChallengeURL, null);
        _ = Task.Run(() => RunQrPollingAsync(qr, myCts));
        return (true, qr.ChallengeURL, null);
    }

    private async Task RunQrPollingAsync(QrAuthSession qr, CancellationTokenSource myCts)
    {
        try
        {
            var result = await qr.PollingWaitForResultAsync(myCts.Token).ConfigureAwait(false);
            LastRefreshToken = result.RefreshToken;
            LastAccountName = result.AccountName;
            _username = result.AccountName ?? _username;

            if (_user is null)
            {
                SetQr("error", null, "Steam 连接尚未初始化");
                return;
            }
            var logOn = new SteamUser.LogOnDetails
            {
                Username = _username,
                AccessToken = result.RefreshToken,
                LoginID = _loginId,
                ShouldRememberPassword = true,
                MachineName = DeviceName,
            };
            _cmRetries = 0;
            LoginError = null;
            _lastLogOn = logOn;
            _user.LogOn(logOn);
            var ok = await WaitForLogOnAsync(logOn, LogOnWaitPolls).ConfigureAwait(false);
            SetQr(ok ? "done" : "error", null, ok ? null : LoginError);
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(myCts, _qrCts)) SetQr("idle", null, null);
            return;
        }
        catch (AuthenticationException ex)
        {
            SetQr("error", null, ex.Message);
        }
        catch (Exception ex)
        {
            SetQr("error", null, ex.Message);
        }
        finally
        {
            QrLoginCompleted?.Invoke();
        }
    }

    /// <summary>取消进行中的后台扫码登录。</summary>
    public void CancelQrLogin()
    {
        lock (_qrLock)
        {
            _qrCts?.Cancel();
        }
        SetQr("idle", null, null);
    }

    private void SetQr(string state, string? challengeUrl, string? error)
    {
        lock (_qrLock)
        {
            _qr = new QrLoginSnapshot(state, challengeUrl, error);
        }
    }

    /// <summary>退出登录：清状态 + 登出（供界面"退出登录"调用）。</summary>
    public void LogOff()
    {
        try
        {
            if (IsLoggedOn)
            {
                _ = SetStatusAsync(string.Empty);
                _user?.LogOff();
            }
        }
        catch
        {
            // 忽略
        }
        IsLoggedOn = false;
        IsLoggingIn = false;
        CancelQrLogin();
    }

    public void SubmitGuardCode(string code)
    {
        TaskCompletionSource<string>? tcs;
        lock (_guardLock)
        {
            tcs = _guardTcs;
        }
        tcs?.TrySetResult(code);
    }

    // ── 回调 ──

    private void OnConnected(SteamClient.ConnectedCallback cb)
    {
        _connected.Set();
        // 断线重连后自动用令牌重登（首次连接不在此列，由调用方负责登录）
        if (_reconnectRunning && !IsLoggedOn && !string.IsNullOrEmpty(_username)
            && !string.IsNullOrEmpty(RefreshTokenForReconnect))
        {
            var token = RefreshTokenForReconnect;
            _ = Task.Run(async () =>
            {
                try
                {
                    if (await LoginWithTokenAsync(_username, token)) Logger.Info("已用保存的会话自动重新登录");
                }
                catch (Exception ex)
                {
                    Logger.Warn($"自动重登异常: {ex.Message}");
                }
            });
        }
    }

    private void OnDisconnected(SteamClient.DisconnectedCallback cb)
    {
        IsLoggedOn = false;
        _connected.Reset();
        Logger.Warn($"Steam 连接断开 (UserInitiated={cb.UserInitiated})");
        if (cb.UserInitiated || !_isRunning || _reconnectRunning) return;
        _ = Task.Run(ReconnectLoopAsync);
    }

    private async Task ReconnectLoopAsync()
    {
        if (_reconnectRunning) return;
        _reconnectRunning = true;
        var delay = ReconnectStartSeconds;
        try
        {
            while (_isRunning && _client?.IsConnected != true && !_cts.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(delay)).ConfigureAwait(false);
                if (_client?.IsConnected == true) break;
                Logger.Info($"正在重连 Steam（退避 {delay}s）...");
                // Connect 可能抛（连接进行中/状态异常等）：必须就地捕获，否则外层 catch 会把
                // 整个重连循环杀掉 -> 桥接从此不再重连，卡在"无法连接到 Steam 服务器"。
                try
                {
                    _client?.Connect();
                }
                catch (Exception ex)
                {
                    Logger.Warn($"发起 Steam 连接异常: {ex.Message}");
                }
                bool connected;
                try
                {
                    connected = await Task.Run(() => _connected.Wait(TimeSpan.FromSeconds(20))).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.Warn($"等待 Steam 连接异常: {ex.Message}");
                    connected = false;
                }
                if (connected) break;
                delay = Math.Min(delay * 2, ReconnectMaxSeconds);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"重连循环异常: {ex.Message}");
        }
        finally
        {
            _reconnectRunning = false;
        }
    }

    private void OnLoggedOn(SteamUser.LoggedOnCallback cb)
    {
        if (cb.Result == EResult.OK)
        {
            IsLoggedOn = true;
            _selfId = cb.ClientSteamID;
            IsRealGameActive = false;
            _currentStatus = string.Empty; // 新会话：允许重推
            LoginError = null;
            _friends?.SetPersonaState(EPersonaState.Online);
            Logger.Info($"Steam 登录成功（SteamID: {Mask(cb.ClientSteamID)}）");
            try
            {
                LoginSucceeded?.Invoke();
            }
            catch (Exception ex)
            {
                Logger.Warn($"登录成功回调异常: {ex.Message}");
            }
        }
        else
        {
            IsLoggedOn = false;
            _lastResult = cb.Result;
            LoginError = DescribeResult(cb.Result);
            Logger.Warn($"Steam 登录失败: {cb.Result} / {cb.ExtendedResult}");

            // TryAnotherCM：换节点重试
            if (cb.Result == EResult.TryAnotherCM && _lastLogOn is { } d && _cmRetries < MaxCmRetries)
            {
                _cmRetries++;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        _client?.Disconnect();
                        _connected.Reset();
                        await Task.Delay(1500).ConfigureAwait(false);
                        if (!_isRunning) return;
                        _client?.Connect();
                        await Task.Run(() => _connected.Wait(TimeSpan.FromSeconds(10))).ConfigureAwait(false);
                        _user?.LogOn(d);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"换节点重试异常: {ex.Message}");
                    }
                });
            }
        }
    }

    private void OnLoggedOff(SteamUser.LoggedOffCallback cb)
    {
        IsLoggedOn = false;
        Logger.Info($"Steam 已登出: {cb.Result}");
    }

    private void OnPersonaState(SteamFriends.PersonaStateCallback cb)
    {
        if (_selfId is not { } self || cb.FriendID != self) return;
        var realGame = IsRealGame(cb.GameID);
        if (realGame == IsRealGameActive) return;
        IsRealGameActive = realGame;
        Logger.Info(realGame
            ? "检测到正在玩真实 Steam 游戏，暂停状态推送"
            : "真实游戏已结束，恢复状态推送");
        try
        {
            RealGameStateChanged?.Invoke(realGame);
        }
        catch (Exception ex)
        {
            Logger.Warn($"游戏状态回调异常: {ex.Message}");
        }
    }

    private static bool IsRealGame(GameID? gameId)
    {
        if (gameId is null || gameId.AppID == 0) return false;
        return gameId.AppType is GameID.GameType.App or GameID.GameType.GameMod;
    }

    // ── 状态推送 ──

    /// <summary>
    /// 设置"正在玩"状态文字；传空串则清除。
    /// 自定义文字必须先"清场"再发：直接发带 game_extra_info 的消息 Steam 常常不显示。
    /// 更新"正在玩"状态文字。direct（默认）= 直接发，不清场、无延迟；
    /// clearSet = 先发空包清场、等 500ms、再发文字（见下）。
    /// </summary>
    public async Task SetStatusAsync(string text)
    {
        if (!IsLoggedOn || _client is null) return;
        if (text == _currentStatus) return;

        // direct（默认，MuSync 模型）：直接发，不清场、无延迟——歌词/切歌更新不再出现"在线"空白。
        // MuSync（ZhaoBuyan/MuSync，与本站点同用途、久经实战）用完全相同的
        // CMsgClientGamesPlayed + Shortcut GameID(ModID=uint.MaxValue) + client_os_type=Windows10，
        // 每次文本变化都直接 Send、从不清场、无 delay，仅靠 _currentGameName 去重；
        // 其 GitHub 仓库没有任何"状态不更新/闪烁"issue。v0.3.10 我们曾实测"直接发被忽略"，
        // 与 MuSync 生产表现相悖，判定为当时测试有干扰（如附带真实游戏/时序），故恢复 direct 为默认。
        //
        // clearSet（ASF 模型，兜底）：Steam 网络对同一 Shortcut 的 game_extra_info 原位更新存在
        // 被忽略的可能，ASF 因此在带自定义名时先发空包再重发（源码注释 "workaround the Steam network
        // broken behaviour"），间隔 Bot.CallbackSleep=500ms。代价是每次更新约 500ms 的"在线"空白。
        // 若 direct 在某个账号/客户端上真的不刷新，可切回此模式。
        if (!string.IsNullOrEmpty(text) && UpdateMode != "direct")
        {
            SendGamesPlayed(string.Empty);
            await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            if (!IsLoggedOn) return;
        }

        SendGamesPlayed(text);
        _currentStatus = text;
    }

    /// <summary>发一条 CMsgClientGamesPlayed（text 为空 = 清掉"正在玩"）。</summary>
    private void SendGamesPlayed(string text)
    {
        var request = new ClientMsgProtobuf<CMsgClientGamesPlayed>(EMsg.ClientGamesPlayedWithDataBlob)
        {
            Body = { client_os_type = unchecked((uint)EOSType.Windows10) },
        };
        if (!string.IsNullOrEmpty(text))
        {
            request.Body.games_played.Add(new CMsgClientGamesPlayed.GamePlayed
            {
                game_extra_info = text,
                game_id = new GameID
                {
                    AppType = GameID.GameType.Shortcut,
                    ModID = uint.MaxValue,
                },
            });
        }
        _client!.Send(request);
    }

    // ── 内部 ──

    private async Task<bool> WaitForConnectionAsync(int timeoutMs = 15000)
    {
        if (IsConnected) return true;
        // 网络刚恢复 / DNS 慢 / Steam 端点切换时，一次 Connect 可能失败或很慢。
        // 在超时内轮询并主动补发 Connect，避免"启动时连不上就彻底失败"（要重载插件才能重试）。
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        var tries = 0;
        while (DateTime.UtcNow < deadline)
        {
            if (IsConnected || _client?.IsConnected == true) return true;
            var remain = (int)Math.Max(1000, (deadline - DateTime.UtcNow).TotalMilliseconds);
            if (await Task.Run(() => _connected.Wait(remain)).ConfigureAwait(false)) return true;
            tries++;
            if (tries <= 4)
            {
                Logger.Info($"Steam 连接尚未就绪，补发连接（{tries}/4）...");
                try { _client?.Connect(); } catch (Exception ex) { Logger.Warn($"补发连接异常: {ex.Message}"); }
            }
        }
        Logger.Warn($"Steam 连接失败（协议={_protocol}）：可能是断网、DNS 不通、或 Steam 拒绝该账号的连接");
        return false;
    }

    private void CallbackLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested && _isRunning)
        {
            var mgr = _callbacks;
            if (mgr is null) break;
            try
            {
                mgr.RunWaitCallbackAsync(token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Logger.Warn($"回调循环异常（继续）: {ex.Message}");
                Thread.Sleep(200);
            }
        }
    }

    private static string Mask(SteamID? id)
    {
        if (id is null) return "****";
        var s = id.ToString();
        return s.Length <= 4 ? "****" : $"****{s[^4..]}";
    }

    private static string DescribeResult(EResult result) => result switch
    {
        EResult.InvalidPassword => "账号或密码错误",
        EResult.InvalidLoginAuthCode => "邮箱验证码错误",
        EResult.TwoFactorCodeMismatch => "手机令牌验证码错误",
        EResult.AccountLoginDeniedNeedTwoFactor => "该账号需要手机令牌（请先绑定）",
        EResult.AccountLogonDenied => "需要邮箱验证码验证",
        EResult.RateLimitExceeded => "操作过于频繁，请稍后再试",
        EResult.Expired => "验证码已过期，请重新登录",
        EResult.AccessDenied => "访问被拒绝（可能受 IP / 地区限制）",
        EResult.Timeout => "服务器响应超时，请重试",
        EResult.ServiceUnavailable => "Steam 服务暂不可用，请稍后再试",
        EResult.TryAnotherCM => "服务器繁忙，正在自动重试",
        _ => $"登录失败（{result}）",
    };

    // ── Steam Guard 验证器 ──

    private sealed class GuardAuthenticator(SteamSession owner) : IAuthenticator
    {
        public Task<string> GetDeviceCodeAsync(bool previousCodeWasIncorrect) => owner.WaitGuardCodeAsync(true);
        public Task<string> GetEmailCodeAsync(string email, bool previousCodeWasIncorrect) => owner.WaitGuardCodeAsync(false);
        public Task<bool> AcceptDeviceConfirmationAsync()
        {
            owner.GuardRequired?.Invoke(true);
            return Task.FromResult(true);
        }
    }

    private Task<string> WaitGuardCodeAsync(bool device)
    {
        GuardRequired?.Invoke(device);
        lock (_guardLock)
        {
            _guardTcs = new TaskCompletionSource<string>();
        }
        return _guardTcs.Task;
    }

    public void Dispose()
    {
        _isRunning = false;
        _cts.Cancel();
        if (IsLoggedOn)
        {
            try
            {
                SetStatusAsync(string.Empty);
                _user?.LogOff();
            }
            catch
            {
                // 忽略
            }
        }
        try
        {
            _client?.Disconnect();
        }
        catch
        {
            // 忽略
        }
        _cts.Dispose();
        _connected.Dispose();
        _loginGate.Dispose();
    }
}

/// <summary>后台扫码登录快照（供 HTTP /login/status 返回给插件）。</summary>
/// <param name="State">idle / connecting / waiting / done / error。</param>
public sealed record QrLoginSnapshot(string State, string? ChallengeUrl, string? Error)
{
    public static readonly QrLoginSnapshot Idle = new("idle", null, null);
}