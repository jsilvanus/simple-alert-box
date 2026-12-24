// simple-alert-box for Windows: shows the alert list on top of other windows, on the primary screen only.
//
//   SimpleAlertBox.exe                                 run the box (single instance)
//   SimpleAlertBox.exe --set-source <base-url>         store the alert source address (no token)
//   SimpleAlertBox.exe --set-connect-address <ip>      connect to this IP; the name, TLS and certificate check stay the same
//   SimpleAlertBox.exe --clear-connect-address         connect by name again
//   SimpleAlertBox.exe --set-picontrol-url <url>       the address the "Open picontrol" button opens (http or https only)
//   SimpleAlertBox.exe --clear-picontrol-url           hide the button
//   SimpleAlertBox.exe --set-token                     read the screen token from standard input, store it protected
//   SimpleAlertBox.exe --autostart on|off              start the box at login (current user only)
//
// Files live in %APPDATA%\SimpleAlertBox. The token is protected with Windows (DPAPI, current user). The program makes
// the connection itself; the web page never gets the token and only receives events.
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SimpleAlertBox.Core;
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

    // The program is a GUI program, so a command started from a shell gets no console. Attach to the parent's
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
                if (!Uri.TryCreate(args[1], UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http"))
                {
                    Console.Error.WriteLine("The source address must be an http or https address.");
                    return 2;
                }
                SaveSettings(LoadSettings() with { BaseUrl = args[1].TrimEnd('/') });
                Console.WriteLine("Source saved.");
                return 0;

            case "--set-connect-address" when args.Length == 2:
                if (!IPAddress.TryParse(args[1], out _))
                {
                    Console.Error.WriteLine("The connect address must be an IP address, for example 192.0.2.10.");
                    return 2;
                }
                SaveSettings(LoadSettings() with { ConnectAddress = args[1] });
                Console.WriteLine("Connect address saved. The name, TLS and the certificate check are unchanged.");
                return 0;

            case "--clear-connect-address" when args.Length == 1:
                SaveSettings(LoadSettings() with { ConnectAddress = null });
                Console.WriteLine("Connect address cleared.");
                return 0;

            case "--set-picontrol-url" when args.Length == 2:
                var picontrol = PicontrolLink.Normalize(args[1]);
                if (picontrol is null)
                {
                    Console.Error.WriteLine("The picontrol address must be a plain http or https address, without user name or password.");
                    return 2;
                }
                SaveSettings(LoadSettings() with { PicontrolUrl = picontrol });
                Console.WriteLine("Picontrol address saved. The button shows the next time the box starts.");
                return 0;

            case "--clear-picontrol-url" when args.Length == 1:
                SaveSettings(LoadSettings() with { PicontrolUrl = null });
                Console.WriteLine("Picontrol address cleared. The button is hidden the next time the box starts.");
                return 0;

            case "--set-token" when args.Length == 1:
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
                Console.Error.WriteLine("Usage: SimpleAlertBox.exe [--set-source <url> | --set-connect-address <ip> | --clear-connect-address | --set-picontrol-url <url> | --clear-picontrol-url | --set-token | --autostart on|off]");
                return 2;
        }
    }

    private static void SaveSettings(Settings settings) => File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings));

    internal static Settings LoadSettings()
    {
        if (!File.Exists(SettingsPath)) return new Settings(null, null);
        try
        {
            return JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath)) ?? new Settings(null, null);
        }
        catch (JsonException)
        {
            return new Settings(null, null);
        }
    }

    internal static string? LoadToken()
    {
        if (!File.Exists(TokenPath)) return null;
        try
        {
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(TokenPath), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch (CryptographicException)
        {
            // Stored by another Windows user or damaged: the box says so and asks for the token to be set again.
            return null;
        }
    }

    internal sealed record Settings(string? BaseUrl, string? ConnectAddress, string? PicontrolUrl = null);
}
