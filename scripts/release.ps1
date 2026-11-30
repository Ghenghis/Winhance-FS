param(
    # Defaults to the <Version> in src/Winhance.WPF/Winhance.WPF.csproj.
    [string]$Version = '',
    [string]$Runtime = 'win-x64',
    [switch]$SkipTests,
    [switch]$UseLegacyReleaseScript
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$solution = Join-Path $repoRoot 'Winhance.sln'
$project = Join-Path $repoRoot 'src\Winhance.WPF\Winhance.WPF.csproj'

# Resolve the default version first, so the legacy script never receives an empty -Version.
if ([string]::IsNullOrWhiteSpace($Version)) {
    $Version = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
    if (-not $Version) { Write-Error "No -Version given and none found in $project"; exit 1 }
}

if ($UseLegacyReleaseScript) {
    $legacyScript = Join-Path $PSScriptRoot 'release-legacy.ps1'
    if (-not (Test-Path -LiteralPath $legacyScript)) {
        Write-Error "Legacy release script not found: $legacyScript"
        exit 1
    }

    & $legacyScript -Version $Version -SkipTests:$SkipTests
    exit $LASTEXITCODE
}

# Same names as the CI release (build-release.yml): Winhance-<arch>-FrameworkDependent-v<version>.zip
$rustTarget, $archLabel = switch ($Runtime) {
    'win-x64'   { 'x86_64-pc-windows-msvc', 'x64' }
    'win-x86'   { 'i686-pc-windows-msvc', 'x86' }
    'win-arm64' { 'aarch64-pc-windows-msvc', 'ARM64' }
    default     { Write-Error "Unsupported runtime: $Runtime"; exit 1 }
}
$publishDir = Join-Path $repoRoot 'artifacts\publish\Winhance.WPF'
$versionTag = if ($Version.StartsWith('v', [System.StringComparison]::OrdinalIgnoreCase)) { $Version } else { "v$Version" }
$versionNumber = $versionTag.Substring(1)
$assemblyVersionBase = ($versionNumber -split '-', 2)[0]
$assemblyVersionParts = @($assemblyVersionBase -split '\.')
while ($assemblyVersionParts.Count -lt 4) {
    $assemblyVersionParts += '0'
}
if ($assemblyVersionParts.Count -gt 4) {
    $assemblyVersionParts = $assemblyVersionParts[0..3]
}
$assemblyVersion = [string]::Join('.', $assemblyVersionParts)
$releaseDir = Join-Path $repoRoot ("artifacts\release\{0}" -f $versionTag)
$archivePath = Join-Path $releaseDir ("Winhance-{0}-FrameworkDependent-{1}.zip" -f $archLabel, $versionTag)
$checksumPath = "$archivePath.sha256"

# The search engine ships inside the app; build it for the target first (tests load it too).
cargo build --release --manifest-path (Join-Path $repoRoot 'src\Cargo.toml') --target $rustTarget
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
if (-not $SkipTests -or $Runtime -eq 'win-x64') {
    # Tests run on this machine's build output, which loads the host build from src\target\release,
    # so build it whenever tests run, whatever the target runtime.
    cargo build --release --manifest-path (Join-Path $repoRoot 'src\Cargo.toml')
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

if (-not $SkipTests) {
    dotnet test $solution --configuration Release --nologo --logger 'console;verbosity=normal'
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

# Publish into a clean folder so files from older builds never end up in the archive.
if (Test-Path -LiteralPath $publishDir) {
    Remove-Item -LiteralPath $publishDir -Recurse -Force
}

dotnet publish $project `
    --configuration Release `
    --runtime $Runtime `
    --self-contained false `
    --output $publishDir `
    --nologo `
    -p:RequireNexusCore=true `
    -p:Version=$versionNumber `
    -p:AssemblyVersion=$assemblyVersion `
    -p:FileVersion=$assemblyVersion `
    -p:InformationalVersion=$versionNumber
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null
if (Test-Path -LiteralPath $archivePath) {
    Remove-Item -LiteralPath $archivePath -Force
}
if (Test-Path -LiteralPath $checksumPath) {
    Remove-Item -LiteralPath $checksumPath -Force
}

Compress-Archive -Path (Join-Path $publishDir '*') -DestinationPath $archivePath -Force

if (-not (Test-Path -LiteralPath $archivePath)) {
    Write-Error "Release archive was not produced: $archivePath"
    exit 1
}

$hash = Get-FileHash -LiteralPath $archivePath -Algorithm SHA256
$archiveName = Split-Path -Leaf $archivePath
Set-Content -Path $checksumPath -Value "$($hash.Hash)  $archiveName"

Write-Host "Release archive produced: $archivePath"
Write-Host "SHA256 produced: $checksumPath"
exit 0
