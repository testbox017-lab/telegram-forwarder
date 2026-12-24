using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Forwarder.App;

/// <summary>Шифрование ключей для текущего пользователя Windows (DPAPI).</summary>
public static class Dpapi
{
    public static string Protect(string s) =>
        Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(Encoding.UTF8.GetBytes(s), null, System.Security.Cryptography.DataProtectionScope.CurrentUser));

    /// <summary>null — не расшифровалось: файл с другого ПК или от другого пользователя.</summary>
    public static string? Unprotect(string s)
    {
        try { return Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(Convert.FromBase64String(s), null, System.Security.Cryptography.DataProtectionScope.CurrentUser)); }
        catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or FormatException) { return null; }
    }
}

/// <summary>Запуск по расписанию и вместе с Windows. Имя задачи то же, что у версии на Python: новая задача заменяет прежнюю,
/// и обе программы не пересылают одно и то же.</summary>
public static class Autorun
{
    private const string TaskName = "Telegram forwarder";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "TelegramForwarder";
    private static string Command => $"\"{Environment.ProcessPath}\" --auto";
    private static string OldStartup => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup), "Telegram forwarder.bat");

    public static (bool Ok, string Text) Daily(TimeOnly at) => Schtasks("/Create", "/F", "/TN", TaskName, "/TR", Command, "/SC", "DAILY", "/ST", at.ToString("HH:mm"));
    public static (bool Ok, string Text) Hourly(int hours) => Schtasks("/Create", "/F", "/TN", TaskName, "/TR", Command, "/SC", "HOURLY", "/MO", $"{hours}");
    /// <summary>null — задачи нет, true — запускает эту программу, false — другую (версию на Python).</summary>
    public static bool? Task()
    {
        var (ok, xml) = Schtasks("/Query", "/TN", TaskName, "/XML");
        return ok ? xml.Contains(System.Security.SecurityElement.Escape(Environment.ProcessPath!), StringComparison.OrdinalIgnoreCase) : null;
    }
    public static (bool Ok, string Text) RemoveTask() => Schtasks("/Delete", "/F", "/TN", TaskName);

    public static bool AtLogon
    {
        get { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue(RunName) as string == Command; }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) k.SetValue(RunName, Command);
            else k.DeleteValue(RunName, false);
        }
    }

    /// <summary>Версия на Python тоже умеет запускаться при входе в Windows.</summary>
    public static bool PythonAtLogon => File.Exists(OldStartup);
    public static void RemovePythonAtLogon() => File.Delete(OldStartup);

    private static (bool, string) Schtasks(params string[] args)
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var oem = Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
            var info = new ProcessStartInfo("schtasks.exe") { CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = oem, StandardErrorEncoding = oem };
            foreach (var a in args) info.ArgumentList.Add(a);
            using var p = Process.Start(info)!;
            var err = p.StandardError.ReadToEndAsync();
            var text = p.StandardOutput.ReadToEnd() + err.Result;
            if (!p.WaitForExit(20_000)) return (false, "планировщик не ответил");
            return (p.ExitCode == 0, text.Trim());
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { return (false, e.Message); }
    }
}

/// <summary>Значок в трее: виден всегда, пока программа работает.</summary>
public sealed class Tray : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Forms.ToolStripItem _stop;
    private readonly System.Drawing.Icon _still = Load("icon");
    private readonly System.Drawing.Icon[] _moving = [.. Enumerable.Range(0, 8).Select(i => Load($"busy{i}"))];
    private readonly System.Windows.Threading.DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private int _frame;

    public Tray(Shell shell)
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Открыть", null, (_, _) => shell.ShowWindow());
        _stop = menu.Items.Add("Остановить пересылку", null, (_, _) => shell.Stop());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => shell.Quit());
        menu.Opening += (_, _) => _stop.Enabled = shell.Busy;
        _icon = new() { Icon = _still, Text = "Пересылка Telegram", ContextMenuStrip = menu, Visible = true };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) shell.ShowWindow(); };
        _icon.BalloonTipClicked += (_, _) => shell.ShowWindow();
        _timer.Tick += (_, _) =>
        {
            var next = shell.Working ? _moving[_frame++ % _moving.Length] : _still;
            if (_icon.Icon != next) _icon.Icon = next;
        };
        _timer.Start();
    }

    private static System.Drawing.Icon Load(string name)
    {
        using var s = Application.GetResourceStream(new Uri($"pack://application:,,,/TelegramForwarder;component/{name}.ico")).Stream;
        return new(s, Forms.SystemInformation.SmallIconSize);
    }

    public void Say(string text) => _icon.ShowBalloonTip(8000, Program.Title, text.Length > 250 ? text[..249] + "…" : text, Forms.ToolTipIcon.None);
    public void Tip(string text) => _icon.Text = text.Length > 120 ? text[..119] + "…" : text;

    public void Dispose()
    {
        _timer.Stop();
        _icon.Visible = false;
        _icon.Dispose();
    }
}
