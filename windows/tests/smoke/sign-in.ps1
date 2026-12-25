# Signs in for real, in the app's own window with its own browser, against a stand-in for claude.ai that
# runs on this machine (stand_in.py). For Windows CI only: it changes the hosts file and the trusted
# certificates of the machine for as long as it runs, and it needs an administrator and a desktop.
using namespace System.Security.Cryptography
using namespace System.Security.Cryptography.X509Certificates
using namespace System.Windows.Automation

param([Parameter(Mandatory)] [string]$Exe)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms, System.Drawing, UIAutomationClient, UIAutomationTypes
Add-Type -Namespace Smoke -Name User32 -MemberDefinition @(
  '[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string className, string title);'
  '[DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr window);'
  '[DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);'
)

$Exe = Resolve-Path $Exe
$pictures = 'artifacts/smoke'
New-Item -ItemType Directory -Force -Path $pictures | Out-Null
$serverLog = Join-Path $pictures 'stand-in.log'
$certificateFile = Join-Path ([IO.Path]::GetTempPath()) 'stand-in.pem'
$hosts = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$appData = Join-Path $env:LOCALAPPDATA 'ClaudeBatteryWin'
$appSettings = Join-Path $env:APPDATA 'ClaudeBatteryWin'

# The titles of the app's two windows.
$panelTitle = 'Claude Battery'
$signInTitle = 'Sign in to Claude'

function Take-Screenshot([string]$name) {
  $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
  $bmp = New-Object System.Drawing.Bitmap $b.Width, $b.Height
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size)
  $bmp.Save("$pictures/$name.png")
  $g.Dispose(); $bmp.Dispose()
  Write-Host "screenshot $name.png ($($b.Width)x$($b.Height))"
}

# Repeats the check until it gives an answer. When it never does, the step ends with this message.
function Wait-For([string]$otherwise, [scriptblock]$check, [int]$seconds = 30) {
  $deadline = (Get-Date).AddSeconds($seconds)
  do {
    if ($null -ne $app -and $app.HasExited) { throw "The app ended by itself, with exit code $($app.ExitCode)." }
    try {
      $answer = & $check
      if ($answer) { return $answer }
    } catch {
      # The stand-in may not be up yet, and a window that closes meanwhile can end a search in it.
      Write-Host "will try again: $($_.Exception.Message)"
    }
    Start-Sleep -Milliseconds 500
  } while ((Get-Date) -lt $deadline)
  throw "$otherwise (waited $seconds seconds)"
}

# The handle of the app's window with this title, or nothing while it is not on the screen.
function Get-AppWindow([string]$title) {
  $handle = [Smoke.User32]::FindWindow([NullString]::Value, $title)
  if ([Smoke.User32]::IsWindowVisible($handle)) { $handle }
}

# Waits until the window shows the element with this name (its x:Name in the XAML).
function Wait-ForElement([string]$title, [string]$name, [string]$description) {
  $condition = [PropertyCondition]::new([AutomationElement]::AutomationIdProperty, $name)
  Wait-For "The app does not show $description ($name)." {
    $window = Get-AppWindow $title
    if ($window) {
      $element = [AutomationElement]::FromHandle($window).FindFirst([TreeScope]::Descendants, $condition)
      if ($null -ne $element -and -not $element.Current.IsOffscreen) { $element }
    }
  }
}

function Press([AutomationElement]$button) {
  $button.GetCurrentPattern([InvokePattern]::Pattern).Invoke()
}

# How much of the sign-in window shows the colour of the stand-in's page, in percent. Read from the
# screen, because only the screen knows what Windows painted on top.
function Get-PageShare {
  $bounds = [AutomationElement]::FromHandle($signInWindow).Current.BoundingRectangle
  $bmp = New-Object System.Drawing.Bitmap ([int]$bounds.Width), ([int]$bounds.Height)
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.CopyFromScreen([int]$bounds.X, [int]$bounds.Y, 0, 0, $bmp.Size)
  $seen = 0
  $page = 0
  for ($x = 0; $x -lt $bmp.Width; $x += 8) {
    for ($y = 0; $y -lt $bmp.Height; $y += 8) {
      $pixel = $bmp.GetPixel($x, $y)
      $seen++
      if ($pixel.R -gt 240 -and $pixel.G -lt 15 -and $pixel.B -gt 240) { $page++ }
    }
  }
  $g.Dispose(); $bmp.Dispose()
  $share = [Math]::Round(100 * $page / $seen)
  Write-Host "the page's colour covers $share% of the sign-in window"
  $share
}

function Set-StandInState([string]$state) {
  Invoke-RestMethod "https://claude.ai/stand-in/state/$state" -Method Post -TimeoutSec 10 | Out-Null
}

