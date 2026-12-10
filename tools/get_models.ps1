# Fetches the two body models the away check uses (once), checks them, and unpacks them to models\.
# Both come from OpenMMLab's own server (rtmlib's model zoo). They stay on this PC: models\ is git-ignored and the
# weights are never committed or pushed (their licence beyond the Apache-2.0 code is not confirmed).
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$models = Join-Path $root 'models'
$dl = Join-Path $models 'dl'
New-Item -ItemType Directory -Force $dl | Out-Null
$base = 'https://download.openmmlab.com/mmpose/v1/projects/rtmposev1/onnx_sdk/'
$want = @(
    @{ Zip = 'yolox_nano_8xb8-300e_humanart-40f6f0d0.zip'; Sha = 'cd4fbef13d5325fb550e06ac70c8dc06b082f206ea24abc5bc4b1e60652a2596'; As = 'person.onnx'; Sample = $true },
    @{ Zip = 'rtmpose-t_simcc-body7_pt-body7_420e-256x192-026a1439_20230504.zip'; Sha = '937003a70832d9cc34ea16927f504792f3133e92dda1b9c626236bbbe9e805cb'; As = 'body.onnx'; Sample = $false }
)
Add-Type -AssemblyName System.IO.Compression.FileSystem
foreach ($m in $want) {
    $zip = Join-Path $dl $m.Zip
    if (-not (Test-Path $zip)) {
        Write-Host "Downloading $($m.Zip)"
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        (New-Object Net.WebClient).DownloadFile($base + $m.Zip, $zip)
    }
    $sha = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($sha -ne $m.Sha) { Remove-Item $zip; throw "$($m.Zip): SHA-256 $sha is not the expected $($m.Sha); deleted" }
    $z = [IO.Compression.ZipFile]::OpenRead($zip)
    try {
        foreach ($e in $z.Entries) {
            if ($e.Name -eq 'end2end.onnx') { [IO.Compression.ZipFileExtensions]::ExtractToFile($e, (Join-Path $models $m.As), $true) }
            if ($m.Sample -and $e.Name -eq 'output_onnxruntime.jpg') { [IO.Compression.ZipFileExtensions]::ExtractToFile($e, (Join-Path $models 'sample_person.jpg'), $true) }
        }
    } finally { $z.Dispose() }
}
Get-ChildItem $models -File | Select-Object Name, Length
