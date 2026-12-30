<#
  Fabrique dist\HWCTRL (dossier prêt à lancer) et dist\HWCTRL.zip (à partager).
  .NET est inclus. Le runtime WebView2 et le pilote PawnIO s'installent séparément s'ils sont absents.
#>
param([switch]$NoZip, [string]$Name = 'HWCTRL')
$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
$root = $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($Name) -or $Name -in '.', '..' -or $Name -match '[\\/:*?"<>|\[\]]' -or $Name.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0 -or $Name -ne $Name.Trim() -or $Name.EndsWith('.')) {
    throw "Nom de dossier de publication invalide : '$Name'"
}
$dist = [IO.Path]::GetFullPath((Join-Path $root 'dist'))
$out = [IO.Path]::GetFullPath((Join-Path $dist $Name))
$distNorm = $dist.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
if (-not $out.StartsWith($distNorm + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or -not ([IO.Path]::GetDirectoryName($out).Equals($distNorm, [StringComparison]::OrdinalIgnoreCase))) {
    throw "Le dossier de sortie doit se trouver directement dans '$dist' : '$out'"
}
$cache = "$root\.cache"
$local = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
$dotnet = if (Test-Path $local) { $local } else { 'dotnet' }

# Moteur RGB : version figée, contrôlée par empreinte.
$url = 'https://codeberg.org/OpenRGB/OpenRGB/releases/download/release_1.1/OpenRGB_1.1_Windows_64_8e16de2.zip'
$sha = '63291726C6FC84EB479EF2EE752E97E1187F6CE9C49FD27EEE40DED588A8172A'
$zip = "$cache\OpenRGB_1.1.zip"
New-Item -ItemType Directory -Force $cache | Out-Null
if (-not (Test-Path $zip)) { & curl.exe -fsSL -o $zip $url; if ($LASTEXITCODE) { throw 'Téléchargement d''OpenRGB impossible' } }
if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne $sha) { throw "Empreinte d'OpenRGB inattendue : supprimez $zip et recommencez" }

$runningInOut = Get-Process HWCTRL -ErrorAction SilentlyContinue | Where-Object {
    if ($_.Path) { $_.Path.StartsWith($out + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) }
    else { $Name -eq 'HWCTRL' }
}
if ($runningInOut) {
    throw "HWCTRL est ouvert dans '$out' : quittez-le depuis la zone de notification, ou choisissez un autre dossier avec -Name"
}
if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out -Recurse -Force }
& $dotnet publish "$root\src\HWCTRL" -c Release -r win-x64 --self-contained true -o $out -v q --nologo -p:DebugType=none
if ($LASTEXITCODE) { throw 'La compilation a échoué' }

$tmp = "$cache\openrgb"; if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
New-Item -ItemType Directory -Force $tmp, "$out\engine" | Out-Null
& "$env:SystemRoot\System32\tar.exe" -xf $zip -C $tmp; if ($LASTEXITCODE) { throw 'Extraction impossible' }
Move-Item (Get-ChildItem $tmp -Directory | Select-Object -First 1).FullName "$out\engine\OpenRGB"
Copy-Item "$root\docs\licenses\GPL-2.0.txt" "$out\engine\OpenRGB\LICENSE.GPL-2.0.txt"
Copy-Item "$root\LICENSE", "$root\LICENCES.md", "$root\README.md" $out
if (-not $NoZip) {
    $zipOut = [IO.Path]::GetFullPath((Join-Path $dist "$Name.zip"))
    if (Test-Path -LiteralPath $zipOut) { Remove-Item -LiteralPath $zipOut -ErrorAction SilentlyContinue }
    & "$env:SystemRoot\System32\tar.exe" -a -cf $zipOut -C $dist $Name
    if ($LASTEXITCODE) { throw "Création de l'archive ZIP impossible" }
}
'{0:N0} Mo dans {1}' -f ((Get-ChildItem $out -Recurse -File | Measure-Object Length -Sum).Sum / 1MB), $out
