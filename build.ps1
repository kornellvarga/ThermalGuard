# Builds bin\ThermalGuard.exe against .NET Framework 4.8 (part of Windows 11, nothing to install for the user).
# Needs any .NET SDK for the C# compiler only.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$csc = Get-ChildItem "$env:ProgramFiles\dotnet\sdk\*\Roslyn\bincore\csc.dll" |
    Sort-Object { [version](($_.Directory.Parent.Parent.Name) -replace '-.*$', '') } -Descending |
    Select-Object -First 1
if (-not $csc) { throw 'No .NET SDK found (needed for the C# compiler).' }

if (-not (Test-Path "$root\icon.ico")) { & "$root\tools\make_icon.ps1" }
New-Item -ItemType Directory -Force "$root\bin" | Out-Null
$refs = 'mscorlib', 'System', 'System.Core', 'System.Drawing', 'System.Windows.Forms' | ForEach-Object { "-r:$fw\$_.dll" }
$sources = (Get-ChildItem "$root\src\*.cs").FullName
& dotnet $csc.FullName -nologo -noconfig -nostdlib+ -target:winexe -platform:x64 -optimize+ -langversion:7.3 `
    "-out:$root\bin\ThermalGuard.exe" "-win32manifest:$root\app.manifest" "-win32icon:$root\icon.ico" @refs @sources
if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)" }
Copy-Item "$root\app.config" "$root\bin\ThermalGuard.exe.config" -Force
Get-Item "$root\bin\ThermalGuard.exe" | Select-Object FullName, Length, LastWriteTime
