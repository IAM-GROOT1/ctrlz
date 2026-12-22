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
[DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint p);
[DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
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
function FrontProcess { $id = [uint32]0; $null = [Native.U]::GetWindowThreadProcessId([Native.U]::GetForegroundWindow(), [ref]$id); Get-Process -Id $id -ErrorAction SilentlyContinue }
# Windows' own first-sign-in page, its Start menu and the runner's WSL prompt can cover the app and
# swallow the keys. The runner is thrown away afterwards, so they are closed.
$covers = 'WWAHost|CloudExperienceHost|UserOOBEBroker|SearchHost|StartMenuExperienceHost|^wsl'
function Uncover {
    Note "  in front: $((FrontProcess).ProcessName) '$(Front)'"
    # Who opened it: proof that it was not CTRL+Z.
    Get-CimInstance Win32_Process -Filter "Name='wsl.exe'" | ForEach-Object { $parent = Get-CimInstance Win32_Process -Filter "ProcessId=$($_.ParentProcessId)"; Note "  wsl was opened by: $($parent.Name)"; if ($parent.ProcessId -eq $p.Id) { Check $false 'CTRL+Z does not open a WSL window' } }
    $window = [Native.U]::GetForegroundWindow()
    Get-Process | Where-Object ProcessName -match $covers | Stop-Process -Force -ErrorAction SilentlyContinue
    if ((FrontProcess).Id -ne $p.Id) { $null = [Native.U]::ShowWindow($window, 6) }
    Start-Sleep 1
}
function To-Front {
    foreach ($try in 1..10) {
        $null = [Native.U]::SetForegroundWindow($p.MainWindowHandle); Start-Sleep -Milliseconds 400
        $front = FrontProcess
        if ($front -and $front.Id -eq $p.Id) { return $true }
        Note "  in front of the app: $($front.ProcessName) '$(Front)'"
        # Who opened it: proof that it was not CTRL+Z.
        Get-CimInstance Win32_Process -Filter "Name='wsl.exe'" | ForEach-Object { $parent = Get-CimInstance Win32_Process -Filter "ProcessId=$($_.ParentProcessId)"; Note "  wsl was opened by: $($parent.Name) ($($_.CommandLine))"; if ($parent.ProcessId -eq $p.Id) { Check $false 'CTRL+Z does not open a WSL window' } }
        Get-Process | Where-Object ProcessName -match $covers | Stop-Process -Force -ErrorAction SilentlyContinue
        $null = [Native.U]::ShowWindow($p.MainWindowHandle, 6); $null = [Native.U]::ShowWindow($p.MainWindowHandle, 9); Start-Sleep 1
    }
    return $false
}
function Keys($keys) { if (-not (To-Front)) { Check $false 'the app can be brought to the front' }; [System.Windows.Forms.SendKeys]::SendWait($keys) }
# Presses the go-ahead button of the uninstaller that is open, without needing the keyboard.
function Answer-Uninstaller {
    foreach ($window in $uia::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)) {
        $name = (Get-Process -Id $window.Current.ProcessId -ErrorAction SilentlyContinue).ProcessName
        if ($window.Current.ProcessId -in $p.Id, $PID -or $name -match '^(explorer|WindowsTerminal|conhost|pwsh|powershell|cmd|wsl|msedge|ApplicationFrameHost|SystemSettings|ShellHost|ShellExperienceHost|TextInputHost|Widgets)$|' + $covers) { continue }
        $button = All $window $types::Button | Where-Object { $_.Current.IsEnabled -and ($_.Current.Name -replace '&') -match '^(Yes|Uninstall|Next( >)?|OK|Close|Finish|Remove)$' -and $_.Current.AutomationId -notin 'Close' } | Select-Object -First 1
        if ($button) { try { $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); return "$name '$($window.Current.Name)': $($button.Current.Name)" } catch { } }
    }
}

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
        $now = Texts $win; Check ($now -ne $script:before) "$label $page is another page than the one before"; $script:before = $now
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
    $null = New-Item 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\OOBE' -Force; Set-ItemProperty 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\OOBE' DisablePrivacyExperience 1 -Type DWord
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

    Note "== Search"
    Set-Settings 'dark' 'en'; Start-App; $null = Wait-For { (Texts $win) -match 'Marvel Rivals' } 90
    function Search-For($box, $text) {
        $field = Wait-For { All $win $types::Edit | Where-Object { $_.Current.Name -eq $box } | Select-Object -First 1 } 20
        if (-not $field) { Check $false "the box '$box' is there"; return '' }
        $field.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($text); Start-Sleep 2; return " | $(Texts $win) | "
    }
    $found = Search-For 'Search programs' 'rivals marvel'; Shot 'search-scan'
    Check ($found.Contains(' | Marvel Rivals')) 'Scan finds an app with its words the other way round'
    Check ((Search-For 'Search programs' 'marvle rivals').Contains(' | Marvel Rivals')) 'Scan forgives a small typo'
    Check (-not (Search-For 'Search programs' 'no such program').Contains(' | Marvel Rivals')) 'Scan hides what does not match'
    Check ((Search-For 'Search programs' '').Contains(' | Marvel Rivals')) 'clearing the search shows the apps again'
    Keys '^5'; $null = Wait-For { All $win $types::Edit | Where-Object { $_.Current.Name -eq 'Search the catalog' } } 20; Start-Sleep 3
    $found = Search-For 'Search the catalog' 'notepad ++'
    Check ($found.Contains(' | Notepad++ | ') -and -not $found.Contains(' | Obsidian | ')) 'the Catalog finds Notepad++ typed with a space'
    $found = Search-For 'Search the catalog' 'git'; Shot 'search-catalog'
    $best = $found.IndexOf(' | Git | '); $other = $found.IndexOf(' | GitHub Desktop | ')
    Check ($best -ge 0 -and $other -gt $best) 'the Catalog lists the best match first'
    Alive 'searching'; Stop-App

    Note "== Damaged data files"
    foreach ($content in '{ "broken', '[]', 'null', '') {
        Get-ChildItem $data -Recurse -Filter *.json | ForEach-Object { Set-Content $_.FullName $content }
        Start-App; $dialog = Dialog; if ($dialog) { Note "  message: $(Texts $dialog)" }; Alive "start with '$content'"; Stop-App
    }

    Note "== Ready to wipe: copy to a FAT32 drive and put back"
    Remove-Item $data -Recurse -Force; Set-Settings 'dark' 'en'
    $desktop = [Environment]::GetFolderPath('Desktop'); $videos = [Environment]::GetFolderPath('MyVideos')
    Set-Content "$desktop\e2e note.txt" 'keep me'; Set-Content "$desktop\e2e secret.txt" 'only for me'
    $null = cipher.exe /e "$desktop\e2e secret.txt"
    $encrypted = [bool]((Get-Item "$desktop\e2e secret.txt").Attributes -band [IO.FileAttributes]::Encrypted); Note "  Windows encrypted a file: $encrypted"
    $null = New-Item -ItemType Junction "$desktop\e2e link" -Target $env:RUNNER_TEMP
    $null = fsutil.exe file createnew "$videos\e2e film.bin" 4831838208
    $disk = Join-Path $env:RUNNER_TEMP 'e2e-usb.vhdx'
    "create vdisk file=`"$disk`" maximum=12000 type=expandable", "select vdisk file=`"$disk`"", 'attach vdisk', 'create partition primary', 'format fs=fat32 quick label=E2EUSB', 'assign letter=U' | Set-Content "$env:RUNNER_TEMP\usb.txt"
    Note "  $((diskpart.exe /s "$env:RUNNER_TEMP\usb.txt" | Select-Object -Last 2) -join ' ')"
    $null = New-Item -ItemType Directory -Force 'C:\e2e-letter'; subst.exe V: 'C:\e2e-letter'
    if (-not (Test-Path 'U:\')) { Check $false 'the test drive could not be made' }
    else {
        Start-App; Keys '^7'; $null = Wait-For { Button $win 'Next' } 60; Start-Sleep 3
        Check (Press $win 'Next') 'the folders are chosen'
        $row = Wait-For { All $win $types::RadioButton | Where-Object { $_.Current.Name -like '*E2EUSB*' } | Select-Object -First 1 } 30
        $names = @(All $win $types::RadioButton | ForEach-Object { $_.Current.Name }); Note "  places: $($names -join ' / ')"; Shot 'copy-where'
        Check ($row -and $row.Current.Name -match 'Virtual or cloud') 'a virtual disk carries a warning'
        Check (-not ($names -match '\(V:\)')) 'a made-up letter for the Windows drive is not offered'
        Check (-not $row.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected) 'a place with a warning is not chosen by itself'
        $row.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); Start-Sleep 1
        $null = Press $win 'Copy *'; $dialog = Wait-For { Dialog } 20; Note "  asks: $(Texts $dialog)"; Shot 'copy-asks'; $null = Press $dialog 'Copy anyway'
        # Issue #94: before copying, FAT32's 4 GB limit is named with the file that is too big.
        $big = Wait-For { $d = Dialog; if ($d -and (Texts $d) -match 'FAT32') { $d } } 60
        Note "  before: $(if ($big) { Texts $big })"; Shot 'copy-fat32'
        Check ($big -and (Texts $big) -match 'e2e film\.bin') 'the file over 4 GB is named before copying'
        if ($big) { $null = Press $big 'Copy the rest' }
        $null = Wait-For { (Texts $win) -match 'Some files were not copied|Finished, but|Your folders are copied|broke off' } 120; $texts = Texts $win; Shot 'copy-done'
        Note "  result: $($texts.Substring([Math]::Max(0, $texts.IndexOf('Copied '))))".Substring(0, 400)
        Check ($texts -match 'over 4 GB[^|]*: 1') 'the file that is too large is named'
        Check ((-not $encrypted) -or $texts -match 'readable by anyone|Files encrypted by Windows: 1') 'the page says what happened to the encrypted file'
        Check ($texts -match 'Links to other places[^|]*: 1') 'the link is named'
        $copy = Get-ChildItem 'U:\' -Directory -Filter 'CTRL+Z folders*' | Select-Object -First 1
        Check ((Get-Content "$($copy.FullName)\Desktop\e2e note.txt" -ErrorAction SilentlyContinue) -eq 'keep me') 'the note is in the copy'
        Check ((Get-Content "$($copy.FullName)\Desktop\e2e secret.txt" -ErrorAction SilentlyContinue) -eq 'only for me') 'the encrypted file is in the copy'
        Check (-not (Get-ChildItem $copy.FullName -Recurse -Force -Filter '~ctrlz*')) 'no half files are left'

        Remove-Item "$desktop\e2e note.txt"; Set-Content "$desktop\e2e secret.txt" 'changed later'
        $null = Press $win 'Back to your folders'; Start-Sleep 2; Shot 'copy-after'
        $pressed = [powershell]::Create()
        # The folder window blocks the button press, so the press runs on its own thread.
        $null = $pressed.AddScript({ param($b) $b.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }).AddArgument((Button $win 'Already reinstalled*')); $null = $pressed.BeginInvoke()
        # Keys typed before the folder window is ready are lost, and half a path chooses nothing.
        Check (Wait-For { (Front) -like 'Choose the CTRL+Z folder*' } 60) 'the folder window opens'; Start-Sleep 3
        # The runner's own WSL prompt can open over the folder window at any moment and take the keys.
        # It is closed and the path typed again; nothing is confirmed unless the folder window is in front.
        $isPicker = { (Front) -like 'Choose the CTRL+Z folder*' }
        $onButton = $false
        foreach ($try in 1..6) {
            if (-not (& $isPicker)) { Uncover; if (-not (Wait-For $isPicker 5)) { continue } }
            if ($onButton) { [System.Windows.Forms.SendKeys]::SendWait('+{TAB}'); $onButton = $false; Start-Sleep 1 }
            [System.Windows.Forms.SendKeys]::SendWait('^a'); [System.Windows.Forms.SendKeys]::SendWait(($copy.FullName -replace '([+^%~(){}\[\]])', '{$1}')); Start-Sleep 1; Shot "back-pick-$try"
            # With the whole path typed, "Select Folder" (the next field) chooses it. Enter would only open it.
            if (-not (& $isPicker)) { continue }
            [System.Windows.Forms.SendKeys]::SendWait('{TAB}'); $onButton = $true; Start-Sleep 1
            if (-not (& $isPicker)) { continue }
            [System.Windows.Forms.SendKeys]::SendWait('{ENTER}')
            if (Wait-For { $d = Dialog; $d -and (Button $d 'Put back') } 10) { break }
            Note "  the folder was not chosen yet (try $try)"
        }
        $dialog = Wait-For { $d = Dialog; if ($d -and (Button $d 'Put back')) { $d } } 15; Note "  asks: $(if ($dialog) { Texts $dialog })"; if ($dialog) { $null = Press $dialog 'Put back' }
        $null = Wait-For { (Texts $win) -match 'Put back \d+ files' } 60; Shot 'back-done'
        Check ((Get-Content "$desktop\e2e note.txt" -ErrorAction SilentlyContinue) -eq 'keep me') 'the note is back'
        Check ((Get-Content "$desktop\e2e secret.txt") -eq 'changed later') 'a newer file is not replaced'
        Check ((Texts $win) -match 'This copy was not complete') 'putting back says the copy had gaps'
        Alive 'copying'; Stop-App
    }
    subst.exe V: /d; "select vdisk file=`"$disk`"", 'detach vdisk' | Set-Content "$env:RUNNER_TEMP\usb.txt"; $null = diskpart.exe /s "$env:RUNNER_TEMP\usb.txt"
    Remove-Item "$videos\e2e film.bin", $disk -Force -ErrorAction SilentlyContinue; [IO.Directory]::Delete("$desktop\e2e link")

    Note "== winget turned off by an administrator"
    $policy = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppInstaller'
    $blocked = Join-Path $env:RUNNER_TEMP 'e2e-blocked.json'
    Set-Content $blocked '{"schemaVersion":1,"name":"blocked","apps":[{"name":"7-Zip","packageId":"Rufus.Rufus"}]}'
    $null = New-Item $policy -Force; Set-ItemProperty $policy EnableAppInstaller 0 -Type DWord
    $null = winget.exe --version; Note ("  winget answers 0x{0:X8}" -f $LASTEXITCODE)
    $text = (& $Cli dry-run $blocked) + (& $Cli install $blocked --yes) | Out-String; Set-Content (Join-Path $Out 'blocked.txt') $text
    Check ($text -match 'administrator turned winget off') 'the policy is respected and named'
    Check ($text -notmatch 'downloads the installer itself') 'the policy is not worked around'
    Remove-ItemProperty $policy EnableAppInstaller; Set-ItemProperty $policy EnableDefaultSource 0 -Type DWord
    $text = & $Cli install $blocked --yes | Out-String; Add-Content (Join-Path $Out 'blocked.txt') $text
    Check ($text -notmatch 'downloads the installer itself' -and -not (Test-Path (Join-Path $data 'cache\winget'))) 'turning off only the public list is respected too'
    Remove-Item $policy -Recurse -Force

    Note "== Install real apps"
    Set-Settings 'dark' 'en'
    $profile = Join-Path $env:RUNNER_TEMP 'e2e-profile.json'
    Set-Content $profile '{"schemaVersion":1,"name":"test","apps":[{"name":"Notepad++","packageId":"Notepad++.Notepad++"},{"name":"CPU-Z","packageId":"CPUID.CPU-Z"},{"name":"KeePassXC","packageId":"KeePassXCTeam.KeePassXC"}]}'
    & $Cli dry-run $profile | Out-File (Join-Path $Out 'dry-run.txt'); Check ($LASTEXITCODE -eq 0) 'dry run'
    Check (-not (Listed 'KeePassXC*')) 'a dry run installs nothing'
    & $Cli install $profile --yes | Out-File (Join-Path $Out 'install.txt'); Check ($LASTEXITCODE -eq 0) "install (exit $LASTEXITCODE)"
    foreach ($app in 'Notepad++*', '*CPU-Z*', 'KeePassXC*') { Check (Listed $app) "$app is installed" }
    Get-Content (Join-Path $Out 'install.txt') | Where-Object { $_ -match '--locale|no installer in|not in winget' } | ForEach-Object { Note "  $_" }
    $installLines = Get-Content (Join-Path $Out 'install.txt')
    $installLines | Where-Object { $_ -match '^.{0,30}\[\d/\d\]|winget install|already download|app list once|Downloading http|success' } | ForEach-Object { Note "  $_" }
    $installText = $installLines | Out-String
    Check ($installText -match 'next ones are already downloading \(up to 3') 'the next apps are downloaded ahead'
    Check ($installText -match 'is already downloaded and its SHA-256 matches') 'an app was ready before its turn'
    Check (-not (Get-ChildItem (Join-Path $data 'logs') -Filter *.log -Recurse | Select-String 'winget did not use a file')) 'winget used the files downloaded ahead'
    Check (-not (Get-ChildItem (Join-Path $data 'downloads') -Filter '*.ahead*' -ErrorAction SilentlyContinue)) 'nothing downloaded ahead is left behind'

    Note "== Install in another language"
    Set-Content (Join-Path $data 'settings.json') (@{ theme = 'dark'; language = 'en'; hasCompletedOnboarding = $true; autoRefreshCatalog = $false; autoCheckForUpdates = $false; installLanguage = 'de-DE' } | ConvertTo-Json)
    # The runners come with English Firefox, and winget leaves an installed app alone.
    $uninstallKeys = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*'
    foreach ($old in @(Get-ItemProperty $uninstallKeys -ErrorAction SilentlyContinue | Where-Object DisplayName -like 'Mozilla Firefox*')) {
        Note "  removing the runner's $($old.DisplayName)"; Start-Process ($old.UninstallString -replace '"') '/S' -Wait; Start-Sleep 5
    }
    $german = Join-Path $env:RUNNER_TEMP 'e2e-german.json'
    Set-Content $german '{"schemaVersion":1,"name":"german","apps":[{"name":"Firefox","packageId":"Mozilla.Firefox"},{"name":"7-Zip","packageId":"7zip.7zip"}]}'
    & $Cli install $german --yes | Out-File (Join-Path $Out 'install-german.txt'); Check ($LASTEXITCODE -eq 0) "install in German (exit $LASTEXITCODE)"
    Get-Content (Join-Path $Out 'install-german.txt') | Where-Object { $_ -match 'winget install|no installer in|not in winget' } | ForEach-Object { Note "  $_" }
    $firefox = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue | Where-Object DisplayName -like 'Mozilla Firefox*' | Select-Object -First 1
    Note "  Firefox: $($firefox.DisplayName)"
    Check ($firefox.DisplayName -match '\bde\)') 'Firefox is the German one'
    Check (Listed '7-Zip*') '7-Zip, which has no German installer, still installs'
    if ($firefox.UninstallString) { Start-Process ($firefox.UninstallString -replace '"') '/S' -Wait }
    Set-Settings 'dark' 'en'

    Note "== Install from Scoop and Chocolatey"
    $scoopCmd = Join-Path $env:USERPROFILE 'scoop\shims\scoop.cmd'; $choco = Join-Path $env:ProgramData 'chocolatey\bin\choco.exe'
    Note "  Scoop installed: $(Test-Path $scoopCmd); Chocolatey installed: $(Test-Path $choco)"
    $managers = Join-Path $env:RUNNER_TEMP 'e2e-managers.json'
    Set-Content $managers '{"schemaVersion":1,"name":"managers","apps":[{"name":"jq","source":"scoop","packageId":"main/jq"},{"name":"lessmsi","source":"chocolatey","packageId":"lessmsi"}]}'
    & $Cli install $managers --yes | Out-File (Join-Path $Out 'install-managers.txt'); $managersExit = $LASTEXITCODE
    Get-Content (Join-Path $Out 'install-managers.txt') | Where-Object { $_ -match 'scoop|choco|Scoop|Chocolatey|jq|lessmsi' } | Select-Object -First 25 | ForEach-Object { Note "  $_" }
    $jq = @(Get-ChildItem (Join-Path $data 'apps'), (Join-Path $env:USERPROFILE 'scoop\apps\jq') -Recurse -Filter 'jq*.exe' -ErrorAction SilentlyContinue | Select-Object -First 1)
    Note "  jq: $($jq.FullName)"
    Check ($jq.Count -eq 1) 'jq from Scoop is installed'
    if ($jq.Count -eq 1) { Check ((& $jq[0].FullName --version) -match 'jq-1') 'jq runs' }
    if (Test-Path $choco) {
        Check ($managersExit -eq 0) "Scoop and Chocolatey installs succeed (exit $managersExit)"
        Check (Test-Path (Join-Path $env:ProgramData 'chocolatey\lib\lessmsi')) 'lessmsi from Chocolatey is installed'
    } else {
        Check ((Get-Content (Join-Path $Out 'install-managers.txt') -Raw) -match 'Chocolatey, which is not installed') 'without Chocolatey the app asks for it'
    }

    Note "== Uninstall three apps in a row, quietly where they allow it"
    # Something the uninstaller does not know about, and settings that a reinstall would use again.
    $leftover = Get-Item 'C:\Program Files\KeePassXC', 'C:\Program Files (x86)\KeePassXC' -ErrorAction SilentlyContinue | Select-Object -First 1
    $leftoverPath = if ($leftover) { $leftover.FullName } else { 'C:\Program Files\KeePassXC' }
    Note "  KeePassXC folder: $leftoverPath"
    Set-Content (Join-Path $leftoverPath 'ctrlz-leftover.txt') 'left behind'
    $settingsPath = Join-Path $env:APPDATA 'KeePassXC'; $null = New-Item $settingsPath -ItemType Directory -Force; Set-Content (Join-Path $settingsPath 'ctrlz-settings.txt') 'settings'
    Start-App; Keys '^1'; $null = Wait-For { (Texts $win) -match 'Found \d+ programs' } 120
    $search = All $win $types::Edit | Select-Object -First 1
    foreach ($app in 'Notepad++', 'CPU-Z', 'KeePassXC') { $search.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($app); Start-Sleep 2; $null = Press $win 'Select all' }
    $search.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue(''); Start-Sleep 2; Shot 'uninstall-ticked'
    Check (Press $win 'Uninstall selected*') 'the button for several apps is there'
    $dialog = Wait-For { Dialog } 30; Note "  asks: $(Texts $dialog)"
    $quietBox = All $dialog $types::CheckBox | Where-Object { $_.Current.Name -like 'Remove quietly*' } | Select-Object -First 1
    Check ([bool]$quietBox) 'quiet removal is offered'
    if ($quietBox) { $quietBox.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle() }
    Shot 'uninstall-asks'; $null = Press $dialog 'Uninstall'
    $end = (Get-Date).AddMinutes(4); $last = ''; $sawLeftovers = $false; $doneAt = $null
    while ((Get-Date) -lt $end) {
        $texts = Texts $win
        $top = Dialog
        if ($top -and (Texts $top) -match 'left these folders behind') {
            $sawLeftovers = $true
            $boxes = All $top $types::CheckBox | ForEach-Object { "$($_.Current.Name) [$($_.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Current.ToggleState)]" }
            Note "  leftovers: $($boxes -join ' / ')"; Shot 'uninstall-leftovers'
            Check (($boxes -join ' ') -match [regex]::Escape($leftoverPath) + '.*\[On\]') 'the program folder is offered and ticked'
            Check (($boxes -join ' ') -match 'Settings: .*KeePassXC.*\[Off\]') 'the settings folder is offered and not ticked'
            $null = Press $top 'Move to Recycle Bin'; Start-Sleep 3; continue
        }
        if ($texts -match 'Uninstalled: \d+ of \d+\.[^|]*') {
            # The folders left behind are looked up after the result is shown, which takes a slow runner a while.
            if (-not $sawLeftovers -and -not $doneAt) { $doneAt = Get-Date }
            if (-not $sawLeftovers -and (Get-Date) -lt $doneAt.AddSeconds(30)) { Start-Sleep 1; continue }
            Start-Sleep 2; Note "  result: $((Texts $win) -replace '.*(Uninstalled: [^|]*).*', '$1')"; break }
        if ($texts -match '\d+ of \d+ \S+ Removing [^|]*quietly[^|]*') { if ($Matches[0] -ne $last) { Note "  $($Matches[0])"; $last = $Matches[0] } }
        $step = if ($texts -match '\d+ of \d+ \S+ Waiting for [^|]*') { $Matches[0] } else { '' }
        if ($step) {
            if ($step -ne $last) { Note "  $step"; $last = $step; Shot "uninstall-$(($step -split ' ')[0])" }
            $answer = Answer-Uninstaller
            if ($answer) { Note "    pressed $answer" }
            else {
                # UI Automation does not always see the uninstallers' own windows; the keyboard reaches them.
                $front = FrontProcess; $title = Front
                if ($front -and $front.Id -ne $p.Id -and $front.ProcessName -notmatch '^(explorer|WindowsTerminal|pwsh|powershell)$|' + $covers) {
                    Note "    keys to $($front.ProcessName) '$title'"
                    [System.Windows.Forms.SendKeys]::SendWait($(if ($title -match 'CPU-Z|Installer') { '%y' } else { '{ENTER}' })); Start-Sleep 1
                    if ($title -match 'CPU-Z') { [System.Windows.Forms.SendKeys]::SendWait('{ENTER}') }
                }
            }
        }
        Start-Sleep 2
    }
    Shot 'uninstall-result'
    foreach ($app in 'Notepad++*', '*CPU-Z*', 'KeePassXC*') { Check (-not (Listed $app)) "$app is gone" }
    Check $sawLeftovers 'the folders left behind are offered'
    Check (-not (Test-Path $leftoverPath)) 'the ticked folder went to the Recycle Bin'
    Check (Test-Path (Join-Path $settingsPath 'ctrlz-settings.txt')) 'the unticked settings folder is kept'
    Check ((Texts $win) -match 'Folders moved to the Recycle Bin: 1 of 1') 'the result says what was moved'
    Remove-Item $settingsPath -Recurse -Force -ErrorAction SilentlyContinue
    Alive 'uninstalling'

    Note "== Remove a Store app"
    $store = Get-AppxPackage | Where-Object { -not $_.NonRemovable -and -not $_.IsFramework -and $_.Name -match 'FeedbackHub|Calculator|SoundRecorder|Sticky|Alarms|Clipchamp|Solitaire|Todos' } | Select-Object -First 1
    if (-not $store) { Note '  this runner has no removable Store app' }
    else {
        $word = ($store.Name -split '\.')[-1] -replace '^Windows|^Microsoft|Collection$', ''
        Note "  $($store.Name), looking for '$word'"
        $search = All $win $types::Edit | Select-Object -First 1
        $search.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue(($word -creplace '(?<=[a-z])(?=[A-Z])', ' ')); Start-Sleep 2
        $names = All $win $types::Button | Where-Object { $_.Current.Name -like 'Uninstall *' } | ForEach-Object { $_.Current.Name }
        Note "  rows: $($names -join ' / ')"
        $button = Wait-For { All $win $types::Button | Where-Object { ($_.Current.Name -replace ' ') -like "Uninstall*$word*" } | Select-Object -First 1 } 10
        if (-not $button) { Note '  it is not in the visible rows' }
        else {
            try { $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() } catch { Note "  the button could not be pressed: $($_.Exception.Message)" }; $dialog = Wait-For { Dialog } 15; Note "  asks: $(Texts $dialog)"; $null = Press $dialog 'Uninstall'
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
