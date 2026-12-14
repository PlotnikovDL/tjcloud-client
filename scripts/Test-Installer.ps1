[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$SetupPath,
    [Parameter(Mandatory)][string]$PublishDirectory,
    [string]$RestartProbeOldSetupPath,
    [string]$RestartProbeSetupPath
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:RUNNER_OS -ne 'Windows' -or -not $env:RUNNER_TEMP) {
    throw 'Only an ephemeral GitHub-hosted Windows runner may execute installer acceptance. Never run on a user workstation.'
}
. (Join-Path $PSScriptRoot 'Common.ps1')
if (-not $RestartProbeOldSetupPath -or -not $RestartProbeSetupPath) { throw 'Hosted acceptance requires both synthetic restart probe installers.' }
$metadata = Get-PackageMetadata
$SetupPath = (Resolve-Path -LiteralPath $SetupPath).Path
$PublishDirectory = (Resolve-Path -LiteralPath $PublishDirectory).Path
$destination = Join-Path $env:ProgramFiles 'TJCloudClient'
$profile = Join-Path $env:LOCALAPPDATA 'TJCloudClient'
$key = "HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$($metadata.ProductCode)"
if ((Test-Path -LiteralPath $destination) -or (Test-Path -LiteralPath $profile) -or (Test-Path -LiteralPath $key)) { throw 'Runner is not clean. Refusing to touch existing installation or profile.' }
if (Get-Process -Name TjCloudClient -ErrorAction SilentlyContinue) { throw 'A client is already running. It will not be closed.' }
New-Item -ItemType Directory -Path $profile | Out-Null
[IO.File]::WriteAllBytes((Join-Path $profile 'preserve-profile.fixture'), [byte[]](1, 3, 5, 7, 11))
$profileBefore = @(Get-ChildItem -LiteralPath $profile -File -Recurse | ForEach-Object { "$($_.FullName):$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash)" })
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
function Get-StartupSnapshot {
    $values = @()
    if (Test-Path -LiteralPath $runKey) {
        $key = Get-Item -LiteralPath $runKey
        try {
            $values = @(foreach ($name in ($key.GetValueNames() | Sort-Object)) {
                [ordered]@{
                    Name = $name
                    Kind = $key.GetValueKind($name).ToString()
                    Data = $key.GetValue($name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
                }
            })
        }
        finally { $key.Close() }
    }
    ConvertTo-Json -InputObject $values -Depth 5 -Compress
}
$startupBefore = Get-StartupSnapshot
$legacyKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\$($metadata.ProductCode)"
$legacyDirectory = Join-Path $env:LOCALAPPDATA 'Programs/TJCloudClient'
if ((Test-Path -LiteralPath $legacyKey) -or (Test-Path -LiteralPath $legacyDirectory)) { throw 'Unexpected existing user installation.' }
$legacySetup = Join-Path $env:RUNNER_TEMP 'published-1.0.1.exe'
Invoke-WebRequest -Uri "$($metadata.RepositoryUrl)/releases/download/v1.0.1/TJCloudClient-1.0.1-win-x64-setup.exe" -OutFile $legacySetup
if ((Get-FileHash -LiteralPath $legacySetup).Hash -ine '546cc636b7f0f537f5338f4f92d18eadaeb4fd8aa07dccdcf617861a1506d764') { throw 'Legacy release checksum mismatch.' }
$quiet = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/SP-', '/NORESTART', '/NOICONS')
$legacy = Start-Process -FilePath $legacySetup -ArgumentList $quiet -Wait -PassThru
if ($legacy.ExitCode -ne 0 -or (Get-ItemProperty -LiteralPath $legacyKey).DisplayVersion -cne '1.0.1' -or
    (Get-ItemProperty -LiteralPath $legacyKey).InstallLocation.TrimEnd('\') -ine $legacyDirectory) { throw 'Published per-user installation failed.' }
$blockedUpgrade = Start-Process -FilePath $SetupPath -ArgumentList $quiet -Wait -PassThru
if ($blockedUpgrade.ExitCode -eq 0 -or (Test-Path -LiteralPath $key)) { throw 'A machine installation was allowed over a legacy user installation.' }
$removeLegacy = Start-Process -FilePath (Join-Path $legacyDirectory 'unins000.exe') -ArgumentList $quiet -Wait -PassThru
if ($removeLegacy.ExitCode -ne 0 -or (Test-Path -LiteralPath $legacyKey)) { throw 'Legacy uninstall failed.' }
& (Join-Path $PSScriptRoot 'Test-InstallerWizard.ps1') -SetupPath $SetupPath -ExpectedDirectory $destination
$install = Start-Process -FilePath $SetupPath -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/NOCLOSEAPPLICATIONS', '/NORESTARTAPPLICATIONS', '/NOICONS') -PassThru
try {
    if (-not $install.WaitForExit(120000)) { throw 'Installer timed out on the runner.' }
    if ($install.ExitCode -ne 0) { throw "Installer failed: $($install.ExitCode)" }
}
finally { $install.Dispose() }
if (Get-Process -Name TjCloudClient -ErrorAction SilentlyContinue) { throw 'Silent installation unexpectedly launched the client.' }
$registration = Get-ItemProperty -LiteralPath $key
if ($registration.InstallLocation.TrimEnd('\') -ine $destination) { throw 'Default destination must be the 64-bit Program Files directory.' }
if ($registration.DisplayName -ne $metadata.Product -or $registration.Publisher -ne $metadata.Publisher -or $registration.DisplayVersion -ne $metadata.Version) { throw 'Uninstall registration does not match package metadata.' }
foreach ($source in Get-ChildItem -LiteralPath $PublishDirectory -File -Recurse) {
    $relative = $source.FullName.Substring($PublishDirectory.Length).TrimStart('\', '/')
    $installed = Join-Path $destination $relative
    if (-not (Test-Path -LiteralPath $installed)) { throw "Installed payload is missing: $relative" }
    if ((Get-FileHash -LiteralPath $source.FullName).Hash -ne (Get-FileHash -LiteralPath $installed).Hash) { throw "Installed payload differs: $relative" }
}
& (Join-Path $PSScriptRoot 'Test-Smoke.ps1') -ExePath (Join-Path $destination 'TjCloudClient.exe') -ExpectedMode installed -ReportDirectory (Join-Path $env:RUNNER_TEMP 'gui-smoke')
$uninstall = Start-Process -FilePath (Join-Path $destination 'unins000.exe') -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART') -PassThru
try {
    if (-not $uninstall.WaitForExit(120000)) { throw 'Uninstaller timed out on the runner.' }
    if ($uninstall.ExitCode -ne 0) { throw "Uninstaller failed: $($uninstall.ExitCode)" }
}
finally { $uninstall.Dispose() }
if ((Test-Path -LiteralPath $key) -or (Test-Path -LiteralPath (Join-Path $destination 'TjCloudClient.exe'))) { throw 'Uninstall left the application or registration behind.' }
foreach ($source in Get-ChildItem -LiteralPath $PublishDirectory -File -Recurse) {
    $relative = $source.FullName.Substring($PublishDirectory.Length).TrimStart('\', '/')
    if (Test-Path -LiteralPath (Join-Path $destination $relative)) { throw "Uninstall left payload: $relative" }
}
$profileAfter = @(Get-ChildItem -LiteralPath $profile -File -Recurse | ForEach-Object { "$($_.FullName):$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash)" })
if (Compare-Object $profileBefore $profileAfter) { throw 'Install, smoke or uninstall changed the profile.' }
$startupAfter = Get-StartupSnapshot
if ($startupBefore -ne $startupAfter) { throw 'Install, smoke or uninstall changed autostart registration.' }
Write-Host 'PASS runner-only install, registration, exact payload, native smoke, uninstall, profile preservation and unchanged autostart.'

$probeDestination = Join-Path $env:RUNNER_TEMP 'restart-probe-app'
$report = Join-Path $env:RUNNER_TEMP 'restart-probe.jsonl'
if ((Test-Path $probeDestination) -or (Test-Path $report)) { throw 'Restart probe paths must be fresh.' }
$oldReport = $env:TJCLIENT_RESTART_PROBE_REPORT
$env:TJCLIENT_RESTART_PROBE_REPORT = $report
function Invoke-ProbeSetup([string]$Path, [string[]]$ExtraArguments, [bool]$ExpectFailure = $false) {
    $arguments = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/SP-', '/NORESTART', '/NOCLOSEAPPLICATIONS', '/NORESTARTAPPLICATIONS', '/NOICONS', "/DIR=`"$probeDestination`"") + $ExtraArguments
    $process = Start-Process -FilePath $Path -ArgumentList $arguments -PassThru
    try {
        if (-not $process.WaitForExit(120000)) { throw 'Restart probe installer timed out.' }
        if (($process.ExitCode -eq 0) -eq $ExpectFailure) { throw "Unexpected restart probe installer exit: $($process.ExitCode)" }
    }
    finally { $process.Dispose() }
}
try {
    Invoke-ProbeSetup $RestartProbeOldSetupPath @()
    if (Test-Path $report) { throw 'Old manual/silent probe installation launched a process.' }
    if ((Get-ItemProperty $key).DisplayVersion -ne '0.0.1') { throw 'Old probe version was not installed.' }
    Invoke-ProbeSetup $RestartProbeOldSetupPath @('/RESTARTCLIENT=0')
    if (Test-Path $report) { throw 'Invalid restart request launched a process.' }
    Invoke-ProbeSetup $RestartProbeOldSetupPath @('/RESTARTCLIENT=1', '/RESTARTCLIENT=1')
    if (Test-Path $report) { throw 'Duplicated restart request launched a process.' }
    $blocked = Join-Path $env:RUNNER_TEMP 'blocked-probe-target'
    if (Test-Path $blocked) { throw 'Blocked install target must be fresh.' }
    [IO.File]::WriteAllText($blocked, 'Synthetic file, not an installation directory.')
    Invoke-ProbeSetup $RestartProbeSetupPath @('/RESTARTCLIENT=1', "/DIR=`"$blocked`"") $true
    if (Test-Path $report) { throw 'Failed setup launched a process.' }
    Invoke-ProbeSetup $RestartProbeSetupPath @('/RESTARTCLIENT=1')
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    while (-not (Test-Path $report) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 100 }
    if (-not (Test-Path $report)) { throw 'Guarded restart did not run. A pending reboot also intentionally blocks restart.' }
    Start-Sleep -Milliseconds 500
    $reports = @(Get-Content $report)
    if ($reports.Count -ne 1) { throw 'Expected exactly one guarded restart.' }
    $started = $reports[0] | ConvertFrom-Json
    if ($started.executable -ne (Join-Path $probeDestination 'TjCloudClient.exe') -or $started.directory -ne $probeDestination) { throw 'Restart used the wrong executable or working directory.' }
    if ((Get-ItemProperty $key).DisplayVersion -ne $metadata.Version) { throw 'New probe version was not installed.' }

    # Unrelated OS reboot-pending markers must NOT block reopening when {app} files themselves are clean.
    Remove-Item -LiteralPath $report
    $wuPath = 'SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired'
    $wuCreated = $false
    $smSaved = $false
    $smExisted = $false
    $smOriginal = $null
    $smKind = [Microsoft.Win32.RegistryValueKind]::MultiString
    try {
        $existingWu = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($wuPath, $false)
        if ($null -eq $existingWu) {
            $createdWu = [Microsoft.Win32.Registry]::LocalMachine.CreateSubKey($wuPath)
            if ($null -ne $createdWu) { $createdWu.Close() }
            $wuCreated = $true
        } else { $existingWu.Close() }
        $smKey = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SYSTEM\CurrentControlSet\Control\Session Manager', $true)
        try {
            $smOriginal = $smKey.GetValue('PendingFileRenameOperations', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
            $smExisted = ($null -ne $smOriginal)
            if ($smExisted) { $smKind = $smKey.GetValueKind('PendingFileRenameOperations') }
            $smSaved = $true
            $entries = @()
            if ($smExisted) { $entries += @($smOriginal) }
            $entries += @('\??\C:\Windows\Temp\tjcloud-unrelated-probe.tmp', '')
            $smKey.SetValue('PendingFileRenameOperations', [string[]]$entries, [Microsoft.Win32.RegistryValueKind]::MultiString)
        } finally { $smKey.Close() }

        Invoke-ProbeSetup $RestartProbeSetupPath @('/RESTARTCLIENT=1')
        $deadline = [DateTime]::UtcNow.AddSeconds(20)
        while (-not (Test-Path $report) -and [DateTime]::UtcNow -lt $deadline) { Start-Sleep -Milliseconds 100 }
        if (-not (Test-Path $report)) { throw 'Unrelated OS reboot-pending markers blocked guarded client reopen.' }
        $unrelatedReports = @(Get-Content $report)
        if ($unrelatedReports.Count -ne 1) { throw 'Expected exactly one guarded restart under unrelated reboot-pending.' }
    }
    finally {
        if ($smSaved) {
            $smRestore = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SYSTEM\CurrentControlSet\Control\Session Manager', $true)
            try {
                if ($smExisted) { $smRestore.SetValue('PendingFileRenameOperations', $smOriginal, $smKind) }
                else { $smRestore.DeleteValue('PendingFileRenameOperations', $false) }
            } finally { $smRestore.Close() }
        }
        if ($wuCreated) {
            $wuParent = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update', $true)
            if ($null -ne $wuParent) {
                try { $wuParent.DeleteSubKey('RebootRequired', $false) }
                finally { $wuParent.Close() }
            }
        }
    }

    # Targeted {app} pending file renames:
    # 1) When a packaged file ({app}\TjCloudClient.exe) already awaits rename, Inno Setup PreviousInstallCompleted exits with code 8 without launching or rebooting.
    # 2) When another file inside {app} awaits rename, setup completes file copy, skips client launch, shows the Russian explanation dialog in /SILENT without rebooting Windows, and stays non-blocking in /VERYSILENT.
    Remove-Item -LiteralPath $report
    $appSaved = $false
    $appExisted = $false
    $appOriginal = $null
    $appKind = [Microsoft.Win32.RegistryValueKind]::MultiString
    try {
        $smKey = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SYSTEM\CurrentControlSet\Control\Session Manager', $true)
        try {
            $appOriginal = $smKey.GetValue('PendingFileRenameOperations', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
            $appExisted = ($null -ne $appOriginal)
            if ($appExisted) { $appKind = $smKey.GetValueKind('PendingFileRenameOperations') }
            $appSaved = $true
            $exeEntries = @()
            if ($appExisted) { $exeEntries += @($appOriginal) }
            $exeEntries += @("\??\$probeDestination\TjCloudClient.exe", '')
            $smKey.SetValue('PendingFileRenameOperations', [string[]]$exeEntries, [Microsoft.Win32.RegistryValueKind]::MultiString)
        } finally { $smKey.Close() }

        $blockedArgs = @('/SILENT', '/SUPPRESSMSGBOXES', '/SP-', '/NORESTART', '/NOCLOSEAPPLICATIONS', '/NORESTARTAPPLICATIONS', '/NOICONS', "/DIR=`"$probeDestination`"", '/RESTARTCLIENT=1')
        $blockedSetup = Start-Process -FilePath $RestartProbeSetupPath -ArgumentList $blockedArgs -PassThru
        try {
            if (-not $blockedSetup.WaitForExit(60000)) { throw 'Pending-EXE setup timed out.' }
            if ($blockedSetup.ExitCode -ne 8) { throw "Expected Inno Setup exit code 8 for pending packaged EXE rename, got: $($blockedSetup.ExitCode)" }
        }
        finally { $blockedSetup.Dispose() }
        Start-Sleep -Milliseconds 300
        if (Test-Path $report) { throw 'Pending-EXE setup launched client despite exit code 8.' }

        $smKey = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SYSTEM\CurrentControlSet\Control\Session Manager', $true)
        try {
            $entries = @()
            if ($appExisted) { $entries += @($appOriginal) }
            $entries += @("\??\$probeDestination\pending-reboot-marker.dll", '')
            $smKey.SetValue('PendingFileRenameOperations', [string[]]$entries, [Microsoft.Win32.RegistryValueKind]::MultiString)
        } finally { $smKey.Close() }

        $silentArgs = @('/SILENT', '/SUPPRESSMSGBOXES', '/SP-', '/NORESTART', '/NOCLOSEAPPLICATIONS', '/NORESTARTAPPLICATIONS', '/NOICONS', "/DIR=`"$probeDestination`"", '/RESTARTCLIENT=1')
        $silentSetup = Start-Process -FilePath $RestartProbeSetupPath -ArgumentList $silentArgs -PassThru
        try {
            $dialog = $null
            $okButton = $null
            $waitUntil = [DateTime]::UtcNow.AddSeconds(45)
            while ([DateTime]::UtcNow -lt $waitUntil -and $null -eq $okButton) {
                if ($silentSetup.HasExited) { throw "Reboot-required /SILENT setup exited prematurely without showing explanation dialog: $($silentSetup.ExitCode)" }
                $ownedPids = [Collections.Generic.HashSet[uint32]]::new()
                [void]$ownedPids.Add([uint32]$silentSetup.Id)
                foreach ($child in Get-CimInstance Win32_Process -Filter "ParentProcessId=$($silentSetup.Id)") {
                    [void]$ownedPids.Add([uint32]$child.ProcessId)
                }
                foreach ($window in [WizardControl]::Visible([IntPtr]::Zero, 0)) {
                    if (-not $ownedPids.Contains($window.Pid)) { continue }
                    $children = [WizardControl]::Visible($window.Handle, $window.Pid)
                    $button = $children | Where-Object { $_.Text -match '^Понятно, перезагружу позже$' -and $_.Enabled -and $_.Class -match 'Button|Link' } | Select-Object -First 1
                    if ($button) {
                        $dialog = $window
                        $okButton = $button
                        break
                    }
                }
                if ($null -eq $okButton) { Start-Sleep -Milliseconds 150 }
            }
            if ($null -eq $dialog -or $null -eq $okButton) { throw 'Timed out waiting for reboot-required explanation dialog in /SILENT mode.' }
            $evidenceDir = Join-Path $env:RUNNER_TEMP 'wizard-evidence'
            [WizardControl]::Visible($dialog.Handle, $dialog.Pid) | Select-Object Class, Text, Enabled | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $evidenceDir '07-reboot-required.json') -Encoding utf8
            $rect = New-Object WizardControl+Rect
            if (-not [WizardControl]::GetWindowRect($dialog.Handle, [ref]$rect)) { throw 'Reboot dialog rectangle unavailable.' }
            $image = [Drawing.Bitmap]::new($rect.Right - $rect.Left, $rect.Bottom - $rect.Top)
            $graphics = [Drawing.Graphics]::FromImage($image)
            try {
                $dc = $graphics.GetHdc()
                try { if (-not [WizardControl]::PrintWindow($dialog.Handle, $dc, 2)) { throw 'Reboot dialog screenshot failed.' } }
                finally { $graphics.ReleaseHdc($dc) }
                $image.Save((Join-Path $evidenceDir '07-reboot-required.png'), [Drawing.Imaging.ImageFormat]::Png)
            } finally { $graphics.Dispose(); $image.Dispose() }
            $okButton.Click()
            if (-not $silentSetup.WaitForExit(30000) -or $silentSetup.ExitCode -ne 0) { throw "Reboot-required /SILENT setup failed after acknowledging dialog: $($silentSetup.ExitCode)" }
        }
        finally { $silentSetup.Dispose() }
        Start-Sleep -Milliseconds 500
        if (Test-Path $report) { throw 'Setup launched client despite pending file rename inside {app}.' }

        # /VERYSILENT must still finish unattended without launching or hanging on a dialog.
        Invoke-ProbeSetup $RestartProbeSetupPath @('/RESTARTCLIENT=1')
        Start-Sleep -Milliseconds 500
        if (Test-Path $report) { throw '/VERYSILENT setup launched client despite pending file rename inside {app}.' }
    }
    finally {
        if ($appSaved) {
            $smRestore = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SYSTEM\CurrentControlSet\Control\Session Manager', $true)
            try {
                if ($appExisted) { $smRestore.SetValue('PendingFileRenameOperations', $appOriginal, $appKind) }
                else { $smRestore.DeleteValue('PendingFileRenameOperations', $false) }
            } finally { $smRestore.Close() }
        }
    }

    $uninstall = Start-Process -FilePath (Join-Path $probeDestination 'unins000.exe') -ArgumentList @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART') -PassThru
    try {
        if (-not $uninstall.WaitForExit(120000) -or $uninstall.ExitCode -ne 0) { throw 'Probe uninstall failed.' }
    }
    finally { $uninstall.Dispose() }
    if ((Test-Path $key) -or (Test-Path (Join-Path $probeDestination 'TjCloudClient.exe'))) { throw 'Probe uninstall left its registration or executable.' }
    $profileAfter = @(Get-ChildItem -LiteralPath $profile -File -Recurse | ForEach-Object { "$($_.FullName):$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash)" })
    if (Compare-Object $profileBefore $profileAfter) { throw 'Restart probe changed the synthetic profile.' }
    $startupAfter = Get-StartupSnapshot
    if ($startupBefore -ne $startupAfter) { throw 'Restart probe changed autostart.' }
    Write-Host 'PASS synthetic installer upgrade and guarded single restart, profile bytes and autostart preserved. This is not full client auto-update acceptance.'
}
finally { $env:TJCLIENT_RESTART_PROBE_REPORT = $oldReport }
