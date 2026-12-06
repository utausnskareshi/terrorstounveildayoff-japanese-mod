# third_party

`tools/fetch-deps.ps1` (run by `build.ps1`) downloads the third-party files here. They are not committed.
On every run, each downloaded file is checked against the SHA-256 in the script or in `tools/deps.sha256`
(a file that does not match is deleted and the build stops), and `bepinex/files/` is extracted afresh from the
checked zip, so edits made there are not kept. `tools/deps.sha256` also records the URL each hash was made from:
after a URL change, the file is used only once `fetch-deps.ps1 -UpdatePins` has downloaded it from the new URL.

| Path | What | License |
| --- | --- | --- |
| `bepinex/BepInEx_win_x64_5.4.23.6.zip`, `bepinex/files/` | BepInEx 5.4.23.6 (includes BepInEx.Harmony, UnityDoorstop 4.6.0, HarmonyX, MonoMod, Mono.Cecil) | MIT / LGPL-2.1 (Doorstop) |
| `font/NotoSansJP-Regular.otf` | Noto Sans JP 2.004 (Japanese subset) | SIL OFL 1.1 |
| `licenses/` | License texts of everything in the distribution zip | — |
| `source/UnityDoorstop-4.6.0-source.zip` | Source code of UnityDoorstop 4.6.0 (GitHub archive of the v4.6.0 tag), shipped next to the license texts because winhttp.dll is LGPL | LGPL-2.1 |

See `THIRD-PARTY-NOTICES.txt` in the repository root.
