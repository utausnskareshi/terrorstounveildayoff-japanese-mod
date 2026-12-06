#Requires -Version 7.2
<#
.SYNOPSIS
  Builds the distribution zip of the unofficial Japanese patch for "Terrors to Unveil - Day Off".

.DESCRIPTION
  1. Downloads the pinned third-party files (tools/fetch-deps.ps1, SHA-256 verified) and extracts BepInEx afresh.
  2. Builds the BepInEx plugin against YOUR installed copy of the game. The game's assemblies are only
     referenced while compiling; they are never copied into the output.
  3. Stages the files the patcher installs into the game folder and packs them into payload.zip. payload.json
     records the SHA-256 of every file; the patcher checks each file before it puts it into the game folder.
  4. Publishes the patcher as a single self-contained exe (no .NET install needed) with payload.zip embedded.
  5. Creates dist\TTU_DayOff_JP_v<version>.zip (exe, README, licenses) and its SHA-256.

.PARAMETER GameDir
  Folder of the installed game, if it is not in the default Steam library (see Directory.Build.props).

.PARAMETER TestBuild
  Local test build that must not be distributed: RepositoryUrl may be empty and the game build may be unknown.
  The zip is named TTU_DayOff_JP_v<version>-TEST.zip and its README says that it is a test build.

.EXAMPLE
  pwsh -File .\build.ps1
  pwsh -File .\build.ps1 -GameDir "D:\SteamLibrary\steamapps\common\Terrors to Unveil - Day Off"
  pwsh -File .\build.ps1 -TestBuild
#>
[CmdletBinding()]
param(
    [string]$GameDir,
    [switch]$TestBuild
)
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem, System.Text.Json

$root = $PSScriptRoot
$BepInExVersion = '5.4.23.6'
# UnityDoorstop (winhttp.dll) inside that BepInEx release: its LGPL source code is shipped for this exact version.
$DoorstopVersion = '4.6.0'
# Files taken from the BepInEx release (THIRD-PARTY-NOTICES.txt lists the same files).
$BepInExRootFiles = 'winhttp.dll', 'doorstop_config.ini', '.doorstop_version'
$BepInExCoreFiles = '0Harmony.dll', '0Harmony20.dll', 'BepInEx.dll', 'BepInEx.Harmony.dll', 'BepInEx.Preloader.dll',
    'HarmonyXInterop.dll', 'Mono.Cecil.dll', 'Mono.Cecil.Mdb.dll', 'Mono.Cecil.Pdb.dll', 'Mono.Cecil.Rocks.dll',
    'MonoMod.RuntimeDetour.dll', 'MonoMod.Utils.dll'

# Runs a command in the repository folder: dotnet takes global.json (the SDK version) from the current folder, not
# from the project's, so the caller's current folder must not matter.
function Invoke-InRoot([scriptblock]$Command) {
    Push-Location -LiteralPath $root
    try { & $Command } finally { Pop-Location }
}

function Invoke-Native([string]$What, [scriptblock]$Command) {
    Invoke-InRoot $Command
    if ($LASTEXITCODE -ne 0) { throw "$What failed (exit code $LASTEXITCODE)" }
}

# A value for -p:Name=value. MSBuild splits a command-line value at ',' and ';', and expands '$(..)', '@(..)' and
# '%(..)' found in it later, so these characters (and '%' itself) are passed as %XX escapes, which MSBuild reads as
# the plain characters. A path containing them would otherwise stop the build or name another folder.
function ConvertTo-MSBuildValue([string]$Value) {
    $sb = [Text.StringBuilder]::new()
    foreach ($c in $Value.ToCharArray()) {
        if ('%*?@$();,'''.Contains($c)) { [void]$sb.AppendFormat('%{0:X2}', [int]$c) } else { [void]$sb.Append($c) }
    }
    return $sb.ToString()
}

