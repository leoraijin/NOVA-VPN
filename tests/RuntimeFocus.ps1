$ErrorActionPreference='Stop'
if($env:RUNNER_ENVIRONMENT -ne 'github-hosted'){throw 'scope'}
Add-Type -AssemblyName PresentationFramework,PresentationCore,WindowsBase
$app=[Windows.Application]::new()
$app.ShutdownMode=[Windows.ShutdownMode]::OnExplicitShutdown
$assembly=[Reflection.Assembly]::LoadFrom((Resolve-Path 'work/candidate/NOVA VPN.exe').Path)
[Windows.Application]::ResourceAssembly=$assembly
$type=$assembly.GetType('NovaVpn.MainWindow')
$flags=[Reflection.BindingFlags]'Instance,NonPublic'
$window=[Activator]::CreateInstance($type,@($true))
$window.ShowInTaskbar=$false
$window.WindowStartupLocation='Manual'
$window.Left=-30000
$window.Top=-30000
function Elements($node){
 if($node -is [Windows.Controls.Button] -or $node -is [Windows.Controls.ScrollViewer]){$node}
 for($i=0;$i -lt [Windows.Media.VisualTreeHelper]::GetChildrenCount($node);$i++){Elements ([Windows.Media.VisualTreeHelper]::GetChild($node,$i))}
}
function Layout { $window.Dispatcher.Invoke([Action]{},[Windows.Threading.DispatcherPriority]::ApplicationIdle);$window.UpdateLayout() }
$detail=@{};$gaps=@{};$focusCount=0;$named=0;$missing=0;$checks=0;$scrolls=0
try {
 $window.Show()
 foreach($theme in 'Windows 11','Material You','One UI 9','Amber Glass',('iOS 27 '+[char]183+' Liquid Glass')){
 foreach($dark in $true,$false){
 foreach($scale in 1.0,2.0){
    $window.ConfigureSnapshot('Windows 11 Light','','','',$scale,$false)
    $state=$type.GetField('state',$flags).GetValue($window)
    $state.Visual.ThemeName=$theme
    $state.Visual.DarkMode=$dark
    $type.GetMethod('BuildShell',$flags).Invoke($window,@())|Out-Null
    foreach($page in 'home','servers','routing','settings','diagnostics','error-report','engine','workloads'){
      $type.GetMethod('Navigate',$flags).Invoke($window,@($page,$false))|Out-Null
      foreach($width in 1200,760){
        $window.Width=$width;$window.Height=690;Layout
        $controls=@(Elements $window.Content)
        $buttons=@($controls|Where-Object {$_ -is [Windows.Controls.Button] -and $_.IsEnabled -and $_.IsVisible -and $_.Focusable -and $_.IsTabStop})
        if($buttons.Count -lt 2){throw "No tab stops $page"}
        $content=$type.GetField('contentHost',$flags).GetValue($window)
        $items=@(Elements $content | Where-Object {$_ -is [Windows.Controls.Button] -and $_.IsEnabled -and $_.IsVisible -and $_.Focusable -and $_.IsTabStop})
        $start=$named;$prior=$missing
        foreach($item in $items){
          $ap=[Windows.Automation.Peers.UIElementAutomationPeer]::CreatePeerForElement($item)
          if(!$ap -or $ap.GetAutomationControlType().ToString() -ne 'Button' -or [string]::IsNullOrWhiteSpace($ap.GetName())){
            $missing++
            $why=if(!$ap){'no-peer'}elseif($ap.GetAutomationControlType().ToString() -ne 'Button'){'role-'+$ap.GetAutomationControlType().ToString()}else{'empty-name'}
            $contentType=if($null -eq $item.Content){'none'}else{$item.Content.GetType().Name}
            $tool=if($null -eq $item.ToolTip){'none'}else{'present'}
            $detail["$page $why $contentType tooltip=$tool width=$($item.Width)"]++
            continue
          }
          $named++
          if($named -eq $start+1){
            if(!$item.Focus() -or !$item.IsKeyboardFocused){throw "Content focus unavailable $page"}
            $focusCount++
          }
        }
        if($missing -gt $prior){$gaps[$page]+=$missing-$prior}; if($start -eq $named){Write-Host "HOLD no named page button $page"}
        $first=$buttons[0]
        $peer=[Windows.Automation.Peers.UIElementAutomationPeer]::CreatePeerForElement($first)
        if(!$peer -or [string]::IsNullOrWhiteSpace($peer.GetName())){throw "Missing automation name on first tab stop: $theme $page"}
        if(!$first.Focus()){throw "Focus unavailable on $page"}
        $traversal=[Windows.Input.TraversalRequest]::new([Windows.Input.FocusNavigationDirection]::Next)
        if(!$first.MoveFocus($traversal) -or $first.IsKeyboardFocused){throw "Focus stuck on $page"}
        foreach($viewer in $controls|Where-Object {$_ -is [Windows.Controls.ScrollViewer] -and $_.IsVisible -and $_.ScrollableHeight -gt 3}){
          $viewer.ScrollToBottom();Layout
          if($viewer.VerticalOffset -le 0){throw "Scroll stuck on $page"}
          $viewer.ScrollToTop();Layout;$scrolls++
        }
        $checks++
      }
    }
 }}}
 Write-Host "UIA named=$named missingOrOther=$missing contentFocus=$focusCount combinations=$checks"
 foreach($key in $detail.Keys){Write-Host "UIA detail $key n=$($detail[$key])"}; foreach($key in $gaps.Keys){Write-Host "UIA review $key count=$($gaps[$key])"}
 if($focusCount -ne 320 -or $checks -ne 320 -or $missing){throw "Incomplete content accessibility"}
 if(!$scrolls){throw 'No dynamic scrolling'}
 Write-Host "PASS: $checks live focus and resize combinations; $scrolls scroll checks"
}finally{$window.Close();$app.Shutdown()}
