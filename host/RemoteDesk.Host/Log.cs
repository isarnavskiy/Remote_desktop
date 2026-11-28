namespace RemoteDesk.Host;

public static class Paths
{
    public static string DataDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteDesk");

    public static string ConfigFile => Path.Combine(DataDir, "config.json");
    public static string CertFile => Path.Combine(DataDir, "host-cert.pfx");
    public static string CertPasswordFile => Path.Combine(DataDir, "host-cert.key");
    public static string LogFile => Path.Combine(DataDir, "host.log");
}

public static class Log
{
    private static readonly object Sync = new();
    private static bool _fileEnabled;

    public static bool ConsoleEnabled { get; set; }

    public static void Init()
    {
        try
        {
            Directory.CreateDirectory(Paths.DataDir);
            var fi = new FileInfo(Paths.LogFile);
            if (fi.Exists && fi.Length > 5_000_000)
                File.Move(Paths.LogFile, Paths.LogFile + ".1", overwrite: true);
            _fileEnabled = true;
        }
        catch
        {
            _fileEnabled = false;
        }
    }

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);

    public static void Error(string message, Exception? ex = null) =>
        Write("ERROR", ex == null ? message : $"{message}: {ex}");

    private static void Write(string level, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
        lock (Sync)
        {
            if (ConsoleEnabled)
            {
                try { Console.WriteLine(line); } catch { /* консоль могли закрыть */ }
            }
            if (_fileEnabled)
            {
                try { File.AppendAllText(Paths.LogFile, line + Environment.NewLine); } catch { }
            }
        }
    }
}
