namespace YpmSteamBridge;

public static class Logger
{
    private static readonly object Sync = new();
    private static readonly string LogFile = Path.Combine(Config.DirPath, "bridge.log");

    /// <summary>日志超过该体积就轮转（写到 .old），避免长期运行把插件数据目录撑大。</summary>
    private const long MaxLogBytes = 512 * 1024;

    /// <summary>本进程已写入日志的累计字节数（含启动时日志文件的既有大小，只 stat 一次），用于判定轮转。</summary>
    private static long _logBytes = -1;

    static Logger()
    {
        try
        {
            Directory.CreateDirectory(Config.DirPath);
        }
        catch
        {
            // 忽略
        }
    }

    public static void Info(string msg) => Write("INFO ", msg);
    public static void Warn(string msg) => Write("WARN ", msg);
    public static void Error(string msg) => Write("ERROR", msg);

    private static void Write(string level, string msg)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {level} {msg}";
        lock (Sync)
        {
            try
            {
                Console.WriteLine(line);
            }
            catch
            {
                // 无控制台（隐藏模式）
            }
            try
            {
                RotateIfNeeded((line + Environment.NewLine).Length);
                File.AppendAllText(LogFile, line + Environment.NewLine);
            }
            catch
            {
                // 忽略
            }
        }
    }

    /// <summary>
    /// 日志体积超限时轮转到 bridge.log.old（覆盖上一次的轮转），主日志重新开始。
    /// 体积用「启动时文件既有大小 + 本进程累计写入字节」估算，只 stat 一次，热路径上不重复做文件系统查询。
    /// </summary>
    private static void RotateIfNeeded(int appendedBytes)
    {
        if (_logBytes < 0)
        {
            try
            {
                _logBytes = File.Exists(LogFile) ? new FileInfo(LogFile).Length : 0;
            }
            catch
            {
                _logBytes = 0;
            }
        }
        _logBytes += appendedBytes;
        if (_logBytes <= MaxLogBytes) return;
        try
        {
            var old = LogFile + ".old";
            File.Delete(old);
            File.Move(LogFile, old);
        }
        catch
        {
            // 轮转失败不影响正常写日志
        }
        _logBytes = 0;
    }
}