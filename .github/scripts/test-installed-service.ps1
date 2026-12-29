# Installs the real service (SYSTEM), then checks that a lock can be created over the pipe,
# that it closes apps, and that it survives a service restart. Meant for CI machines.
$ErrorActionPreference = 'Stop'
$name = 'CooldownService'
$dir = Join-Path $env:RUNNER_TEMP 'cooldown-service'

function Send-Command([string]$command, $payload) {
    $pipe = [System.IO.Pipes.NamedPipeClientStream]::new('.', 'Cooldown.Service.IPC', 'InOut')
    try {
        $pipe.Connect(15000)
        $writer = [System.IO.StreamWriter]::new($pipe); $writer.AutoFlush = $true
        $reader = [System.IO.StreamReader]::new($pipe)
        $writer.WriteLine((@{ protocolVersion = 1; messageType = 'Command'; command = $command; correlationId = 'ci'; timestampUtc = [DateTime]::UtcNow.ToString('o'); payload = $payload } | ConvertTo-Json -Compress -Depth 5))
        while ($true) {
            $message = $reader.ReadLine() | ConvertFrom-Json
            if ($message.messageType -eq 'Response') { return $message.payload }
        }
    } finally { $pipe.Dispose() }
}

function Assert($condition, [string]$what) {
    if (-not $condition) { throw "FAILED: $what" }
    Write-Host "ok: $what"
}

function Assert-AppIsClosed([string]$what) {
    $app = Start-Process (Join-Path $env:RUNNER_TEMP 'cdfakegame.exe') -ArgumentList '-n 60 127.0.0.1' -PassThru
    Assert ($app.WaitForExit(15000)) $what
}

dotnet publish src/Cooldown.Service -c Release -o $dir
if ($LASTEXITCODE) { throw 'publish failed' }
Copy-Item "$env:SystemRoot\System32\PING.EXE" (Join-Path $env:RUNNER_TEMP 'cdfakegame.exe')

New-Service -Name $name -BinaryPathName "`"$dir\Cooldown.Service.exe`"" -StartupType Manual | Out-Null
try {
    Start-Service $name
    $account = (Get-CimInstance Win32_Service -Filter "Name='$name'").StartName
    Assert ($account -eq 'LocalSystem') 'service runs as SYSTEM'

    $lock = Send-Command 'Lock.Create' @{ type = 'Hard'; durationSeconds = 600; blockedApps = @('cdfakegame') }
    Assert $lock.success 'hard lock created'
    Assert-AppIsClosed 'installed service closes a blocked app'

    Restart-Service $name
    $state = Send-Command 'Lock.GetState' @{}
    Assert ($state.result.hasActiveLock -and $state.result.lock.type -eq 'Hard') 'hard lock survives a service restart'
    Assert-AppIsClosed 'restored lock closes a blocked app'
    Assert ((Send-Command 'Lock.Cancel' @{}).error.code -eq 'HardLockActive') 'hard lock cannot be canceled'

    # The runner is an administrator, so check the pipe permissions normal users depend on directly.
    $pipe = [System.IO.Pipes.NamedPipeClientStream]::new('.', 'Cooldown.Service.IPC', 'InOut')
    $pipe.Connect(15000)
    $rules = [System.IO.Pipes.PipesAclExtensions]::GetAccessControl($pipe).GetAccessRules($true, $false, [System.Security.Principal.SecurityIdentifier])
    $pipe.Dispose()
    $interactive = $rules | Where-Object { $_.IdentityReference.Value -eq 'S-1-5-4' }
    Assert ($interactive -and ($interactive.PipeAccessRights -band [System.IO.Pipes.PipeAccessRights]::ReadWrite) -eq [System.IO.Pipes.PipeAccessRights]::ReadWrite) 'signed-in users may read and write the pipe'
    Assert (-not ($interactive.PipeAccessRights -band [System.IO.Pipes.PipeAccessRights]::ChangePermissions)) 'signed-in users may not change pipe permissions'
} catch {
    Get-WinEvent -LogName Application -MaxEvents 30 -ErrorAction SilentlyContinue | Format-List TimeCreated, ProviderName, Message | Out-Host
    throw
} finally {
    Stop-Service $name -ErrorAction SilentlyContinue
    sc.exe delete $name | Out-Null
}
