namespace Orient.DataSync;

internal static class Log
{
    private static string Stamp => DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

    public static void Info(string msg) => Console.WriteLine($"{Stamp}  {msg}");
    public static void Warn(string msg) => Console.WriteLine($"{Stamp}  WARN  {msg}");
    public static void Error(string msg) => Console.Error.WriteLine($"{Stamp}  ERROR {msg}");
}
