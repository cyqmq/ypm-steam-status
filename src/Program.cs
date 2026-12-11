using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using QRCoder;

namespace YpmSteamBridge;

public static class Program
{
    public static async Task Main(string[] args)
    {
        var hidden = args.Contains("--hidden");
        var loginOnly = args.Contains("--login");

        // 插件会传 --data-dir（插件数据目录）和 --parent-pid（YesPlayMusic 的 PID）。
        var dataDir = GetArgValue(args, "--data-dir");
        if (dataDir is not null) Config.SetDataDir(dataDir);

        if (hidden) HideConsole();

        try
        {
            Console.OutputEncoding = Encoding.UTF8;
        }
        catch
        {
            // 隐藏模式可能没有可用的控制台
        }

        var config = Config.Load();

        // 父进程看门狗：宿主（YesPlayMusic）退出则桥接自动结束。防止 YPM 崩溃后留下孤儿桥接进程
        // 锁住 bridge/ypm-steam-bridge.exe（会挡住插件的更新/卸载）。
        if (int.TryParse(GetArgValue(args, "--parent-pid"), out var ppid))
            _ = Task.Run(() => WatchParentAsync(ppid));

        // 一次性登录：扫码或账号密码，存令牌后退出。之后由插件自动拉起桥接（--hidden），不再需要输入。
        if (loginOnly)
        {
            using var loginSession = new SteamSession();
            WireGuardPrompt(loginSession);
            loginSession.QrChallengeAvailable += ShowQr;
            loginSession.Start();
            var ok = await LoginInteractivelyAsync(loginSession, config);
            if (ok)
            {
                Console.WriteLine("登录成功，令牌已保存。现在可关闭本窗口，之后由插件自动拉起桥接。");
            }
            else
            {
                Console.WriteLine("登录未完成。");
            }
            return;
        }

        if (hidden) Logger.Info("ypm-steam-bridge 以无窗口模式启动");

        // 插件每次加载生成一个实例标识（--instance），桥接通过 /instance 原样带回。
        // 插件据此判断"端口上在服务的桥接是不是我自己"，不是就让它退出（/exit）并接管，
        // 避免把旧版本/手动运行的桥接当自己的复用——那会让宿主（YPM）在更新时杀不掉它。
        var instance = GetArgValue(args, "--instance") ?? "";

        using var session = new SteamSession();
        var status = new StatusService(session, config);
        using var http = new HttpServer(session, config, instance);
        using var pipe = new MessageServer(); // 保留命名管道，便于手动联调

        session.LoginSucceeded += () => status.OnLoginSucceeded();
        WireGuardPrompt(session);
        // 界面内扫码登录（插件经 HTTP 触发）成功后，把账号 + 刷新令牌落盘，之后免登录
        session.QrLoginCompleted += () =>
        {
            if (session.IsLoggedOn) SaveLogin(session, config);
        };
        // 真实 Steam 游戏结束后，把最新歌曲状态补推回去（否则要等切歌才恢复）
        session.RealGameStateChanged += active =>
        {
            if (!active) status.OnLoginSucceeded();
        };

        session.Start();
        http.MessageReceived += status.Apply;
        // 有保存的令牌时，先置位"正在自动登录"，再起 HTTP 监听。
        // 否则 HTTP 一起来、令牌登录还没完成的那段窗口里，/login/status 会误报 loggedIn=false，
        // 插件/宿主可能据此断定"未登录"（实际正在登录，几秒后就绪）。
        var hasToken = !string.IsNullOrEmpty(config.GetRefreshToken())
                       && !string.IsNullOrEmpty(config.SteamUsername);
        if (hasToken) session.IsLoggingIn = true;
        if (!http.Start())
        {
            // 抢不到端口（另一个桥接实例已在服务，通常是上次加载残留的实例还没退干净）：
            // 本实例已无用，立刻退出并释放 exe 文件锁——否则会留下一个既连 Steam、
            // 又锁着 exe 的"僵尸"桥接（挡住插件更新/卸载，且任务管理器里出现两个桥接进程）。
            Logger.Info("HTTP 端口已被占用（另一个桥接实例在服务），本实例退出");
            return;
        }
        pipe.MessageReceived += status.Apply;
        pipe.Start();

        // 令牌自动登录；失败且不是隐藏模式时，退回交互登录（扫码或账号密码）。
        var loggedIn = false;
        var token = config.GetRefreshToken();
        if (!string.IsNullOrEmpty(token) && !string.IsNullOrEmpty(config.SteamUsername))
        {
            // 让断线/断网重连后能用令牌自动重登。否则 OnConnected 的自动重登条件
            // （RefreshTokenForReconnect 非空）永远不满足：断网启动→令牌登录失败→
            // 网络恢复→重连成功→却不会重新登录，用户会一直卡在「未登录」。
            // （Steam 刷新令牌可复用，直接用保存的令牌即可，登录成功后再由下面保存新令牌。）
            session.RefreshTokenForReconnect = token;
            Console.WriteLine("尝试用保存的会话自动登录...");
            loggedIn = await session.LoginWithTokenAsync(config.SteamUsername, token);
            if (!loggedIn) Console.WriteLine($"自动登录失败: {session.LoginError}");
        }
        if (!loggedIn && !hidden)
        {
            loggedIn = await LoginInteractivelyAsync(session, config);
        }

        if (loggedIn)
        {
            Console.WriteLine("已登录 Steam。等待 YesPlayMusic 播放状态...");
        }
        else if (hidden)
        {
            Logger.Warn("尚未登录：请在 YesPlayMusic 的「设置 → 插件 → Steam 状态 → ⋯ → 登录」扫码，" +
                       "或运行 ypm-steam-bridge.exe --login");
        }
        else
        {
            Console.WriteLine("未登录。请重启程序并登录，或直接登录后继续。");
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        try
        {
            await Task.Delay(Timeout.Infinite, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C
        }
    }

    /// <summary>登录方式菜单：默认扫码（免输密码），也可选账号密码。</summary>
    private static async Task<bool> LoginInteractivelyAsync(SteamSession session, Config config)
    {
        Console.WriteLine("── Steam 登录 ──");
        Console.WriteLine("  1) 手机扫码登录（推荐，免输密码/验证码）");
        Console.WriteLine("  2) 账号密码登录");
        Console.Write("请选择 [默认 1]: ");
        var choice = (Console.ReadLine() ?? "").Trim();
        return choice == "2"
            ? await LoginWithPasswordAsync(session, config)
            : await LoginWithQrAsync(session, config);
    }

    /// <summary>手机扫码登录：生成二维码 -> 等手机 App 扫码 -> 保存令牌。</summary>
    private static async Task<bool> LoginWithQrAsync(SteamSession session, Config config)
    {
        Console.WriteLine("正在向 Steam 请求登录二维码...\n");
        var ok = await session.LoginWithQrAsync();
        if (!ok)
        {
            Console.WriteLine($"扫码登录失败: {session.LoginError}");
            return false;
        }
        return SaveLogin(session, config);
    }

    /// <summary>账号密码登录：需要账号、密码，可能还要 Steam Guard 验证码。</summary>
    private static async Task<bool> LoginWithPasswordAsync(SteamSession session, Config config)
    {
        Console.Write("账号: ");
        var username = (Console.ReadLine() ?? "").Trim();
        if (username.Length == 0) return false;

        Console.Write("密码: ");
        var password = ReadPassword();
        Console.WriteLine();

        var ok = await session.LoginWithPasswordAsync(username, password);
        if (!ok)
        {
            Console.WriteLine($"登录失败: {session.LoginError}");
            return false;
        }
        return SaveLogin(session, config);
    }

    /// <summary>把登录结果（账号 + 刷新令牌）落盘，之后可免登录自动重登。</summary>
    private static bool SaveLogin(SteamSession session, Config config)
    {
        var username = session.LastAccountName ?? session.CurrentUsername ?? "";
        config.SteamUsername = username;
        if (session.LastRefreshToken is { } rt)
        {
            config.SetRefreshToken(rt);
            session.RefreshTokenForReconnect = rt;
        }
        config.Save();
        var msg = "已登录 Steam: " + (username.Length > 0 ? username : "（未拿到账号名）");
        Console.WriteLine(msg);
        Logger.Info(msg);
        return true;
    }

    private static void WireGuardPrompt(SteamSession session) =>
        session.GuardRequired += device =>
        {
            Console.Write(device ? "请输入手机令牌验证码: " : "请输入邮箱验证码: ");
            var code = Console.ReadLine()?.Trim() ?? "";
            session.SubmitGuardCode(code);
        };

    /// <summary>
    /// 把二维码链接渲染出来：优先生成 PNG 并用系统默认程序打开（手机 App 对着屏幕扫），
    /// 同时在终端打印一份纯 ASCII 兜底；都失败就打印链接本身。
    /// 注意：渲染期间不要 Dispose 生成器/渲染器，否则共享的二维码数据会被释放、后续渲染抛异常。
    /// </summary>
    private static void ShowQr(string url)
    {
        Console.WriteLine("── 请用 Steam 手机 App 扫描下方二维码登录 ──");

        // 生成器在渲染期间保持存活（QRCodeData 与渲染器共享内部数据，早释放会导致后续渲染抛异常）
        using var generator = new QRCodeGenerator();
        QRCodeData data;
        try
        {
            data = generator.CreateQrCode(url, QRCodeGenerator.ECCLevel.Q);
        }
        catch (Exception ex)
        {
            Console.WriteLine("二维码生成失败: " + ex.Message);
            return;
        }

        try
        {
            var pngBytes = new PngByteQRCode(data).GetGraphic(10); // 约 410x410
            var path = Path.Combine(Path.GetTempPath(), "ypm-steam-bridge-qr.png");
            File.WriteAllBytes(path, pngBytes);
            Console.WriteLine("已生成二维码图片: " + path);
            Console.WriteLine("正在用默认图片程序打开（请用手机 Steam 的「扫码登录」对准它）...");
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Console.WriteLine("打开二维码图片失败: " + ex.Message);
        }

        try
        {
            // 纯 ASCII 兜底：深色用 "##"、浅色用两个空格，任何终端都能正确显示
            var ascii = new AsciiQRCode(data).GetGraphic(1, "##", "  ", true);
            Console.WriteLine(ascii);
        }
        catch
        {
            // 忽略
        }

        Console.WriteLine("（若无法扫码，可复制此链接自行生成二维码后扫描:）");
        Console.WriteLine(url);
    }

    /// <summary>读取形如 "--key value" 或 "--key=value" 的参数值；没有则返回 null。</summary>
    private static string? GetArgValue(string[] args, string name)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == name && i + 1 < args.Length) return args[i + 1];
            if (args[i].StartsWith(name + "=", StringComparison.Ordinal))
                return args[i][(name.Length + 1)..];
        }
        return null;
    }

    /// <summary>阻塞直到指定进程退出，然后结束本进程（父进程看门狗）。</summary>
    private static async Task WatchParentAsync(int pid)
    {
        try
        {
            using var parent = Process.GetProcessById(pid);
            await Task.Run(() => parent.WaitForExit());
        }
        catch
        {
            // 宿主进程号已失效（早已退出）
        }
        Logger.Info("宿主（YesPlayMusic）已退出，桥接自动结束");
        Environment.Exit(0);
    }

    /// <summary>不回显地读取密码。</summary>
    private static string ReadPassword()
    {
        var sb = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace)
            {
                if (sb.Length > 0) sb.Length--;
                continue;
            }
            if (char.IsControl(key.KeyChar)) continue;
            sb.Append(key.KeyChar);
        }
        return sb.ToString();
    }

    // ── 隐藏本进程的控制台窗口（插件自启桥接时用，避免弹出一个黑窗） ──

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private const int SW_HIDE = 0;

    private static void HideConsole()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            ShowWindow(GetConsoleWindow(), SW_HIDE);
        }
        catch
        {
            // 忽略
        }
    }
}