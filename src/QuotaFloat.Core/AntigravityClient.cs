using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace QuotaFloat.Core;

public interface IAntigravitySession
{
    Task<JsonElement> ReadUsageAsync(CancellationToken ct = default);
}

public sealed class AntigravityLoginRequiredException : InvalidOperationException
{
    public AntigravityLoginRequiredException() : base("请先在终端运行 agy 完成 Google 账号登录。") { }
}

public sealed class AntigravityNotInstalledException : InvalidOperationException
{
    public AntigravityNotInstalledException() : base("未找到 agy CLI，请先安装 Antigravity CLI。") { }
}

public sealed class AntigravityClient : IAntigravitySession
{
    public static string? FindExecutable()
    {
        var defaultExe = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "agy",
            "bin",
            "agy.exe");
        if (File.Exists(defaultExe)) return defaultExe;

        foreach (var part in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator))
        {
            var dir = part.Trim().Trim('"');
            if (string.IsNullOrEmpty(dir)) continue;
            var exe = Path.Combine(dir, "agy.exe");
            if (File.Exists(exe)) return exe;
        }
        return null;
    }

    public async Task<JsonElement> ReadUsageAsync(CancellationToken ct = default)
    {
        var path = FindExecutable() ?? throw new AntigravityNotInstalledException();
        var info = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        info.ArgumentList.Add("-p");
        info.ArgumentList.Add("/usage");
        info.ArgumentList.Add("--output-format");
        info.ArgumentList.Add("json");

        using var process = Process.Start(info) ?? throw new IOException("agy CLI 数据查询未能启动。");
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException) { }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

        try
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            // Detect interactive auth prompt immediately so we don't wait 20s when unauthenticated.
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            await process.WaitForExitAsync(timeoutCts.Token);

            if (ContainsAuthPrompt(stdout) || ContainsAuthPrompt(stderr))
            {
                throw new AntigravityLoginRequiredException();
            }

            if (string.IsNullOrWhiteSpace(stdout))
            {
                throw new IOException("agy CLI 未返回额度数据。");
            }

            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            var status = root.Get("status").Str();
            if (string.Equals(status, "ERROR", StringComparison.OrdinalIgnoreCase))
            {
                var err = root.Get("error").Str() ?? string.Empty;
                if (ContainsAuthPrompt(err)) throw new AntigravityLoginRequiredException();
                throw new InvalidOperationException("Antigravity 额度服务暂不可用，请检查登录与网络状态。");
            }

            if (root.Get("command").Get("data").Get("groups").ValueKind != JsonValueKind.Array)
            {
                throw new JsonException("agy /usage 返回缺少 groups 字段。");
            }

            return root.Clone();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TryKill(process);
            throw new TimeoutException("agy CLI 查询超时。");
        }
        catch
        {
            if (!process.HasExited) TryKill(process);
            throw;
        }
    }

    private static bool ContainsAuthPrompt(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        return text.Contains("Authentication required", StringComparison.OrdinalIgnoreCase)
            || text.Contains("not logged in", StringComparison.OrdinalIgnoreCase);
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(true);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }
}