# Writes a certificate for claude.ai and its key for the server, and returns the authority that signed
# it. The authority's own key is never written down, so nothing else can be signed with it.
function New-StandInCertificate {
  $now = [DateTimeOffset]::FromUnixTimeSeconds([DateTimeOffset]::UtcNow.ToUnixTimeSeconds())
  $from = $now.AddDays(-1)
  $to = $now.AddDays(1)
  $hash = [HashAlgorithmName]::SHA256
  $padding = [RSASignaturePadding]::Pkcs1

  $request = [CertificateRequest]::new('CN=Claude Battery CI stand-in', [RSA]::Create(2048), $hash, $padding)
  $request.CertificateExtensions.Add([X509BasicConstraintsExtension]::new($true, $false, 0, $true))
  $request.CertificateExtensions.Add([X509KeyUsageExtension]::new([X509KeyUsageFlags]::KeyCertSign, $true))
  $authority = $request.CreateSelfSigned($from, $to)

  $key = [RSA]::Create(2048)
  $request = [CertificateRequest]::new('CN=claude.ai', $key, $hash, $padding)
  $names = [SubjectAlternativeNameBuilder]::new()
  $names.AddDnsName('claude.ai')
  $request.CertificateExtensions.Add($names.Build())
  $serverUse = [OidCollection]::new()
  $serverUse.Add([Oid]::new('1.3.6.1.5.5.7.3.1')) | Out-Null
  $request.CertificateExtensions.Add([X509EnhancedKeyUsageExtension]::new($serverUse, $false))
  $certificate = $request.Create($authority, $from, $to, [Guid]::NewGuid().ToByteArray())

  $certificate.ExportCertificatePem(), $key.ExportPkcs8PrivateKeyPem() | Set-Content $certificateFile
  [X509Certificate2]::new($authority.RawData)
}

