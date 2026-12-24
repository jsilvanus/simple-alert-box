// simple-alert-box for Windows: shows the alert list on top of other windows, on the primary screen only.
//
//   SimpleAlertBox.exe                 run the box (single instance)
//   SimpleAlertBox.exe --set-source <base-url>   store the alert source address (no token)
//   SimpleAlertBox.exe --set-token              read the read-only token from standard input, store it protected
//   SimpleAlertBox.exe --autostart on|off       start the box at login (current user only)
//
// Files live in %APPDATA%\SimpleAlertBox. The token is protected with Windows (DPAPI, current user) and is never
// written to the repository or to the release. Nothing is sent to the source except receipts, made by the page.
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace SimpleAlertBox;

internal static class Program
{
    private const string AppFolderName = "SimpleAlertBox";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "simple-alert-box";
    private static readonly string AppDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppFolderName);
    private static readonly string SettingsPath = Path.Combine(AppDir, "settings.json");
    private static readonly string TokenPath = Path.Combine(AppDir, "token.bin");

    // The app is a GUI program, so a command started from a shell gets no console. Attach to the parent's
    // console so the commands can print and read standard input.
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int processId);

    private const int AttachParentProcess = -1;

    [STAThread]
    private static int Main(string[] args)
    {
        Directory.CreateDirectory(AppDir);
        if (args.Length > 0)
        {
            AttachConsole(AttachParentProcess);
            return RunCommand(args);
        }

        using var mutex = new Mutex(true, "SimpleAlertBox.SingleInstance", out bool first);
        if (!first)
        {
            return 0;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new AlertBoxForm(LoadSettings(), LoadToken()));
        return 0;
    }

    private static int RunCommand(string[] args)
    {
        switch (args[0])
        {
            case "--set-source" when args.Length == 2:
                var settings = LoadSettings();
                var uri = new Uri(args[1], UriKind.Absolute);
                if (uri.Scheme != "https" && uri.Scheme != "http")
                {
                    Console.Error.WriteLine("The source address must be http or https.");
                    return 2;
                }
                settings = settings with { BaseUrl = args[1].TrimEnd('/') };
                File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings));
                Console.WriteLine("Source saved.");
                return 0;

            case "--set-token":
                // Read from standard input so the token does not end up in the command line or shell history.
                var token = Console.In.ReadLine()?.Trim() ?? "";
                if (token.Length == 0)
                {
                    Console.Error.WriteLine("No token was given on standard input.");
                    return 2;
                }
                var protectedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser);
                File.WriteAllBytes(TokenPath, protectedBytes);
                Console.WriteLine("Token saved (protected for this Windows user).");
                return 0;

            case "--autostart" when args.Length == 2 && (args[1] == "on" || args[1] == "off"):
                using (var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true) ?? Registry.CurrentUser.CreateSubKey(RunKeyPath))
                {
                    if (args[1] == "on")
                    {
                        key.SetValue(RunValueName, $"\"{Environment.ProcessPath}\"");
                        Console.WriteLine("The box starts when you sign in.");
                    }
                    else
                    {
                        key.DeleteValue(RunValueName, throwOnMissingValue: false);
                        Console.WriteLine("The box no longer starts at sign in.");
                    }
                }
                return 0;

            default:
                Console.Error.WriteLine("Usage: SimpleAlertBox.exe [--set-source <base-url> | --set-token | --autostart on|off]");
                return 2;
        }
    }

    private static Settings LoadSettings()
    {
        if (!File.Exists(SettingsPath)) return new Settings(null);
        try
        {
            return JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath)) ?? new Settings(null);
        }
        catch (JsonException)
        {
            return new Settings(null);
        }
    }

    private static string? LoadToken()
    {
        if (!File.Exists(TokenPath)) return null;
        try
        {
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(TokenPath), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (CryptographicException)
        {
            // Stored by another Windows user or damaged: the box shows "No source set" until the token is set again.
            return null;
        }
    }

    internal sealed record Settings(string? BaseUrl);
}

internal sealed class AlertBoxForm : Form
{
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExTopmost = 0x00000008;
    private readonly Program.Settings settings;
    private readonly string? token;
    private readonly Microsoft.Web.WebView2.WinForms.WebView2 web = new() { Dock = DockStyle.Fill };

    public AlertBoxForm(Program.Settings settings, string? token)
    {
        this.settings = settings;
        this.token = token;
        Text = "Alert box";
        FormBorderStyle = FormBorderStyle.SizableToolWindow;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(22, 22, 22);
        Size = new Size(420, 640);
        Controls.Add(web);
        Load += async (_, _) => await StartAsync();
        Shown += (_, _) => PlaceOnPrimaryScreen();
    }

    // The window never takes keyboard focus from the operator's work, and it is not in the taskbar.
    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WsExNoActivate | WsExToolWindow | WsExTopmost;
            return cp;
        }
    }

    private void PlaceOnPrimaryScreen()
    {
        // Only the primary screen: a second display may be seen by the congregation.
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        Location = new Point(area.Right - Width - 12, area.Top + 12);
    }

    private async Task StartAsync()
    {
        var webDir = Path.Combine(AppContext.BaseDirectory, "web");
        await web.EnsureCoreWebView2Async();
        web.CoreWebView2.SetVirtualHostNameToFolderMapping("alertbox.local", webDir, CoreWebView2HostResourceAccessKind.Deny);
        web.CoreWebView2.Settings.AreDevToolsEnabled = false;
        web.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
        web.CoreWebView2.Settings.IsStatusBarEnabled = false;

        // The page gets its source and token before any of its own script runs.
        var config = new { baseUrl = settings.BaseUrl, token };
        var configScript = "window.ALERT_BOX_CONFIG = " + JsonSerializer.Serialize(config) + ";";
        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            configScript = "window.ALERT_BOX_CONFIG = null;";
        }
        await web.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(configScript);
        web.CoreWebView2.Navigate("https://alertbox.local/index.html");
    }
}
