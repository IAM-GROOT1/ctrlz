# SPDX-License-Identifier: AGPL-3.0-only
# Copyright (c) 2026 iam-groot1
#
# What can happen to a real install: every kind of source, the settings, no internet, a wrong file, a full
# drive, an install that is cut off, two at once, updates, Scoop, and a PC without winget. It installs apps,
# changes the firewall and removes winget, so it refuses to run outside a throw-away GitHub runner.
# Keep this file ASCII. Used by .github/workflows/e2e-arm64.yml.
param(
    [Parameter(Mandatory)][string]$Cli,
    [Parameter(Mandatory)][string]$Out
)
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'This changes the PC. It only runs on a GitHub runner.' }
$ErrorActionPreference = 'Continue'
New-Item -ItemType Directory -Force $Out | Out-Null
$failed = [System.Collections.Generic.List[string]]::new()
function Note($text) { Write-Host "$(Get-Date -Format HH:mm:ss) $text" }
function Check($ok, $text) { if ($ok) { Note "  ok: $text" } else { Note "  FAILED: $text"; $failed.Add($text) } }
$step = 0
# A folder name with spaces and letters from other alphabets, as many user names have.
$work = Join-Path $env:RUNNER_TEMP ("e2e " + [char]0x0416 + [char]0x00FC + [char]0x0645 + " (1) & co")
$null = New-Item -ItemType Directory -Force $work
function New-Data($name, $settings = @{}) {
    $script:data = Join-Path $work $name; $env:CTRLZ_DATA_DIR = $data
    $null = New-Item -ItemType Directory -Force $data
    $all = @{ theme = 'dark'; language = 'en'; hasCompletedOnboarding = $true; autoRefreshCatalog = $false; autoCheckForUpdates = $false } + $settings
    Set-Content (Join-Path $data 'settings.json') ($all | ConvertTo-Json)
}
function New-Profile($apps) {
    $script:step++; $path = Join-Path $work "profile $step.json"
    Set-Content $path (@{ schemaVersion = 1; name = "scenario $step"; apps = @($apps) } | ConvertTo-Json -Depth 6) -Encoding utf8
    $path
}
function Run {
    $script:text = & $Cli @args 2>&1 | Out-String; $script:code = $LASTEXITCODE
    Add-Content (Join-Path $Out 'output.txt') "==== ctrlz $args`n$text`nexit $code"
}
function Show { $text -split "`r?`n" | Where-Object { $_ } | Select-Object -Last 14 | ForEach-Object { Note "    $_" } }
function Must($ok, $what) { Check $ok $what; if (-not $ok) { Show } }
function Installed($name) { [bool](Get-ChildItem (Join-Path $data 'apps') -Recurse -Filter $name -ErrorAction SilentlyContinue) }
function Link($name, $asset) {
    @{ id = $name; name = $name; source = 'directUrl'; downloadUrl = $asset.browser_download_url; fileName = $asset.name; expectedSha256 = ($asset.digest -replace '^sha256:') }
}

