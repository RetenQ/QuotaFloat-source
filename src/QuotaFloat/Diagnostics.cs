using System.Diagnostics;
using System.Text.Json;

namespace QuotaFloat;

public static class Diagnostics
{
    private static readonly object gate = new();
    public static string FilePath => Path.Combine(Settings.DataDirectory, "errors.log");

    public static void Record(Exception error, string operation)
    {
        try
        {
            // Messages, data payloads, account identifiers and local source paths are deliberately omitted.
            var errors = new List<object>();
            for (Exception? current = error; current != null && errors.Count < 8; current = current.InnerException)
                errors.Add(new { type = current.GetType().FullName, code = current.HResult,
                    stack = new StackTrace(current, false).GetFrames()?.Take(20).Select(f =>
                    { var method = f.GetMethod(); return method?.DeclaringType?.FullName + "." + method?.Name; }).ToArray() });
            var line = JsonSerializer.Serialize(new { time = DateTimeOffset.Now, operation, errors });
            lock (gate)
            {
                Directory.CreateDirectory(Settings.DataDirectory);
                if (File.Exists(FilePath) && new FileInfo(FilePath).Length > 131072)
                    File.Move(FilePath, FilePath + ".previous", true);
                File.AppendAllText(FilePath, line + Environment.NewLine);
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
    }
}
