param([Parameter(Mandatory=$true)][string]$AssemblyPath)
$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom([IO.Path]::GetFullPath($AssemblyPath))
$service = $assembly.GetType('NovaVpn.ReleaseNotesService', $true)
$flags = [Reflection.BindingFlags]'Public,Static'
$current = $service.GetProperty('CurrentVersion', $flags).GetValue($null, $null)
$currentText = $current.ToString(3)

if (-not $service.GetMethod('HasNotesFor', $flags).Invoke($null, @($current))) {
    throw "Release notes are missing for the current app version $currentText."
}

$getPending = $service.GetMethod('GetPendingNotes', $flags)
$allNotes = $getPending.Invoke($null, [object[]]@($null, $current))
if ($allNotes.Count -lt 1) { throw 'A fresh upgrade should have at least one release note entry.' }
if ($allNotes[$allNotes.Count - 1].Version.ToString(3) -ne $currentText) {
    throw 'The current version release note is not included last in the pending notes.'
}

$seenCurrent = $getPending.Invoke($null, [object[]]@($currentText, $current))
if ($seenCurrent.Count -ne 0) { throw 'Release notes should not reappear after the current version was acknowledged.' }

$previous = if ($allNotes.Count -gt 1) { $allNotes[$allNotes.Count - 2].Version } else { [Version]::new(0, 0, 0) }
$afterPrevious = $getPending.Invoke($null, [object[]]@($previous.ToString(3), $current))
if ($afterPrevious.Count -ne 1 -or $afterPrevious[0].Version.ToString(3) -ne $currentText) {
    throw 'Only versions newer than the last-seen release should be shown.'
}

# Pinned history, independent of the assembly version after the next release.
$has = $service.GetMethod('HasNotesFor', $flags)
foreach ($v in '2.6.35','2.6.35.0','2.6.36','2.6.36.0') {
    $target = [Version]$v
    if (!$has.Invoke($null, @($target))) { throw "Missing $v" }
    $history = $getPending.Invoke($null, [object[]]@($null, $target))
    if ($history[-1].Version.ToString(3) -ne $target.ToString(3)) { throw "Upper bound $v" }
    foreach ($bad in '', 'invalid', '2.6', '2.6.-1') {
        $fallback = $getPending.Invoke($null, [object[]]@($bad, $target))
        if ($fallback.Count -ne $history.Count) { throw "Malformed marker lost history for $v" }
    }
    foreach ($seen in $target.ToString(3), ($target.ToString(3)+'.0'), '2.6.37', '2.6.37.0') {
        if ($getPending.Invoke($null, [object[]]@($seen, $target)).Count) { throw "Repeated notes for $seen -> $v" }
    }
}
foreach ($seen in '2.6.35','2.6.35.0') {
    foreach ($v in '2.6.36','2.6.36.0') {
        $delta = $getPending.Invoke($null, [object[]]@($seen, [Version]$v))
        if ($delta.Count -ne 1 -or $delta[0].Version.ToString(3) -ne '2.6.36') { throw "Upgrade $seen -> $v" }
    }
}
foreach ($unknown in $null, [Version]'2.6', [Version]'2.6.36.1') {
    if ($has.Invoke($null, [object[]]@(,$unknown))) { throw "Unexpected note for $unknown" }
}

$stateStore = $assembly.GetType('NovaVpn.StateStore', $true)
$createDefault = $stateStore.GetMethod('CreateDefault', [Reflection.BindingFlags]'NonPublic,Static')
$freshState = $createDefault.Invoke($null, @())
$marker = $freshState.GetType().GetField('LastSeenReleaseNotesVersion').GetValue($freshState)
if ($marker -ne $currentText) { throw 'A fresh install should start with the current release marker and not show historical updates.' }

Write-Output "PASS: release notes exist for $currentText, unseen notes are filtered, seen notes stay dismissed, and new installs do not receive an upgrade popup."