try {
    $assets = @{}
    foreach ($repo in 'BurntSushi/ripgrep', 'sharkdp/fd', 'sharkdp/bat') {
        $release = gh api "repos/$repo/releases/latest" | ConvertFrom-Json
        $assets[($repo -split '/')[1]] = $release.assets | Where-Object name -like '*x86_64-pc-windows-msvc.zip' | Select-Object -First 1
    }
    $links = 'ripgrep', 'fd', 'bat' | ForEach-Object { Link $_ $assets[$_] }
    $env:GITHUB_TOKEN = $env:GH_TOKEN

    Note '== Direct links, and the choice of how many downloads run at once'
    New-Data 'links'; $all = New-Profile $links
    Run install $all; Must ($code -eq 5 -and -not (Installed 'rg.exe')) 'without --yes nothing is installed'
    Run install $all --yes
    Must ($code -eq 0) "three links install (exit $code)"
    foreach ($exe in 'rg.exe', 'fd.exe', 'bat.exe') { Check (Installed $exe) "$exe is there" }
    Must ($text -match 'up to 3') 'three downloads at once by default'
    Run install $all --yes; Must ($code -eq 0) 'installing the same apps again works'
    New-Data 'off' @{ parallelDownloads = 0 }; Run install $all --yes
    Must ($code -eq 0 -and $text -notmatch 'already downloading') 'with downloading ahead off, apps install as before'
    New-Data 'ten' @{ parallelDownloads = 10 }; Run install $all --yes
    Must ($code -eq 0 -and $text -match 'up to 10') 'ten at once works'
    New-Data 'nonsense' @{ parallelDownloads = 9999 }; Run install $all --yes
    Must ($code -eq 0 -and $text -notmatch 'up to 9999') 'a nonsense number in the settings file is limited'

    Note '== GitHub, and files on this PC'
    New-Data 'github'
    $local = Join-Path $work 'my tool.zip'; Invoke-WebRequest $assets.fd.browser_download_url -OutFile $local
    Run install (New-Profile @(
        @{ name = 'ripgrep'; source = 'gitHub'; gitHubRepo = 'BurntSushi/ripgrep'; gitHubAsset = 'ripgrep-1.0-x86_64-pc-windows-msvc.zip'; gitHubAssetExtension = '.zip'; gitHubAssetKind = 'portableArchive' },
        @{ name = 'fd'; source = 'localFile'; localPath = $local; gitHubAssetKind = 'portableArchive' })) --yes
    Must ($code -eq 0 -and (Installed 'rg.exe')) 'an app installs from its newest GitHub release'
    Check (Installed 'fd.exe') 'an app installs from a file on this PC'

    Note '== What goes wrong for one app stays with that app'
    New-Data 'wrong'
    $bad = Link 'bad hash' $assets.bat; $bad.expectedSha256 = '0' * 64
    $dead = Link 'dead link' $assets.bat; $dead.downloadUrl = 'https://github.com/sharkdp/bat/releases/download/nothing/here.zip'; $dead.fileName = 'here.zip'
    Run install (New-Profile @($bad, $dead, @{ name = 'gone'; source = 'localFile'; localPath = 'C:\not\here.exe' },
        @{ name = 'no such app'; source = 'winget'; packageId = 'Nobody.HasThisApp' }, $links[0])) --yes
    Must ($code -eq 2) "some failed, and the exit code says so (exit $code)"
    Must ((Installed 'rg.exe') -and -not (Installed 'bat.exe')) 'the good app is installed and the file with the wrong hash is not'
    $bad.id = 'first'; $after = Link 'second' $assets.fd; $after.afterAppIds = @('first')
    Run install (New-Profile @($bad, $after)) --yes
    Must ($code -eq 4 -and -not (Installed 'fd.exe')) "an app that needs a failed one is not attempted (exit $code)"
    Set-Content (Join-Path $work 'broken.json') '{ "apps": ['
    foreach ($case in @('broken.json', 'missing.json')) { Run install (Join-Path $work $case) --yes; Must ($code -eq 3) "$case is refused (exit $code)" }

    Note '== Order'
    $mixed = New-Profile @(
        @{ name = 'Big'; packageId = 'Microsoft.VisualStudio.2022.Community'; category = 'development' }, @{ name = 'Game'; packageId = 'Valve.Steam'; category = 'gaming' },
        @{ name = 'Web'; packageId = 'Mozilla.Firefox'; category = 'browser' })
    New-Data 'order'; Run install $mixed; Must ($text -match '(?s)\d\. Web.*\d\. Game.*\d\. Big') 'everyday apps come first'
    New-Data 'own order' @{ everydayAppsFirst = $false }; Run install $mixed; Must ($text -match '(?s)\d\. Big.*\d\. Game.*\d\. Web') 'turned off, your own order stays'

    Note '== Commands after an install'
    New-Data 'commands'; $mark = Join-Path $work 'made by a command.bin'; $risky = Join-Path $work 'risky.txt'
    $one = Link 'ripgrep' $assets.ripgrep; $one.postInstall = @{ executable = "$env:SystemRoot\System32\fsutil.exe"; arguments = @('file', 'createnew', $mark, '1'); enabled = $true }
    $two = Link 'fd' $assets.fd; $two.postInstall = @{ executable = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"; enabled = $true
        arguments = @('-NoProfile', '-EncodedCommand', [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes("Set-Content -LiteralPath '$risky' 'ran'"))) }
    $commands = New-Profile @($one, $two)
    Run install $commands --yes; Must ((Installed 'rg.exe') -and -not (Test-Path $mark) -and -not (Test-Path $risky)) 'a command from another PC does not run by itself'
    Run install $commands --yes --allow-commands; Must ((Test-Path $mark) -and -not (Test-Path $risky)) 'an approved command runs and a risky one still does not'
    Run install $commands --yes --allow-commands --allow-risky; Must (Test-Path $risky) 'a risky command runs only when that is allowed too'

    Note '== No internet'
    New-Data 'offline'; $old = Get-NetFirewallProfile | Select-Object Name, Enabled
    Set-NetFirewallProfile -All -Enabled True
    $null = New-NetFirewallRule -DisplayName 'ctrlz-e2e' -Direction Outbound -Action Block -Program (Resolve-Path $Cli).Path
    Run install $all --yes; Must ($code -eq 2 -and -not (Installed 'rg.exe')) "without internet every app fails politely (exit $code)"
    Must ($text -notmatch 'unexpected error|   at CtrlZ') 'no raw error is shown'
    Remove-NetFirewallRule -DisplayName 'ctrlz-e2e'; foreach ($item in $old) { Set-NetFirewallProfile -Name $item.Name -Enabled $item.Enabled }
    Run install $all --yes; Must ($code -eq 0) 'back online the same list installs'

    Note '== A full drive'
    $disk = Join-Path $env:RUNNER_TEMP 'e2e-small.vhdx'
    "create vdisk file=`"$disk`" maximum=64 type=expandable", "select vdisk file=`"$disk`"", 'attach vdisk', 'create partition primary', 'format fs=ntfs quick', 'assign letter=S' | Set-Content "$env:RUNNER_TEMP\small.txt"
    $null = diskpart.exe /s "$env:RUNNER_TEMP\small.txt"
    if (-not (Test-Path 'S:\')) { Check $false 'the small drive could not be made' }
    else {
        $script:data = 'S:\data'; $env:CTRLZ_DATA_DIR = $data; $null = New-Item -ItemType Directory $data
        Set-Content 'S:\data\settings.json' '{"hasCompletedOnboarding":true,"language":"en"}'
        $free = (Get-PSDrive S).Free; $null = fsutil.exe file createnew 'S:\fill.bin' ($free - 2MB)
        Run install $all --yes; Must ($code -eq 2) "a full drive fails the apps and not CTRL+Z (exit $code)"
        Remove-Item 'S:\fill.bin'
        Run install $all --yes; Must ($code -eq 0) 'with room again the same list installs'
        Check (-not (Get-ChildItem 'S:\data\downloads' -Filter '*.ahead*' -ErrorAction SilentlyContinue)) 'no waiting files are left on it'
        "select vdisk file=`"$disk`"", 'detach vdisk' | Set-Content "$env:RUNNER_TEMP\small.txt"; $null = diskpart.exe /s "$env:RUNNER_TEMP\small.txt"
    }

    Note '== Two installs at once, and one that is cut off'
    New-Data 'cut off'
    $large = New-Profile (@($links) + @(@{ name = 'PowerToys'; packageId = 'Microsoft.PowerToys' }, @{ name = 'VLC'; packageId = 'VideoLAN.VLC' }))
    $first = Start-Process $Cli "install `"$large`" --yes" -PassThru -NoNewWindow -RedirectStandardOutput (Join-Path $Out 'cut-off.txt')
    for ($i = 0; $i -lt 60 -and -not $first.HasExited -and -not (Get-ChildItem (Join-Path $data 'downloads') -Filter '*.ahead*' -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Milliseconds 500 }
    Check (-not $first.HasExited) 'the first install is still running'
    Run install $all --yes; Must ($code -eq 7) "a second one is told to wait (exit $code)"
    $first.Kill($true); $first.WaitForExit(); Start-Sleep 2
    Note "  left after the cut: $((Get-ChildItem (Join-Path $data 'downloads') -ErrorAction SilentlyContinue | ForEach-Object Name) -join ', ')"
    Run install $all --yes; Must ($code -eq 0) "after a crash the next install works (exit $code)"
    Check (-not (Get-ChildItem (Join-Path $data 'downloads') -Filter '*.ahead*' -ErrorAction SilentlyContinue)) 'what the crash left behind is cleaned up'

    Note '== App updates'
    New-Data 'updates'
    $id = 'KeePassXCTeam.KeePassXC'
    $older = @(winget.exe show --id $id --exact --versions --source winget --accept-source-agreements --disable-interactivity | Where-Object { $_ -match '^\d+(\.\d+)+\s*$' })[2].Trim()
    # The install that was cut off may still be finishing in Windows Installer, which does one at a time.
    foreach ($try in 1..12) {
        $null = winget.exe install --id $id --exact --version $older --source winget --silent --accept-package-agreements --accept-source-agreements --disable-interactivity
        if ($LASTEXITCODE -ne -1978334974) { break }
        Note '  another install is still finishing'; Start-Sleep 10
    }
    Note "  KeePassXC $older installed: exit $LASTEXITCODE"
    Run updates; Must ($code -eq 0 -and $text -match ("$([regex]::Escape($id))\s+$([regex]::Escape($older))\S* -> ")) 'the old version is listed with its update'
    Run updates --id $id; Must ($code -eq 5) 'nothing is updated without --yes'
    Run updates --id Nobody.HasThisApp --yes; Must ($code -eq 1) 'an app without an update is named'
    Run updates --id $id --yes; Must ($code -eq 0) "the update installs (exit $code)"
    Run updates; Check ($code -eq 0 -and $text -notmatch [regex]::Escape($id)) 'afterwards it is up to date'

    Note '== A PC that has Scoop'
    New-Data 'scoop'; $installer = Join-Path $env:RUNNER_TEMP 'get-scoop.ps1'
    Invoke-WebRequest 'https://get.scoop.sh' -OutFile $installer; & $installer -RunAsAdmin *> (Join-Path $Out 'scoop.txt')
    $shim = Join-Path $env:USERPROFILE 'scoop\shims\scoop.cmd'
    if (-not (Test-Path $shim)) { Check $false 'Scoop could not be set up on this runner' }
    else {
        Run install (New-Profile @{ name = 'jq'; source = 'scoop'; packageId = 'main/jq' }) --yes
        Must ($code -eq 0 -and $text -match 'scoop install') "Scoop itself installs the app (exit $code)"
        Check (Test-Path (Join-Path $env:USERPROFILE 'scoop\apps\jq')) 'the app is in Scoop''s own folder'
    }

    Note '== A PC without winget'
    New-Data 'no winget'
    # Windows does not let a runner remove the App Installer; without its command nobody finds winget.
    foreach ($command in @(Get-Command winget.exe -All -ErrorAction SilentlyContinue)) {
        $folder = Split-Path $command.Source; Note "  hiding $folder"
        if ($folder -like "$env:LOCALAPPDATA*") { Remove-Item $command.Source -Force -ErrorAction SilentlyContinue }
        $env:PATH = ($env:PATH -split ';' | Where-Object { $_.TrimEnd('\') -ne $folder }) -join ';'
    }
    $gone = -not (Get-Command winget.exe -ErrorAction SilentlyContinue); Note "  winget is gone: $gone"
    Check $gone 'winget cannot be found'
    Run install (New-Profile @(@{ name = 'CPU-Z'; packageId = 'CPUID.CPU-Z' }, @{ name = 'Notepad++'; packageId = 'Notepad++.Notepad++' })) --yes
    Must ($code -eq 0) "apps install without winget (exit $code)"
    $text -split "`r?`n" | Where-Object { $_ -match 'winget|installer itself|SHA-256' } | Select-Object -First 8 | ForEach-Object { Note "    $_" }
    foreach ($app in '*CPU-Z*', 'Notepad++*') {
        Check ([bool](Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*' -ErrorAction SilentlyContinue | Where-Object DisplayName -like $app)) "$app is installed"
    }
}
catch { $failed.Add("stopped: $($_.Exception.Message)"); Note "STOPPED $($_.Exception.Message) $($_.ScriptStackTrace)" }
finally {
    Remove-NetFirewallRule -DisplayName 'ctrlz-e2e' -ErrorAction SilentlyContinue
    Get-ChildItem $work -Directory -ErrorAction SilentlyContinue | ForEach-Object { Copy-Item (Join-Path $_.FullName 'logs') (Join-Path $Out "logs $($_.Name)") -Recurse -ErrorAction SilentlyContinue }
    $crash = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = '.NET Runtime', 'Application Error' } -ErrorAction SilentlyContinue | Where-Object { $_.Message -match 'ctrlz' }
    foreach ($event in $crash) { Note $event.Message }
    Check (-not $crash) 'Windows logged no crash'
}
Note "$($failed.Count) failed"
$failed | ForEach-Object { Write-Host "::error::$_" }
exit [Math]::Min($failed.Count, 1)
