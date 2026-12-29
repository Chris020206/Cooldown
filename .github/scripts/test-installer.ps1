# Runs the real installer, then checks that the service runs as SYSTEM, blocks apps, keeps a hard lock
# through an upgrade, and is gone after uninstalling. Meant for CI machines.
$ErrorActionPreference = 'Stop'
$name = 'CooldownService'
$setup = (Get-Item installer/output/CooldownSetup-*.exe).FullName
$app = Join-Path $env:ProgramFiles 'Cooldown'
$data = Join-Path $env:ProgramData 'CooldownGG'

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

function Invoke-Setup([string]$file, [string]$log) {
    $process = Start-Process $file -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=$env:RUNNER_TEMP\$log" -PassThru
    if (-not $process.WaitForExit(180000)) { throw "$file did not finish" }
    Assert ($process.ExitCode -eq 0) "$(Split-Path $file -Leaf) succeeded"
}

function Assert-AppIsClosed([string]$what) {
    $game = Start-Process (Join-Path $env:RUNNER_TEMP 'cdfakegame.exe') -ArgumentList '-n 60 127.0.0.1' -PassThru
    Assert ($game.WaitForExit(15000)) $what
}

Copy-Item "$env:SystemRoot\System32\PING.EXE" (Join-Path $env:RUNNER_TEMP 'cdfakegame.exe')

try {
    Invoke-Setup $setup 'install.log'
    $service = Get-Service $name
    $service.WaitForStatus('Running', '00:00:15')
    Assert ($service.StartType -eq 'Automatic') 'service starts with Windows'
    Assert (Test-Path "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\Cooldown.gg.lnk") 'start menu shortcut exists'
    $account = (Get-CimInstance Win32_Service -Filter "Name='$name'").StartName
    Assert ($account -eq 'LocalSystem') 'service runs as SYSTEM'

    $lock = Send-Command 'Lock.Create' @{ type = 'Hard'; durationSeconds = 600; blockedApps = @('cdfakegame') }
    Assert $lock.success 'hard lock created'
    Assert-AppIsClosed 'installed service closes a blocked app'

    $desktop = Start-Process "$app\Cooldown.Desktop.exe" -PassThru
    Start-Sleep 5
    Assert (-not $desktop.HasExited) 'installed desktop app starts'
    Invoke-Setup $setup 'upgrade.log'
    Assert $desktop.HasExited 'upgrade closes the desktop app'
    $state = Send-Command 'Lock.GetState' @{}
    Assert ($state.result.hasActiveLock -and $state.result.lock.type -eq 'Hard') 'hard lock survives an upgrade'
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

    $readers = (Get-Acl $data).Access | ForEach-Object { $_.IdentityReference.Translate([System.Security.Principal.SecurityIdentifier]).Value } | Sort-Object -Unique
    Assert (($readers -join ' ') -eq 'S-1-5-18 S-1-5-32-544') 'only SYSTEM and administrators can open the data folder'
    $database = (Get-Acl "$data\service.db").Access | ForEach-Object { $_.IdentityReference.Translate([System.Security.Principal.SecurityIdentifier]).Value } | Sort-Object -Unique
    Assert (($database -join ' ') -eq 'S-1-5-18 S-1-5-32-544') 'only SYSTEM and administrators can open the database'

    Invoke-Setup "$app\unins000.exe" 'uninstall.log'
    # The uninstaller continues in a copy of itself, so give it a moment.
    for ($i = 0; $i -lt 60 -and ((Get-Service $name -ErrorAction SilentlyContinue) -or (Test-Path "$app\Cooldown.Desktop.exe")); $i++) { Start-Sleep 1 }
    Assert (-not (Get-Service $name -ErrorAction SilentlyContinue)) 'uninstall removes the service'
    Assert (-not (Test-Path "$app\Cooldown.Desktop.exe")) 'uninstall removes the app'
} catch {
    Get-ChildItem $env:RUNNER_TEMP -Filter *.log | ForEach-Object { Write-Host "== $($_.Name)"; Get-Content $_ -Tail 40 | Out-Host }
    Get-WinEvent -LogName Application -MaxEvents 30 -ErrorAction SilentlyContinue | Format-List TimeCreated, ProviderName, Message | Out-Host
    throw
}
