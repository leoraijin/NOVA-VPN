param(
    [Parameter(Mandatory)] [string]$AppPath,
    [Parameter(Mandatory)] [string]$SingBoxPath,
    [string]$WorkPath
)
$ErrorActionPreference = 'Stop'
$app = (Resolve-Path -LiteralPath $AppPath).Path
$sing = (Resolve-Path -LiteralPath $SingBoxPath).Path
$xray = Join-Path (Split-Path -Parent $app) 'core/xray.exe'
$null = [Reflection.Assembly]::LoadFrom($app)
if (!$WorkPath) { $WorkPath = Join-Path ([IO.Path]::GetTempPath()) ('nova-xray-' + [Guid]::NewGuid().ToString('N')) }
New-Item -ItemType Directory -Path $WorkPath -Force | Out-Null
$WorkPath = (Resolve-Path -LiteralPath $WorkPath).Path

function Free-Port {
    $reserve = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try { $reserve.Start(); $reserve.LocalEndpoint.Port } finally { $reserve.Stop() }
}
function Write-Config($Name,$Json) {
    $path = Join-Path $WorkPath $Name
    [IO.File]::WriteAllText($path,$Json,[Text.UTF8Encoding]::new($false))
    $path
}
function Start-ProcessHidden([string]$File, [string]$Arguments, [string]$Sidecar = '', [string]$Cleanup = '') {
    $info = [Diagnostics.ProcessStartInfo]::new($File, $Arguments)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.WorkingDirectory = Split-Path -Parent $File
    if ($Sidecar) { $info = [NovaVpn.OwnedCoreProcess]::Wrap($info,$Cleanup,$false,$false,$null,$null,$false,$Sidecar) }
    [Diagnostics.Process]::Start($info)
}
function Wait-Listener([int]$Port,$Process) {
    for ($i=0; $i -lt 36; $i++) {
        if ($Process.HasExited) { throw ('Fixture process exited before startup: ' + $Process.ExitCode + ' ' + $Process.StandardError.ReadToEnd()) }
        $client = [Net.Sockets.TcpClient]::new()
        try {
            $client.Connect('127.0.0.1',$Port)
            return
        } catch [Net.Sockets.SocketException] {
            Start-Sleep -Milliseconds 100
        } finally { $client.Dispose() }
    }
    throw "Fixture listener did not start: $Port"
}
function Stop-Fixture($Process) {
    if (!$Process) { return }
    try { if (!$Process.HasExited) { $Process.Kill(); $null = $Process.WaitForExit(3000) } }
    finally { $Process.Dispose() }
}

