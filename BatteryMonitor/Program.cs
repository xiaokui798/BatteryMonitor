using Serilog; // 引入结构化日志库（对标 Java 的 SLF4J + Logback）

namespace BatteryMonitor;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        // 日志目录放在 exe 同级下的 logs\battery-YYYYMMDD.log，按天滚动，保留最近 14 天
        string logPath = Path.Combine(AppContext.BaseDirectory, "logs", "battery-.log");

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(
                path: logPath,
                rollingInterval: RollingInterval.Day,   // 按天自动切分日志文件
                retainedFileCountLimit: 14,               // 最多保留 14 天，防磁盘爆满
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}")
            .CreateLogger();

        try
        {
            Log.Information("BatteryMonitor 启动，日志目录：{LogPath}", logPath);
            ApplicationConfiguration.Initialize();
            Application.Run(new MainForm());
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "BatteryMonitor 发生未捕获致命异常");
            throw;
        }
        finally
        {
            Log.Information("BatteryMonitor 退出");
            Log.CloseAndFlush(); // 退出前强刷缓冲区，防止最后几条日志丢失
        }
    }
}