# Time of the last commit, used for every zip entry. The same sources then give the same zips when they are built
# with the same tools: the zip bytes also depend on the .NET runtime that PowerShell runs on (its deflate), and the
# exe on the .NET SDK. Both versions are printed at the start of the build.
function Get-SourceTime {
    try {
        $t = & git -C $root log -1 --format=%ct 2>$null
        if ($LASTEXITCODE -eq 0 -and "$t" -match '^[0-9]+\z') { return [DateTimeOffset]::FromUnixTimeSeconds([long]"$t") }
    } catch { }
    return [DateTimeOffset]::new(2026, 1, 1, 0, 0, 0, [TimeSpan]::Zero) # not a git checkout
}

# Relative paths ('/' separators) of all files below a folder, in ordinal order.
function Get-RelativeFiles([string]$Dir) {
    $base = [IO.Path]::GetFullPath($Dir).TrimEnd('\') + '\'
    $names = [Collections.Generic.List[string]]::new()
    foreach ($f in Get-ChildItem -LiteralPath $Dir -Recurse -File -Force) { $names.Add($f.FullName.Substring($base.Length).Replace('\', '/')) }
    $names.Sort([StringComparer]::Ordinal)
    return , $names
}

# Zip with '/' separators and the given folder prefix: files in ordinal order, all with the same time.
function New-Zip([string]$SourceDir, [string]$ZipPath, [string]$Prefix = '') {
    if (Test-Path -LiteralPath $ZipPath) { Remove-Item -LiteralPath $ZipPath -Force }
    $names = Get-RelativeFiles $SourceDir
    $fs = [IO.File]::Open($ZipPath, [IO.FileMode]::CreateNew)
    try {
        $zip = [IO.Compression.ZipArchive]::new($fs, [IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($rel in $names) {
                $entry = $zip.CreateEntry($Prefix + $rel, [IO.Compression.CompressionLevel]::Optimal)
                $entry.LastWriteTime = $script:SourceTime
                $in = [IO.File]::OpenRead((Join-Path $SourceDir $rel))
                $out = $entry.Open()
                try { $in.CopyTo($out) } finally { $out.Dispose(); $in.Dispose() }
            }
        } finally { $zip.Dispose() }
    } finally { $fs.Dispose() }
}

# Text for players: UTF-8 with a BOM and CRLF, so that every Windows text viewer shows the Japanese correctly
# (and the bytes do not depend on how Git checked the file out).
function Write-WindowsText([string]$Text, [string]$Path) {
    $crlf = ($Text -replace "`r`n", "`n") -replace "`n", "`r`n"
    [IO.File]::WriteAllText($Path, $crlf, [Text.UTF8Encoding]::new($true))
}

function Copy-WindowsText([string]$Source, [string]$Path) {
    Write-WindowsText ([IO.File]::ReadAllText($Source, [Text.UTF8Encoding]::new($false, $true))) $Path
}

# The members of a JSON object as the plugin's parser sees them: names are case-sensitive, the last of the same name wins.
function Get-JsonMembers([Text.Json.JsonElement]$Element) {
    $members = [Collections.Generic.Dictionary[string, Text.Json.JsonElement]]::new([StringComparer]::Ordinal)
    foreach ($p in $Element.EnumerateObject()) { $members[$p.Name] = $p.Value }
    return , $members
}

# The string of a JSON value, or $null if it is not a string (or not valid UTF-16, such as half of a surrogate pair).
function Get-JsonText([Text.Json.JsonElement]$Element) {
    if ($Element.ValueKind -ne [Text.Json.JsonValueKind]::String) { return $null }
    try { return $Element.GetString() } catch { return $null }
}

# translation/ja.json, read as strictly as the plugin reads it: its parser refuses the whole file for a comment, a
# trailing comma or anything else that is not plain JSON (ConvertFrom-Json accepts those), and the plugin then stays
# off. Every entry must be one the plugin uses, as tools/ttu_text.py check expects, and there must be at least one.
function Read-Translation([string]$Path) {
    try {
        $doc = [Text.Json.JsonDocument]::Parse([IO.File]::ReadAllText($Path, [Text.UTF8Encoding]::new($false, $true)))
    } catch {
        throw "translation/ja.json is not valid JSON: $($_.Exception.GetBaseException().Message) (run tools/ttu_text.py apply, then check)."
    }
    $object = [Text.Json.JsonValueKind]::Object
    $problems = [Collections.Generic.List[string]]::new()
    $info = [pscustomobject]@{ Version = ''; GameBuild = ''; Entries = 0 }
    try {
        $top = if ($doc.RootElement.ValueKind -eq $object) { Get-JsonMembers $doc.RootElement }
        if (-not $top) { $problems.Add('the file is not a JSON object') }
        elseif (-not $top.ContainsKey('meta') -or $top['meta'].ValueKind -ne $object) { $problems.Add('no "meta" object') }
        else {
            $meta = Get-JsonMembers $top['meta']
            if ($meta.ContainsKey('version')) { $info.Version = [string](Get-JsonText $meta['version']) }
            if ($meta.ContainsKey('gameBuild')) { $info.GameBuild = [string](Get-JsonText $meta['gameBuild']) }
        }
        foreach ($section in 'tables', 'texts') {
            if ($top -and (-not $top.ContainsKey($section) -or $top[$section].ValueKind -ne $object)) { $problems.Add("no ""$section"" object") }
        }
        if ($problems.Count -eq 0) {
            foreach ($table in (Get-JsonMembers $top['tables']).GetEnumerator()) {
                if ([string]::IsNullOrWhiteSpace($table.Key)) { $problems.Add('a table without a name'); continue }
                if ($table.Value.ValueKind -ne $object) { $problems.Add("table '$($table.Key)' is not an object"); continue }
                foreach ($e in (Get-JsonMembers $table.Value).GetEnumerator()) {
                    if ($e.Key -notmatch '^[0-9]+\z' -or -not (Get-JsonText $e.Value)) {
                        $problems.Add("table '$($table.Key)' entry '$($e.Key)' is not a numeric id with a translation")
                    } else { $info.Entries++ }
                }
            }
            foreach ($e in (Get-JsonMembers $top['texts']).GetEnumerator()) {
                if ($e.Key -cnotmatch '^[0-9a-f]{16}\z' -or -not (Get-JsonText $e.Value)) {
                    $problems.Add("text '$($e.Key)' is not a text key with a translation")
                } else { $info.Entries++ }
            }
            if ($info.Entries -eq 0) { $problems.Add('it contains no translation') }
        }
    } finally { $doc.Dispose() }
    if ($problems.Count -gt 0) {
        $more = if ($problems.Count -gt 5) { " (and $($problems.Count - 5) more)" } else { '' }
        throw "translation/ja.json cannot be used: $(@($problems)[0..4] -join '; ')$more. Run tools/ttu_text.py apply, then check."
    }
    return $info
}

# --- Versions and release checks ------------------------------------------------------------------------------
$props = [xml](Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw)
$version = $props.SelectSingleNode('//PatchVersion').InnerText.Trim()
if (-not $GameDir) { $GameDir = $props.SelectSingleNode('//GameDir').InnerText.Trim() }
# MSBuild resolves a relative path against the project folder: pass it on as an absolute path.
$GameDir = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($GameDir, (Get-Location -PSProvider FileSystem).ProviderPath))
$managed = Join-Path $GameDir 'Terrors to Unveil - Day Off_Data\Managed'
if (-not (Test-Path -LiteralPath (Join-Path $managed 'UnityEngine.CoreModule.dll'))) {
    throw "The game was not found in '$GameDir'. Install it with Steam, or pass -GameDir <folder of the game>."
}

$ja = Read-Translation (Join-Path $root 'translation\ja.json')
$gameBuild = $ja.GameBuild
$pluginSource = Get-Content -LiteralPath (Join-Path $root 'src\TTU.DayOff.JP.Plugin\Plugin.cs') -Raw
if ($pluginSource -notmatch 'PluginVersion\s*=\s*"([^"]+)"' -or $Matches[1] -ne $version) {
    throw "PluginVersion in Plugin.cs must be $version (Directory.Build.props PatchVersion)."
}
if ($ja.Version -ne $version) {
    throw "translation/ja.json meta.version is '$($ja.Version)', expected $version (run tools/ttu_text.py apply)."
}

$repositoryUrl = $props.SelectSingleNode('//RepositoryUrl').InnerText.Trim()
if ($TestBuild) {
    Write-Warning 'Test build: the zip must not be distributed.'
    $repositoryUrl = '（テスト用のビルドです。配布しないでください）'
} else {
    # Players use this page to check the SHA-256, find updates and report problems (README.txt).
    if ($repositoryUrl -notmatch '^https://[^\s/]+/\S*$') {
        throw 'RepositoryUrl in Directory.Build.props must be the https:// address of the download page. For a local test build, use -TestBuild.'
    }
    # The patcher compares this with the installed game's build to warn about game updates.
    if ($gameBuild -notmatch '^[0-9]+\z') {
        throw "translation/ja.json meta.gameBuild is '$gameBuild', not a Steam build ID (run tools/ttu_text.py extract, sheet and apply)."
    }
    # Where the translation worksheet is (the translator's machine), the release checklist's
    # "tools/ttu_text.py check --strict" must pass too: it also finds a ja.json older than the worksheet.
    if (Test-Path -LiteralPath (Join-Path $root 'work\worksheet.json')) {
        $python = Join-Path $root '.venv\Scripts\python.exe'
        if (-not (Test-Path -LiteralPath $python)) {
            # Not the Microsoft Store placeholder that only offers to install Python.
            $python = Get-Command python, py -CommandType Application -ErrorAction SilentlyContinue |
                Where-Object Source -notlike '*\WindowsApps\*' | Select-Object -First 1 -ExpandProperty Source
        }
        if ($python) {
            $pyArgs = @(if ((Split-Path -Leaf $python) -eq 'py.exe') { '-3' })
            Invoke-Native 'tools/ttu_text.py check --strict' { & $python @pyArgs (Join-Path $root 'tools\ttu_text.py') check --strict }
        } else {
            Write-Warning 'Python was not found, so tools/ttu_text.py check --strict was not run: run it before publishing this build.'
        }
    }
}
$SourceTime = Get-SourceTime
$sdkVersion = "$(Invoke-InRoot { dotnet --version })".Trim()
Write-Host "Patch $version / game build $gameBuild / BepInEx $BepInExVersion$(if ($TestBuild) { ' / TEST BUILD' })"
Write-Host "Tools: PowerShell $($PSVersionTable.PSVersion) on .NET $([Environment]::Version), .NET SDK $sdkVersion"

# A failed build must not leave the previous build's zip and .sha256 under this name (the .sha256 goes first).
$name = "TTU_DayOff_JP_v$version$(if ($TestBuild) { '-TEST' })"
$distRoot = Join-Path $root 'dist'
$dist = Join-Path $distRoot $name
$zipPath = Join-Path $distRoot "$name.zip"
foreach ($old in "$zipPath.sha256", $zipPath, "$zipPath.part", $dist) {
    if (Test-Path -LiteralPath $old) { Remove-Item -LiteralPath $old -Recurse -Force }
}

$artifacts = Join-Path $root 'artifacts'
if (Test-Path -LiteralPath $artifacts) { Remove-Item -LiteralPath $artifacts -Recurse -Force }
New-Item -ItemType Directory $artifacts | Out-Null

# --- 1. Third-party files -------------------------------------------------------------------------------------
$deps = @(& (Join-Path $root 'tools\fetch-deps.ps1'))
$fontFile = ($deps | Where-Object Path -eq 'font/NotoSansJP-Regular.otf').FullName
# The license texts and the UnityDoorstop source code go into every "licenses" folder (the zip and, through the
# payload, the exe and the game folder), so that each copy of winhttp.dll comes with its source code (LGPL-2.1).
$licenseFiles = @($deps | Where-Object Kind -in 'license', 'source' | ForEach-Object FullName)
$doorstopSource = ($deps | Where-Object Path -eq "source/UnityDoorstop-$DoorstopVersion-source.zip").FullName
if (-not $fontFile -or -not $doorstopSource -or $licenseFiles.Count -eq 0) {
    throw 'tools/fetch-deps.ps1 did not report the font, the license files and the UnityDoorstop source code.'
}
$bepFiles = Join-Path $root 'third_party\bepinex\files'
$bepCore = Join-Path $bepFiles 'BepInEx\core'
$bepVersion = (Get-Item -LiteralPath (Join-Path $bepCore 'BepInEx.dll')).VersionInfo.FileVersion
if ($bepVersion -ne $BepInExVersion) { throw "third_party BepInEx.dll is version $bepVersion, expected $BepInExVersion." }
$bepDoorstop = (Get-Content -LiteralPath (Join-Path $bepFiles '.doorstop_version') -Raw).Trim()
if ($bepDoorstop -ne $DoorstopVersion) {
    throw "BepInEx contains UnityDoorstop $bepDoorstop, but the source code in tools/fetch-deps.ps1 is for $DoorstopVersion (update it and THIRD-PARTY-NOTICES.txt)."
}
$unexpected = @(Get-ChildItem -LiteralPath $bepCore -Filter '*.dll' -File | Where-Object Name -notin $BepInExCoreFiles)
if ($unexpected) { throw "Unexpected DLLs in BepInEx\core (update build.ps1 and THIRD-PARTY-NOTICES.txt): $($unexpected.Name -join ', ')" }

# --- 2. Plugin (Release) --------------------------------------------------------------------------------------
$pluginProject = Join-Path $root 'src\TTU.DayOff.JP.Plugin'
# Built afresh, so that only this build's DLL can be packed. Platform=AnyCPU on the command line wins over a Platform
# environment variable (as set by Visual Studio's "x64 Native Tools" prompt), which would move the output to
# bin\x64\Release.
foreach ($d in 'bin', 'obj') { $p = Join-Path $pluginProject $d; if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Recurse -Force } }
Invoke-Native 'Plugin build' {
    dotnet build $pluginProject -c Release --no-incremental -nologo -v minimal "-p:GameDir=$(ConvertTo-MSBuildValue $GameDir)" -p:Platform=AnyCPU
}
$pluginDll = Join-Path $pluginProject 'bin\Release\TTU.DayOff.JP.dll'

# --- 3. Payload: files exactly as they go into the game folder ------------------------------------------------
$stage = Join-Path $artifacts 'payload'
$game = Join-Path $stage 'game'
$core = Join-Path $game 'BepInEx\core'
$plugin = Join-Path $game 'BepInEx\plugins\TTU_DayOff_JP'
New-Item -ItemType Directory -Force $core, (Join-Path $plugin 'licenses') | Out-Null

foreach ($f in $BepInExRootFiles) { Copy-Item -LiteralPath (Join-Path $bepFiles $f) -Destination $game }
foreach ($f in $BepInExCoreFiles) { Copy-Item -LiteralPath (Join-Path $bepCore $f) -Destination $core }
Copy-Item -LiteralPath $pluginDll, (Join-Path $root 'translation\ja.json'), $fontFile -Destination $plugin
Copy-WindowsText (Join-Path $root 'THIRD-PARTY-NOTICES.txt') (Join-Path $plugin 'THIRD-PARTY-NOTICES.txt')
Copy-Item -LiteralPath $licenseFiles -Destination (Join-Path $plugin 'licenses')

$hashes = [ordered]@{}
$payloadFiles = Get-RelativeFiles $game # one List object: assign it before enumerating
foreach ($rel in $payloadFiles) {
    $hashes[$rel] = (Get-FileHash -LiteralPath (Join-Path $game $rel) -Algorithm SHA256).Hash.ToLowerInvariant()
}
$payloadInfo = [ordered]@{ patchVersion = $version; gameBuild = $gameBuild; bepinexVersion = $BepInExVersion; files = $hashes } |
    ConvertTo-Json -Depth 3
[IO.File]::WriteAllText((Join-Path $stage 'payload.json'), $payloadInfo + "`n", [Text.UTF8Encoding]::new($false))
$payloadZip = Join-Path $artifacts 'payload.zip'
New-Zip $stage $payloadZip
Write-Host ("payload.zip: {0} files, {1:N0} bytes" -f $hashes.Count, (Get-Item -LiteralPath $payloadZip).Length)

# --- 4. Patcher: one self-contained exe with the payload embedded ---------------------------------------------
$patcherProject = Join-Path $root 'src\TTU.DayOff.JP.Patcher'
foreach ($d in 'bin', 'obj') { $p = Join-Path $patcherProject $d; if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Recurse -Force } }
$publish = Join-Path $artifacts 'publish'
# PublishDir instead of -o, which cannot take a path with ',' or ';' (dotnet passes it on unescaped).
Invoke-Native 'Patcher publish' {
    dotnet publish $patcherProject -c Release -nologo -v minimal "-p:PayloadZip=$(ConvertTo-MSBuildValue $payloadZip)" "-p:PublishDir=$(ConvertTo-MSBuildValue $publish)" -p:Platform=AnyCPU
}
$exe = Join-Path $publish 'TTU_DayOff_JP_Patcher.exe'
$extra = Get-ChildItem -LiteralPath $publish -File | Where-Object Name -ne 'TTU_DayOff_JP_Patcher.exe'
if ($extra) { throw "Unexpected files next to the exe: $($extra.Name -join ', ')" }
# The exe reads and hash-checks every file of its embedded payload, then exits (no window).
$check = [Diagnostics.Process]::Start([Diagnostics.ProcessStartInfo]::new($exe, '--check-payload'))
$check.WaitForExit()
if ($check.ExitCode -ne 0) { throw "The published exe does not contain a valid payload (exit code $($check.ExitCode))." }

# --- 5. Distribution zip --------------------------------------------------------------------------------------
New-Item -ItemType Directory -Force (Join-Path $dist 'licenses') | Out-Null
Copy-Item -LiteralPath $exe -Destination $dist
$readme = (Get-Content -LiteralPath (Join-Path $root 'docs\README-dist.txt') -Raw -Encoding utf8).
    Replace('{{VERSION}}', $version).Replace('{{GAME_BUILD}}', $gameBuild).
    Replace('{{BEPINEX_VERSION}}', $BepInExVersion).Replace('{{DOORSTOP_VERSION}}', $DoorstopVersion).
    Replace('{{REPOSITORY_URL}}', $repositoryUrl)
if ($readme -match '\{\{[A-Z_]+\}\}') { throw "Unreplaced placeholder in README-dist.txt: $($Matches[0])" }
Write-WindowsText $readme (Join-Path $dist 'README.txt')
Copy-WindowsText (Join-Path $root 'LICENSE') (Join-Path $dist 'LICENSE.txt')
Copy-WindowsText (Join-Path $root 'THIRD-PARTY-NOTICES.txt') (Join-Path $dist 'THIRD-PARTY-NOTICES.txt')
Copy-Item -LiteralPath $licenseFiles -Destination (Join-Path $dist 'licenses')

# The zip gets its name only when it is complete; its .sha256 is written last.
try { New-Zip $dist "$zipPath.part" "$name/" }
catch { Remove-Item -LiteralPath "$zipPath.part" -Force -ErrorAction SilentlyContinue; throw }
$hash = (Get-FileHash -LiteralPath "$zipPath.part" -Algorithm SHA256).Hash.ToLowerInvariant()
Move-Item -LiteralPath "$zipPath.part" -Destination $zipPath
[IO.File]::WriteAllText("$zipPath.sha256", "$hash  $name.zip`n", [Text.UTF8Encoding]::new($false))

Write-Host ''
Write-Host "Done: $zipPath"
Write-Host ("  {0:N0} bytes, SHA-256 {1}" -f (Get-Item -LiteralPath $zipPath).Length, $hash)
if ($TestBuild) { Write-Warning 'Test build: do not distribute this zip.' }
