param([Parameter(Mandatory)][ValidateSet('Seed','Verify')][string]$Mode)
$ErrorActionPreference='Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'Only run this synthetic migration test on a disposable GitHub runner.'
}
$exe=Join-Path $env:ProgramW6432 'NOVA VPN\NOVA VPN.exe'
$expected=([Version](Get-Item -LiteralPath $exe).VersionInfo.FileVersion).ToString(3)
if (($Mode -eq 'Seed' -and $expected -ne '2.6.34') -or
    ($Mode -eq 'Verify' -and [Version]$expected -le [Version]'2.6.34')) {
    throw 'Wrong installed version in profile upgrade test'
}
Add-Type -AssemblyName WindowsBase,PresentationCore,PresentationFramework,System.Web.Extensions
$null=[Reflection.Assembly]::LoadFrom($exe)
if($Mode -eq 'Seed'){
    if(Test-Path -LiteralPath ([NovaVpn.StateStore]::StatePath)){throw 'Expected empty test state'}
    $s=[NovaVpn.StateStore]::CreateEphemeral()
    $p=[NovaVpn.LinkParser]::ParseSingle('vless://11111111-2222-4333-8444-555555555555@legacy.invalid:443?security=tls&type=tcp#fixture')
    $s.Profiles.Add($p)
    $s.SelectedProfileId=$p.Id
    $s.Routing.DirectDomains.Add('legacy-route.invalid')
    [NovaVpn.StateStore]::Save($s)
}
$read=[NovaVpn.StateStore]::Load()
if ($read.Profiles.Count -ne 1 -or $read.Profiles[0].Server -ne 'legacy.invalid' -or
    $read.SelectedProfileId -ne $read.Profiles[0].Id -or
    $read.Routing.DirectDomains -notcontains 'legacy-route.invalid') { throw 'Synthetic profile or route did not survive' }
Write-Host "Verified synthetic selected profile and direct domain in $expected"
