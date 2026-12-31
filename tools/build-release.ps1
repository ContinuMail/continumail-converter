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
$tauri = Join-Path $repo 'desktop/src-tauri'
$before = $env:CARGO_ENCODED_RUSTFLAGS
$work = Join-Path ([IO.Path]::GetTempPath()) "continumail-release-$PID"
$job = $null
$clock = [Diagnostics.Stopwatch]::StartNew()
Push-Location (Join-Path $repo 'desktop')
try {
    $env:CARGO_ENCODED_RUSTFLAGS = "--remap-path-prefix=$cargo=/cargo", "--remap-path-prefix=$repo=/_" -join [char]0x1f
    npm ci
    if ($LASTEXITCODE) { throw 'npm ci failed' }
    Write-Host "npm ci ready after $([int]$clock.Elapsed.TotalSeconds) s"
    npm run sidecar
    if ($LASTEXITCODE) { throw 'The build of the program inside the app failed' }
    Write-Host "Program inside the app ready after $([int]$clock.Elapsed.TotalSeconds) s"

    # The command-line programs are made while Rust builds the app: the two write to different folders. Among themselves they
    # share src/*/obj, so they come one after the other, and only after the sidecar, which empties those folders.
    $job = Start-ThreadJob {
        $ErrorActionPreference = 'Stop'
        foreach ($rid in 'win-x64', 'osx-arm64', 'linux-x64') {
            # The last one is checked for code that fails in a single file, because the sidecar is not. A finding stops the build.
            # NU1605 and SYSLIB0011 are what .NET itself stops for; an argument replaces that list.
            [string[]]$check = if ($rid -eq 'linux-x64') { '-p:EnableSingleFileAnalyzer=true', '-p:WarningsAsErrors=IL3000%3BIL3001%3BIL3002%3BIL3003%3BNU1605%3BSYSLIB0011' }
                     else { '-p:EnableSingleFileAnalyzer=false' }
            dotnet publish (Join-Path $using:repo 'src/Mail2Pst.Cli') -c Release -r $rid --self-contained true -p:PublishSingleFile=true `
                -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishTrimmed=false @check -o (Join-Path $using:work $rid)
            if ($LASTEXITCODE) { throw "The build for $rid failed" }
            "$rid ready after $([int]($using:clock).Elapsed.TotalSeconds) s"
        }
    }
    npx --no tauri build    # not "npm run tauri", which would make the sidecar again and empty the folders in use
    if ($LASTEXITCODE) { throw 'The build of the app failed' }
    Write-Host "App and installer ready after $([int]$clock.Elapsed.TotalSeconds) s"
    Receive-Job $job -Wait
    if ($job.State -ne 'Completed') { throw 'The command-line programs failed' }
    $installer = Get-ChildItem (Join-Path $tauri "target/release/bundle/nsis/*_${version}_x64-setup.exe")
    if (@($installer).Count -ne 1) { throw "Expected one installer of $version" }
    # Only now, so that a failed build leaves the folder empty.
    Copy-Item $installer (Join-Path $Output "ContinuMail.Converter_${version}_x64-setup.exe")
    foreach ($rid in 'win-x64', 'linux-x64', 'osx-arm64') {
        $end = if ($rid -eq 'win-x64') { '.exe' } else { '' }
        Copy-Item (Join-Path $work "$rid/Mail2Pst.Cli$end") (Join-Path $Output "mail2pst-cli-$version-$rid$end")
    }
} finally {
    if ($job) { Remove-Job $job -Force }
    $env:CARGO_ENCODED_RUSTFLAGS = $before
    Pop-Location
    if (Test-Path $work) { Remove-Item -Recurse -Force $work }
}

# The installer is compressed, so the two programs in it are checked instead.
$programs = @(Get-ChildItem (Join-Path $Output 'mail2pst-cli-*')) + (Get-Item (Join-Path $tauri 'target/release/desktop.exe'), (Join-Path $tauri 'binaries/mail2pst-cli-x86_64-pc-windows-msvc.exe'))
node (Join-Path $PSScriptRoot 'check-local-paths.mjs') $repo $HOME $cargo -- @($programs.FullName)
if ($LASTEXITCODE) { throw 'A program names a folder of this computer' }

Copy-Item (Join-Path $repo 'LICENSE'), (Join-Path $repo 'NOTICE'), (Join-Path $repo 'LICENSES-THIRD-PARTY.txt') $Output
$sums = Get-ChildItem -File $Output | Sort-Object Name | ForEach-Object { "$((Get-FileHash $_).Hash.ToLowerInvariant())  $($_.Name)" }
[IO.File]::WriteAllText((Join-Path $Output 'SHA256SUMS.txt'), ($sums -join "`n") + "`n")
Get-ChildItem $Output | Select-Object Name, Length
