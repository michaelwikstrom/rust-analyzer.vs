#Requires -PSEdition Core
#Requires -Version 7.1
[CmdletBinding()]
param ()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$fixture = Join-Path $repoRoot "_built\metadata-tests\$([guid]::NewGuid().ToString('N'))"
$scripts = Join-Path $fixture '.github\scripts'
$project = Join-Path $fixture 'src\RustAnalyzer'
[void][IO.Directory]::CreateDirectory($scripts)
[void][IO.Directory]::CreateDirectory($project)
foreach ($name in 'Set-VsixVersion.ps1', 'Sync-VsctGeneratedMetadata.ps1') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination $scripts
}
$writer = Join-Path $scripts 'Sync-VsctGeneratedMetadata.ps1'
$source = Join-Path $project 'VSCommandTable.vsct'
$output = Join-Path $project 'VSCommandTable.cs'
$table = '<CommandTable xmlns="http://schemas.microsoft.com/VisualStudio/2005-10-18/CommandTable"><Symbols><GuidSymbol name="guidOne" value="{65707791-0942-416d-9e19-3fa588d9e8d0}"><IDSymbol name="First" value="0x0010"/></GuidSymbol><GuidSymbol name="guidTwo" value="{16537f6e-cb14-44da-b087-d1387ce3bf57}"><IDSymbol name="Second" value="16"/></GuidSymbol></Symbols></CommandTable>'
[IO.File]::WriteAllText($source, $table)
& $writer
$baseline = [IO.File]::ReadAllText($output)
$timestamp = [IO.File]::GetLastWriteTimeUtc($output)
& $writer
& $writer -Check
if ([IO.File]::GetLastWriteTimeUtc($output) -ne $timestamp) { throw 'Unchanged generation rewrote output.' }
[IO.File]::WriteAllText($source, $table.Replace('First', 'Added'))
$failed = $false
try { & $writer -Check } catch { $failed = $true }
if (-not $failed -or [IO.File]::ReadAllText($output) -cne $baseline) { throw 'Check must fail on drift without writing.' }
& $writer
$changed = [IO.File]::ReadAllText($output)
if (-not $changed.Contains('int Added') -or $changed.Contains('int First')) { throw 'Generation must add and remove symbols.' }
foreach ($invalid in @(
    $table.Replace('Second', 'First'),
    $table.Replace('guidTwo', 'guidOneString'),
    $table.Replace('First', 'class'),
    $table.Replace('0x0010', 'untrusted()'),
    $table.Replace('0x0010', '2147483648'),
    $table.Replace('65707791-0942-416d-9e19-3fa588d9e8d0', 'invalid')
)) {
    [IO.File]::WriteAllText($source, $invalid)
    $failed = $false
    try { & $writer } catch { $failed = $true }
    if (-not $failed -or [IO.File]::ReadAllText($output) -cne $changed) { throw 'Malformed symbols must fail without writing.' }
}
$manifest = Join-Path $project 'source.extension.vsixmanifest'
$constants = Join-Path $project 'source.extension.cs'
[IO.File]::WriteAllText($manifest, '<PackageManifest><Identity Version="3.0.298" /></PackageManifest>')
[IO.File]::WriteAllText($constants, 'public const string Version = "3.0.298";')
$versionWriter = Join-Path $scripts 'Set-VsixVersion.ps1'
$first = & $versionWriter -BuildNumber 12
$second = & $versionWriter -BuildNumber 12
$third = & $versionWriter -BuildNumber 13
if ($first -ne '0.1.0.12' -or $second -ne $first -or $third -ne '0.1.0.13') { throw 'Version stamping is not idempotent.' }
if (-not [IO.File]::ReadAllText($manifest).Contains('Version="0.1.0.13"') -or
    -not [IO.File]::ReadAllText($constants).Contains('Version = "0.1.0.13"')) { throw 'Version outputs disagree.' }
$failed = $false
try { & $versionWriter -BuildNumber 65535 } catch { $failed = $true }
if (-not $failed) { throw 'Version writer accepted an invalid assembly component.' }
Write-Host 'Generated metadata regressions passed.'
