# The dashboard with the bridge down: photograph the launcher card.
#
# The python probe drives the window through the bridge's own desktop tools, which is exactly what is not
# available in this state - the host is stopped, so the thing that would take the picture is gone. This drives
# the window with UI Automation directly and captures it with the screen, so the card can be looked at by eye
# instead of argued about from the source.
#
# Usage: pwsh tests/dashboard_offline.ps1 -OutDir <dir>
param(
  [Parameter(Mandatory = $true)][string]$OutDir,
  [string]$Title = "Instinct Direct Bridge X",
  # first-run: the journal is empty, so the START HERE card is on the Status tab.
  # offline:   the host has been stopped, so the launcher card is on the Status tab.
  [ValidateSet("first-run", "offline", "light")][string]$Expect = "offline"
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms

$failures = 0
function Check($ok, $key, $data) {
  if ($ok) { Write-Host ("PASS " + $key + $(if ($data) { " :: " + $data } else { "" })) }
  else { Write-Host ("FAIL " + $key + $(if ($data) { " :: " + $data } else { "" })); $script:failures++ }
}

$automation = [System.Windows.Automation.AutomationElement]
$scope = [System.Windows.Automation.TreeScope]

function Find-ByPrefix($root, $prefix, $timeoutSeconds = 20) {
  # A TextBlock's UIA name is its whole text, and the first-run steps are sentences. Matching the start of the
  # sentence is what a person reading the card would recognise.
  $deadline = (Get-Date).AddSeconds($timeoutSeconds)
  do {
    $all = $root.FindAll($scope::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
    foreach ($element in $all) {
      $name = $element.Current.Name
      if ($name -and $name.StartsWith($prefix)) { return $element }
    }
    Start-Sleep -Milliseconds 400
  } while ((Get-Date) -lt $deadline)
  return $null
}

function Find-ByName($root, $name, $timeoutSeconds = 20) {
  $condition = New-Object System.Windows.Automation.PropertyCondition($automation::NameProperty, $name)
  $deadline = (Get-Date).AddSeconds($timeoutSeconds)
  do {
    $found = $root.FindFirst($scope::Descendants, $condition)
    if ($found) { return $found }
    Start-Sleep -Milliseconds 400
  } while ((Get-Date) -lt $deadline)
  return $null
}

# The window: by process first, so a stale window with the same title from an earlier run cannot be photographed.
$process = Get-Process -Name "InstinctBridgeXDashboard" -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $process) { Check $false "the dashboard is running" "no InstinctBridgeXDashboard process"; exit 1 }
$window = $automation::FromHandle($process.MainWindowHandle)
Check ($null -ne $window) "the dashboard window was found" ("handle " + $process.MainWindowHandle)

# Bring it forward: a capture of whatever is on top of it proves nothing about the card.
try { $window.SetFocus() } catch { }
Start-Sleep -Milliseconds 600

# The card lives on the Status tab, and the probe above walks tabs - it finished on Internet Access. Selecting
# the tab is part of looking at the card: a window that is offline and showing another tab is not showing what a
# person would see when he opens it.
$statusTab = $null
$tabCondition = New-Object System.Windows.Automation.PropertyCondition($automation::NameProperty, "Status")
$tabType = New-Object System.Windows.Automation.PropertyCondition($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::TabItem)
$tabBoth = New-Object System.Windows.Automation.AndCondition($tabCondition, $tabType)
$statusTab = $window.FindFirst($scope::Descendants, $tabBoth)
if ($statusTab) {
  try {
    $select = $statusTab.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
    $select.Select()
    Check $true "the Status tab was selected"
  } catch {
    Check $false "the Status tab was selected" $_.Exception.Message
  }
} else {
  Check $false "the Status tab was selected" "the tab was not found"
}
Start-Sleep -Milliseconds 800

# Refresh, because the card appears on the status call that fails and the window may still be showing the last
# good answer. This is the same button the owner would press. Not for the first-run capture: pressing Refresh
# there would prove the card survives a redraw, but the state it is testing is the one the window opened in.
if ($Expect -eq "offline") {
$refresh = Find-ByName $window "Refresh" 10
if ($refresh) {
  try {
    $invoke = $refresh.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
    $invoke.Invoke()
    Check $true "Refresh was pressed with the host stopped"
  } catch {
    Check $false "Refresh was pressed with the host stopped" $_.Exception.Message
  }
} else {
  Check $false "Refresh was pressed with the host stopped" "the button was not found"
}
}

if ($Expect -eq "light") {
  # The light palette, on a real screen. Its colours were chosen by contrast rather than by looking at them, and a
  # palette nobody has seen is a palette with a surprise in it.
  $switch = Find-ByName $window "Light" 15
  Check ($null -ne $switch) "the theme switch is in the header, offering Light"
  if ($switch) {
    try {
      $invoke = $switch.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
      $invoke.Invoke()
      Check $true "the switch was pressed"
    } catch {
      Check $false "the switch was pressed" $_.Exception.Message
    }
    Start-Sleep -Seconds 2
    $dark = Find-ByName $window "Dark" 10
    Check ($null -ne $dark) "the button now offers Dark, which is what pressing it again gives you"
    # The Status tab, where the cards and the tokens are most visible.
    $statusTabLight = $window.FindFirst($scope::Descendants, (New-Object System.Windows.Automation.AndCondition(
      (New-Object System.Windows.Automation.PropertyCondition($automation::NameProperty, "Status")),
      (New-Object System.Windows.Automation.PropertyCondition($automation::ControlTypeProperty, [System.Windows.Automation.ControlType]::TabItem)))))
    if ($statusTabLight) { try { $statusTabLight.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select() } catch { } }
    Start-Sleep -Milliseconds 900
  }
} elseif ($Expect -eq "first-run") {
  # A fresh install says where to start and nothing else. The journal is empty in this state, which is the whole
  # signal: the first tool call ends it.
  $start = Find-ByName $window "START HERE" 25
  Check ($null -ne $start) "the first-run card appears on an install that has recorded nothing"
  $pair = Find-ByPrefix $window "1. Give an agent access" 10
  Check ($null -ne $pair) "the first step is pairing an agent"
  $phone = Find-ByPrefix $window "2. Open the phone page once" 10
  Check ($null -ne $phone) "the second step is the phone page"
  $tunnel = Find-ByPrefix $window "3. Internet access only if you need it" 10
  Check ($null -ne $tunnel) "the third step is internet access, and says it is optional"
  $notYet = Find-ByName $window "THE BRIDGE IS NOT RUNNING" 3
  Check ($null -eq $notYet) "the launcher card is not showing, because the bridge is running"
} else {
# The card itself. Its heading is the text a person reads, so that is what is looked for - not a control name.
$heading = Find-ByName $window "THE BRIDGE IS NOT RUNNING" 25
Check ($null -ne $heading) "the launcher card appears when the bridge is not answering"

$button = Find-ByName $window "Start the bridge" 10
Check ($null -ne $button) "the card offers the button that starts the bridge"
if ($button) {
  # The button is disabled when this build does not carry a host beside the window, which is what a developer
  # layout looks like - the dashboard runs out of its own bin directory and the host out of the server's. The
  # installed layout puts both in one folder, which the installer job's own listing shows. So the check is that
  # the button tells the truth about this layout, not that it is enabled.
  $enabled = $button.Current.IsEnabled
  $dashboardDir = Split-Path -Parent $process.Path
  $hostBeside = Test-Path (Join-Path $dashboardDir "InstinctBridgeX.exe")
  Check ($enabled -eq $hostBeside) "the button's state matches whether a host sits beside the window" ("enabled=" + $enabled + " hostBeside=" + $hostBeside)
}

$looked = $null
if ($window) {
  $all = $window.FindAll($scope::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
  foreach ($element in $all) {
    $name = $element.Current.Name
    if ($name -and $name.StartsWith("Looked for InstinctBridgeX.exe in")) { $looked = $name; break }
  }
}
Check ($null -ne $looked) "the card says where it looked for the host" $looked
}

# The picture: the window's own rectangle, not the whole screen, so it is comparable with the other captures.
if ($window) {
  # A window wider than the screen cannot be photographed whole: its rectangle starts at a negative x and the
  # capture loses the left edge. Moving or resizing it here would hand the probe a window geometry it did not set
  # up, which is how the confirmation click ended up missing in run 5286...; so the picture is clamped instead and
  # the card's heading is checked through UI Automation, which does not care where the window is.
  $rect = $window.Current.BoundingRectangle
  $bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
  $left = [Math]::Max([int]$rect.X, 0)
  $top = [Math]::Max([int]$rect.Y, 0)
  $width = [Math]::Min([int]$rect.Width - ($left - [int]$rect.X), $bounds.Width - $left)
  $height = [Math]::Min([int]$rect.Height - ($top - [int]$rect.Y), $bounds.Height - $top)
  $bitmap = New-Object System.Drawing.Bitmap($width, $height)
  $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
  $graphics.CopyFromScreen($left, $top, 0, 0, $bitmap.Size)
  $graphics.Dispose()
  $path = Join-Path $OutDir ("dashboard-" + $Expect + ".png")
  $bitmap.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
  $bitmap.Dispose()
  Check (Test-Path $path) "the window was photographed" $path
}

if ($Expect -eq "light") {
  # Back to dark: the captures that follow this one are the committed pictures, and a window left in the light
  # palette would change every one of them for a reason nobody asked for.
  $back = Find-ByName $window "Dark" 10
  if ($back) { try { $back.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() } catch { } }
  Start-Sleep -Seconds 1
}

if ($failures -gt 0) { Write-Host ("dashboard offline probe: " + $failures + " check(s) failed"); exit 1 }
Write-Host "dashboard offline probe: every check passed"
exit 0
