<#
    Pester 3.4 (Windows PowerShell 5.1) - "Should Be", not "Should -Be".

    Invoke-Patch.ps1 runs top to bottom, so its helpers are lifted out with the PowerShell AST. Every test works
    in its own sandbox under $env:TEMP; no node is touched.

    Run:  Invoke-Pester -Path .\deploy\Invoke-Patch.Tests.ps1
#>

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$patchScript = Join-Path $here 'Invoke-Patch.ps1'

function Get-ScriptFunctionSource {
    param([string]$Path, [string[]]$Names)

    $ast = [System.Management.Automation.Language.Parser]::ParseFile($Path, [ref]$null, [ref]$null)
    $fns = $ast.FindAll({ $args[0] -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $true)
    $sb = New-Object System.Text.StringBuilder
    foreach ($n in $Names) {
        $f = @($fns | Where-Object { $_.Name -eq $n })
        if ($f.Count -eq 0) { throw "Function '$n' not found in $Path" }
        [void]$sb.AppendLine($f[0].Extent.Text)
    }
    return $sb.ToString()
}

. ([scriptblock]::Create((Get-ScriptFunctionSource -Path $patchScript -Names @(
    'Write-Ok', 'Write-Warn', 'Write-Bad', 'Write-Info', 'Get-Sha', 'Wait-FileUnlocked', 'Invoke-PatchRollback',
    'Get-ControllerDataFile', 'Backup-DataFile', 'Get-StaleSpaReason'
))))

function New-Sandbox {
    $root = Join-Path $env:TEMP ('patch-test-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Path (Join-Path $root '_patchbackup\20261202-120000') -Force | Out-Null
    Set-Content (Join-Path $root 'App.dll') 'new build' -Encoding ASCII
    Set-Content (Join-Path $root 'Other.dll') 'new other' -Encoding ASCII
    Set-Content (Join-Path $root '_patchbackup\20261202-120000\App.dll') 'old build' -Encoding ASCII
    Set-Content (Join-Path $root '_patchbackup\20261202-120000\Other.dll') 'old other' -Encoding ASCII
    return $root
}

Describe 'Invoke-Patch script' {
    It 'parses without errors' {
        $errors = $null
        [void][System.Management.Automation.Language.Parser]::ParseFile($patchScript, [ref]$null, [ref]$errors)
        @($errors).Count | Should Be 0
    }
}

Describe 'Get-StaleSpaReason' {
    # A throwaway repo with the two folders the check compares.
    function New-SpaRepo {
        $repo = Join-Path $env:TEMP ('spa-test-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
        New-Item -ItemType Directory -Path (Join-Path $repo 'TestController.WebClient\src') -Force | Out-Null
        New-Item -ItemType Directory -Path (Join-Path $repo 'TestController.WebApi\wwwroot') -Force | Out-Null
        & git -C $repo init -q 2>$null
        & git -C $repo config user.email 't@t' ; & git -C $repo config user.name 't'
        return $repo
    }
    function Commit([string]$Repo, [string]$File, [string]$Text) {
        Set-Content (Join-Path $Repo $File) $Text -Encoding ASCII
        & git -C $Repo add -A 2>$null; & git -C $Repo commit -q -m $File 2>$null
    }

    It 'reports nothing when the bundle was committed after the source' {
        $repo = New-SpaRepo
        try {
            Commit $repo 'TestController.WebClient\src\App.tsx' 'v1'
            Commit $repo 'TestController.WebApi\wwwroot\index.html' 'bundle v1'
            Get-StaleSpaReason -RepoRoot $repo | Should Be $null
        }
        finally { Remove-Item $repo -Recurse -Force -ErrorAction SilentlyContinue }
    }

    It 'reports nothing when source and bundle land in the same commit' {
        $repo = New-SpaRepo
        try {
            Set-Content (Join-Path $repo 'TestController.WebClient\src\App.tsx') 'v1' -Encoding ASCII
            Commit $repo 'TestController.WebApi\wwwroot\index.html' 'bundle v1'
            Get-StaleSpaReason -RepoRoot $repo | Should Be $null
        }
        finally { Remove-Item $repo -Recurse -Force -ErrorAction SilentlyContinue }
    }

    It 'names the source commit when the source changed after the bundle' {
        $repo = New-SpaRepo
        try {
            Commit $repo 'TestController.WebApi\wwwroot\index.html' 'bundle v1'
            Commit $repo 'TestController.WebClient\src\App.tsx' 'timeline'
            Get-StaleSpaReason -RepoRoot $repo | Should Match 'App.tsx after the bundle was last committed'
        }
        finally { Remove-Item $repo -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

Describe 'Wait-FileUnlocked' {
    It 'reports a file held open by another process when the timeout passes' {
        $root = New-Sandbox
        $file = Join-Path $root 'App.dll'
        $stream = [IO.File]::Open($file, 'Open', 'Read', 'Read')
        try {
            $locked = @(Wait-FileUnlocked -Paths @($file) -TimeoutSeconds 1)
            $locked.Count | Should Be 1
            $locked[0] | Should Be $file
        }
        finally { $stream.Dispose(); Remove-Item $root -Recurse -Force }
    }

    It 'waits for the lock to go and then reports nothing' {
        $root = New-Sandbox
        $file = Join-Path $root 'App.dll'
        # A separate process holds the file for ~2 s, like IIS while it unloads the site.
        $holder = Start-Process powershell -PassThru -WindowStyle Hidden -ArgumentList '-NoProfile', '-Command',
            "`$s=[IO.File]::Open('$file','Open','Read','Read'); Start-Sleep -Seconds 2; `$s.Dispose()"
        try {
            Start-Sleep -Milliseconds 700
            $sw = [Diagnostics.Stopwatch]::StartNew()
            $locked = @(Wait-FileUnlocked -Paths @($file) -TimeoutSeconds 20)
            $sw.Stop()
            $locked.Count | Should Be 0
            ($sw.Elapsed.TotalMilliseconds -gt 300) | Should Be $true
        }
        finally { $holder.WaitForExit(); Remove-Item $root -Recurse -Force }
    }

    It 'ignores paths that do not exist yet (new files)' {
        @(Wait-FileUnlocked -Paths @((Join-Path $env:TEMP 'no-such-file-xyz.dll')) -TimeoutSeconds 1).Count | Should Be 0
    }
}

Describe 'Invoke-PatchRollback' {
    It 'restores every file, verifies it, and marks the matching deploy record rolled back' {
        $root = New-Sandbox
        try {
            Set-Content (Join-Path $root '_patchbackup\DEPLOYED_COMMIT.txt') "abc123`n20261202-120000" -Encoding ASCII

            $ok = Invoke-PatchRollback -TargetRoot $root -Stamp '20261202-120000' -Label 'test' -DoIt -TimeoutSeconds 1

            $ok | Should Be $true
            (Get-Content (Join-Path $root 'App.dll')) | Should Be 'old build'
            (Get-Content (Join-Path $root 'Other.dll')) | Should Be 'old other'
            Test-Path (Join-Path $root '_patchbackup\DEPLOYED_COMMIT.txt') | Should Be $false
            Test-Path (Join-Path $root '_patchbackup\DEPLOYED_COMMIT.rolledback-20261202-120000.txt') | Should Be $true
        }
        finally { Remove-Item $root -Recurse -Force }
    }

    It 'keeps a deploy record that belongs to a different stamp' {
        $root = New-Sandbox
        try {
            Set-Content (Join-Path $root '_patchbackup\DEPLOYED_COMMIT.txt') "def456`n20261118-095712" -Encoding ASCII

            Invoke-PatchRollback -TargetRoot $root -Stamp '20261202-120000' -Label 'test' -DoIt -TimeoutSeconds 1 | Out-Null

            Test-Path (Join-Path $root '_patchbackup\DEPLOYED_COMMIT.txt') | Should Be $true
        }
        finally { Remove-Item $root -Recurse -Force }
    }

    It 'restores nothing and reports failure when a file stays locked' {
        $root = New-Sandbox
        $stream = [IO.File]::Open((Join-Path $root 'App.dll'), 'Open', 'Read', 'Read')
        try {
            $ok = Invoke-PatchRollback -TargetRoot $root -Stamp '20261202-120000' -Label 'test' -DoIt -TimeoutSeconds 1

            $ok | Should Be $false
            (Get-Content (Join-Path $root 'Other.dll')) | Should Be 'new other'
        }
        finally { $stream.Dispose(); Remove-Item $root -Recurse -Force }
    }

    It 'takes the site offline during the restore and brings it back' {
        $root = New-Sandbox
        try {
            $ok = Invoke-PatchRollback -TargetRoot $root -Stamp '20261202-120000' -Label 'web' -DoIt -TakeOffline -TimeoutSeconds 1

            $ok | Should Be $true
            Test-Path (Join-Path $root 'app_offline.htm') | Should Be $false
        }
        finally { Remove-Item $root -Recurse -Force }
    }

    It 'changes nothing without -DoIt' {
        $root = New-Sandbox
        try {
            Invoke-PatchRollback -TargetRoot $root -Stamp '20261202-120000' -Label 'test' -TimeoutSeconds 1 | Out-Null

            (Get-Content (Join-Path $root 'App.dll')) | Should Be 'new build'
        }
        finally { Remove-Item $root -Recurse -Force }
    }

    It 'picks the latest deploy stamp, never a data backup folder' {
        $root = New-Sandbox
        try {
            New-Item -ItemType Directory -Path (Join-Path $root '_patchbackup\data-20261203-090000') -Force | Out-Null
            Set-Content (Join-Path $root '_patchbackup\data-20261203-090000\run-history.db') 'history' -Encoding ASCII

            $ok = Invoke-PatchRollback -TargetRoot $root -Label 'test' -DoIt -TimeoutSeconds 1

            $ok | Should Be $true
            (Get-Content (Join-Path $root 'App.dll')) | Should Be 'old build'
            Test-Path (Join-Path $root 'run-history.db') | Should Be $false
        }
        finally { Remove-Item $root -Recurse -Force }
    }
}

Describe 'Get-ControllerDataFile' {
    It 'defaults to the Data folder on the node, not Logs' {
        $root = New-Sandbox
        try {
            Set-Content (Join-Path $root 'appsettings.json') '{ "Logging": { "LogDirectory": "D:\\TC\\Logs" } }' -Encoding ASCII
            Get-ControllerDataFile -TargetRoot $root -Node 'JVGR22' | Should Be '\\JVGR22\C$\TestControllerService\Data\run-history.db'
        }
        finally { Remove-Item $root -Recurse -Force }
    }

    It 'follows an absolute or relative RunHistory path' {
        $root = New-Sandbox
        try {
            Set-Content (Join-Path $root 'appsettings.json') '{ "RunHistory": { "DatabasePath": "E:\\Hist\\h.db" } }' -Encoding ASCII
            Get-ControllerDataFile -TargetRoot $root -Node 'N1' | Should Be '\\N1\E$\Hist\h.db'

            Set-Content (Join-Path $root 'appsettings.json') '{ "RunHistory": { "DatabasePath": "h2.db" } }' -Encoding ASCII
            Get-ControllerDataFile -TargetRoot $root -Node 'N1' | Should Be '\\N1\C$\TestControllerService\Data\h2.db'
        }
        finally { Remove-Item $root -Recurse -Force }
    }
}

Describe 'Backup-DataFile' {
    It 'copies the database into data-<stamp> and verifies it' {
        $root = New-Sandbox
        try {
            $db = Join-Path $root 'Logs\run-history.db'
            New-Item -ItemType Directory -Path (Split-Path $db) -Force | Out-Null
            Set-Content $db 'samples' -Encoding ASCII

            $copy = Backup-DataFile -TargetRoot $root -DataFile $db -Stamp '20261203-100000'

            $copy | Should Be (Join-Path $root '_patchbackup\data-20261203-100000\run-history.db')
            (Get-Content $copy) | Should Be 'samples'
        }
        finally { Remove-Item $root -Recurse -Force }
    }

    It 'does nothing when there is no database yet' {
        $root = New-Sandbox
        try {
            Backup-DataFile -TargetRoot $root -DataFile (Join-Path $root 'Logs\run-history.db') -Stamp '20261203-100000' | Should Be $null
            Test-Path (Join-Path $root '_patchbackup\data-20261203-100000') | Should Be $false
        }
        finally { Remove-Item $root -Recurse -Force }
    }
}
