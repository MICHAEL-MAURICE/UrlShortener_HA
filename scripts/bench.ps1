# Windows / PowerShell entry point for the most common tasks (the full experiment suite is Bash-only).
# NOTE: written for Windows PowerShell 7+ with Docker Desktop; not executed in the benchmark environment (Linux only).
#   ./scripts/bench.ps1 up                 # build + start stack (with monitoring)
#   ./scripts/bench.ps1 smoke              # quick functional check (create + redirect)
#   ./scripts/bench.ps1 load -Rate 2000 -Duration 30s -Target http://localhost:8080
#   ./scripts/bench.ps1 down
param([string]$Command = "up", [int]$Rate = 1000, [string]$Duration = "30s", [string]$Target = "http://localhost:8080",
      [string]$Mix = "mixed", [int]$Links = 2000, [string]$Out = "results/adhoc")
$ErrorActionPreference = "Stop"
Set-Location (Join-Path $PSScriptRoot "..")
$tool = "tools/UrlShortener.LoadTest/bin/Release/net10.0/UrlShortener.LoadTest.dll"
switch ($Command) {
  "up"    { docker compose --profile monitoring up -d --build --wait }
  "smoke" {
    $r = Invoke-RestMethod -Method Post -Uri "$Target/api/v1/shorten" -ContentType "application/json" -Body '{"long_url":"https://example.com/ps"}'
    $resp = Invoke-WebRequest -Uri "$Target/$($r.short_code)" -MaximumRedirection 0 -SkipHttpErrorCheck
    "created $($r.short_code) -> GET returned $($resp.StatusCode) Location=$($resp.Headers.Location)"
  }
  "load"  {
    dotnet build tools/UrlShortener.LoadTest -c Release | Out-Null
    $stamp = Get-Date -Format "yyyyMMddTHHmmss"
    dotnet $tool run --out "$Out/$stamp" --create-links $Links --target $Target --rate $Rate --duration $Duration --mix $Mix
  }
  "down"  { docker compose --profile monitoring down }
}
