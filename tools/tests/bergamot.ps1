# Checks for the on-device (Bergamot) caption translation. Builds the Browser plugin, then runs unit checks over the
# model catalog and code mapping, the LocalServer routes that feed the engine, and a live translation with the real
# engine (the en->tr model downloads once, ~21 MB, into %LOCALAPPDATA%\Lanternfall and is reused afterwards; the
# engine needs the WebView2 runtime and network on the first run).
$ErrorActionPreference = 'Stop'
$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$framework = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'

# Build Browser first so the DLL under test always matches the current source.
& (Join-Path $repo 'Browser\build.ps1') | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Browser build failed' }

$output = Join-Path $PSScriptRoot 'obj\bergamot'
New-Item -ItemType Directory -Force $output | Out-Null
Copy-Item (Join-Path $repo 'Browser\build\*.dll') $output -Force
# the engine files live beside the DLL (BergamotHost.EngineDir)
New-Item -ItemType Directory -Force (Join-Path $output 'bergamot') | Out-Null
Copy-Item (Join-Path $repo 'Browser\build\bergamot\*') (Join-Path $output 'bergamot') -Force

$sdk = Join-Path $env:LOCALAPPDATA 'Playnite\Playnite.SDK.dll'
if (-not (Test-Path -LiteralPath $sdk)) { $sdk = Join-Path $repo '..\Sandbox\Playnite\Playnite.SDK.dll' }
if (Test-Path -LiteralPath $sdk) { Copy-Item $sdk $output -Force }

$refs = @('System.dll', 'System.Core.dll', 'System.Web.Extensions.dll',
          (Join-Path $output 'SeleneBrowser.dll')) | ForEach-Object { "/r:$_" }
# x86 like Playnite itself: the vendored WebView2Loader.dll is the 32-bit one, so a 64-bit test process could not use the runtime
& "$framework\csc.exe" /nologo /target:exe /platform:x86 "/out:$output\Bergamot.Check.exe" $refs (Join-Path $PSScriptRoot 'Bergamot.Check.cs')
if ($LASTEXITCODE -ne 0) { throw 'Bergamot check did not compile' }
& (Join-Path $output 'Bergamot.Check.exe')
if ($LASTEXITCODE -ne 0) { throw 'Bergamot checks failed' }
