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
        var probeDir = Path.Combine(Path.GetTempPath(), "QuotaFloat-agy-probe");
        Directory.CreateDirectory(probeDir);
        var logPath = Path.Combine(probeDir, $"agy-{Guid.NewGuid():N}.log");

        var info = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = probeDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        info.Environment["CI"] = "true";
        info.Environment["NO_BROWSER"] = "1";
        info.Environment["BROWSER"] = "none";
        info.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";

        info.ArgumentList.Add("--log-file");
        info.ArgumentList.Add(logPath);
        info.ArgumentList.Add("-p");
        info.ArgumentList.Add("/usage");
        info.ArgumentList.Add("--output-format");
        info.ArgumentList.Add("json");

        using var process = Process.Start(info) ?? throw new IOException("agy CLI 数据查询未能启动。");
        try { process.StandardInput.Close(); }
        catch (IOException) { }

        var stdoutBuffer = new StringBuilder();
        var authPromptDetected = false;
        using var authAbortCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        authAbortCts.CancelAfter(TimeSpan.FromSeconds(20));

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (stdoutBuffer) stdoutBuffer.AppendLine(e.Data);
            if (ContainsAuthPrompt(e.Data))
            {
                authPromptDetected = true;
                try { authAbortCts.Cancel(); } catch (ObjectDisposedException) { }
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            if (ContainsAuthPrompt(e.Data))
            {
                authPromptDetected = true;
                try { authAbortCts.Cancel(); } catch (ObjectDisposedException) { }
            }
        };

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(authAbortCts.Token);
            // Flush async OutputDataReceived callbacks before reading stdoutBuffer.
            process.WaitForExit();

            if (authPromptDetected)
            {
                throw new AntigravityLoginRequiredException();
            }

            string stdout;
            lock (stdoutBuffer) stdout = stdoutBuffer.ToString();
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
            if (authPromptDetected) throw new AntigravityLoginRequiredException();
            throw new TimeoutException("agy CLI 查询超时。");
        }
        catch
        {
            TryKill(process);
            throw;
        }
        finally
        {
            try { if (File.Exists(logPath)) File.Delete(logPath); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool ContainsAuthPrompt(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        return text.Contains("Authentication required", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Visit the following URL", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Please visit the URL", StringComparison.OrdinalIgnoreCase)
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