$target = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$server = $worker = $client = $bridge = $null
try {
    $target.Start()
    $targetPort = $target.LocalEndpoint.Port
    $upstreamPort = Free-Port
    $fixtureId = '93ad71b1-7540-450a-9c2c-3308e9379673'
    $source = @{
        inbounds = @(@{ protocol='socks'; listen='0.0.0.0'; port=9999 })
        routing = @{ rules = @() }
        outbounds = @(
            @{ protocol='vless'; tag='Synthetic Xray'; settings=@{vnext=@(@{address='127.0.0.1';port=$upstreamPort;users=@(@{id=$fixtureId;encryption='none'})})}
               streamSettings=@{network='tcp';security='none';tcpSettings=@{};finalmask=@{tcp=@()}} },
            @{ protocol='freedom';tag='direct' }
        )
    } | ConvertTo-Json -Depth 20 -Compress
    $result = [NovaVpn.LinkParser]::ImportDetailedAsync($source).GetAwaiter().GetResult()
    if ($result.Profiles.Count -ne 1 -or $result.Profiles[0].Protocol -ne 'xray' -or
        $result.Profiles[0].RawJson -notmatch 'finalmask' -or $result.Profiles[0].RawJson -match '0\.0\.0\.0') {
        throw 'Finalmask was lost or source inbounds leaked into the native profile.'
    }

    $binding = [Reflection.BindingFlags]'Instance,NonPublic'
    $bridgeType = [NovaVpn.VpnProfile].Assembly.GetType('NovaVpn.XrayInterop', $true)
    $bridge = $bridgeType.GetConstructor($binding,$null,[type[]]@([NovaVpn.VpnProfile]),$null).Invoke(@($result.Profiles[0]))
    $nativePath = Write-Config 'xray-client.json' ($bridgeType.GetProperty('NativeConfig',$binding).GetValue($bridge))
    $profile = $bridgeType.GetProperty('BridgeProfile',$binding).GetValue($bridge)
    # The egress listener and its rules are production code. Replace only the
    # machine TUN listener so the fixture can run beside an installed VPN.
    $config = @{
        log=@{level='error'}
        inbounds=@(@{type='mixed';tag='test-in';listen='127.0.0.1';listen_port=(Free-Port)})
        outbounds=@(([NovaVpn.ConfigBuilder]::ExportOutbound($profile) | ConvertFrom-Json),@{type='direct';tag='direct'})
        route=@{final='proxy'}
    }
    $testPort = $config.inbounds[0].listen_port
    $managed = ($config | ConvertTo-Json -Depth 20 -Compress).ToString()
    $config = $bridgeType.GetMethod('AttachPhysicalEgress',$binding).Invoke($bridge,[object[]]@($managed, $result.Profiles[0]))
    $singConfig = Write-Config 'sing-client.json' $config
    $serverPath = Write-Config 'xray-server.json' (@{
        log=@{loglevel='none'}
        inbounds=@(@{protocol='vless';listen='127.0.0.1';port=$upstreamPort;settings=@{decryption='none';clients=@(@{id=$fixtureId})}})
        outbounds=@(@{protocol='freedom';settings=@{finalRules=@(@{action='allow';network='tcp';ip=@('127.0.0.1/32');port=[string]$targetPort})}})
    } | ConvertTo-Json -Depth 12 -Compress)
    $bridge.Dispose()
    $bridge = $null
    $server = Start-ProcessHidden $xray ('run -config "' + $serverPath + '"')
    Wait-Listener $upstreamPort $server
    $worker = Start-ProcessHidden $sing ('run -c "' + $singConfig + '"') $nativePath $singConfig
    Wait-Listener $testPort $worker

    $remote = $target.AcceptTcpClientAsync()
    $client = Start-ProcessHidden "$env:WINDIR/System32/curl.exe" "--noproxy none --silent --show-error --max-time 10 --proxy http://127.0.0.1:$testPort http://127.0.0.1:$targetPort/"
    if (!$remote.Wait(9000)) { throw 'Synthetic HTTP did not reach the server through both cores.' }
    $socket = $remote.Result
    try {
        $stream = $socket.GetStream()
        $stream.ReadTimeout = 4000
        $request = [byte[]]::new(2048)
        if ($stream.Read($request,0,$request.Length) -le 0) { throw 'No HTTP request received through the tunnel.' }
        $nl = [string][char]13 + [char]10
        $reply = [Text.Encoding]::ASCII.GetBytes(('HTTP/1.1 200 OK' + $nl + 'Content-Length: 12' + $nl + 'Connection: close' + $nl + $nl + 'nova-xray-ok'))
        $stream.Write($reply,0,$reply.Length)
    } finally { $socket.Dispose() }
    if (!$client.WaitForExit(4000) -or $client.ExitCode -ne 0 -or $client.StandardOutput.ReadToEnd() -ne 'nova-xray-ok') {
        throw 'Synthetic HTTP response was not returned through the tunnel.'
    }
    'PASS: Finalmask import and a real local HTTP request through the owned sing-box/Xray workers'
} finally {
    if ($bridge) { $bridge.Dispose() }
    $target.Stop()
    Stop-Fixture $client
    Stop-Fixture $worker
    Stop-Fixture $server
}
