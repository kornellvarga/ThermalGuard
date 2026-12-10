# Builds bin\ThermalGuard.exe against .NET Framework 4.8 (part of Windows 11, nothing to install for the user).
# Needs any .NET SDK for the C# compiler only. -Out bin-dev builds a copy for tests while the widget runs from bin.
param([string]$Out = 'bin')
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$fw = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
$csc = Get-ChildItem "$env:ProgramFiles\dotnet\sdk\*\Roslyn\bincore\csc.dll" |
    Sort-Object { [version](($_.Directory.Parent.Parent.Name) -replace '-.*$', '') } -Descending |
    Select-Object -First 1
if (-not $csc) { throw 'No .NET SDK found (needed for the C# compiler).' }

if (-not (Test-Path "$root\icon.ico")) { & "$root\tools\make_icon.ps1" }
New-Item -ItemType Directory -Force "$root\$Out" | Out-Null
$refs = 'mscorlib', 'System', 'System.Core', 'System.Drawing', 'System.Windows.Forms', 'System.Security', 'Microsoft.CSharp', 'System.Web.Extensions' | ForEach-Object { "-r:$fw\$_.dll" }
# The webcam glance (src\Look.cs) uses Windows Runtime APIs: the Windows SDK's union metadata plus the .NET facades.
$winmd = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\UnionMetadata\10.*\Windows.winmd" |
    Sort-Object { [version]$_.Directory.Name } -Descending | Select-Object -First 1
if (-not $winmd) { throw 'No Windows 10/11 SDK found (needed for Windows.winmd).' }
$refs += "-r:$($winmd.FullName)"
$refs += 'System.Runtime.WindowsRuntime', 'System.Runtime.InteropServices.WindowsRuntime', 'System.Runtime', 'System.Threading.Tasks', 'System.ObjectModel' |
    ForEach-Object { if (Test-Path "$fw\$_.dll") { "-r:$fw\$_.dll" } else { "-r:$fw\Facades\$_.dll" } }
$sources = (Get-ChildItem "$root\src\*.cs").FullName
& dotnet $csc.FullName -nologo -noconfig -nostdlib+ -target:winexe -platform:x64 -optimize+ -langversion:7.3 `
    "-out:$root\$Out\ThermalGuard.exe" "-win32manifest:$root\app.manifest" "-win32icon:$root\icon.ico" @refs @sources
if ($LASTEXITCODE -ne 0) { throw "Build failed ($LASTEXITCODE)" }
Copy-Item "$root\app.config" "$root\$Out\ThermalGuard.exe.config" -Force
Get-Item "$root\$Out\ThermalGuard.exe" | Select-Object FullName, Length, LastWriteTime
