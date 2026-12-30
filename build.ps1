<#
  Fabrique dist\HWCTRL (dossier prêt à lancer) et dist\HWCTRL.zip (à partager).
  Le programme est autonome : rien d'autre à installer sur le PC cible, à part le pilote PawnIO.
#>
param([switch]$NoZip, [string]$Name = 'HWCTRL')
$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
$root = $PSScriptRoot; $out = "$root\dist\$Name"; $cache = "$root\.cache"
$local = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
$dotnet = if (Test-Path $local) { $local } else { 'dotnet' }

# Moteur RGB : version figée, contrôlée par empreinte.
$url = 'https://codeberg.org/OpenRGB/OpenRGB/releases/download/release_1.1/OpenRGB_1.1_Windows_64_8e16de2.zip'
$sha = '63291726C6FC84EB479EF2EE752E97E1187F6CE9C49FD27EEE40DED588A8172A'
$zip = "$cache\OpenRGB_1.1.zip"
New-Item -ItemType Directory -Force $cache | Out-Null
if (-not (Test-Path $zip)) { & curl.exe -fsSL -o $zip $url; if ($LASTEXITCODE) { throw 'Téléchargement d''OpenRGB impossible' } }
if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne $sha) { throw "Empreinte d'OpenRGB inattendue : supprimez $zip et recommencez" }

if (Get-Process HWCTRL -ErrorAction SilentlyContinue | Where-Object { -not $_.Path -or $_.Path -like "$out\*" }) { if ($Name -eq 'HWCTRL') { throw 'HWCTRL est ouvert : quittez-le depuis la zone de notification, ou choisissez un autre dossier avec -Name' } }
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
& $dotnet publish "$root\src\HWCTRL" -c Release -r win-x64 --self-contained true -o $out -v q --nologo -p:DebugType=none
if ($LASTEXITCODE) { throw 'La compilation a échoué' }

$tmp = "$cache\openrgb"; if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
New-Item -ItemType Directory -Force $tmp, "$out\engine" | Out-Null
& "$env:SystemRoot\System32\tar.exe" -xf $zip -C $tmp; if ($LASTEXITCODE) { throw 'Extraction impossible' }
Move-Item (Get-ChildItem $tmp -Directory | Select-Object -First 1).FullName "$out\engine\OpenRGB"
Copy-Item "$root\LICENCES.md", "$root\README.md" $out
if (-not $NoZip) {
    Remove-Item "$root\dist\$Name.zip" -ErrorAction SilentlyContinue
    & "$env:SystemRoot\System32\tar.exe" -a -cf "$root\dist\$Name.zip" -C "$root\dist" $Name
    if ($LASTEXITCODE) { throw "Création de l'archive ZIP impossible" }
}
'{0:N0} Mo dans {1}' -f ((Get-ChildItem $out -Recurse -File | Measure-Object Length -Sum).Sum / 1MB), $out
