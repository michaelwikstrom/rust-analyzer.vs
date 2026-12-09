#Requires -PSEdition Core
#Requires -Version 7.1
[CmdletBinding()]
param ([Parameter(Mandatory)][string] $OutputDirectory)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..'))
$projectRoot = Join-Path $repoRoot 'src\RustAnalyzer'
$templatesRoot = Join-Path $projectRoot 'Templates'
$destination = [IO.Path]::GetFullPath($OutputDirectory)
$ownedRoot = [IO.Path]::GetFullPath((Join-Path $projectRoot 'obj')) + [IO.Path]::DirectorySeparatorChar
if (-not $destination.StartsWith($ownedRoot, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Template archives must be built beneath $ownedRoot."
}
[void][IO.Directory]::CreateDirectory($destination)
[xml]$manifest = [IO.File]::ReadAllText((Join-Path $projectRoot 'source.extension.vsixmanifest'))
$version = ([version]$manifest.PackageManifest.Metadata.Identity.Version).ToString(4)
$wizardAssembly = "RustAnalyzer, Version=$version, Culture=neutral, PublicKeyToken=null"
$shared = Join-Path $templatesRoot 'Shared'
$outputs = @{
    Console = '$cargoname$.exe'
    Library = 'lib$cargoname$.rlib'
    Workspace = '$cargoname$_app.exe'
}

foreach ($kind in @('Console', 'Library', 'Workspace')) {
    $source = Join-Path $templatesRoot $kind
    $files = @(Get-ChildItem -LiteralPath $source -Recurse -File)
    $sourceItems = @($files | Where-Object Extension -In '.rs', '.toml' | ForEach-Object {
        $relative = [IO.Path]::GetRelativePath($source, $_.FullName)
        '<None Include="' + $relative + '" />'
    }) -join "`r`n    "
    $debugger = if ($kind -eq 'Library') { '' } else {
        '<LocalDebuggerCommand>$(NMakeOutput)</LocalDebuggerCommand>' +
        '<LocalDebuggerWorkingDirectory>$(ProjectDir)</LocalDebuggerWorkingDirectory>' +
        '<DebuggerFlavor>WindowsLocalDebugger</DebuggerFlavor>' +
        '<LocalDebuggerDebuggerType>NativeOnly</LocalDebuggerDebuggerType>'
    }
    $zipPath = Join-Path $destination "Rust$kind.zip"
    $stream = [IO.File]::Open($zipPath, [IO.FileMode]::Create)
    $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create)
    try {
        $inputs = @($files | ForEach-Object {
            [pscustomobject]@{ Path = $_.FullName; Name = [IO.Path]::GetRelativePath($source, $_.FullName).Replace('\', '/') }
        })
        $inputs += @(Get-ChildItem -LiteralPath $shared -File -Force | ForEach-Object {
            [pscustomobject]@{ Path = $_.FullName; Name = $_.Name }
        })
        $inputs += [pscustomobject]@{ Path = (Join-Path $projectRoot 'Resources\Rust.png'); Name = 'Rust.png' }
        foreach ($inputFile in $inputs | Sort-Object Name) {
            $entry = $archive.CreateEntry($inputFile.Name, [IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
            $entryStream = $entry.Open()
            try {
                if ($inputFile.Name.EndsWith('.png')) {
                    $bytes = [IO.File]::ReadAllBytes($inputFile.Path)
                } else {
                    $content = [IO.File]::ReadAllText($inputFile.Path)
                    $content = $content.Replace('$wizardassembly$', $wizardAssembly)
                    $content = $content.Replace('$outputname$', $outputs[$kind])
                    $content = $content.Replace('$debuggerproperties$', $debugger)
                    $content = $content.Replace('$sourceitems$', $sourceItems)
                    $content = $content.Replace("`r`n", "`n").Replace("`n", "`r`n")
                    $encoding = [Text.UTF8Encoding]::new($inputFile.Name.EndsWith('.rs'))
                    $bytes = $encoding.GetPreamble() + $encoding.GetBytes($content)
                }
                $entryStream.Write($bytes, 0, $bytes.Length)
            } finally { $entryStream.Dispose() }
        }
    } finally { $archive.Dispose(); $stream.Dispose() }
    Write-Host "Built template: $zipPath"
}
