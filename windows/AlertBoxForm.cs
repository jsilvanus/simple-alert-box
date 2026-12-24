using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using SimpleAlertBox.Core;

namespace SimpleAlertBox;

/// <summary>
/// The box window: a small topmost window that hosts the list (../web) in WebView2. The connection to the source is
/// made here, not in the page. The page receives events as web messages and sends receipts back.
/// </summary>
internal sealed class AlertBoxForm : Form
{
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExTopmost = 0x00000008;
    private const int CachedAlerts = 200;

    private readonly Program.Settings settings;
    private readonly string? token;
    private readonly Microsoft.Web.WebView2.WinForms.WebView2 web = new() { Dock = DockStyle.Fill };
    private readonly List<string> alertMessages = new();
    private string? indicatorsMessage;
    private string statusMessage = PageMessage("status", ("state", "connecting"), ("reason", null));
    private bool pageReady;
    private SourceConnection? connection;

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
        Shown += (_, _) =>
        {
            PlaceOnPrimaryScreen();
            StartConnection();
        };
        FormClosed += (_, _) => connection?.Dispose();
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
        var core = web.CoreWebView2;
        core.SetVirtualHostNameToFolderMapping("alertbox.local", webDir, CoreWebView2HostResourceAccessKind.Deny);
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsStatusBarEnabled = false;
        core.WebMessageReceived += OnPageMessage;
        // Marks the page as running in the program: it then takes events from the host and never connects itself.
        await core.AddScriptToExecuteOnDocumentCreatedAsync("window.ALERT_BOX_HOST = true;");
        core.Navigate("https://alertbox.local/index.html");
    }

    private void StartConnection()
    {
        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            SetStatus("lost", "no source set: run SimpleAlertBox.exe --set-source <address>");
            return;
        }
        if (token is null)
        {
            SetStatus("lost", "no token set: run SimpleAlertBox.exe --set-token");
            return;
        }
        connection = new SourceConnection(new SourceSettings(settings.BaseUrl, settings.ConnectAddress), token);
        connection.Frame += frame => OnUi(() => OnFrame(frame));
        connection.Status += status => OnUi(() => OnStatus(status));
        connection.Start();
    }

    private void OnUi(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        BeginInvoke(action);
    }

    private void OnFrame(SseFrame frame)
    {
        if (frame.Comment)
        {
            Send(PageMessage("sse", ("event", "comment"), ("id", null), ("data", "")));
            return;
        }
        var message = PageMessage("sse", ("event", frame.Event), ("id", frame.Id), ("data", frame.Data));
        if (frame.Event == "alert")
        {
            alertMessages.Add(message);
            if (alertMessages.Count > CachedAlerts) alertMessages.RemoveRange(0, alertMessages.Count - CachedAlerts);
        }
        else if (frame.Event == "indicators")
        {
            indicatorsMessage = message;
        }
        Send(message);
    }

    private void OnStatus(LinkStatus status)
    {
        if (status.State == SimpleAlertBox.Core.LinkState.Connected) SetStatus("connected", null);
        else if (status.State == SimpleAlertBox.Core.LinkState.Connecting) SetStatus("connecting", null);
        else
        {
            var text = FailText.For(status.Reason ?? FailReason.Other);
            if (status.HttpStatus > 0) text += $" (HTTP {status.HttpStatus})";
            SetStatus("lost", text);
        }
    }

    private void SetStatus(string state, string? reason)
    {
        statusMessage = PageMessage("status", ("state", state), ("reason", reason));
        Send(statusMessage);
    }

    private void Send(string json)
    {
        if (!pageReady) return;
        web.CoreWebView2?.PostWebMessageAsJson(json);
    }

    private void OnPageMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var document = JsonDocument.Parse(e.WebMessageAsJson);
            var root = document.RootElement;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            switch (type)
            {
                case "ready":
                    // The page (re)loaded: send it the current state, then the events it may have missed.
                    pageReady = true;
                    // The button is shown only when a picontrol address is set; the address itself never goes to the page.
                    Send(PageMessage("capabilities", ("picontrol", PicontrolLink.TryParse(settings.PicontrolUrl, out _))));
                    Send(statusMessage);
                    foreach (var message in alertMessages) Send(message);
                    if (indicatorsMessage is not null) Send(indicatorsMessage);
                    break;
                case "open-picontrol":
                    // The program opens the saved address itself. The page only says the button was pressed.
                    OpenPicontrol();
                    break;
                case "receipt":
                    if (root.TryGetProperty("id", out var id) && id.TryGetInt64(out var alertId) && alertId > 0)
                    {
                        // Only the receipt goes to the source. The token stays in this program.
                        _ = connection?.ReceiptAsync(alertId);
                    }
                    break;
            }
        }
        catch (JsonException)
        {
            // A message that is not JSON is ignored.
        }
    }

    private void OpenPicontrol()
    {
        if (!PicontrolLink.TryParse(settings.PicontrolUrl, out var uri) || uri is null) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // No browser could be started; the box keeps showing the list.
        }
    }

    /// <summary>Builds a JSON message for the page. Values are plain strings, numbers or null; no token is ever included.</summary>
    private static string PageMessage(string type, params (string Key, object? Value)[] fields)
    {
        var dictionary = new Dictionary<string, object?> { ["type"] = type };
        foreach (var (key, value) in fields) dictionary[key] = value;
        return JsonSerializer.Serialize(dictionary);
    }
}
