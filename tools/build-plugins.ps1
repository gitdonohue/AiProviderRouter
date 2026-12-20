param(
    [switch]$SkipToolCheck
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

# The plugins are WIT components compiled to wasm32-unknown-unknown. wasm-tools wraps each core
# module into a Component Model binary with no WASI imports, because the .NET Wasmtime package does
# not implement WASI resources. The compiled .wasm files are committed so normal dotnet builds and
# tests do not need Rust.
$plugins = @(
    @{
        Name = 'opencode-go-session'
        Directory = 'plugins/opencode-go-session'
        CoreName = 'opencode_go_session.wasm'
        Output = 'opencode-go-session.wasm'
    },
    @{
        Name = 'test-transform'
        Directory = 'tests/fixtures/plugins/test-transform'
        CoreName = 'aipr_test_transform.wasm'
        Output = 'test-transform.wasm'
    }
)

if (-not $SkipToolCheck) {
    foreach ($tool in @('cargo', 'rustup', 'wasm-tools')) {
        if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) {
            throw "Required tool '$tool' was not found on PATH. Run 'rustup target add wasm32-unknown-unknown' and 'cargo install wasm-tools --locked'."
        }
    }

    $targets = & rustup target list --installed 2>$null
    if ($LASTEXITCODE -ne 0 -or $targets -notcontains 'wasm32-unknown-unknown') {
        throw "The wasm32-unknown-unknown Rust target is not installed. Run 'rustup target add wasm32-unknown-unknown'."
    }
}

foreach ($plugin in $plugins) {
    $directory = Join-Path $root $plugin.Directory
    if (-not (Test-Path $directory)) {
        throw "Plugin source directory '$directory' was not found."
    }

    Write-Host "Building $($plugin.Name)..." -ForegroundColor Cyan
    Push-Location $directory
    try {
        & cargo build --release --target wasm32-unknown-unknown
        if ($LASTEXITCODE -ne 0) {
            throw "cargo build failed for $($plugin.Name)."
        }

        $core = Join-Path $directory "target/wasm32-unknown-unknown/release/$($plugin.CoreName)"
        $output = Join-Path $directory $plugin.Output
        & wasm-tools component new $core -o $output
        if ($LASTEXITCODE -ne 0) {
            throw "wasm-tools component new failed for $($plugin.Name)."
        }

        $wit = & wasm-tools component wit $output
        if ($LASTEXITCODE -ne 0) {
            throw "wasm-tools could not inspect the generated component $($plugin.Name)."
        }

        if (($wit -join "`n") -match 'wasi:') {
            throw "Component $($plugin.Name) imports a WASI interface. This router only supports plugins with the router host imports and no WASI dependencies."
        }

        $file = Get-Item $output
        $hash = (Get-FileHash $output -Algorithm SHA256).Hash.ToLowerInvariant()
        Write-Host "  $($file.Name): $($file.Length) bytes, sha256 $hash" -ForegroundColor DarkGray
    }
    finally {
        Pop-Location
    }
}

Write-Host 'Plugin components built successfully.' -ForegroundColor Green
