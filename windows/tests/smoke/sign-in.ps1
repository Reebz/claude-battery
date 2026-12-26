# Signs in for real, in the app's own window with its own browser, against a stand-in for claude.ai that
# runs on this machine (stand_in.py). Then it plays every state the panel can be in after a sign-in, takes
# a picture of each and checks its texts. For Windows CI only: it changes the hosts file and the trusted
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
  '[DllImport("user32.dll")] public static extern bool PostMessage(IntPtr window, uint message, IntPtr command, IntPtr position);'
)

$Exe = Resolve-Path $Exe
$pictures = 'artifacts/smoke'
New-Item -ItemType Directory -Force -Path $pictures | Out-Null
$serverLog = Join-Path $pictures 'stand-in.log'
$certificateFile = Join-Path ([IO.Path]::GetTempPath()) 'stand-in.pem'
$hosts = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$appData = Join-Path $env:LOCALAPPDATA 'ClaudeBatteryWin'
$appSettings = Join-Path $env:APPDATA 'ClaudeBatteryWin'

# Everything this script looks for by name. Change it together with the app.
#
# The titles of the app's two windows.
$panelTitle = 'Claude Battery'
$signInTitle = 'Sign in to Claude'
# By x:Name in the XAML: the panel's button while nobody is signed in, and the sign-in window's card.
$signInButton = 'SignInButton'
$cardMessage = 'ErrorMessageText'
$cardRetry = 'RetryButton'
$cardManual = 'ManualButton'
# The panel's other buttons, by the name a screen reader says. Upper and lower case count as the same.
$retryNow = 'Retry fetching usage now'
$signInAgain = 'Sign in again'
$addSecondAccount = 'Add another account' # while one account is stored
$addAccount = 'Add Account' # under the list of two or more
$settings = 'Settings'
# The panel's account rows, which are buttons too. An address that has two rows gets the organization's
# name as well. The people and the organizations are the stand-in's.
$ada = 'ada@example.com'
$grace = 'grace@example.com'
$adaInFirst = 'ada@example.com (Stand-in Organization)'
$adaInSecond = 'ada@example.com (Stand-in Team)'
# Where Windows keeps what starts with it, and the name of the app's entry there.
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$runValue = 'ClaudeBatteryWin'
# Windows' own button that shows the hidden tray icons.
$hiddenIcons = 'Show Hidden Icons'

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

# Starting the exe again opens the running copy's panel, as a click on the tray icon does, and then ends.
function Open-Panel {
  Start-Process -FilePath $Exe
}

# Presses one of the panel's buttons. One that cannot be pressed yet, as Retry Now while a request is
# running, is tried again.
function Press-InPanel([string]$name) {
  $condition = [AndCondition]::new(
    [PropertyCondition]::new([AutomationElement]::NameProperty, $name, [PropertyConditionFlags]::IgnoreCase),
    [PropertyCondition]::new([AutomationElement]::IsInvokePatternAvailableProperty, $true))
  Wait-For "The panel has no button '$name' that can be pressed." {
    $panel = Get-AppWindow $panelTitle
    if ($panel) {
      Press ([AutomationElement]::FromHandle($panel).FindFirst([TreeScope]::Descendants, $condition))
      $true
    }
  } | Out-Null
}

# Waits until the panel shows all of the first names and none of the others, then takes a picture of it. A
# name is a text on the panel or what a screen reader says for a button, and can have wildcards.
function Confirm-Panel([string]$picture, [string[]]$shows, [string[]]$hides) {
  $script:lastPanel = ''
  $script:wrong = 'it is not on the screen'
  try {
    Wait-For "The panel is not as it should be for $picture" {
      $panel = Get-AppWindow $panelTitle
      if ($panel) {
        $elements = [AutomationElement]::FromHandle($panel).FindAll([TreeScope]::Descendants, [Condition]::TrueCondition)
        $names = @($elements | ForEach-Object { $_.Current.Name } | Where-Object { $_ } | Select-Object -Unique)
        $now = "the panel shows: $($names -join ' | ')"
        if ($now -cne $script:lastPanel) { Write-Host $now }
        $script:lastPanel = $now
        $script:wrong = @(
          $shows.Where({ -not ($names -like $_) }) | ForEach-Object { "'$_' is missing" }
          $hides.Where({ $names -like $_ }) | ForEach-Object { "'$_' must not be there" }
          # A row of a list without a name of its own is read out as its data, "AccountRow { Id = ...".
          $names.Where({ $_ -like '* { * = *' }) | ForEach-Object { "a screen reader says '$_'" }) -join ', '
        -not $script:wrong
      }
    } | Out-Null
  } catch {
    throw "$($_.Exception.Message): $script:wrong"
  }
  Start-Sleep -Seconds 1
  Take-Screenshot $picture
}

