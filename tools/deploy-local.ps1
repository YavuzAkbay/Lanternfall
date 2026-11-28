# Deploys the built Lanternfall Browser add-on into the INSTALLED Playnite (%APPDATA%\Playnite\Extensions), unlike
# deploy-to-sandbox.ps1, which never touches it. The packaged .pext can never carry the web route overlay (Browser\ytweb
# is not part of the repository on purpose, and package.ps1 refuses to ship it), so installing a packaged update always
# removes the overlay - the YouTube web route then reports "unavailable (no WebView2 runtime or ytweb files)" and
# bot-walled videos play through public Invidious servers and buffer. This script brings the whole build (overlay
# included) back into the installed add-on. Build first: Browser\build.ps1.
#
#   Browser\build.ps1
#   tools\deploy-local.ps1
#
# YouTubeWeb.Available is decided once per Playnite run: restart Playnite afterwards (fully exit it first - the tray
# icon too - or the DLL cannot be replaced).
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$src = Join-Path $repo 'Browser\build'
if (-not (Test-Path -LiteralPath (Join-Path $src 'SeleneBrowser.dll'))) { throw "No build in $src - run Browser\build.ps1 first." }
$browserId = ((Get-Content (Join-Path $repo 'Browser\extension.yaml')) -match '^Id:' | Select-Object -First 1).Substring(3).Trim()
$dest = Join-Path $env:APPDATA ('Playnite\Extensions\' + $browserId)
if (-not (Test-Path -LiteralPath (Join-Path $dest 'SeleneBrowser.dll'))) { throw "No installed Lanternfall Browser at $dest - install it once, then deploy again." }

# Playnite keeps SeleneBrowser.dll locked while it runs; every other file (ytweb, lib, bergamot, extension.yaml)
# deploys fine anyway. A fully exited Playnite lets the whole build through.
$dllLocked = $true
try { $fs = [IO.File]::Open((Join-Path $src 'SeleneBrowser.dll'), 'Open', 'ReadWrite', 'None'); $fs.Close(); $dllLocked = $false } catch { }

if ($dllLocked) {
    Get-ChildItem $src | Where-Object { $_.Name -ne 'SeleneBrowser.dll' } | ForEach-Object { Copy-Item $_.FullName $dest -Recurse -Force }
    Write-Warning "Playnite is running: SeleneBrowser.dll was NOT replaced. The web route overlay IS in place and works; close Playnite completely and run this script again to also update the DLL (it carries the playback/proxy fixes)."
}
else {
    Copy-Item (Join-Path $src '*') $dest -Recurse -Force
    "add-on -> $dest"
}
"DONE. Fully restart Playnite (exit the tray icon too), then check extensions.log for 'web route:' lines."
