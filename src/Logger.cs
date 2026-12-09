namespace YpmSteamBridge;

public static class Logger
{
    private static readonly object Sync = new();
    private static readonly string LogFile = Path.Combine(Config.DirPath, "bridge.log");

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
                File.AppendAllText(LogFile, line + Environment.NewLine);
            }
            catch
            {
                // 忽略
            }
        }
    }
}