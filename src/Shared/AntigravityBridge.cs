using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace QuotaFloat.Startup;

public sealed record AntigravityBridgeStatus(
    bool CliDirectoryExists,
    bool SettingsFileExists,
    bool Enabled,
    bool NeedsPathUpdate,
    bool HasUpstreamCommand,
    bool SettingsCorrupted);

public static class AntigravityBridge
{
    public const string ArgumentFlag = "--agy-statusline";

    public static string DefaultCliDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".gemini",
        "antigravity-cli");

    public static string DefaultCliSettingsPath => Path.Combine(DefaultCliDirectory, "settings.json");

    public static string GetStatusFilePath(string dataDirectory) => Path.Combine(dataDirectory, "antigravity-status.json");

    public static string GetBridgeStatePath(string dataDirectory) => Path.Combine(dataDirectory, "antigravity-bridge.json");

    public static AntigravityBridgeStatus Inspect(string launcherPath, string dataDirectory, string? cliSettingsPath = null)
    {
        var settingsPath = cliSettingsPath ?? DefaultCliSettingsPath;
        var cliDirExists = Directory.Exists(Path.GetDirectoryName(settingsPath)!);
        if (!File.Exists(settingsPath))
        {
            return new AntigravityBridgeStatus(cliDirExists, false, false, false, false, false);
        }

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(settingsPath)) as JsonObject;
            if (root == null)
            {
                return new AntigravityBridgeStatus(cliDirExists, true, false, false, false, true);
            }

            var statusLine = root["statusLine"] as JsonObject;
            var cmd = statusLine?["command"]?.GetValue<string>() ?? string.Empty;
            var isBridge = cmd.Contains(ArgumentFlag, StringComparison.OrdinalIgnoreCase);
            var expectedCmd = BuildCommand(launcherPath);
            var needsUpdate = isBridge && !string.Equals(cmd.Trim(), expectedCmd, StringComparison.OrdinalIgnoreCase);
            var hasUpstream = isBridge
                ? ReadPreviousStatusLine(dataDirectory) != null
                : !string.IsNullOrWhiteSpace(cmd);

            return new AntigravityBridgeStatus(cliDirExists, true, isBridge, needsUpdate, hasUpstream, false);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return new AntigravityBridgeStatus(cliDirExists, true, false, false, false, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new AntigravityBridgeStatus(cliDirExists, true, false, false, false, false);
        }
    }

    public static void Enable(string launcherPath, string dataDirectory, string? cliSettingsPath = null)
    {
        var settingsPath = cliSettingsPath ?? DefaultCliSettingsPath;
        var cliDir = Path.GetDirectoryName(settingsPath)!;
        Directory.CreateDirectory(cliDir);
        Directory.CreateDirectory(dataDirectory);

        JsonObject root;
        if (File.Exists(settingsPath))
        {
            var parsed = JsonNode.Parse(File.ReadAllText(settingsPath)) as JsonObject
                ?? throw new InvalidDataException("Antigravity CLI settings.json 根结构不是 JSON 对象。");
            root = parsed;
        }
        else
        {
            root = new JsonObject();
        }

        var existingStatusLine = root["statusLine"] as JsonObject;
        var existingCommand = existingStatusLine?["command"]?.GetValue<string>() ?? string.Empty;
        var stackWithDefault = true;

        if (existingStatusLine != null && !existingCommand.Contains(ArgumentFlag, StringComparison.OrdinalIgnoreCase))
        {
            if (existingStatusLine["stack_with_default"] is JsonValue stackVal && stackVal.TryGetValue<bool>(out var stackBool))
            {
                stackWithDefault = stackBool;
            }
            SaveBridgeState(dataDirectory, launcherPath, existingStatusLine.DeepClone() as JsonObject);
        }
        else
        {
            var previous = ReadPreviousStatusLine(dataDirectory);
            if (previous?["stack_with_default"] is JsonValue prevStack && prevStack.TryGetValue<bool>(out var prevBool))
            {
                stackWithDefault = prevBool;
            }
            SaveBridgeState(dataDirectory, launcherPath, previous);
        }

        root["statusLine"] = new JsonObject
        {
            ["type"] = "command",
            ["command"] = BuildCommand(launcherPath),
            ["stack_with_default"] = stackWithDefault
        };

        WriteTextAtomic(settingsPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);
    }

    public static void Disable(string dataDirectory, string? cliSettingsPath = null)
    {
        var settingsPath = cliSettingsPath ?? DefaultCliSettingsPath;
        var previous = ReadPreviousStatusLine(dataDirectory);

        if (File.Exists(settingsPath))
        {
            var root = JsonNode.Parse(File.ReadAllText(settingsPath)) as JsonObject;
            if (root != null)
            {
                var cmd = (root["statusLine"] as JsonObject)?["command"]?.GetValue<string>() ?? string.Empty;
                if (cmd.Contains(ArgumentFlag, StringComparison.OrdinalIgnoreCase))
                {
                    if (previous != null) root["statusLine"] = previous;
                    else root.Remove("statusLine");
                    WriteTextAtomic(settingsPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);
                }
            }
        }

        var statePath = GetBridgeStatePath(dataDirectory);
        if (File.Exists(statePath)) File.Delete(statePath);
    }

    public static string? ProcessStatusLineInput(string rawInput, string dataDirectory)
    {
        if (!string.IsNullOrWhiteSpace(rawInput))
        {
            try
            {
                using var doc = JsonDocument.Parse(rawInput);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object &&
                    root.TryGetProperty("quota", out var quota) &&
                    quota.ValueKind == JsonValueKind.Object &&
                    quota.EnumerateObject().Any())
                {
                    var email = root.TryGetProperty("email", out var emailElem) && emailElem.ValueKind == JsonValueKind.String
                        ? emailElem.GetString()
                        : null;
                    var plan = root.TryGetProperty("plan_tier", out var planElem) && planElem.ValueKind == JsonValueKind.String
                        ? planElem.GetString()
                        : null;

                    var normalizedEmail = string.IsNullOrWhiteSpace(email) ? "default" : email.Trim().ToLowerInvariant();
                    var accountHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("antigravity|" + normalizedEmail)));

                    var sanitized = new JsonObject
                    {
                        ["accountHash"] = accountHash,
                        ["plan_tier"] = string.IsNullOrWhiteSpace(plan) ? "Antigravity" : plan.Trim(),
                        ["capturedAt"] = DateTimeOffset.UtcNow.ToString("O"),
                        ["quota"] = JsonNode.Parse(quota.GetRawText())
                    };

                    Directory.CreateDirectory(dataDirectory);
                    WriteTextAtomic(GetStatusFilePath(dataDirectory), sanitized.ToJsonString());
                }
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
        }

        var previous = ReadPreviousStatusLine(dataDirectory);
        if (previous == null) return null;
        if (previous["enabled"] is JsonValue enabledVal && enabledVal.TryGetValue<bool>(out var enabled) && !enabled) return null;

        var upstreamCmd = previous["command"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(upstreamCmd) || upstreamCmd.Contains(ArgumentFlag, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return ForwardToUpstreamCommand(upstreamCmd, rawInput);
    }

    private static string BuildCommand(string executablePath)
    {
        var resolved = executablePath.Trim().Trim('"');
        if (resolved.Any(char.IsWhiteSpace) && OperatingSystem.IsWindows())
        {
            var shortPath = TryGetShortPath(resolved);
            if (!string.IsNullOrWhiteSpace(shortPath) && !shortPath.Any(char.IsWhiteSpace))
            {
                resolved = shortPath;
            }
        }
        return resolved.Any(char.IsWhiteSpace)
            ? $"\"{resolved}\" {ArgumentFlag}"
            : $"{resolved} {ArgumentFlag}";
    }

    private static string? TryGetShortPath(string path)
    {
        if (!File.Exists(path)) return null;
        var buffer = new char[1024];
        var len = GetShortPathNameW(path, buffer, (uint)buffer.Length);
        return len > 0 && len < buffer.Length ? new string(buffer, 0, (int)len) : null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(string lpszLongPath, [Out] char[] lpszShortPath, uint cchBuffer);

    private static JsonObject? ReadPreviousStatusLine(string dataDirectory)
    {
        var statePath = GetBridgeStatePath(dataDirectory);
        if (!File.Exists(statePath)) return null;
        try
        {
            var state = JsonNode.Parse(File.ReadAllText(statePath)) as JsonObject;
            return state?["previousStatusLine"]?.DeepClone() as JsonObject;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static void SaveBridgeState(string dataDirectory, string launcherPath, JsonObject? previousStatusLine)
    {
        var state = new JsonObject
        {
            ["launcherPath"] = launcherPath,
            ["previousStatusLine"] = previousStatusLine
        };
        WriteTextAtomic(GetBridgeStatePath(dataDirectory), state.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string? ForwardToUpstreamCommand(string command, string rawInput)
    {
        try
        {
            var expanded = ExpandHomePrefix(command.Trim());
            var info = new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            info.ArgumentList.Add("/d");
            info.ArgumentList.Add("/c");
            info.ArgumentList.Add(expanded);

            using var process = Process.Start(info);
            if (process == null) return null;

            process.StandardInput.Write(rawInput);
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(3500))
            {
                try { process.Kill(true); } catch (InvalidOperationException) { }
                return null;
            }
            return string.IsNullOrEmpty(stdout) ? null : stdout;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static string ExpandHomePrefix(string command)
    {
        if (command.StartsWith("~/", StringComparison.Ordinal) || command.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, command[2..]);
        }
        return command;
    }

    private static void WriteTextAtomic(string path, string content)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, content, new UTF8Encoding(false));
        File.Move(temp, path, true);
    }
}
