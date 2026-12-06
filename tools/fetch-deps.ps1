#Requires -Version 7.2
<#
.SYNOPSIS
  Downloads the pinned third-party files needed to build the patch (BepInEx, the Japanese font, the license
  texts of everything that is redistributed and the source code of the LGPL-licensed UnityDoorstop) into
  third_party/ and verifies their SHA-256 hashes (given in this script or in tools/deps.sha256).
  BepInEx is extracted afresh from its verified zip on every run.
  Writes one object per verified file (Path, FullName, Kind) for build.ps1.

.PARAMETER UpdatePins
  Also accepts files without a valid pin: a new dependency, or one whose URL has changed (a pin in tools/deps.sha256
  only counts for the URL it was made from). Each of them is downloaded, even if a file is already there, and its
  SHA-256 and URL are recorded in tools/deps.sha256. Check the printed URLs, the files and their hashes before
  committing deps.sha256.
#>
[CmdletBinding()]
param(
    [switch]$UpdatePins
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$root = Split-Path -Parent $PSScriptRoot
$tp = Join-Path $root 'third_party'

# Kind: bepinex = the BepInEx release, font = the font file, license = a license text shipped in the zip,
# source = the source code of a shipped library whose license requires it (shipped next to the license texts).
$deps = @(
    @{
        Name   = 'BepInEx 5.4.23.6 (win x64)'
        Url    = 'https://github.com/BepInEx/BepInEx/releases/download/v5.4.23.6/BepInEx_win_x64_5.4.23.6.zip'
        Path   = 'bepinex/BepInEx_win_x64_5.4.23.6.zip'
        Sha256 = '6c57a714a892efb4e9e1fef63d608a3391f30ec984031c465404e4ee381a0755'
        Kind   = 'bepinex'
    },
    @{
        Name   = 'Noto Sans JP Regular (Sans2.004)'
        Url    = 'https://raw.githubusercontent.com/notofonts/noto-cjk/Sans2.004/Sans/SubsetOTF/JP/NotoSansJP-Regular.otf'
        Path   = 'font/NotoSansJP-Regular.otf'
        Kind   = 'font'
    },
    @{
        Name   = 'Noto Sans CJK license (OFL 1.1)'
        Url    = 'https://raw.githubusercontent.com/notofonts/noto-cjk/Sans2.004/LICENSE'
        Path   = 'font/LICENSE-NotoSansJP.txt'
        Kind   = 'license'
    },
    # License texts of everything that ends up in the distributed zip (see THIRD-PARTY-NOTICES.txt),
    # taken from the exact versions that are bundled.
    @{
        Name   = 'BepInEx 5.4.23.6 license (MIT)'
        Url    = 'https://raw.githubusercontent.com/BepInEx/BepInEx/v5.4.23.6/LICENSE'
        Path   = 'licenses/BepInEx-LICENSE.txt'
        Kind   = 'license'
    },
    @{
        Name   = 'UnityDoorstop 4.6.0 license (LGPL-2.1)'
        Url    = 'https://raw.githubusercontent.com/NeighTools/UnityDoorstop/v4.6.0/LICENSE'
        Path   = 'licenses/UnityDoorstop-LICENSE.txt'
        Kind   = 'license'
    },
    @{
        # LGPL-2.1 section 4: winhttp.dll (UnityDoorstop object code) is shipped together with its complete
        # corresponding source code. GitHub generates this archive from the v4.6.0 tag; if its hash ever changes,
        # compare the new archive with the tag before updating the pin.
        Name   = 'UnityDoorstop 4.6.0 source code (LGPL-2.1)'
        Url    = 'https://github.com/NeighTools/UnityDoorstop/archive/refs/tags/v4.6.0.zip'
        Path   = 'source/UnityDoorstop-4.6.0-source.zip'
        Kind   = 'source'
    },
    @{
        Name   = 'HarmonyX 2.9.0 license (MIT)'
        Url    = 'https://raw.githubusercontent.com/BepInEx/HarmonyX/v2.9.0/LICENSE'
        Path   = 'licenses/HarmonyX-LICENSE.txt'
        Kind   = 'license'
    },
    @{
        Name   = 'MonoMod 22.01.29.01 license (MIT)'
        Url    = 'https://raw.githubusercontent.com/MonoMod/MonoMod/v22.01.29.01/LICENSE'
        Path   = 'licenses/MonoMod-LICENSE.txt'
        Kind   = 'license'
    },
    @{
        Name   = 'Mono.Cecil 0.10.4 license (MIT)'
        Url    = 'https://raw.githubusercontent.com/jbevain/cecil/0.10.4/LICENSE.txt'
        Path   = 'licenses/Mono.Cecil-LICENSE.txt'
        Kind   = 'license'
    },
    @{
        Name   = '.NET 10 runtime license (MIT)'
        Url    = 'https://raw.githubusercontent.com/dotnet/runtime/v10.0.0/LICENSE.TXT'
        Path   = 'licenses/dotnet-runtime-LICENSE.txt'
        Kind   = 'license'
    },
    @{
        Name   = '.NET 10 runtime third-party notices'
        Url    = 'https://raw.githubusercontent.com/dotnet/runtime/v10.0.0/THIRD-PARTY-NOTICES.TXT'
        Path   = 'licenses/dotnet-runtime-THIRD-PARTY-NOTICES.txt'
        Kind   = 'license'
    },
    @{
        Name   = 'Windows Forms (.NET 10) license (MIT)'
        Url    = 'https://raw.githubusercontent.com/dotnet/winforms/v10.0.0/LICENSE.TXT'
        Path   = 'licenses/dotnet-winforms-LICENSE.txt'
        Kind   = 'license'
    },
    @{
        Name   = 'Windows Forms (.NET 10) third-party notices'
        Url    = 'https://raw.githubusercontent.com/dotnet/winforms/v10.0.0/THIRD-PARTY-NOTICES.TXT'
        Path   = 'licenses/dotnet-winforms-THIRD-PARTY-NOTICES.txt'
        Kind   = 'license'
    }
)

foreach ($d in $deps) {
    if ($d.Path -match '\s' -or $d.Url -match '\s') { throw "Path and Url of '$($d.Name)' must not contain spaces." }
}
$bepinex = @($deps | Where-Object { $_.Kind -eq 'bepinex' })
if ($bepinex.Count -ne 1) { throw 'tools/fetch-deps.ps1 must list exactly one BepInEx release (Kind = bepinex).' }

# tools/deps.sha256: one "<sha256>  <path>  <url>" line per file. A pin only counts for the URL it was made from:
# a file whose URL has changed is not used until it has been downloaded from the new URL and pinned again.
$pinFile = Join-Path $PSScriptRoot 'deps.sha256'
$pinLines = [Collections.Generic.List[string]]::new()
$pins = @{}
if (Test-Path -LiteralPath $pinFile) {
    foreach ($line in [IO.File]::ReadAllLines($pinFile)) {
        $pinLines.Add($line)
        if ($line -match '^\s*([0-9a-fA-F]{64})\s+(\S+)(?:\s+(\S+))?\s*$') {
            $pins[$Matches[2]] = @{ Hash = $Matches[1].ToLowerInvariant(); Url = $Matches[3] }
        }
    }
}

# Records the pin of one file in tools/deps.sha256 in place of its old line (or as a new line), with LF line ends
# like the committed file (.gitattributes); written under a temporary name first.
function Set-Pin([string]$Path, [string]$Line) {
    $lines = [Collections.Generic.List[string]]::new()
    $done = $false
    foreach ($l in $script:pinLines) {
        if ($l -match '^\s*[0-9a-fA-F]{64}\s+(\S+)' -and $Matches[1] -eq $Path) {
            if (-not $done) { $lines.Add($Line); $done = $true }
        } else { $lines.Add($l) }
    }
    if (-not $done) { $lines.Add($Line) }
    $script:pinLines = $lines
    [IO.File]::WriteAllText("$pinFile.tmp", (($lines -join "`n") + "`n"), [Text.UTF8Encoding]::new($false))
    [IO.File]::Move("$pinFile.tmp", $pinFile, $true)
}

foreach ($d in $deps) {
    $dest = Join-Path $tp $d.Path
    $pin = $pins[$d.Path]
    $expected = if ($d.Sha256) { $d.Sha256 } elseif ($pin -and $pin.Url -ceq $d.Url) { $pin.Hash }
    if (-not $expected -and -not $UpdatePins) {
        $why = if (-not $pin) { 'has no SHA-256 pin' }
            elseif (-not $pin.Url) { 'has a pin without its URL (old format)' }
            else { "was pinned for another URL ($($pin.Url))" }
        throw "$($d.Path) ($($d.Url)) $why. Run tools/fetch-deps.ps1 -UpdatePins, check the file and commit tools/deps.sha256."
    }
    New-Item -ItemType Directory -Force (Split-Path -Parent $dest) | Out-Null
    # A file to be pinned is always downloaded: a file already there may come from an older URL.
    if (-not $expected -or -not (Test-Path -LiteralPath $dest)) {
        # Downloaded next to the target and moved into place only when complete (and matching its pin).
        $part = "$dest.part"
        Remove-Item -LiteralPath $part -Force -ErrorAction SilentlyContinue
        Write-Host "Downloading $($d.Name) ..."
        try {
            Invoke-WebRequest -Uri $d.Url -OutFile $part -Headers @{ 'User-Agent' = 'ttu-dayoff-jp-build' }
            $got = (Get-FileHash -Algorithm SHA256 -LiteralPath $part).Hash.ToLowerInvariant()
            if ($expected -and $got -ne $expected) { throw "SHA-256 mismatch for $($d.Name): got $got, expected $expected" }
            [IO.File]::Move($part, $dest, $true)
        }
        catch {
            Remove-Item -LiteralPath $part -Force -ErrorAction SilentlyContinue
            throw
        }
    }
    $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $dest).Hash.ToLowerInvariant()
    if ($expected) {
        if ($hash -ne $expected) {
            Remove-Item -LiteralPath $dest -Force
            throw "SHA-256 mismatch for $($d.Name): got $hash, expected $expected (the file was deleted; run again to download it)."
        }
        Write-Host "OK  $($d.Path)"
    }
    else {
        Set-Pin $d.Path "$hash  $($d.Path)  $($d.Url)"
        Write-Host "NEW $($d.Path)  <- $($d.Url)"
        Write-Host "    sha256 $hash recorded in tools/deps.sha256 (check the file before committing)"
    }
    [pscustomobject]@{ Path = $d.Path; FullName = $dest; Kind = $d.Kind }
}

# BepInEx is extracted afresh from the verified zip on every run (it is compiled against and shipped from there),
# so a stale, edited or partly extracted file can never be used.
$bepZip = Join-Path $tp $bepinex[0].Path
$bepDir = Join-Path $tp 'bepinex/files'
if (Test-Path -LiteralPath $bepDir) { Remove-Item -LiteralPath $bepDir -Recurse -Force }
Expand-Archive -LiteralPath $bepZip -DestinationPath $bepDir
Write-Host 'Extracted BepInEx to third_party/bepinex/files'
