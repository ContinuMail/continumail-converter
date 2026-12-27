# SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Builds every file of a release into an empty folder: the Windows installer, the command-line programs, the licence
# files and SHA256SUMS.txt. Stops when a program names a folder of this computer.
#   pwsh tools/build-release.ps1 -Output C:\release-0.4.1
param([Parameter(Mandatory)][string]$Output)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$version = ([xml](Get-Content -Raw (Join-Path $repo 'src/Mail2Pst.Cli/Mail2Pst.Cli.csproj'))).Project.PropertyGroup.Version | Select-Object -First 1
if ((Test-Path $Output) -and (Get-ChildItem -Force $Output)) { throw "$Output is not empty" }
$Output = (New-Item -ItemType Directory -Force $Output).FullName

# Rust writes the folder of each source file into the program. .NET does the same, see Directory.Build.props.
$cargo = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { Join-Path $HOME '.cargo' }
$before = $env:CARGO_ENCODED_RUSTFLAGS
Push-Location (Join-Path $repo 'desktop')
try {
    $env:CARGO_ENCODED_RUSTFLAGS = "--remap-path-prefix=$cargo=/cargo", "--remap-path-prefix=$repo=/_" -join [char]0x1f
    npm ci
    if ($LASTEXITCODE) { throw 'npm ci failed' }
    npm run tauri build
    if ($LASTEXITCODE) { throw 'The build of the app failed' }
} finally {
    $env:CARGO_ENCODED_RUSTFLAGS = $before
    Pop-Location
}
$tauri = Join-Path $repo 'desktop/src-tauri'
$installer = Get-ChildItem (Join-Path $tauri "target/release/bundle/nsis/*_${version}_x64-setup.exe")
if (@($installer).Count -ne 1) { throw "Expected one installer of $version" }
Copy-Item $installer (Join-Path $Output "ContinuMail.Converter_${version}_x64-setup.exe")

$work = Join-Path ([IO.Path]::GetTempPath()) "continumail-release-$PID"
try {
    foreach ($rid in 'win-x64', 'linux-x64', 'osx-arm64') {
        dotnet publish (Join-Path $repo 'src/Mail2Pst.Cli') -c Release -r $rid --self-contained true -p:PublishSingleFile=true `
            -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishTrimmed=false -o (Join-Path $work $rid)
        if ($LASTEXITCODE) { throw "The build for $rid failed" }
        $end = if ($rid -eq 'win-x64') { '.exe' } else { '' }
        Copy-Item (Join-Path $work "$rid/Mail2Pst.Cli$end") (Join-Path $Output "mail2pst-cli-$version-$rid$end")
    }
} finally { if (Test-Path $work) { Remove-Item -Recurse -Force $work } }

# The installer is compressed, so the two programs in it are checked instead.
$programs = @(Get-ChildItem (Join-Path $Output 'mail2pst-cli-*')) + (Get-Item (Join-Path $tauri 'target/release/desktop.exe'), (Join-Path $tauri 'binaries/mail2pst-cli-x86_64-pc-windows-msvc.exe'))
node (Join-Path $PSScriptRoot 'check-local-paths.mjs') $repo $HOME $cargo -- @($programs.FullName)
if ($LASTEXITCODE) { throw 'A program names a folder of this computer' }

Copy-Item (Join-Path $repo 'LICENSE'), (Join-Path $repo 'NOTICE'), (Join-Path $repo 'LICENSES-THIRD-PARTY.txt') $Output
$sums = Get-ChildItem -File $Output | Sort-Object Name | ForEach-Object { "$((Get-FileHash $_).Hash.ToLowerInvariant())  $($_.Name)" }
[IO.File]::WriteAllText((Join-Path $Output 'SHA256SUMS.txt'), ($sums -join "`n") + "`n")
Get-ChildItem $Output | Select-Object Name, Length
