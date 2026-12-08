using System.Text.Json;
using System.Text.Json.Serialization;

namespace MovieLibrary;

// 结构化日志：JSON 行（ts/level/msg[/err]），保留分级、5MB 轮转与可读性；
// Info/Warn/Error 签名不变，既有调用点无需改动。JSON 序列化自动转义中文/引号/异常换行。
internal static class Log
{
    private static readonly object Gate = new();
    private const long MaxBytes = 5 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // 日志为本地文件、非 HTML/JS 上下文，用宽松编码器让中文原样输出，保留可读性
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string FilePath =>
        Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory, "movie-library.log");

    public static void Info(string message) => Write("INFO", message, null);

    public static void Warn(string message) => Write("WARN", message, null);

    public static void Error(string message, Exception? ex = null) => Write("ERROR", message, ex);

    private static void Write(string level, string message, Exception? ex)
    {
        try
        {
            var line = JsonSerializer.Serialize(new
            {
                ts = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                level,
                msg = message,
                err = ex?.ToString()
            }, JsonOpts);
            lock (Gate)
            {
                var path = FilePath;
                var file = new FileInfo(path);
                if (file.Exists && file.Length > MaxBytes)
                    File.Move(path, path + ".1", true);
                File.AppendAllText(path, line + Environment.NewLine);
            }
        }
        catch
        {
            // 日志写入失败不能影响主流程
        }
    }
}
