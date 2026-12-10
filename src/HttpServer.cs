using System.Net;
using System.Text;
using System.Text.Json;

namespace YpmSteamBridge;

/// <summary>
/// 回环 HTTP 服务：
///   · POST /status      —— 插件把播放状态推过来（NDJSON，见 plugin/index.js）；
///   · POST /login/qr    —— 插件在 YesPlayMusic 界面里点「登录」后，请桥接开始一次扫码登录会话；
///   · GET  /login/status —— 插件轮询登录状态 / 扫码会话状态；
///   · POST /login/out  —— 界面「退出登录」。
/// 只监听 127.0.0.1，不联网。同时保留命名管道 MessageServer 供手动联调。
/// </summary>
public sealed class HttpServer : IDisposable
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly SteamSession _session;
    private readonly Config _config;
    private readonly string _instance;
    private Task? _loop;

    public HttpServer(SteamSession session, Config config, string instance)
    {
        _session = session;
        _config = config;
        _instance = instance;
    }

    /// <summary>每收到一条完整消息就触发（已在后台任务中调用，勿阻塞）。</summary>
    public event Action<PlaybackState>? MessageReceived;

    public bool Start()
    {
        // 另一个桥接实例可能正在退出、尚未释放端口（插件重载/更新时的交接窗口）。
        // 重试几秒再放弃；确实抢不到才失败——调用方据此退出本进程，避免留下
        // "既连 Steam 又锁着 exe"的僵尸桥接（会挡住插件更新/卸载，也白占资源）。
        //
        // 注意：必须每次用全新的 HttpListener。HttpListener.Start() 失败一次后，旧对象内部
        // 已被 dispose，直接重试同一个对象会抛 ObjectDisposedException（实测：第一次报
        // "端口被占用"，第二次就变成 "Cannot access a disposed object"）。
        for (var attempt = 1; ; attempt++)
        {
            try { _listener.Close(); } catch { /* 忽略 */ }
            _listener = new HttpListener();
            try
            {
                _listener.Prefixes.Add(Config.HttpPrefix);
            }
            catch (Exception ex)
            {
                Logger.Error($"无法配置 HTTP 监听: {ex.Message}");
                return false;
            }
            try
            {
                _listener.Start();
                Logger.Info($"HTTP 监听 {Config.HttpPrefix}（插件推状态 / 触发扫码登录）");
                _loop = Task.Run(LoopAsync);
                return true;
            }
            catch (HttpListenerException ex)
            {
                // 端口被占用 / 前缀冲突（另一个实例已注册同一前缀）
                if (attempt >= 10)
                {
                    Logger.Error($"HTTP 监听失败：端口 {Config.HttpPort} 已被另一个桥接实例占用（{ex.Message}）");
                    return false;
                }
                Logger.Warn($"端口 {Config.HttpPort} 被占用，等待另一个实例释放（{attempt}/10）...");
                Thread.Sleep(500);
            }
            catch (Exception ex)
            {
                Logger.Error($"无法启动 HTTP 监听: {ex.Message}");
                return false;
            }
        }
    }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync();
            }
            catch
            {
                break; // 停止监听
            }
            _ = Task.Run(() => HandleAsync(ctx));
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        try
        {
            var req = ctx.Request;
            var res = ctx.Response;

            if (req.HttpMethod == "POST" && req.Url?.AbsolutePath == "/status")
            {
                using var reader = new StreamReader(req.InputStream, Encoding.UTF8);
                var body = await reader.ReadToEndAsync().ConfigureAwait(false);
                foreach (var line in body.Split('\n'))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var msg = JsonSerializer.Deserialize<PlaybackState>(line, Json);
                        if (msg is not null) MessageReceived?.Invoke(msg);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn($"无法解析的状态行: {ex.Message}");
                    }
                }
                await WriteJsonAsync(res, 200, new { ok = true }).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "POST" && req.Url?.AbsolutePath == "/login/qr")
            {
                await HandleStartQrLoginAsync(res).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "GET" && req.Url?.AbsolutePath == "/login/status")
            {
                await WriteJsonAsync(res, 200, new
                {
                    loggedIn = _session.IsLoggedOn,
                    loggingIn = _session.IsLoggingIn,
                    accountName = _session.CurrentUsername,
                    // 最近一次自动登录失败的具体原因（令牌失效/需验证码/账号被限制等），
                    // 插件据此把「为什么没登录」提示给用户，而不是只显示一个「未登录」。
                    loginError = _session.LoginError,
                    qr = new
                    {
                        _session.QrLogin.State,
                        challengeUrl = _session.QrLogin.ChallengeUrl,
                        error = _session.QrLogin.Error,
                    },
                }).ConfigureAwait(false);
                return;
            }

            if (req.HttpMethod == "POST" && req.Url?.AbsolutePath == "/login/out")
            {
                _session.LogOff();
                _config.ClearSession();
                Logger.Info("已退出 Steam 登录（界面触发），已清除保存的会话");
                await WriteJsonAsync(res, 200, new { ok = true }).ConfigureAwait(false);
                return;
            }

            // 插件发现"另一个桥接实例"在占用端口时，让旧实例先退出（释放 exe 文件锁，
            // 否则 YPM 更新/重装时删不掉还在运行的 exe，报"安装失败"）。
            if (req.HttpMethod == "POST" && req.Url?.AbsolutePath == "/exit")
            {
                Logger.Info("收到退出请求（插件准备接管端口）");
                try
                {
                    await WriteJsonAsync(res, 200, new { ok = true }).ConfigureAwait(false);
                }
                finally
                {
                    _ = Task.Run(() => Environment.Exit(0)); // 先回响应再退，避免客户端读到连接被重置
                }
                return;
            }

            // 本实例的唯一标识（插件 --instance 传入）。插件据此判断端口上在服务的桥接
            // 是不是自己（临时副本 / 上次启动的实例），还是需要接管/退出的他人实例。
            if (req.HttpMethod == "GET" && req.Url?.AbsolutePath == "/instance")
            {
                await WriteJsonAsync(res, 200, new { instance = _instance }).ConfigureAwait(false);
                return;
            }

            // 其余 GET（含无参 health 探测）返回 200
            res.StatusCode = 200;
            res.Close();
        }
        catch (Exception ex)
        {
            Logger.Warn($"HTTP 请求处理异常: {ex.Message}");
            try
            {
                ctx.Response.Close();
            }
            catch
            {
                // 忽略
            }
        }
    }

    private async Task HandleStartQrLoginAsync(HttpListenerResponse res)
    {
        Logger.Info("收到扫码登录请求（插件界面触发）");
        var (ok, challengeUrl, error) = await _session.StartQrLoginAsync().ConfigureAwait(false);
        await WriteJsonAsync(res, 200, new
        {
            ok,
            challengeUrl,
            error,
            state = _session.QrLogin.State,
        }).ConfigureAwait(false);
    }

    private static async Task WriteJsonAsync(HttpListenerResponse res, int status, object payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, Json);
        res.StatusCode = status;
        res.ContentType = "application/json; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        if (bytes.Length > 0) await res.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        res.Close();
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _listener.Stop();
        }
        catch
        {
            // 忽略
        }
        _listener.Close();
        _cts.Dispose();
    }
}