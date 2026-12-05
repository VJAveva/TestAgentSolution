# Pester 3.4 (built into Windows PowerShell 5.1). Run:
#   Invoke-Pester .\Utilites\InstallScripts\Tests
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$scripts = Split-Path -Parent $here
$monitor = Join-Path $scripts 'Monitor-SilentInstall.ps1'
$report = Join-Path $scripts 'New-InstallReport.ps1'

# Load only the pure functions of the monitor; running the script would start watching an install.
$ast = [System.Management.Automation.Language.Parser]::ParseFile($monitor, [ref]$null, [ref]$null)
$parts = @($ast.FindAll({ param($n)
    ($n -is [System.Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text -in '$codeText', '$okCodes', '$hexText') -or
    ($n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -in 'Explain', 'Read-KnownMessages', 'Get-Known', 'Get-InstallVerdict',
        'Read-KnownFailures', 'Test-KnownFailure', 'Get-HexMeaning', 'Test-EventSuccess', 'Group-InstallEvents', 'Format-EventGroup',
        'Get-MonitorPhase', 'Test-Stalled', 'Test-CpuProgress')
}, $true) | ForEach-Object { $_.Extent.Text })
. ([scriptblock]::Create($parts -join "`n"))

function Comp([string]$Name, [bool]$Ok, $Code = 0) { [pscustomobject]@{ Name = $Name; Ok = $Ok; Code = $Code } }
function Comps([int]$Count) { @(1..$Count | ForEach-Object { Comp "Component $_" $true }) }

# Real monitor logs from the 5 Dec 2026 run: warmgr (38/38 installed, false "timed out") and jvhist (41/41, success).
$fixtures = Join-Path $here 'Fixtures'
$day = [datetime]'2026-12-05'
function Read-FixtureEvents([string]$File) {
    foreach ($l in (Get-Content (Join-Path $fixtures $File))) {
        if ($l -match '^\[(\d\d:\d\d:\d\d)\] \[(?:FAIL|WARN)\] Event (\d+): (.+)$') {
            [pscustomobject]@{ Id = [int]$Matches[2]; ProviderName = 'MsiInstaller'; TimeCreated = $day + [timespan]$Matches[1]; Message = $Matches[3] }
        } elseif ($l -match '^\[(\d\d:\d\d:\d\d)\] \[EVT \] \[EventLog\] (.+?) - installed successfully') {
            [pscustomobject]@{ Id = 11707; ProviderName = 'MsiInstaller'; TimeCreated = $day + [timespan]$Matches[1]; Message = "Product: $($Matches[2]) -- Installation completed successfully." }
        }
    }
}
function Get-LastStatus([string]$File) {
    $l = @(Get-Content (Join-Path $fixtures $File) | Where-Object { $_ -match '\] \[INFO\] Active: (.+?) \| Components: (\d+) \((\d+) ok, (\d+) fail\)' })[-1]
    [void]($l -match '\] \[INFO\] Active: (.+?) \| Components: (\d+) \((\d+) ok, (\d+) fail\)')
    [pscustomobject]@{ Procs = $Matches[1]; Components = [int]$Matches[2]; Failed = [int]$Matches[4] }
}
# warmgr batch log: "[Sat 12/05/2026  3:17:44.54] [PASS] Setup.exe launched"
$warmgrLaunch = $day.AddHours(3).AddMinutes(17).AddSeconds(44)
$knownFailures = Read-KnownFailures (Join-Path $scripts 'KnownInstallFailures.txt')

function Invoke-Report([string]$Json, [string[]]$Arguments) {
    $lines = & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $report -ResultJson $Json @Arguments -ResultLine 2>&1
    return @($lines | ForEach-Object { "$_" } | Where-Object { $_ -ne '' })
}

Describe 'Install verdict (Monitor-SilentInstall.ps1)' {
    It 'counts the install as SuccessReboot when Setup.exe returned 3010 as the time limit was reached' {
        $v = Get-InstallVerdict (Comps 38) 3010 $true 'Time limit of 30 min reached; last component: AVEVA Help' @()
        $v.Status | Should Be 'SuccessReboot'
        $v.Rc | Should Be 3010
        $v.TimedOut | Should Be $false
        $v.Reason | Should Match 'time limit was reached'
    }

    It 'reports a timeout with the no-progress reason when Setup.exe has not returned' {
        $stop = 'No progress for 15 min; last component: AVEVA Help at 13:06'
        $v = Get-InstallVerdict (Comps 23) $null $true $stop @()
        $v.Status | Should Be 'TimedOut'
        $v.Rc | Should Be 2
        $v.Reason | Should Be $stop
    }

    It 'names the failed component, which beats a timeout as the reason' {
        $v = Get-InstallVerdict @((Comp 'AVEVA Historian' $false 1603)) $null $true 'Time limit reached' @()
        $v.Status | Should Be 'Failed'
        $v.Rc | Should Be 1
        $v.Reason | Should Be 'AVEVA Historian: 1603 (fatal install error)'
    }

    It 'ignores a component that failed once and then installed on retry' {
        $v = Get-InstallVerdict @((Comp 'AVEVA OI' $false 1618), (Comp 'AVEVA OI' $true)) 0 $false '' @()
        $v.Status | Should Be 'Success'
        $v.BadComps.Count | Should Be 0
    }

    It 'turns other messages into warnings once Setup.exe succeeded' {
        $v = Get-InstallVerdict (Comps 2) 0 $false '' @('Event 11708: something')
        $v.Status | Should Be 'Success'
        $v.FailuresAreWarnings | Should Be $true
    }
}

Describe 'Two phases: the no-progress rule applies only while components install' {
    It 'is finishing, not stalled, when warmgr had 38/38 in and Setup was still alive (5 Dec)' {
        $s = Get-LastStatus 'warmgr-20261205-InstallMonitor.txt'
        $s.Components | Should Be 38
        $phase = Get-MonitorPhase $s.Components 0 $s.Failed ($s.Procs -match '\bSetup\b|FormLoader')
        $phase | Should Be 'finishing'
        # last component 03:32, old monitor gave up at 03:53 - 21 min without a new component
        Test-Stalled $phase 21 25 | Should Be $false
        Test-Stalled $phase 600 25 | Should Be $false
    }

    It 'stayed finishing on jvhist for the 18 min Setup took after its last component' {
        $s = Get-LastStatus 'jvhist-20261205-InstallMonitor.txt'
        Get-MonitorPhase $s.Components 0 $s.Failed ($s.Procs -match '\bSetup\b|FormLoader') | Should Be 'finishing'
    }

    It 'stops after 25 min without progress before any component arrived' {
        Get-MonitorPhase 0 0 0 $true | Should Be 'installing'
        Test-Stalled 'installing' 24.9 25 | Should Be $false
        Test-Stalled 'installing' 25 25 | Should Be $true
    }

    It 'keeps the no-progress rule when a component failed' {
        Get-MonitorPhase 10 0 1 $true | Should Be 'installing'
    }

    It 'is finishing when every expected component is in, even after Setup exited' {
        Get-MonitorPhase 41 41 0 $false | Should Be 'finishing'
        Get-MonitorPhase 40 41 0 $false | Should Be 'installing'
    }

    It 'counts Setup/msiexec CPU time as progress' {
        Test-CpuProgress 10.0 12.5 | Should Be $true
        Test-CpuProgress 10.0 10.4 | Should Be $false
        Test-CpuProgress $null 5.0 | Should Be $false
    }
}

Describe 'Total limit while Setup.exe is still finishing' {
    $stop = 'Time limit of 50 min reached; last component: Operations Control Management Console at 03:32'

    It 'reports warmgr as InstalledSetupStillRunning, exit 5, "38/38 installed, Setup still finishing at 50 min"' {
        $v = Get-InstallVerdict (Comps 38) $null $true $stop @() $true 50
        $v.Status | Should Be 'InstalledSetupStillRunning'
        $v.Rc | Should Be 5
        $v.Reason | Should Be '38/38 installed, Setup still finishing at 50 min'
    }

    It 'stays TimedOut when Setup has exited without a result' {
        (Get-InstallVerdict (Comps 38) $null $true $stop @() $false 50).Status | Should Be 'TimedOut'
    }

    It 'stays TimedOut when fewer than the expected components are in' {
        (Get-InstallVerdict (Comps 30) $null $true $stop @() $true 50 38).Status | Should Be 'TimedOut'
    }

    It 'still names a failed component first' {
        (Get-InstallVerdict @((Comp 'AVEVA Historian' $false 1603)) $null $true $stop @() $true 50).Status | Should Be 'Failed'
    }

    It 'accepts the List[object] the live script passes, empty or not' {
        $list = New-Object System.Collections.Generic.List[object]
        $fails = New-Object System.Collections.Generic.List[string]
        (Get-InstallVerdict $list $null $true $stop $fails $false 50).Status | Should Be 'TimedOut'
        foreach ($c in (Comps 38)) { $list.Add(@{ Name = $c.Name; Ok = $true; Code = 0 }) }
        (Get-InstallVerdict $list $null $true $stop $fails $true 50).Status | Should Be 'InstalledSetupStillRunning'
    }
}

Describe 'Event log: only since Setup.exe started, repeats collapsed, FAIL only for known failures' {
    $warmgr = @(Read-FixtureEvents 'warmgr-20261205-InstallMonitor.txt')

    It 'collapses warmgr''s 906 access-denied events after launch into one warning line' {
        $groups = [ordered]@{}
        $new = Group-InstallEvents $warmgr $warmgrLaunch $groups $knownFailures
        @($new).Count | Should Be 1
        $g = @($groups.Values)[0]
        $g.Count | Should Be 906
        $g.IsFailure | Should Be $false
        Format-EventGroup $g | Should Be 'Event 1015 0x80070005 (access denied) x 906 between 03:22 and 03:39, source MsiInstaller'
    }

    It 'drops the 410 events written before Setup.exe started' {
        $groups = [ordered]@{}
        [void](Group-InstallEvents $warmgr $day $groups $knownFailures)
        @($groups.Values)[0].Count | Should Be 1316
    }

    It 'adds later polls to the same line instead of a new one' {
        $groups = [ordered]@{}
        [void](Group-InstallEvents @($warmgr | Select-Object -First 700) $warmgrLaunch $groups $knownFailures)
        $new = Group-InstallEvents @($warmgr | Select-Object -Skip 700) $warmgrLaunch $groups $knownFailures
        @($new).Count | Should Be 0
        @($groups.Values)[0].Count | Should Be 906
    }

    It 'finds nothing to report in jvhist''s successful run' {
        $groups = [ordered]@{}
        [void](Group-InstallEvents @(Read-FixtureEvents 'jvhist-20261205-InstallMonitor.txt') $day $groups $knownFailures)
        $groups.Count | Should Be 0
    }

    It 'marks only known failures as FAIL, with the provider name' {
        $events = @(
            [pscustomobject]@{ Id = 11708; ProviderName = 'MsiInstaller'; TimeCreated = $warmgrLaunch.AddMinutes(5); Message = 'Product: AVEVA Historian -- Installation operation failed.' }
            [pscustomobject]@{ Id = 1015; ProviderName = 'MsiInstaller'; TimeCreated = $warmgrLaunch.AddMinutes(6); Message = 'Failed to connect to server. Error: 0x80070005' }
        )
        $groups = [ordered]@{}
        [void](Group-InstallEvents $events $warmgrLaunch $groups $knownFailures)
        $byId = @{}; foreach ($g in $groups.Values) { $byId[$g.Id] = $g }
        $byId[11708].IsFailure | Should Be $true
        $byId[1015].IsFailure | Should Be $false
        Format-EventGroup $byId[11708] | Should Be 'Event 11708 Product: AVEVA Historian -- Installation operation failed. at 03:22, source MsiInstaller'
    }
}

Describe 'Installer codes in plain words' {
    It 'explains <code>' -TestCases @(
        @{ code = '1603'; text = '1603 (fatal install error)' }
        @{ code = '1618'; text = '1618 (another install is running)' }
        @{ code = '1619'; text = '1619 (package not found / could not be opened)' }
        @{ code = '1602'; text = '1602 (cancelled)' }
        @{ code = '3010'; text = '3010 (success, restart needed)' }
        @{ code = '1641'; text = '1641 (success, restart started)' }
        @{ code = '1234'; text = 'code 1234 (see MSI log)' }
    ) {
        param($code, $text)
        Explain $code | Should Be $text
    }
}

Describe 'Known installer messages (KnownInstallMessages.txt)' {
    $script:known = Read-KnownMessages (Join-Path $scripts 'KnownInstallMessages.txt')

    It 'treats "<message>" as known, so it is a warning and never a failure' -TestCases @(
        @{ message = 'SMS is not configured to use HTTPS' }
        @{ message = 'Cannot start service License Server Agent Service on computer' }
        @{ message = 'Translator port number is empty' }
        @{ message = 'Error 1618. Another installation is already in progress.' }
    ) {
        param($message)
        Get-Known $message | Should Not BeNullOrEmpty
    }

    It 'does not hide a real error' {
        Get-Known 'Error 1603. Fatal error during installation.' | Should BeNullOrEmpty
    }
}

Describe 'Install summary and RESULT line (New-InstallReport.ps1)' {
    $items = @(1..38 | ForEach-Object {
        [pscustomobject]@{ name = "Component $_"; sub = ''; state = 'ok'; code = '0'; codeText = ''; finished = '13:00:00'; took = '1m'; reboot = $false }
    })
    function New-Result([string]$Name, [hashtable]$Extra = @{}) {
        $o = [ordered]@{
            type = 'install'; product = 'AVEVA System Platform'; machine = 'JVHIST'; build = 'OAK_SP2023R2SP2_20261204.1'
            status = 'SuccessReboot'; reason = 'Setup.exe returned 3010 (success, restart needed)'; result = 'SUCCESS - REBOOT REQUIRED'
            componentsOk = 38; componentsTotal = 38; setupExitCode = '3010'; exitCode = '3010'; reboot = $true
            durationHms = '00:30:10'; duration = '30m 10s'; items = $items
            logs = @([pscustomobject]@{ name = 'Batch log'; path = 'C:\InstallLogs\Install-Build_20261204.log' })
            htmlFile = Join-Path $TestDrive "$Name.html"
        }
        foreach ($k in $Extra.Keys) { $o[$k] = $Extra[$k] }
        $path = Join-Path $TestDrive "$Name.json"
        [pscustomobject]$o | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $path -Encoding UTF8
        return $path
    }

    It 'prints the RESULT line last, with build and log' {
        $out = @(Invoke-Report (New-Result 'ok') @('-ConfiguratorStatus', 'Pass', '-ConfiguratorExit', '0', '-FinalExitCode', '0'))
        $out[-1] | Should Match '^RESULT status=SuccessReboot machine=jvhist build=OAK_SP2023R2SP2_20261204\.1 components=38/38 setup=3010 configurator=Pass duration=00:30:10 exit=0 reason="Setup\.exe returned 3010'
        $out[-1] | Should Match 'log="C:\\InstallLogs\\Install-Build_20261204\.log"$'
    }

    It 'prints status=InstalledSetupStillRunning and exit 5 when Setup was still finishing' {
        $json = New-Result 'still' @{ status = 'InstalledSetupStillRunning'; result = 'INSTALLED - SETUP STILL FINISHING'
                                     reason = '38/38 installed, Setup still finishing at 50 min'; exitCode = '5'; setupExitCode = ''; reboot = $false }
        $out = @(Invoke-Report $json @('-ConfiguratorStatus', 'Skipped', '-ConfiguratorNote', 'Setup.exe still finishing', '-FinalExitCode', '5'))
        $out[-1] | Should Match '^RESULT status=InstalledSetupStillRunning .* exit=5 reason="38/38 installed, Setup still finishing at 50 min"'
    }

    It 'writes InstallSummary_<machine>_<build> HTML and JSON with matching counts and no script or style blocks' {
        Invoke-Report (New-Result 'sum') @('-ConfiguratorStatus', 'Pass', '-ConfiguratorExit', '0', '-FinalExitCode', '0') | Out-Null
        $html = Join-Path $TestDrive 'InstallSummary_jvhist_OAK_SP2023R2SP2_20261204.1.html'
        $json = Join-Path $TestDrive 'InstallSummary_jvhist_OAK_SP2023R2SP2_20261204.1.json'
        Test-Path $html | Should Be $true
        Test-Path $json | Should Be $true
        $text = Get-Content -Raw $html
        $text | Should Not Match '<script'
        $text | Should Not Match '<style'
        $data = Get-Content -Raw $json | ConvertFrom-Json
        @($data.items).Count | Should Be 38
        foreach ($i in 1..38) { $text.Contains(">Component $i<") | Should Be $true }
    }

    It 'reports a Configurator failure as Failed with exit 4' {
        $out = @(Invoke-Report (New-Result 'cfg') @('-ConfiguratorStatus', 'Fail', '-ConfiguratorExit', '1', '-FinalExitCode', '4'))
        $out[-1] | Should Match '^RESULT status=Failed .* exit=4 reason="Configurator exit code 1'
    }

    It 'still prints the RESULT line when the report itself fails' {
        $bad = Join-Path $TestDrive 'bad.json'
        Set-Content -LiteralPath $bad -Value '{ not json' -Encoding UTF8
        $out = @(Invoke-Report $bad @('-FinalExitCode', '2'))
        $out[-1] | Should Match '^RESULT status=TimedOut .* exit=2 reason="install report failed'
    }

    It 'still prints the RESULT line when the result file is missing' {
        $out = @(Invoke-Report (Join-Path $TestDrive 'none.json') @('-FinalExitCode', '1'))
        $out[-1] | Should Match '^RESULT status=Failed .* reason="no result file from the monitor'
    }
}

Describe 'Install-Build.bat and Install_WSP_Patch.bat' {
    It 'Install-Build.bat exits 3 with a PrereqMissing RESULT line when the build path is missing' {
        $out = @(& cmd.exe /c "`"$(Join-Path $scripts 'Install-Build.bat')`" C:\NoSuchDrop\OAK_X jvhist C:\NoSuchResponse 50 /ctrl:nowhere" 2>&1 | ForEach-Object { "$_" } | Where-Object { $_ -ne '' })
        $LASTEXITCODE | Should Be 3
        $out[-1] | Should Match '^RESULT status=PrereqMissing machine=jvhist build=OAK_X .* exit=3 reason="Build path not found'
    }

    It 'Install_WSP_Patch.bat exits 3 with a PrereqMissing RESULT line when the patch folder is missing' {
        $out = @(& cmd.exe /c "`"$(Join-Path $scripts 'Install_WSP_Patch.bat')`" C:\NoSuchDrop\OAK_X SP_Patch01.exe" 2>&1 | ForEach-Object { "$_" } | Where-Object { $_ -ne '' })
        $LASTEXITCODE | Should Be 3
        $out[-1] | Should Match '^RESULT status=PrereqMissing .* exit=3 '
    }
}
