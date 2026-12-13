<#
.SYNOPSIS
  Plan D1: regenerates src/nexus_core/src/search/windows_ai.rs, the Rust bindings of Windows' newer text recognition
  (Microsoft.Windows.AI.Imaging.TextRecognizer) and the types it needs.

.DESCRIPTION
  Those APIs are part of the Windows App SDK, not of Windows, so the windows crate has no bindings for them. This script
  downloads the Microsoft.WindowsAppSDK.AI NuGet package (only its .winmd metadata is used, nothing of it ships),
  builds windows-bindgen (the same version as the windows crate the engine uses) in a scratch folder, and writes the
  bindings for the listed types only. Everything is done in a new temporary folder that is deleted at the end.

  usage: pwsh scripts/gen_windows_ai_bindings.ps1 [-AiVersion 1.8.79]
#>
param(
    [string]$AiVersion = '1.8.79',
    [string]$BindgenVersion = '0.58.0'
)
$ErrorActionPreference = 'Stop'

$repo = Split-Path -Parent $PSScriptRoot
$out = Join-Path $repo 'src/nexus_core/src/search/windows_ai.rs'
$work = Join-Path ([IO.Path]::GetTempPath()) ('winhance-windows-ai-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $work | Out-Null
try {
    $nupkg = Join-Path $work 'ai.zip'
    $url = "https://api.nuget.org/v3-flatcontainer/microsoft.windowsappsdk.ai/$AiVersion/microsoft.windowsappsdk.ai.$AiVersion.nupkg"
    Invoke-WebRequest -Uri $url -OutFile $nupkg -UseBasicParsing
    $metadata = New-Item -ItemType Directory (Join-Path $work 'metadata')
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($nupkg)
    try {
        foreach ($e in $zip.Entries | Where-Object { $_.FullName -like 'metadata/*.winmd' }) {
            [IO.Compression.ZipFileExtensions]::ExtractToFile($e, (Join-Path $metadata $e.Name), $true)
        }
    }
    finally { $zip.Dispose() }

    $gen = New-Item -ItemType Directory (Join-Path $work 'gen')
    New-Item -ItemType Directory (Join-Path $gen 'src') | Out-Null
    Set-Content (Join-Path $gen 'Cargo.toml') "[package]`nname = `"gen`"`nversion = `"0.1.0`"`nedition = `"2021`"`n[dependencies]`nwindows-bindgen = `"=$BindgenVersion`"`n[workspace]`n"
    Set-Content (Join-Path $gen 'src/main.rs') 'fn main() { let a: Vec<String> = std::env::args().skip(1).collect(); match windows_bindgen::bindgen(a) { Ok(s) => println!("{s}"), Err(e) => { eprintln!("{e}"); std::process::exit(1) } } }'
    cargo build --release --quiet --manifest-path (Join-Path $gen 'Cargo.toml')
    if ($LASTEXITCODE -ne 0) { throw 'windows-bindgen did not build' }

    $types = @(
        'Microsoft.Graphics.Imaging.ImageBuffer', 'Microsoft.Graphics.Imaging.IImageBuffer',
        'Microsoft.Graphics.Imaging.IImageBufferStatics', 'Microsoft.Graphics.Imaging.ImageBufferPixelFormat',
        'Microsoft.Windows.AI.Imaging.TextRecognizer', 'Microsoft.Windows.AI.Imaging.ITextRecognizer',
        'Microsoft.Windows.AI.Imaging.ITextRecognizerStatics', 'Microsoft.Windows.AI.Imaging.RecognizedText',
        'Microsoft.Windows.AI.Imaging.IRecognizedText', 'Microsoft.Windows.AI.Imaging.RecognizedLine',
        'Microsoft.Windows.AI.Imaging.IRecognizedLine', 'Microsoft.Windows.AI.Imaging.RecognizedWord',
        'Microsoft.Windows.AI.Imaging.IRecognizedWord', 'Microsoft.Windows.AI.Imaging.RecognizedTextBoundingBox',
        'Microsoft.Windows.AI.Imaging.RecognizedLineStyle', 'Microsoft.Windows.AI.AIFeatureReadyState',
        'Microsoft.Windows.AI.AIFeatureReadyResult', 'Microsoft.Windows.AI.IAIFeatureReadyResult',
        'Microsoft.Windows.AI.IAIFeatureReadyResult2', 'Microsoft.Windows.AI.AIFeatureReadyResultState'
    )
    $winmds = Get-ChildItem $metadata -Filter '*.winmd' | ForEach-Object FullName
    $raw = Join-Path $work 'windows_ai.rs'
    & (Join-Path $gen 'target/release/gen.exe') --in @winmds --out $raw --filter @types
    if ($LASTEXITCODE -ne 0) { throw 'windows-bindgen failed' }

    $header = @(
        "// Plan D1: Rust bindings of Windows' newer text recognition (Microsoft.Windows.AI.Imaging.TextRecognizer) and what it",
        "// needs (Microsoft.Graphics.Imaging.ImageBuffer, Microsoft.Windows.AI.AIFeatureReadyState), part of the Windows App",
        "// SDK, not of Windows. Generated, not edited: scripts/gen_windows_ai_bindings.ps1 (windows-bindgen $BindgenVersion, from",
        "// the .winmd metadata of the Microsoft.WindowsAppSDK.AI $AiVersion NuGet package). Used by ocr_ai.rs only."
    )
    Set-Content -Path $out -Value (($header -join "`n") + "`n" + (Get-Content $raw -Raw)) -NoNewline -Encoding utf8NoBOM
    rustfmt --edition 2021 $out  # as cargo fmt leaves it (CI checks the formatting)
    Write-Host "Wrote $out"
}
finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
