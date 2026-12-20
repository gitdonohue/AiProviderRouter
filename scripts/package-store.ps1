param(
    [string]$Output = (Join-Path $PSScriptRoot "..\publish\store"),
    [string]$Configuration = "Release",
    [switch]$NoRestore
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
if ([System.IO.Path]::IsPathRooted($Output)) {
    $Output = [System.IO.Path]::GetFullPath($Output)
} else {
    $Output = [System.IO.Path]::GetFullPath((Join-Path $root $Output))
}

$appRoot = Join-Path $root "src\AiProviderRouter.App"
$appProject = Join-Path $appRoot "AiProviderRouter.App.csproj"
$manifestPath = Join-Path $appRoot "Package.appxmanifest"

[xml]$manifest = Get-Content $manifestPath -Raw
$identity = $manifest.Package.Identity
if ($identity.Name -match 'Placeholder' -or $identity.Publisher -match 'Placeholder') {
    throw "Package.appxmanifest still has a placeholder identity. Reserve the app in Partner Center, then update the identity, publisher and display name in $manifestPath."
}
if ($identity.Version -notmatch '^\d+\.\d+\.\d+\.0$') {
    throw "Store package version '$($identity.Version)' must have a zero fourth component (for example 1.0.0.0)."
}

$vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) {
    throw "vswhere.exe was not found. Install Visual Studio with the Windows application development workload."
}
$msbuild = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -find "MSBuild\**\Bin\amd64\MSBuild.exe" |
    Select-Object -First 1
if (-not $msbuild) {
    throw "64-bit MSBuild was not found. Install the .NET desktop development workload in Visual Studio."
}

if (Test-Path $Output) {
    Remove-Item $Output -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $Output | Out-Null

# Drop previously bundled bits so a disabled symbol package cannot linger in the upload.
$uploadDir = Join-Path $appRoot "bin\x64\$Configuration\net11.0-windows10.0.19041.0\win-x64\Upload"
if (Test-Path $uploadDir) {
    Remove-Item $uploadDir -Recurse -Force
}

$appxDir = $Output.TrimEnd("\") + "\"
$testDir = Join-Path $Output "Test"
$parameters = @(
    $appProject,
    "/p:Configuration=$Configuration",
    "/p:Platform=x64",
    "/p:WindowsPackageType=MSIX",
    "/p:SelfContained=true",
    "/p:AppxBundle=Always",
    "/p:AppxBundlePlatforms=x64",
    "/p:AppxPackageDir=$appxDir",
    "/p:AppxPackageTestDir=$testDir",
    "/p:UapAppxPackageBuildMode=StoreUpload",
    "/p:GenerateAppxPackageOnBuild=true",
    "/p:AppxPackageSigningEnabled=false",
    "/p:AppxSymbolPackageEnabled=false"
)
if (-not $NoRestore) {
    $parameters = @("/restore") + $parameters
}

Write-Host "Building Store package $($identity.Version) for $($identity.Name)"
& $msbuild @parameters
if ($LASTEXITCODE -ne 0) {
    throw "MSBuild failed with exit code $LASTEXITCODE."
}

$package = Get-ChildItem $Output -File -Filter "*.msixupload" |
    Sort-Object LastWriteTime -Descending |
    Select-Object -First 1
if (-not $package) {
    throw "No .msixupload package was produced in $Output."
}

$hash = (Get-FileHash $package.FullName -Algorithm SHA256).Hash
Write-Host ""
Write-Host "Store package: $($package.FullName)"
Write-Host "Size:          $([math]::Round($package.Length / 1MB, 2)) MB"
Write-Host "SHA-256:       $hash"
Write-Host "Upload this .msixupload on the Partner Center Packages page for the first submission (msstore publish handles later updates)."
