param([Parameter(Mandatory=$true)][string]$AssemblyPath,[Parameter(Mandatory=$true)][string]$WorkPath)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName PresentationFramework,System.Net.Http
$a=[Reflection.Assembly]::LoadFrom([IO.Path]::GetFullPath($AssemblyPath))
function Assert($ok,$message){if(-not $ok){throw $message}}
[IO.Directory]::CreateDirectory($WorkPath)|Out-Null
$s=[Activator]::CreateInstance($a.GetType('NovaVpn.AppState'))
$p=[Activator]::CreateInstance($a.GetType('NovaVpn.VpnProfile'))
$p.Name='Fixture VLESS';$p.Protocol='vless';$p.Server='server.example';$p.Port=443;$p.UserId='00000000-0000-4000-8000-000000000001';$p.Transport='xhttp';$p.Path='/fixture';$p.Security='tls';$p.Sni='server.example';$p.IsFavorite=$true
$p.SubscriptionUrl='https://subscription.example/private';$p.HealthCoreKey='private-local-path';$s.Profiles.Add($p)
$q=[Activator]::CreateInstance($a.GetType('NovaVpn.VpnProfile'));$q.Protocol='sing-box';$q.Name='Full JSON';$q.RawJson='{"outbounds":[{"type":"socks","server":"server.example","server_port":1080,"username":"fixture","password":"fixture-only"}]}';$s.Profiles.Add($q)
$s.Routing.DirectDomains.Add('route-must-not-travel.example')
$key=$a.GetType('NovaVpn.SubscriptionManager').GetMethod('ConfigKey')
$originalId=$p.Id;$originalKey=$key.Invoke($null,@($p))
$path=[IO.Path]::GetFullPath((Join-Path $WorkPath 'servers.json'))
$a.GetType('NovaVpn.PortableConfigService').GetMethod('ExportProfiles').Invoke($null,@($s,$path))
$text=[IO.File]::ReadAllText($path)
Assert ($text -notmatch 'route-must-not-travel|private-local-path|subscription.example') 'export must contain server configs only'
Assert ($p.Id -eq $originalId -and $p.SubscriptionUrl -eq 'https://subscription.example/private') 'export must not mutate source profiles'
$result=$a.GetType('NovaVpn.LinkParser').GetMethod('ImportDetailedAsync').Invoke($null,@($text)).GetAwaiter().GetResult()
Assert ($result.Profiles.Count -eq 2 -and -not $result.IsSubscription) 'native export must import as two manual profiles'
Assert ($key.Invoke($null,@($result.Profiles[0])) -eq $originalKey) 'XHTTP and TLS parameters must survive round trip'
Assert ($result.Profiles[0].Id -ne $originalId -and $result.Profiles[0].IsFavorite) 'new ids and favorites'
Assert ($result.Profiles[1].RawJson -eq $q.RawJson) 'full JSON must survive round trip'
Assert ($result.RoutingPreviews.Count -eq 0) 'server import must not propose replacing routes'
[Windows.Application]::ResourceAssembly=$a
$app=New-Object Windows.Application;$app.ShutdownMode='OnExplicitShutdown'
$window=[Activator]::CreateInstance($a.GetType('NovaVpn.MainWindow'),[object[]]@($true))
$flags=[Reflection.BindingFlags]'Instance,NonPublic'
try {
 $a.GetType('NovaVpn.MainWindow').GetField('state',$flags).SetValue($window,$s)
 $merge=$a.GetType('NovaVpn.MainWindow').GetMethod('MergeImportedProfiles',$flags)
 Assert ($merge.Invoke($window,@($result)) -eq 0) 'reimport must not duplicate existing configs'
 Assert ($s.Profiles.Count -eq 2 -and $s.Routing.DirectDomains.Contains('route-must-not-travel.example')) 'routes and profiles must survive reimport'

 $source = @{ outbounds = @(1..3 | ForEach-Object {
     @{ tag="Fixture Xray $_"; protocol='vless'; settings=@{vnext=@(@{address="fixture$_.example";port=443;users=@(@{id='00000000-0000-4000-8000-000000000001';encryption='none'})})}
        streamSettings=@{network='tcp';security='none';finalmask=@{tcp=@()}} }
 }) } | ConvertTo-Json -Depth 14 -Compress
 $first = [NovaVpn.LinkParser]::ImportDetailedAsync($source).GetAwaiter().GetResult()
 $second = [NovaVpn.LinkParser]::ImportDetailedAsync($source).GetAwaiter().GetResult()
 Assert ($merge.Invoke($window,@($first)) -eq 3) 'the initial Xray import must add three profiles'
 Assert ($merge.Invoke($window,@($second)) -eq 0) 'a second Xray import must not create copies'
 $s.Profiles.Add($second.Profiles[0]) # Existing copy written by older clients.
 $type = $window.GetType()
 $collection = [NovaVpn.ProfileCollection]::new()
 $collection.ProfileIds.Add($p.Id)
 $s.ProfileCollections.Add($collection)
 $s.ActiveProfileCollectionId = $collection.Id
 $type.GetField('serverSearch',$flags).SetValue($window,'no-match')
 $type.GetField('serverFavoritesOnly',$flags).SetValue($window,$true)
 $ids = [string[]]@($first.Profiles | ForEach-Object Id)
 $type.GetMethod('ShowImportedServers',$flags).Invoke($window,[object[]]@(,$ids)) | Out-Null
 function FindNamed($element,[string]$name) {
     if ($element.Name -eq $name) { return ,$element }
     foreach ($child in [Windows.LogicalTreeHelper]::GetChildren($element)) {
         if ($child -is [Windows.DependencyObject]) {
             $found = FindNamed $child $name
             if ($null -ne $found) { return ,$found }
         }
     }
 }
 $page = $type.GetMethod('BuildServersPage',$flags).Invoke($window,@())
 $catalog = FindNamed $page 'ServerCatalogList'
 $shown = @($catalog.ItemsSource | Where-Object { $_ -is [NovaVpn.VpnProfile] -and $_.Protocol -eq 'xray' })
 Assert ($shown.Count -eq 3) 'all imported Xray profiles must be visible even outside the active collection'
 Assert ($s.ActiveProfileCollectionId -eq $collection.Id -and $s.Profiles.Count -eq 6) 'showing results must retain saved profiles and collection policy'
 $editor = $type.GetMethod('CreateClaudeEditor',$flags).Invoke($window,[object[]]@($window,$false,$null))
 $picker = FindNamed $editor 'ClaudeServerSelection'
 $nativeChoices = @($picker.Items | Where-Object { $_.Tag.Protocol -eq 'xray' })
 Assert ($nativeChoices.Count -eq 3 -and @($nativeChoices | Where-Object IsEnabled).Count -eq 3) 'all compatible Xray servers must be selectable for Claude'
 $picker.SelectedItem = $nativeChoices[2]
 Assert ($picker.SelectedItem.Tag.Id -eq $nativeChoices[2].Tag.Id) 'the chosen Xray profile must remain selected in the editor'
}finally {$window.Close();$app.Shutdown()}
Remove-Item -LiteralPath $path
'PASS: server export, duplicate-free Xray import, recent catalog and selectable Claude Xray profiles.'
