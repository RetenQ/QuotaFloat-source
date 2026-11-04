using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;

namespace QuotaFloat.Startup;

public sealed record MonitorState(string LogonId, ReopenState Tracker);

public sealed class MonitorStateStore(string path, string logonId)
{
    private string? saved;

    public ReopenTracker Restore(IReadOnlyList<DesktopWindow> windows, DateTimeOffset now, out bool firstLogon)
    {
        firstLogon = false;
        try
        {
            if (!File.Exists(path)) firstLogon = true;
            else
            {
                var state = JsonSerializer.Deserialize<MonitorState>(File.ReadAllText(path));
                if (state?.LogonId == logonId && state.Tracker?.Processes != null)
                    return new ReopenTracker(state.Tracker);
                if (state != null && state.LogonId != logonId) firstLogon = true;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        // On unreadable state, establish a baseline instead of unexpectedly showing the widget.
        var tracker = new ReopenTracker();
        tracker.Observe(windows, now);
        return tracker;
    }

    public void Save(ReopenTracker tracker)
    {
        var json = JsonSerializer.Serialize(new MonitorState(logonId, tracker.State));
        if (json == saved) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", json);
        File.Move(path + ".tmp", path, true);
        saved = json;
    }

    public static string CurrentLogonId()
    {
        using var identity = WindowsIdentity.GetCurrent();
        GetTokenInformation(identity.AccessToken.DangerousGetHandle(), 10, IntPtr.Zero, 0, out var size);
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenInformation(identity.AccessToken.DangerousGetHandle(), 10, buffer, size, out _))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            // TOKEN_STATISTICS.AuthenticationId follows the 8-byte TokenId LUID.
            return Marshal.ReadInt64(buffer, 8).ToString("X16");
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int informationClass, IntPtr information, int length, out int returned);
}