# Checks what the tray icon says when the mouse rests on it. A screen reader gets that text as the icon's
# name, on Windows Server 2025 with the name of the app in front of it. Windows keeps a new icon behind the
# chevron, so that is opened first, and closed with Escape.
function Confirm-TrayTooltip([string]$picture, [string]$tooltip) {
  $desktop = [AutomationElement]::RootElement
  $isChevron = [PropertyCondition]::new([AutomationElement]::NameProperty, $hiddenIcons)
  $isButton = [PropertyCondition]::new([AutomationElement]::ControlTypeProperty, [ControlType]::Button)
  # Tried again, because a taskbar that has just started still replaces its buttons.
  Wait-For "The taskbar has no button '$hiddenIcons' that can be pressed." {
    Press ($desktop.FindFirst([TreeScope]::Descendants, $isChevron))
    $true
  } | Out-Null
  $script:buttons = $script:tooltips = @()
  try {
    Wait-For "The tray icon does not say '$tooltip'." {
      $script:buttons = @($desktop.FindAll([TreeScope]::Descendants, $isButton) | ForEach-Object { $_.Current.Name })
      $script:tooltips = @($script:buttons -like "$panelTitle*")
      $script:tooltips -like "*$tooltip*"
    } 10 | Out-Null
    Write-Host "the tray icon says: $script:tooltips"
  } catch {
    if ($script:tooltips) { throw "$($_.Exception.Message) It says '$script:tooltips'." }
    throw "The app has no tray icon, or none that a screen reader finds. The buttons it finds: $($script:buttons -join ' | ')"
  }
  Start-Sleep -Seconds 1
  Take-Screenshot $picture
  [System.Windows.Forms.SendKeys]::SendWait('{ESC}')
}

# Waits for the sign-in window and puts it on top, so that the screen shows all of it. Windows may not let
# an app that was started from a script come to the front.
function Show-SignInWindow {
  $window = Wait-For 'The sign-in window does not open.' { Get-AppWindow $signInTitle }
  $onTop = [IntPtr]::new(-1)
  $keepPlaceAndSize = 3
  [Smoke.User32]::SetWindowPos($window, $onTop, 0, 0, 0, 0, $keepPlaceAndSize) | Out-Null
  $window
}

