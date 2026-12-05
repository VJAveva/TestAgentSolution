# Pester 3.4 (built into Windows PowerShell 5.1). Run:
#   Invoke-Pester .\Utilites\InstallScripts\Tests
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$scripts = Split-Path -Parent $here
$monitor = Join-Path $scripts 'Monitor-SilentInstall.ps1'
$report = Join-Path $scripts 'New-InstallReport.ps1'

# Load only the pure functions of the monitor; running the script would start watching an install.
$ast = [System.Management.Automation.Language.Parser]::ParseFile($monitor, [ref]$null, [ref]$null)
$parts = @($ast.FindAll({ param($n)
    ($n -is [System.Management.Automation.Language.AssignmentStatementAst] -and $n.Left.Extent.Text -in '$codeText', '$okCodes') -or
    ($n -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -in 'Explain', 'Read-KnownMessages', 'Get-Known', 'Get-InstallVerdict')
}, $true) | ForEach-Object { $_.Extent.Text })
. ([scriptblock]::Create($parts -join "`n"))

function Comp([string]$Name, [bool]$Ok, $Code = 0) { [pscustomobject]@{ Name = $Name; Ok = $Ok; Code = $Code } }
function Comps([int]$Count) { @(1..$Count | ForEach-Object { Comp "Component $_" $true }) }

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
