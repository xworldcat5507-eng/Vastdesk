# Сборка Vastdesk: self-contained exe, установщик (Inno Setup) и портативный ZIP.
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

Write-Host "==> dotnet publish" -ForegroundColor Cyan
dotnet publish -c Release
if ($LASTEXITCODE -ne 0) { throw "dotnet publish завершился с ошибкой" }

$pub = Join-Path $PSScriptRoot "bin\Release\net8.0-windows\win-x64\publish"
if (-not (Test-Path (Join-Path $pub "Vastdesk.exe"))) { throw "Vastdesk.exe не найден после dotnet publish: $pub" }
$out = Join-Path $PSScriptRoot "installer\output"
New-Item -ItemType Directory -Force $out | Out-Null

# --- портативный ZIP (exe + portable.flag) ---
Write-Host "==> portable zip" -ForegroundColor Cyan
$tmp = Join-Path $out "portable"
Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $tmp | Out-Null
Copy-Item (Join-Path $pub "Vastdesk.exe") $tmp
Copy-Item (Join-Path $PSScriptRoot "README.md") $tmp
Set-Content (Join-Path $tmp "portable.flag") "portable"
$zip = Join-Path $out "Vastdesk-Portable-0.2.0-alpha.zip"
Remove-Item $zip -Force -ErrorAction SilentlyContinue
Compress-Archive -Path (Join-Path $tmp "*") -DestinationPath $zip
Remove-Item $tmp -Recurse -Force

# --- установщик ---
Write-Host "==> installer" -ForegroundColor Cyan
$candidates = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
)
$iscc = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    Write-Host "Inno Setup 6 не найден. Установите: https://jrsoftware.org/isdl.php (портативный ZIP уже готов)." -ForegroundColor Yellow
} else {
    & $iscc (Join-Path $PSScriptRoot "installer\Vastdesk.iss")
    if ($LASTEXITCODE -ne 0) { throw "ISCC завершился с ошибкой" }
}

Write-Host "`nГотово. Файлы: $out" -ForegroundColor Green
Get-ChildItem $out | Format-Table Name, Length
