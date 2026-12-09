using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.IO.Pipes;

namespace YpmSteamBridge;

/// <summary>
/// 接收插件发来的 newline-delimited JSON。
/// Windows：命名管道 \\.\pipe\ypm-steam-bridge；macOS/Linux：Unix 域套接字（$XDG_RUNTIME_DIR 或 /tmp）。
/// </summary>
public sealed class MessageServer : IDisposable
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;
    private readonly bool _windows = OperatingSystem.IsWindows();

    /// <summary>每收到一条完整消息就触发（已在后台任务中调用，勿阻塞）。</summary>
    public event Action<PlaybackState>? MessageReceived;

    public void Start()
    {
        _loop = Task.Run(() => _windows ? RunPipeLoopAsync() : RunSocketLoopAsync(), _cts.Token);
    }

    // ── Windows：命名管道 ──

    private async Task RunPipeLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            using var server = new NamedPipeServerStream(
                Config.ChannelName,
                PipeDirection.In,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);
            try
            {
                await server.WaitForConnectionAsync(_cts.Token);
                Logger.Info($"插件已连接（管道 {Config.ChannelName}）");
                await ReadLinesAsync(server);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Logger.Warn($"管道连接结束: {ex.Message}");
            }
        }
    }

    // ── macOS / Linux：Unix 域套接字 ──

    private async Task RunSocketLoopAsync()
    {
        var path = SocketPath();
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 忽略残留清理失败
        }

        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(path));
            listener.Listen(16);
            Logger.Info($"监听套接字 {path}");
        }
        catch (Exception ex)
        {
            Logger.Error($"无法监听 {path}: {ex.Message}");
            return;
        }

        while (!_cts.IsCancellationRequested)
        {
            Socket conn;
            try
            {
                conn = await listener.AcceptAsync(_cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Logger.Warn($"接受连接失败: {ex.Message}");
                continue;
            }

            _ = Task.Run(async () =>
            {
                using var stream = new NetworkStream(conn, ownsSocket: true);
                try
                {
                    await ReadLinesAsync(stream);
                }
                catch
                {
                    // 插件断开：忽略
                }
            }, _cts.Token);
        }
    }

    private static string SocketPath()
    {
        var dir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (string.IsNullOrEmpty(dir))
            dir = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);
        return Path.Combine(dir, Config.ChannelName);
    }

    // ── 公共：按行读取并解析 ──

    private async Task ReadLinesAsync(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, leaveOpen: true);
        while (!_cts.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
            }
            catch
            {
                break;
            }
            if (line is null) break; // 插件断开

            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var msg = JsonSerializer.Deserialize<PlaybackState>(line, Json);
                if (msg is not null) MessageReceived?.Invoke(msg);
            }
            catch (Exception ex)
            {
                Logger.Warn($"收到无法解析的消息: {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _loop?.Wait(2000);
        }
        catch
        {
            // 忽略
        }
        _cts.Dispose();
    }
}