# Lets this person in on the page of the sign-in window that is opening, and waits until the app is done.
function Complete-SignIn([string]$person) {
  Wait-For 'The sign-in window does not open.' { Get-AppWindow $signInTitle } | Out-Null
  Set-StandIn "sign-in/$person"
  Wait-For "The sign-in window is still open after $person signed in." { $null -eq (Get-AppWindow $signInTitle) } 90 | Out-Null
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

# Returns every request for claude.ai so far, and writes each one to the log.
function Get-Requests {
  $requests = Invoke-RestMethod 'https://claude.ai/stand-in/requests' -TimeoutSec 10
  $requests | ForEach-Object { Write-Host "$($_.status) $($_.path), session: $($_.session), $($_.userAgent)" }
  $requests
}

# Tells the stand-in how to answer from now on, or whom to let in. stand_in.py lists both.
function Set-StandIn([string]$what) {
  Invoke-RestMethod "https://claude.ai/stand-in/$what" -Method Post -TimeoutSec 10 | Out-Null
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
  Open-Panel
  Press (Wait-ForElement $panelTitle $signInButton "the panel's Sign In button")
  $signInWindow = Show-SignInWindow

  # The browser's first start on a machine can take a while.
  Wait-For "The sign-in window does not show the stand-in's login page." { (Get-PageShare) -ge 50 } 90 | Out-Null
  Take-Screenshot 'sign-in-page'

  Set-StandIn 'answers/refused'
  Set-StandIn 'sign-in/ada'
  $message = Wait-ForElement $signInTitle $cardMessage "the sign-in card's message"
  $retry = Wait-ForElement $signInTitle $cardRetry "the sign-in card's Try again button"
  Wait-ForElement $signInTitle $cardManual "the sign-in card's Sign in manually button" | Out-Null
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

  # The refused session stays refused, as on claude.ai. The browser must not send it again: claude.ai may then
  # not ask the user to sign in at all.
  Set-StandIn 'answers/numbers'
  Press $retry
  Complete-SignIn 'ada'
  $again = (Get-Requests).Where({ $_.path -eq '/login' })[-1]
  if ($again.session) { throw "Try again opened the login page with the refused session, $($again.session)." }
  Open-Panel
  Confirm-Panel 'signed-in-panel' ('82%', '37%', $addSecondAccount, $settings) ($addAccount)

  # From here on, every state needs a new answer, and the app asks by itself only every 2 minutes, or less
  # often while that fails. It asks at once when the user
  #   - opens another account by a click on its row. That starts without numbers.
  #   - presses Retry Now, or clicks the row of the open account while that is refused. Both keep the last
  #     numbers. Opening the panel does the same, 15 seconds after the last request at the earliest.
  #   - tries to sign in. The app asks nothing meanwhile, because a late answer could bring the old account's
  #     cookies back over the new ones, and asks about the open account as soon as the attempt ends, also when
  #     it was refused. Nothing else in the app makes it ask again about an open account that works, so this is
  #     the way to a refusal over numbers.

  # Two people in one organization (issue #64). The stand-in answers by the session a request carries, so
  # an entry that got the other person's session shows the other person's numbers.
  Press-InPanel $addSecondAccount
  Complete-SignIn 'grace'
  Open-Panel
  $always = $ada, $grace, $addAccount, $settings # in every state, whatever happens to the numbers
  Confirm-Panel 'second-person-panel' ($always + '55%', '71%') ('82%', '37%', $addSecondAccount)
  Press-InPanel $ada
  Confirm-Panel 'first-person-panel' ($always + '82%', '37%') ('55%', '71%')

  Set-StandIn 'answers/region'
  Press-InPanel $addAccount
  $signInWindow = Show-SignInWindow
  Set-StandIn 'sign-in/ada'
  $message = Wait-ForElement $signInTitle $cardMessage "the sign-in card's message"
  if ($message.Current.Name -ne "Claude isn't available in your region. Check your VPN, then try again.") {
    throw "The sign-in card shows a different message: $($message.Current.Name)"
  }
  Start-Sleep -Seconds 1
  Take-Screenshot 'region-sign-in-card'
  $systemCommand = 0x0112
  $close = [IntPtr]::new(0xF060) # what the window's own close button sends
  [Smoke.User32]::PostMessage($signInWindow, $systemCommand, $close, [IntPtr]::Zero) | Out-Null
  Wait-For 'The sign-in window does not close.' { $null -eq (Get-AppWindow $signInTitle) } | Out-Null
  Open-Panel
  Confirm-Panel 'region-panel' ($always + '82%', '37%', $retryNow,
    "Claude isn't available in your region", 'Check your VPN. Retrying automatically.') ($signInAgain)

  Set-StandIn 'answers/cloudflare'
  Press-InPanel $retryNow
  Confirm-Panel 'cloudflare-panel' ($always + '82%', '37%', $retryNow, $signInAgain,
    'Claude is blocking this connection', 'This can happen on a VPN or shared network.') ("*isn't available*")

  # The person may have left the organization, so the numbers go.
  Set-StandIn 'answers/not-visible'
  Press-InPanel $retryNow
  Confirm-Panel 'organization-not-visible-panel' ($always + $signInAgain,
    'This sign-in can no longer see this organization',
    'Sign in again if you still belong to it, or remove this account in Settings.') ('*%', $retryNow)

  Set-StandIn 'answers/refused'
  Press-InPanel $ada
  Confirm-Panel 'session-expired-panel' ($always + $signInAgain,
    'Session expired', 'Please sign in again to continue.') ('*%', $retryNow)

  # The first organization is an API organization by now, so this sign-in leads to ada's other one. It also
  # tells the app what the first one can do, and from then on the app knows why its usage is refused.
  Set-StandIn 'answers/api-only'
  Press-InPanel $signInAgain
  Complete-SignIn 'ada'
  Open-Panel
  $always = $adaInFirst, $grace, $adaInSecond, $addAccount, $settings
  Confirm-Panel 'signed-in-again-panel' ($always + '64%', '90%') ('Session expired', $signInAgain)
  Press-InPanel $adaInFirst
  Confirm-Panel 'api-organization-panel' ($always + $signInAgain, 'This organization has no plan usage',
    'It is an API organization. Sign in with your Pro or Max account, or remove this one in Settings.') ('*%', $retryNow)

  Set-StandIn 'answers/none-yet'
  Press-InPanel $grace
  Confirm-Panel 'loading-panel' ($always + 'Fetching usage...') ('*%', $retryNow, $signInAgain)

  # The request that is still waiting gets this answer.
  Set-StandIn 'answers/failing'
  Confirm-Panel 'unreachable-panel' ($always + $retryNow,
    'Unable to reach Claude', 'Claude did not answer as expected. Retrying automatically.') ('*%', $signInAgain)

  Set-StandIn 'answers/weekly-only'
  Press-InPanel $retryNow
  Confirm-Panel 'weekly-only-panel' ($always + 'Weekly', '71%') ('*Session*', $retryNow)
  Confirm-TrayTooltip 'weekly-only-tray' 'Claude Battery - Weekly 71%'

  Set-StandIn 'answers/no-limits'
  Open-Panel
  Press-InPanel $adaInSecond
  Confirm-Panel 'no-limits-panel' ($always + 'Claude is not reporting usage limits for this account.',
    'Credits', '$42.17') ('*%', 'Weekly', 'Session')

  # The app is ended from outside, as when the PC is switched off, and starts again. The accounts, their
  # sessions and the open account have to be there without a new sign-in.
  #
  # It also finds two things that an earlier beta could leave behind, and has to correct both by itself: an
  # entry with the address of somebody else (issue #64), and a "Launch at login" for a copy that is gone.
  $ended, $app = $app, $null # so that Wait-For does not take this for a crash
  $ended | Stop-Process -Force
  $ended.WaitForExit()
  $accountList = Join-Path $appSettings 'accounts.json'
  $stored = Get-Content $accountList -Raw
  if (-not $stored.Contains("`"$grace`"")) { throw "The stored accounts do not name $grace." }
  $stored.Replace("`"$grace`"", '"somebody@example.com"') | Set-Content $accountList -NoNewline
  if (-not (Test-Path $runKey)) { New-Item $runKey | Out-Null }
  Set-ItemProperty $runKey $runValue '"C:\an older version\ClaudeBatteryWin.exe"'

  Set-StandIn 'answers/numbers'
  $app = Start-Process -FilePath $Exe -PassThru
  Start-Sleep -Seconds 12
  Open-Panel
  Confirm-Panel 'after-restart-panel' ($always + '64%', '90%') ('somebody*', 'Session expired', $signInAgain)
  $startsWithWindows = (Get-ItemProperty $runKey).$runValue
  if ($startsWithWindows -ne "`"$Exe`"") { throw "Windows would start this at the next login: $startsWithWindows" }

  # Opening the panel asks again after a failure. By itself the app would only do so minutes later.
  Set-StandIn 'answers/failing'
  Press-InPanel $grace
  Confirm-Panel 'unreachable-again-panel' ($always + $retryNow, 'Unable to reach Claude') ('*%')
  Set-StandIn 'answers/numbers'
  Start-Sleep -Seconds 15
  Open-Panel
  Confirm-Panel 'reachable-again-panel' ($always + '55%', '71%') ($retryNow, 'Unable to reach Claude')

  # A taskbar that starts again has lost every icon. Without its icon there is no way into the app.
  $explorer = Get-Process -Name explorer
  $explorer | Stop-Process -Force
  $explorer | Wait-Process -Timeout 30
  $isChevron = [PropertyCondition]::new([AutomationElement]::NameProperty, $hiddenIcons)
  Wait-For 'The taskbar does not come back with its hidden icons.' {
    $null -ne [AutomationElement]::RootElement.FindFirst([TreeScope]::Descendants, $isChevron)
  } 60 | Out-Null
  Confirm-TrayTooltip 'tray-after-taskbar-restart' 'Claude Battery - Session 55% - Weekly 71%'

  # What the real claude.ai would have been asked. Cloudflare can refuse a session that comes from
  # another browser than the one it was given to.
  $requests = Get-Requests
  $browser = $requests.Where({ $_.path -eq '/login' })[0].userAgent
  foreach ($request in $requests.Where({ $_.path -like '/api/*' })) {
    if (-not $request.session) {
      throw "The app asked for $($request.path) without the session cookie."
    }
    if ($request.userAgent -cne $browser) {
      throw "The app asked for $($request.path) as another browser than the one in its sign-in window: $($request.userAgent)"
    }
  }
} catch {
  Write-Host "::error::$($_.Exception.Message)"
  Take-Screenshot 'sign-in-check-failed'
  if ($null -ne $server) { try { Get-Requests | Out-Null } catch { Write-Host "no requests: $($_.Exception.Message)" } }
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
  Remove-ItemProperty $runKey $runValue -ErrorAction SilentlyContinue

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
