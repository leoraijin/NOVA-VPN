param([Parameter(Mandatory=$true)][string]$AssemblyPath)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName PresentationFramework,PresentationCore,WindowsBase
$app = [Windows.Application]::new()
$app.ShutdownMode = [Windows.ShutdownMode]::OnExplicitShutdown
$assembly = [Reflection.Assembly]::LoadFrom([IO.Path]::GetFullPath($AssemblyPath))
[Windows.Application]::ResourceAssembly = $assembly
$type = $assembly.GetType('NovaVpn.MainWindow')
$instance = [Reflection.BindingFlags]'Instance,NonPublic'
$window = [Activator]::CreateInstance($type,@($true))
function Build-Type([string]$name,[object[]]$arguments) {
    $target = $assembly.GetType("NovaVpn.$name")
    [Activator]::CreateInstance($target,$instance,$null,$arguments,[Globalization.CultureInfo]::InvariantCulture)
}
function Parse-Enum([string]$name,[string]$value) {
    [Enum]::Parse($assembly.GetType("NovaVpn.$name"),$value)
}
try {
    $state = $type.GetField('state',$instance).GetValue($window)
    $snapshot = Build-Type 'VpnOnlySnapshot' @((Parse-Enum 'VpnOnlyStatus' 'Protected'), 'HTTPS', [string[]]@('C:\Program Files\Claude\Claude.exe'), [int]0, $true)
    $address = Build-Type 'ClaudeExitAddress' @('8.8.8.8','US',[Net.Sockets.AddressFamily]::InterNetwork)
    $pin = Build-Type 'ClaudeExitPin' @([Guid]::NewGuid(),$address,$null)
    $emptyHistory = [Array]::CreateInstance($assembly.GetType('NovaVpn.ClaudeExitPin'),0)
    $control = Build-Type 'ClaudeControlState' @($true,$true,$snapshot,(Parse-Enum 'ClaudeExitStatus' 'Verified'),$pin,$pin,$emptyHistory,[DateTime]::UtcNow,[int]49171)
    $reply = Build-Type 'ClaudeControlReply' @([Guid]::NewGuid(),[long]1,$control,'')
    $type.GetField('claudeReply',$instance).SetValue($window,$reply)
    $count = 0
    foreach ($theme in $assembly.GetType('NovaVpn.ThemePalette').GetField('ThemeNames').GetValue($null)) {
        $state.Visual.LoadThemeSettings($theme)
        foreach ($dark in @($false,$true)) {
        $state.Visual.DarkMode = $dark
        $type.GetMethod('ApplyVisualPalette',$instance).Invoke($window,@()) | Out-Null
        foreach ($scale in @(1.0,1.35)) {
            $state.Visual.TextScale = $scale
            $type.GetField('claudeExpanded',$instance).SetValue($window,$false)
            $card = $type.GetMethod('BuildClaudeCard',$instance).Invoke($window,@())
            $card.Measure([Windows.Size]::new(380,[double]::PositiveInfinity))
            $card.Arrange([Windows.Rect]::new(0,0,380,$card.DesiredSize.Height))
            $layout = $card.Child.Children
            if ($layout[0].Children[0].Children[0].Text -ne 'Режим Claude' -or
                $layout[0].Children[0].Children[1].Text -notmatch '8\.8\.8\.8') { throw "Claude status missing under $theme" }
            if ($layout[0].Children[1].Content.Name -ne 'ClaudeModeToggle' -or !$layout[0].Children[1].Content.IsEnabled) {
                throw "Claude mode switch unavailable under $theme"
            }
            if ($layout[1].IsExpanded) { throw "Claude card should start collapsed under $theme" }
            $layout[1].IsExpanded = $true
            $card.Measure([Windows.Size]::new(380,[double]::PositiveInfinity))
            $card.Arrange([Windows.Rect]::new(0,0,380,$card.DesiredSize.Height))
            if ($layout[1].Content.Children[0].Text -notmatch '8\.8\.8\.8' -or
                $layout[1].Content.Children[1].Text -notmatch 'Claude\.exe') { throw "Claude expanded details missing under $theme" }
            $count++
        }
        }
    }
    "PASS: $count scoped Claude card checks across current themes and text scales."
} finally {
    $window.Close()
    $app.Shutdown()
}
