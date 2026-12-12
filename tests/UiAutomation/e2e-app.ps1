# SPDX-License-Identifier: AGPL-3.0-only
# Copyright (c) 2026 iam-groot1
#
# Clicks through the real app on a throw-away GitHub runner: installs and removes real apps, so it
# refuses to run anywhere else. Keep this file ASCII. Used by .github/workflows/e2e-arm64.yml.
param(
    [Parameter(Mandatory)][string]$Exe,
    [Parameter(Mandatory)][string]$Cli,
    [Parameter(Mandatory)][string]$Out,
    [string]$OldExe
)
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This installs and removes apps. It only runs on a GitHub runner.' }
$ErrorActionPreference = 'Continue'
New-Item -ItemType Directory -Force $Out | Out-Null
$failed = [System.Collections.Generic.List[string]]::new()
function Note($text) { Write-Host "$(Get-Date -Format HH:mm:ss) $text" }
function Check($ok, $text) { if ($ok) { Note "  ok: $text" } else { Note "  FAILED: $text"; $failed.Add($text) } }

Add-Type -AssemblyName System.Windows.Forms, System.Drawing, UIAutomationClient, UIAutomationTypes
Add-Type -Namespace Native -Name U -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr h, int x, int y, int w, int g, bool r);
[DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
[DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
[DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, System.Text.StringBuilder s, int n);
[DllImport("advapi32.dll", CharSet=CharSet.Unicode)] public static extern int RegSetValueEx(IntPtr k, string n, int r, int t, byte[] d, int c);
'@
$uia = [System.Windows.Automation.AutomationElement]
$types = [System.Windows.Automation.ControlType]
$below = [System.Windows.Automation.TreeScope]::Descendants
function All($root, $type) { @($root.FindAll($below, [System.Windows.Automation.PropertyCondition]::new($uia::ControlTypeProperty, $type))) }
function Texts($root) { (All $root $types::Text | ForEach-Object { $_.Current.Name }) -join ' | ' }
function Button($root, $like) { All $root $types::Button | Where-Object { $_.Current.Name -like $like } | Select-Object -First 1 }
function Press($root, $like) {
    $button = Button $root $like
    if (-not $button -or -not $button.Current.IsEnabled) { Note "  no usable button '$like'"; return $false }
    $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); return $true
}
function Dialog { All $win $types::Window | Select-Object -Last 1 }
function Wait-For([scriptblock]$what, $seconds = 20) {
    $end = (Get-Date).AddSeconds($seconds)
    while ((Get-Date) -lt $end) { $value = & $what; if ($value) { return $value }; Start-Sleep -Milliseconds 400 }
}
function Front { $s = [System.Text.StringBuilder]::new(200); $null = [Native.U]::GetWindowText([Native.U]::GetForegroundWindow(), $s, 200); "$s" }
function Shot($name) {
    try {
        $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
        $bmp = [System.Drawing.Bitmap]::new($b.Width, $b.Height); $g = [System.Drawing.Graphics]::FromImage($bmp)
        $g.CopyFromScreen($b.Location, [System.Drawing.Point]::Empty, $b.Size); $bmp.Save((Join-Path $Out "$name.png")); $g.Dispose(); $bmp.Dispose()
    } catch { Note "  no screenshot: $($_.Exception.Message)" }
}
function Keys($keys) { $null = [Native.U]::SetForegroundWindow($p.MainWindowHandle); Start-Sleep -Milliseconds 400; [System.Windows.Forms.SendKeys]::SendWait($keys) }

$data = Join-Path $env:RUNNER_TEMP 'e2e-data'
$env:CTRLZ_DATA_DIR = $data
function Set-Settings($theme, $language) {
    New-Item -ItemType Directory -Force $data | Out-Null
    Set-Content (Join-Path $data 'settings.json') (@{ theme = $theme; language = $language; hasCompletedOnboarding = $true; autoRefreshCatalog = $false; autoCheckForUpdates = $false } | ConvertTo-Json)
}
function Start-App($path = $Exe) {
    $script:p = Start-Process $path -PassThru
    $handle = Wait-For { $p.Refresh(); if ($p.HasExited) { 'gone' } elseif ($p.MainWindowHandle -ne 0) { $p.MainWindowHandle } } 90
    if (-not $handle -or $handle -eq 'gone') { Check $false "the app opens its window ($path)"; throw 'no window' }
    $script:win = $uia::FromHandle($p.MainWindowHandle); Start-Sleep 4
}
function Stop-App { if (-not $p.HasExited) { $null = $p.CloseMainWindow(); if (-not $p.WaitForExit(10000)) { $p.Kill(); $p.WaitForExit() } } }
function Alive($where) { $p.Refresh(); Check ((-not $p.HasExited) -and $p.Responding) "alive after $where" }
$pages = [ordered]@{ scan = '^1'; apps = '^2'; install = '^3'; add = '^4'; catalog = '^5'; browsers = '^6'; ready = '^7'; updates = '^8'; tweaks = '^9'; settings = '^,' }
function Visit($label, $shots) {
    foreach ($page in $pages.Keys) {
        Keys $pages[$page]; Start-Sleep 3
        $dialog = Dialog; if ($dialog) { Check $false "$label $page shows no message: $(Texts $dialog)"; Shot "$label-$page-message"; [System.Windows.Forms.SendKeys]::SendWait('{ESC}') }
        $missing = Texts $win | Select-String '\[[A-Za-z]+_[A-Za-z0-9_]+\]'
        Check (-not $missing) "$label $page has no missing text"
        if ($shots) { Shot "$label-$page" }
        Alive "$label $page"
    }
}
function Listed($like) {
    [bool](Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue | Where-Object DisplayName -like $like)
}
$uninstallKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall'

try {
    Note "== Broken registry names (issue #92)"
    $key = New-Item "$uninstallKey\CtrlzBroken" -Force
    $text = [System.Text.Encoding]::Unicode.GetBytes('Marvel Rivals') + [byte[]](0, 0, 0, 0) + [byte[]](0xB5, 0xDB, 0xEF, 0x9C, 0x41, 0xD8)
    foreach ($name in 'DisplayName', 'Publisher', 'DisplayVersion', 'DisplayIcon', 'InstallLocation', 'URLInfoAbout') { $null = [Native.U]::RegSetValueEx($key.Handle.DangerousGetHandle(), $name, 0, 1, $text, $text.Length) }
    $lone = [System.Text.Encoding]::Unicode.GetBytes('Lone ') + [byte[]](0xB5, 0xDB, 0x41, 0x00)
    $second = New-Item "$uninstallKey\CtrlzLone" -Force
    $null = [Native.U]::RegSetValueEx($second.Handle.DangerousGetHandle(), 'DisplayName', 0, 1, $lone, $lone.Length)
    $key.Dispose(); $second.Dispose()

    if ($OldExe) {
        Note "== Data made by the previous version"
        Set-Settings 'dark' 'en'; Start-App $OldExe; $null = Wait-For { (Texts $win) -match 'Find installed' } 20; Stop-App
        Get-ChildItem $data -Recurse -File | ForEach-Object { Note "  kept $($_.Name)" }
        Start-App; Visit 'upgrade' $false; Stop-App
    }

    Note "== Every page, English"
    Set-Settings 'dark' 'en'; Start-App
    $seen = Wait-For { if ((Texts $win) -match 'Marvel Rivals') { 'yes' } } 90
    Check $seen 'the broken name is listed as Marvel Rivals'
    Visit 'en' $true
    $null = [Native.U]::MoveWindow($p.MainWindowHandle, 0, 0, 700, 560, $true); Visit 'en-small' $true; Stop-App

    Note "== The other languages"
    foreach ($pair in @('light', 'de'), @('light', 'ar'), @('dark', 'ru'), @('light', 'es')) { Set-Settings $pair[0] $pair[1]; Start-App; Visit $pair[1] $true; Stop-App }

    Note "== Damaged data files"
    foreach ($content in '{ "broken', '[]', 'null', '') {
        Get-ChildItem $data -Recurse -Filter *.json | ForEach-Object { Set-Content $_.FullName $content }
        Start-App; $dialog = Dialog; if ($dialog) { Note "  message: $(Texts $dialog)" }; Alive "start with '$content'"; Stop-App
    }

    Note "== Install real apps"
    Set-Settings 'dark' 'en'
    $profile = Join-Path $env:RUNNER_TEMP 'e2e-profile.json'
    Set-Content $profile '{"schemaVersion":1,"name":"test","apps":[{"name":"Notepad++","packageId":"Notepad++.Notepad++"},{"name":"CPU-Z","packageId":"CPUID.CPU-Z"},{"name":"KeePassXC","packageId":"KeePassXCTeam.KeePassXC"}]}'
    & $Cli dry-run $profile | Out-File (Join-Path $Out 'dry-run.txt'); Check ($LASTEXITCODE -eq 0) 'dry run'
    Check (-not (Listed 'KeePassXC*')) 'a dry run installs nothing'
    & $Cli install $profile --yes | Out-File (Join-Path $Out 'install.txt'); Check ($LASTEXITCODE -eq 0) "install (exit $LASTEXITCODE)"
    foreach ($app in 'Notepad++*', '*CPU-Z*', 'KeePassXC*') { Check (Listed $app) "$app is installed" }

    Note "== Uninstall three apps in a row"
    Start-App; Keys '^1'
    $search = All $win $types::Edit | Select-Object -First 1
    $null = Wait-For { Button $win 'Uninstall Notepad++*' } 120
    foreach ($app in 'Notepad++', 'CPU-Z', 'KeePassXC') { $search.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($app); Start-Sleep 2; $null = Press $win 'Select all' }
    $search.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue(''); Start-Sleep 2; Shot 'uninstall-ticked'
    Check (Press $win 'Uninstall selected*') 'the button for several apps is there'
    $dialog = Wait-For { Dialog } 30; Note "  asks: $(Texts $dialog)"; Shot 'uninstall-asks'; $null = Press $dialog 'Uninstall'
    $end = (Get-Date).AddMinutes(4); $last = ''
    while ((Get-Date) -lt $end) {
        $texts = Texts $win
        if ($texts -match 'Uninstalled: \d+ of \d+\.[^|]*') { Note "  result: $($Matches[0])"; break }
        $step = if ($texts -match '\d+ of \d+ \S+ Waiting for [^|]*') { $Matches[0] } else { '' }
        $front = Front
        if ($step -and $front -notmatch '^CTRL\+Z') {
            if ("$step$front" -ne $last) { Note "  $step || $front"; $last = "$step$front"; Shot "uninstall-$(($step -split ' ')[0])" }
            [System.Windows.Forms.SendKeys]::SendWait($(if ($front -match 'CPU-Z|Installer') { '%y' } else { '{ENTER}' })); Start-Sleep 1
            if ($front -match 'CPU-Z') { [System.Windows.Forms.SendKeys]::SendWait('{ENTER}') }
        }
        Start-Sleep 2
    }
    Shot 'uninstall-result'
    foreach ($app in 'Notepad++*', '*CPU-Z*', 'KeePassXC*') { Check (-not (Listed $app)) "$app is gone" }
    Alive 'uninstalling'

    Note "== Remove a Store app"
    $store = Get-AppxPackage | Where-Object { -not $_.NonRemovable -and -not $_.IsFramework -and $_.Name -match 'Calculator|SoundRecorder|Sticky|Alarms|Clipchamp|Solitaire|Todos' } | Select-Object -First 1
    if (-not $store) { Note '  this runner has no removable Store app' }
    else {
        $word = ($store.Name -split '\.')[-1] -replace '^Windows|^Microsoft|Collection$', ''
        Note "  $($store.Name), looking for '$word'"
        $names = All $win $types::Button | Where-Object { $_.Current.Name -like 'Uninstall *' } | ForEach-Object { $_.Current.Name }
        Note "  rows: $($names -join ' / ')"
        $button = Wait-For { All $win $types::Button | Where-Object { ($_.Current.Name -replace ' ') -like "Uninstall*$word*" } | Select-Object -First 1 } 10
        if (-not $button) { Note '  it is not in the visible rows' }
        else {
            $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); $dialog = Wait-For { Dialog } 15; Note "  asks: $(Texts $dialog)"; $null = Press $dialog 'Uninstall'
            $null = Wait-For { -not (Get-AppxPackage $store.Name) } 90; Start-Sleep 3; Shot 'store-result'
            Check (-not (Get-AppxPackage $store.Name)) "$($store.Name) is removed"
        }
    }
    Stop-App
}
catch { $failed.Add("stopped: $($_.Exception.Message)"); Note "STOPPED $($_.Exception.Message) $($_.ScriptStackTrace)"; Shot 'stopped' }
finally {
    if ($p -and -not $p.HasExited) { $p.Kill() }
    Remove-Item "$uninstallKey\CtrlzBroken", "$uninstallKey\CtrlzLone" -Recurse -ErrorAction SilentlyContinue
    Copy-Item (Join-Path $data 'logs') (Join-Path $Out 'logs') -Recurse -ErrorAction SilentlyContinue
    $crash = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = '.NET Runtime', 'Application Error' } -ErrorAction SilentlyContinue | Where-Object { $_.Message -match 'CTRL\+Z|ctrlz' }
    foreach ($event in $crash) { Note $event.Message }
    Check (-not $crash) 'Windows logged no crash'
}
Note "$($failed.Count) failed"
$failed | ForEach-Object { Write-Host "::error::$_" }
exit [Math]::Min($failed.Count, 1)
