# simple-alert-box

A small, read-only alert list for a Windows PC's main screen. It listens to an alert source and shows each alert in a list on top of other windows. It never sends anything except a receipt for each alert it has shown.

## What it does

- Shows alerts newest first, with the time, severity, type (the sending app) and a short text. Repeats of the same alert are one row with a count.
- Filters by severity and by type. Hiding an alert, filtering and the list itself are local to the window.
- Serious alerts stay highlighted until hidden. Info and warning alerts dim after ten minutes.
- Says plainly when it has lost the source ("No connection to the source since …") and reconnects by itself, with backoff. It asks the source to replay alerts it missed (`Last-Event-ID`).
- Sends one receipt per alert it has shown: `POST <base>/api/v1/screen/alerts/<id>/received`. No other request goes out, and no buttons change anything at the source.
- No sound. It stays on top of other windows, takes no keyboard focus, and sits on the primary screen only.

## Parts

- `web/`: the list itself, plain ES modules, no build step. `alerts-core.js` holds the logic (parsing, grouping, filters, connection state) and has no DOM. `app.js` and `index.html` draw it.
- `windows/`: a small Windows program (.NET 8, WinForms, the WebView2 engine that ships with Windows 11). It hosts `web/` in a window that is always on top and not in the taskbar, stores the settings and the token, and can start at sign in. Its command line is in `Program.cs`.
- `tools/simulate-source.mjs`: a simulated alert source with the same routes, for testing without a real source.
- `test/`: `npm test` (Node 22+, no install needed).

## The alert source

The box expects the alert channel described in the source's OpenAPI document (`GET /api/v1/screen/alerts/stream` as Server-Sent Events, `POST …/received` for receipts). Any source that implements those routes will do.

An alert has: `id`, `at`, `severity` (`info`, `warning`, `serious`), `source` (short app name, used as the type), `key` (repeats with the same key are one row), `title` and `text`.

## Settings and the token

Nothing is built into the program. Both come from the PC:

```
SimpleAlertBox.exe --set-source https://<source address>
SimpleAlertBox.exe --set-connect-address <ip>      # optional: connect to this IP, keep the name for TLS
echo <read token> | SimpleAlertBox.exe --set-token
SimpleAlertBox.exe --autostart on
```

- The source address goes to `%APPDATA%\SimpleAlertBox\settings.json`. See `windows/settings.example.json` for the shape.
- The token is the box's own **screen token** (pinotify's `PINOTIFY_SCREEN_TOKEN`). It is accepted only by the list, stream and receipt routes of the screen channel, so a leaked copy cannot send alerts or change anything else.
- The token is stored with Windows protection (DPAPI, the current Windows user) in `%APPDATA%\SimpleAlertBox\token.bin`. It is never in the repository, the release or the command line history if you use the pipe above.
- `--autostart on` starts the box when that user signs in. `off` removes it.
- `--set-picontrol-url <url>` sets the address of the "Open picontrol" button, which opens it in the default browser. Only plain `http` or `https` addresses without user name or password are accepted (also checked again when the button is pressed). Without it, the button is hidden. `--clear-picontrol-url` hides it again. The page only says that the button was pressed; the program opens the address.
- `--set-connect-address <ip>` connects to that IP address while the name in the source address is still used for the certificate check. Use it when the PC cannot resolve the source's name. `--clear-connect-address` removes it.
- The program makes the connection itself (stream, reconnects, receipts). The page never sees the token; it only gets events and status from the program. If the link is down, the box says why: name not found, no answer, certificate problem, token refused (401/403), or other.

### Updating an existing install

Stop the box, unpack the new zip over the program folder, start it again. Settings and the token are in `%APPDATA%\SimpleAlertBox` and are kept.

```powershell
Get-Process SimpleAlertBox -ErrorAction SilentlyContinue | Stop-Process
Expand-Archive .\SimpleAlertBox-win-x64-<build>.zip -DestinationPath "$env:LOCALAPPDATA\SimpleAlertBox" -Force
& "$env:LOCALAPPDATA\SimpleAlertBox\SimpleAlertBox.exe"
```

Run the box with `SimpleAlertBox.exe`. Only one copy runs at a time.

## What must be running

The box shows what the source sends. When the source is down, the box says so; it does not show old alerts as new. The source must be running and reachable from the PC over the network. Nothing else (no container, no Docker) is needed on the PC.

## Build

```
npm test                                             # the logic, on any machine with Node 22
dotnet test windows/SimpleAlertBox.Tests             # the connection code against a simulated source (.NET 8, any OS)
dotnet publish windows/SimpleAlertBox.csproj -c Release -r win-x64 -o out
```

The Windows build is self-contained (the .NET runtime is inside the file), so no .NET install and no administrator are needed on the PC. The WebView2 Runtime is still needed; Windows 11 has it.

The `ci` workflow runs the tests and a Windows build on each pull request. The `release-build` workflow builds a zip only when it is started by hand; publishing a GitHub Release is a separate step.

## Preview without a Windows machine

```
node tools/simulate-source.mjs 8787                  # simulated alerts every 4 s
node web/serve.mjs 8790                              # the list on http://127.0.0.1:8790/?source=http://127.0.0.1:8787
```

## Status

- The logic is tested (`npm test`) and the page was checked in headless Chromium against the simulated source: connection, filters, hiding, and the lost-connection message.
- The Windows host is not yet built or run on Windows. The first Windows build comes from the `ci` workflow. Treat the window behaviour (topmost, no focus, primary screen) as untested until it has run on the operator PC.

## Licence

EUPL-1.2.
