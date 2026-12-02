#Requires -Version 7.0
param([ValidateSet('x64','arm64')][string]$Architecture='x64')
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$root = Split-Path $PSScriptRoot
$dependencies = Join-Path $root 'artifacts/dependencies'
$archive = Join-Path $dependencies 'zig-0.15.2.zip'
$compiler = Join-Path $dependencies 'zig-x86_64-windows-0.15.2/zig.exe'
if (!(Test-Path -LiteralPath $compiler)) {
    New-Item -ItemType Directory -Force -Path $dependencies | Out-Null
    if (!(Test-Path -LiteralPath $archive)) {
        Invoke-WebRequest 'https://ziglang.org/download/0.15.2/zig-x86_64-windows-0.15.2.zip' -OutFile $archive
    }
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne '3A0ED1E8799A2F8CE2A6E6290A9FF22E6906F8227865911FB7DDEDC3CC14CB0C') {
        throw 'The Shell extension compiler did not match its pinned SHA-256.'
    }
    Expand-Archive -LiteralPath $archive -DestinationPath $dependencies -Force
}
$version = ([xml](Get-Content (Join-Path $root 'src/FilePoint.Windows/FilePoint.Windows.csproj') -Raw)).Project.PropertyGroup.Version
$target = if ($Architecture -eq 'arm64') { 'aarch64-windows-gnu' } else { 'x86_64-windows-gnu' }
$buildDir = Join-Path $root "artifacts/shell/$Architecture"
New-Item -ItemType Directory -Force -Path $buildDir | Out-Null
$output = Join-Path $buildDir "FilePoint.Shell.$version.dll"
& $compiler c++ -shared -target $target -std=c++17 -O2 -Wno-dll-attribute-on-redeclaration (Join-Path $root 'src/FilePoint.Shell/RecycleFolder.cpp') -o $output -lole32 -luuid -lshell32 -lcomctl32 -luxtheme -ladvapi32 -luser32 -lgdi32
$reader = [IO.BinaryReader]::new([IO.File]::OpenRead($output))
try {
    if ($reader.ReadUInt16() -ne 0x5a4d) { throw 'The Shell library is not a Windows PE image.' }
    $reader.BaseStream.Position = 0x3c
    $reader.BaseStream.Position = $reader.ReadInt32() + 4
    $expectedMachine = if ($Architecture -eq 'arm64') { 0xaa64 } else { 0x8664 }
    if ($reader.ReadUInt16() -ne $expectedMachine) { throw 'The Shell library has the wrong architecture.' }
}
finally { $reader.Dispose() }
Copy-Item -LiteralPath $output -Destination (Join-Path $root "src/FilePoint.Windows/Assets/FilePoint.Shell.$version.dll") -Force
& $compiler c++ -target $target -std=c++17 -O2 -municode (Join-Path $root 'tests/ShellLifetime.cpp') -o (Join-Path $root "artifacts/FilePoint-Shell-Test-$Architecture.exe") -lole32 -luuid -lshell32 -ladvapi32 -luser32
