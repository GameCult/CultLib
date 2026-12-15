param(
  [string] $Configuration = "Release",
  [string] $OutputDirectory = "artifacts\cultnet-quic-native\win-x64"
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$manifestPath = Join-Path $repoRoot "packages\cultnet-quic\Cargo.toml"
$outputRoot = if ([IO.Path]::IsPathRooted($OutputDirectory)) {
  $OutputDirectory
} else {
  Join-Path $repoRoot $OutputDirectory
}

$isRelease = $Configuration -ieq "Release"
$profileDir = if ($isRelease) { "release" } else { "debug" }

$prevRustFlags = $env:RUSTFLAGS
try {
  $staticCrtFlag = "-C target-feature=+crt-static"
  if ([string]::IsNullOrWhiteSpace($prevRustFlags)) {
    $env:RUSTFLAGS = $staticCrtFlag
  } elseif ($prevRustFlags -notmatch '\+crt-static') {
    $env:RUSTFLAGS = "$prevRustFlags $staticCrtFlag"
  }

  $cargoArgs = @("build", "--locked", "-j", "2", "--manifest-path", $manifestPath)
  if ($isRelease) {
    $cargoArgs += "--release"
  }

  & cargo @cargoArgs
  if ($LASTEXITCODE -ne 0) {
    throw "cargo build failed with exit code $LASTEXITCODE"
  }
}
finally {
  $env:RUSTFLAGS = $prevRustFlags
}

$builtDll = Join-Path $repoRoot "packages\cultnet-quic\target\$profileDir\cultnet_quic.dll"
if (-not (Test-Path -LiteralPath $builtDll -PathType Leaf)) {
  throw "Expected native DLL not found at $builtDll"
}

New-Item -ItemType Directory -Force -Path $outputRoot | Out-Null
$destDll = Join-Path $outputRoot "cultnet_quic.dll"
Copy-Item -LiteralPath $builtDll -Destination $destDll -Force

Write-Host "CultNet QUIC native runtime: $destDll"
Get-Item -LiteralPath $destDll | Select-Object Name, Length
