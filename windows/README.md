# Claude Battery for Windows

A standalone Windows system-tray app that mirrors the macOS Claude Battery: it shows claude.ai usage
as a battery icon in the tray, with a borderless Fluent flyout, multiple accounts, DPAPI-encrypted
secrets, and Velopack in-app auto-update. C#/.NET 8 + WPF + WebView2. The macOS app under
`../ClaudeBattery/` is a separate codebase and is untouched.

This folder builds version 1.73.1, a beta with the features of macOS v1.72. `<Version>` in
`src/ClaudeBatteryWin/ClaudeBatteryWin.csproj` sets it. Pushing a tag such as
`windows-test-1.73.1-beta` publishes it as a GitHub pre-release
(`.github/workflows/windows-test-build.yml`), and `https://claudebattery.com` links to the newest one.

## Layout

```
windows/
  ClaudeBatteryWin.sln
  src/ClaudeBatteryWin/        # the app (net8.0-windows10.0.19041.0, WPF, tray-only)
    App.xaml(.cs)              # windowless startup, single-instance, DI composition root
    Services/                  # ClaudeApi, UsageService, AccountStore, SecretStore, AuthManager,
                               #   WebView2Runtime, UpdateService, ThemeWatcher, Notifier, ...
    Models/                    # Account, UsageSnapshot, UsageLimit, SpendInfo, Credits, ...
    ViewModels/                # FlyoutViewModel
    Views/                     # FlyoutWindow, LoginWindow, RuntimeMissingWindow, SettingsWindow, OrgPicker
    Icons/                     # StackedBarsRenderer (the default tray icon), DualArcGaugeRenderer
  tests/ClaudeBatteryWin.Tests/  # xUnit (built-in Assert API; no FluentAssertions)
  tests/smoke/                 # the sign-in check that CI runs, with its stand-in for claude.ai
  build/pack.ps1               # vpk pack + SignPath signing (release-side; Windows only)
  spikes/                      # U2 + U13 spike TODO docs (NOT yet run)
```

## Build and test (Windows)

Requires the .NET 8 SDK (`dotnet --version` >= 8.0) on Windows. The target framework is
`net8.0-windows10.0.19041.0` (the Windows-10-versioned moniker needed for the WinRT toast APIs), so
the build and test run on Windows, not macOS or Linux.

```powershell
# from the windows/ directory
dotnet restore
dotnet build -c Release
dotnet test -c Release --no-build
```

CI mirrors these exact steps. `.github/workflows/windows-ci.yml` (at the repo root) runs on
`windows-latest`, restores, builds `-c Release`, and tests `-c Release --no-build`, in
`working-directory: windows`. It triggers on push to `feat/windows-port` and
`fix/windows-session-restore`, and on every pull request. It does not touch the GitHub Pages deploy
(`pages.yml`) or the macOS app.

CI is the only automated gate: there is no Windows machine in the loop. Two jobs carry the evidence.
`build-test` writes every tray-icon state, and the panel in most of its states, as PNGs into the
`tray-icons` artifact. `smoke-launch` publishes the exe and runs it on the runner's desktop. It opens
the tray overflow and the flyout, signs in, tries to delete the files the app has unpacked, and closes
the panel with Alt+F4 and opens it again. Its desktop screenshots are the `smoke-launch` artifact.
Judge a rendering change by opening those artifacts on the run.

The sign-in runs in the app's own window with its own browser, against a small server on the runner
that stands in for claude.ai. It shows that:

- the browser starts and its page is on the screen,
- a refused session leaves a card the user can see, and Try again then signs in,
- the panel shows the numbers the server sent, and the right card for each kind of refusal,
- a second person in the same organization gets an entry of their own,
- each of the app's requests carries a session and names the same browser as the sign-in window.

It never contacts the real claude.ai. So it cannot show whether claude.ai, or Cloudflare in front of
it, accepts the app's requests, or whether the login pages for email code, Google, Apple and company
accounts work in the window.

### Run / package a release build

Releases are built on Windows via `build/pack.ps1` (the analog of the Mac `scripts/release.sh`): it
publishes the self-contained single-file app, runs `vpk pack`, and signs via SignPath Foundation
(OV-cert fallback wired in). That script is gated on the U13 spike below.

## Current state

Verified on CI:

- The app builds, tests, launches, and signs in against the stand-in described above.

CI can never settle the following. Each is written down as unverified rather than assumed fixed:

- **Whether claude.ai answers the app's own requests.** Nobody has confirmed a saved account or a
  usage number on a real Windows PC. The app sends its requests from a `SocketsHttpHandler` with the
  sign-in window's cookies and user agent, and Cloudflare can still refuse them with a 403, because
  it also judges the connection itself. This is the port's biggest open risk. If it happens, polling
  has to move inside WebView2, and the `IClaudeApi` / `SwappableClaudeApi` seam is there for that.
- **Anything judged by eye on a real Windows screen.** Tray icon legibility in the live notification
  area, flyout layout at non-integer DPI scales, and Fluent theming against a real desktop.
- **A real sign-in against claude.ai.** The unit tests use `ILoginWebView` fakes and CI uses the
  stand-in; provider coverage (email code, Google, Apple, company single sign-on) and the exact
  shape of a live `GET /api/account` response can only be confirmed by signing in.
- **Diagnostics export to an unusual destination.** A reparse point, a mapped drive, or a cloud-sync
  placeholder folder cannot be fabricated on the runner.
- **Toast notification permission.** Whether reading the setting throws on this app's unpackaged
  registration is unknown; the read is wrapped either way.
- **The packaging and signing chain.** `build/pack.ps1` encodes the intended Velopack plus SignPath
  flow but has never round-tripped against a real SignPath project. No signed build exists, so
  SmartScreen reputation has not started. Distribution is out of scope for the parity plan.

## Try it on your own PC

You need a Windows 11 PC and a Claude account. No release waits for this list, but every answer helps,
also a single one. Please report what you saw at https://github.com/Reebz/claude-battery/issues.

1. Right-click the tray icon, open Settings and turn on "Enable diagnostic logging". Sign in with the
   code that claude.ai sends to your email. Then press "Export Diagnostic Logs" in Settings and open
   the file in the zip. The line with `org-discovery-status` should say `"status":200`.
2. Compare the numbers with Settings > Usage on claude.ai. It says how much you have used, and the
   app says how much is left, so 30% there is 70% here. When little of the week is left, the app's
   Session number can be lower, because the week then runs out first. The numbers should still update
   after the PC has been asleep, and be right the next day.
3. Sign in with "Continue with Google". Then start another sign-in, press the same button and close
   the Google window at once. The login page should still be there, without an error.
4. Turn on "Launch at login" and quit the app. Copy the exe to another folder and start that copy.
   Sign out of Windows and in again. The copy should be the one that starts. "Open file location" in
   Task Manager shows which one is running.
5. Quit the app. In Task Manager, open Details and end `explorer.exe`, which takes the taskbar away.
   Start the app with "Run new task", then start `explorer.exe` the same way. The tray icon should
   appear.
6. Disconnect your VPN or your internet connection for at least 3 minutes. Connect again and open the
   panel. New numbers should appear within a few seconds.
7. With the app running, double-click the exe again. The panel should open, and Escape should close it.