$app = $null
$server = $null
$hostsBefore = $null
$trusted = [X509Store]::new([StoreName]::Root, [StoreLocation]::LocalMachine)
$failed = $false
try {
  # The step above has just stopped its copy, and a second copy only wakes the first one up.
  Get-Process -Name ClaudeBatteryWin -ErrorAction SilentlyContinue | Wait-Process -Timeout 30

  # This sign-in stores an account, which the steps after this one must not find.
  foreach ($folder in $appData, $appSettings) {
    New-Item -ItemType Directory -Force -Path $folder | Out-Null
    Move-Item $folder "$folder.aside"
  }
  # The app's log explains a failure. The first-run notice would sit in front of the sign-in window.
  New-Item -ItemType Directory -Path $appSettings | Out-Null
  '{ "DiagnosticsEnabled": true, "HasShownTrayNotice": true }' | Set-Content (Join-Path $appSettings 'settings.json')

  # In the machine's store, because adding a root for the current user opens a question on the screen.
  $authority = New-StandInCertificate
  $trusted.Open([OpenFlags]::ReadWrite)
  $trusted.Add($authority)

  $hostsBefore = [IO.File]::ReadAllBytes($hosts)
  Add-Content $hosts "`r`n127.0.0.1 claude.ai`r`n::1 claude.ai"

  $arguments = "`"$PSScriptRoot/stand_in.py`"", '--certificate', "`"$certificateFile`""
  $server = Start-Process python -ArgumentList $arguments -PassThru -NoNewWindow -RedirectStandardError $serverLog

  # The app starts only after this. The name is looked up first, so not even this asks the real
  # claude.ai. The app's own requests trust the same certificates as this one.
  Wait-For 'claude.ai does not lead to the stand-in on this machine.' {
    $addresses = [System.Net.Dns]::GetHostAddresses('claude.ai')
    if ($addresses.Where({ -not [System.Net.IPAddress]::IsLoopback($_) })) { throw "claude.ai is at $addresses" }
    (Invoke-RestMethod 'https://claude.ai/stand-in/' -TimeoutSec 10) -eq 'stand-in for claude.ai'
  } | Out-Null

  $app = Start-Process -FilePath $Exe -PassThru
  Start-Sleep -Seconds 12
  Start-Process -FilePath $Exe # a second launch opens the running copy's panel, then ends
  Press (Wait-ForElement $panelTitle 'SignInButton' "the panel's Sign In button")

  # Windows may not let an app that was started from a script come to the front. Put the window on top,
  # so that the screen shows all of it.
  $signInWindow = Wait-For 'The sign-in window does not open.' { Get-AppWindow $signInTitle }
  $onTop = [IntPtr]::new(-1)
  $keepPlaceAndSize = 3
  [Smoke.User32]::SetWindowPos($signInWindow, $onTop, 0, 0, 0, 0, $keepPlaceAndSize) | Out-Null

  # The browser's first start on a machine can take a while.
  Wait-For "The sign-in window does not show the stand-in's login page." { (Get-PageShare) -ge 50 } 90 | Out-Null
  Take-Screenshot 'sign-in-page'

  Set-StandInState 'refusing'
  $message = Wait-ForElement $signInTitle 'ErrorMessageText' "the sign-in card's message"
  $retry = Wait-ForElement $signInTitle 'RetryButton' "the sign-in card's Try again button"
  Wait-ForElement $signInTitle 'ManualButton' "the sign-in card's Sign in manually button" | Out-Null
  Write-Host "card message: $($message.Current.Name)"
  Write-Host "Try again has the keyboard: $($retry.Current.HasKeyboardFocus)"
  if ($message.Current.Name -notlike 'Sign-in failed*') {
    throw "The sign-in card shows a different message: $($message.Current.Name)"
  }
  Start-Sleep -Seconds 2
  Take-Screenshot 'sign-in-card'
  $share = Get-PageShare
  if ($share -gt 1) {
    throw "The browser is painted over the sign-in card: its page still covers $share% of the window, so the user cannot see why the sign-in failed."
  }

  Set-StandInState 'accepting'
  Press $retry
  Wait-For 'The sign-in window is still open after Try again.' { $null -eq (Get-AppWindow $signInTitle) } | Out-Null

  Start-Process -FilePath $Exe
  $isText = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Text)
  Wait-For "The panel does not show the 37% of the week that the stand-in's answer leaves." {
    $panel = Get-AppWindow $panelTitle
    if ($panel) {
      $texts = @([AutomationElement]::FromHandle($panel).FindAll([TreeScope]::Descendants, $isText) | ForEach-Object { $_.Current.Name })
      Write-Host "the panel shows: $($texts -join ' | ')"
      $texts -contains '37%'
    }
  } | Out-Null
  Start-Sleep -Seconds 2
  Take-Screenshot 'signed-in-panel'

  # What the real claude.ai would have been asked. Cloudflare can refuse a session that comes from
  # another browser than the one it was given to.
  $requests = Invoke-RestMethod 'https://claude.ai/stand-in/requests' -TimeoutSec 10
  $requests | ForEach-Object { Write-Host "$($_.status) $($_.path), session cookie: $($_.hasSession), $($_.userAgent)" }
  $browser = $requests.Where({ $_.path -eq '/login' })[0].userAgent
  foreach ($request in $requests.Where({ $_.path -like '/api/*' })) {
    if (-not $request.hasSession) {
      throw "The app asked for $($request.path) without the session cookie."
    }
    if ($request.userAgent -cne $browser) {
      throw "The app asked for $($request.path) as another browser than the one in its sign-in window: $($request.userAgent)"
    }
  }
} catch {
  Write-Host "::error::$($_.Exception.Message)"
  Take-Screenshot 'sign-in-check-failed'
  if (Test-Path $serverLog) { Get-Content $serverLog -Tail 40 | Write-Host }
  $failed = $true
} finally {
  # The browser goes with the app, and before the hosts file is put back: its page keeps asking
  # claude.ai for a session. Both also hold files open in the folder that is removed below.
  $running = @(Get-Process -Name ClaudeBatteryWin, msedgewebview2 -ErrorAction SilentlyContinue)
  $running | Stop-Process -Force -ErrorAction SilentlyContinue
  $running | Wait-Process -Timeout 30 -ErrorAction SilentlyContinue
  $app = $null

  if ($null -ne $server) { Stop-Process -Id $server.Id -Force -ErrorAction SilentlyContinue }
  if ($null -ne $hostsBefore) { [IO.File]::WriteAllBytes($hosts, $hostsBefore) }
  if ($trusted.IsOpen) { $trusted.Remove($authority) }
  $trusted.Dispose()
  if (Test-Path $certificateFile) { Remove-Item $certificateFile -Force }

  if (Test-Path "$appData.aside") {
    Copy-Item (Join-Path $appData 'Logs/*') $pictures -ErrorAction SilentlyContinue
    $crash = Join-Path $appData 'crash.log'
    if (Test-Path $crash) {
      Write-Host "::error::crash.log was written:"
      Get-Content $crash | Write-Host
      Copy-Item $crash "$pictures/crash-sign-in.log"
      $failed = $true
    }
  }
  foreach ($folder in $appData, $appSettings) {
    if (Test-Path "$folder.aside") {
      Wait-For "Could not put $folder back as it was." {
        if (Test-Path $folder) { Remove-Item $folder -Recurse -Force }
        Move-Item "$folder.aside" $folder
        $true
      } | Out-Null
    }
  }
}
if ($failed) { exit 1 }
