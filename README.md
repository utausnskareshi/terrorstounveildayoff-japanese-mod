# Terrors to Unveil - Day Off 日本語化パッチ（非公式）

Steam 版「[Terrors to Unveil - Day Off](https://store.steampowered.com/app/3587490/)」を日本語で遊べるようにする、有志による**非公式**の日本語化パッチです。
ゲームの開発元・販売元とは一切関係ありません。本パッチについての問い合わせを開発元・販売元へ送らないでください。

## 特徴

- メニュー、会話、字幕、メモ、操作説明など、ゲーム内に表示されるテキストを日本語化します。
- 日本語フォント（Noto Sans JP）を同梱。ゲームのフォントの雰囲気や光彩効果を保ったまま日本語を表示します。
- 英語に合わせて詰めて配置されている吹き出しや字幕は、日本語の表示中だけ自動で調整します。
- 導入も削除も、ツールのボタン 1 つ。「元に戻す」でパッチを当てる前の状態に戻ります。
- ゲーム本体のファイルは書き換えません。
- 言語選択の画面でほかの国旗を選べば、パッチを外さなくても英語などで遊べます（表示の調整も元に戻ります）。

## 使い方

1. [Releases](../../releases) から `TTU_DayOff_JP_v<バージョン>.zip` をダウンロードし、好きな場所に展開します。
2. ゲームを終了した状態で `TTU_DayOff_JP_Patcher.exe` を起動します。
   ゲームのインストール先は自動で見つけます（見つからない場合はその旨を表示して終了します）。
3. 「日本語化する」を押します。終わったらゲームを起動し、言語選択の画面で日本の国旗を選んでください。
4. 元に戻すときは、もう一度ツールを起動して「元に戻す」を押します。

署名のない exe のため、初回起動時に「Windows によって PC が保護されました」と表示されることがあります。
その場合は「詳細情報」→「実行」を押してください。zip の SHA-256 は各リリースに記載しています。

### 動作環境

- Windows 10 / 11（64 ビット）
- Steam 版 Terrors to Unveil - Day Off
- .NET などのインストールは不要です（必要なものはすべて exe に含まれています）。
- Steam Deck / Linux（Proton）は動作未確認です（起動オプションに `WINEDLLOVERRIDES="winhttp=n,b" %command%` が必要です）。

## 仕組み

- MOD ローダー [BepInEx 5](https://github.com/BepInEx/BepInEx) で、ゲームの起動時に日本語化プラグインを読み込みます。
- ゲームは Unity Localization を使っていて、日本語用の文字列テーブルが空のまま入っています（言語選択の日本の国旗も非表示）。
  プラグインは起動時にこのテーブルへ翻訳を読み込み、日本の国旗を表示します。
- Unity Localization を通らない文字列（シーンに直接書かれたテキストなど）は、原文のハッシュ値で照合して置き換えます。
- 日本語フォント（Noto Sans JP）はゲームのフォントの「フォールバック」として追加するため、ゲーム側のフォントの設定はそのまま使われます。
  字幕など一部の旧形式の UI テキストは、Windows の日本語フォント（游ゴシック UI など）で表示します。
  ゲームのフォルダーのパスに半角英数字と記号以外の文字（日本語など）が含まれると TextMeshPro が同梱のフォントを読み込めないため、
  その場合はすべての日本語を Windows の日本語フォントで表示します。
- 行間、文字間、文字の大きさ、字幕や案内表示の位置などの調整は日本語の表示中だけ行い、ほかの言語に切り替えると元に戻します。
  英語の行が画面の中央に来るように置かれた字幕や案内表示と、背景の帯の中央に置かれた名前（セーブポイントの場面名など）は、
  長さの違う日本語の行も中央に来るように位置をずらします。
- 導入ツールは、追加したファイルを SHA-256 付きで `<ゲームのフォルダー>\TTU_DayOff_JP\install.json` に記録します。
  「元に戻す」はこの記録に従ってファイルを削除し（既存のファイルを置き換えた場合はバックアップから復元し）、
  ゲームの実行中に BepInEx が作った設定・ログも削除します。ゲームの言語設定が日本語のままなら英語に戻します。
  後から追加された別の MOD などは削除せずに残し、残したファイルを画面に表示します。

## 法的な配慮について

- 配布物にはゲームのファイル（実行ファイル、アセット、Unity のアセンブリ、原文のテキスト）を一切含めていません。
- 翻訳データ（[translation/ja.json](translation/ja.json)）は日本語訳だけを収録しています。キーは Unity Localization のエントリー ID と原文のハッシュ値で、英語の原文は含みません。
- ゲーム本体のファイルは改変しません。ゲームの実行中に、表示するテキストを差し替えるだけです。
- 原文の抽出ツール（[tools/ttu_text.py](tools/ttu_text.py)）は、利用者が自分でインストールしたゲームからローカルに抽出するだけです。抽出結果を置く `work/` はリポジトリに含めません（`.gitignore` 済み）。
- プラグインのビルド時はゲームの Unity アセンブリを参照するだけで、出力にはコピーしません。
- 同梱する第三者ソフトウェアは、それぞれのライセンスに従って同梱しています（[THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt)）。
  LGPL 2.1 の UnityDoorstop（BepInEx の起動用の `winhttp.dll`）は、ソースコード一式（GitHub の v4.6.0 タグのアーカイブ）も同梱しています。
- 翻訳の元になったゲームの文章の権利は、ゲームの権利者に帰属します。権利者から要請があった場合は、速やかに公開と配布を停止します。

## 開発者向け

### 必要なもの

- Windows 10 / 11（x64）、[.NET SDK 10](https://dotnet.microsoft.com/)、PowerShell 7.2 以降（`pwsh`）
- Steam 版のゲーム（プラグインのビルドでゲームの Unity アセンブリを参照します）
- 翻訳を編集する場合: Python 3.11 と `tools/requirements.txt` のパッケージ（`extract` だけが使います。それらが依存するパッケージの
  バージョンとハッシュは固定していません）

### ビルド

```powershell
pwsh -File .\build.ps1 -TestBuild   # 手元での確認用（zip 名に -TEST が付きます。配布しないでください）
pwsh -File .\build.ps1              # 配布用
```

配布用のビルドは、`Directory.Build.props` の `RepositoryUrl` に https の URL があり、`translation\ja.json` の
`meta.gameBuild` が Steam のビルド ID（数字）のときだけ完了します（URL は配布 zip の README に載り、ビルド ID は README と、
導入ツールがゲームの更新に気づくために使います）。翻訳の作業用データ（`work\worksheet.json`）がある PC では、配布用のビルドは
`tools\ttu_text.py check --strict` も実行し、問題があると止まります。`translation\ja.json` は、テスト用のビルドでもプラグインと同じく
厳密な JSON として読み、プラグインが使えない項目があると止まります。
ゲームが既定以外の Steam ライブラリにある場合は `-GameDir "D:\SteamLibrary\steamapps\common\Terrors to Unveil - Day Off"` を付けます。
`build.ps1` は次の順に処理し、`dist\TTU_DayOff_JP_v<バージョン>.zip` と SHA-256 を出力します。

1. `tools\fetch-deps.ps1` で第三者ファイル（BepInEx、フォント、ライセンス文、UnityDoorstop のソースコード）をダウンロードし、スクリプトと `tools\deps.sha256` に
   記録した SHA-256 と照合（一致しないファイルは削除して止まります）。BepInEx は毎回、照合した zip から展開し直します
2. プラグインを Release でビルド
3. ゲームのフォルダーに入れるファイルを、各ファイルの SHA-256 の一覧（`payload.json`）と一緒に `payload.zip` にまとめる
4. 導入ツールを、`payload.zip` を埋め込んだ自己完結型の単一 exe として発行し、埋め込みを検証
5. exe、README、ライセンス一式を zip にまとめる（zip 内の日時は最新のコミットの日時に揃えます）

同じソースからは、同じツールでビルドしたときに同じ zip ができます（zip の圧縮結果は PowerShell が動く .NET ランタイムによって、exe は
.NET SDK によって変わるため、ビルドの最初にそれぞれのバージョンを表示します）。

第三者ファイルを追加・更新するときは、`tools\fetch-deps.ps1` の URL を変えてから `pwsh -File tools\fetch-deps.ps1 -UpdatePins` を実行し、
表示された URL とファイルを確認してから `tools\deps.sha256` をコミットします。`deps.sha256` には SHA-256 と一緒に取得元の URL を記録します。
記録がないファイルと、記録と URL が違うファイルは、このオプションなしでは使いません。このオプションを付けると、手元に古いファイルが
あっても新しい URL からダウンロードし直して記録します。

### 翻訳の更新

```powershell
python -m venv .venv
.venv\Scripts\pip install -r tools\requirements.txt
.venv\Scripts\python tools\ttu_text.py extract   # 自分のゲームから原文を work\ に抽出（ローカルのみ）
.venv\Scripts\python tools\ttu_text.py sheet     # work\worksheet.json / .txt を作成・更新
#   work\worksheet.json の "ja" を編集するか、{"U0001": "訳文", ...} 形式のファイルを work\tr\ に置く
.venv\Scripts\python tools\ttu_text.py apply     # translation\ja.json を生成
.venv\Scripts\python tools\ttu_text.py check     # 未訳・不整合の確認（リリース前は --strict）
```

- 訳文の元データは `work\worksheet.json` です。`work\tr\` に置いたファイルは `apply` で一度だけ取り込まれ、`work\tr\applied\` に移ります
  （そのあとでワークシートを直しても、古いファイルで上書きされることはありません）。
- ワークシートで `"ja"` を空にした訳は、`sheet` で `translation\ja.json` から戻されることはなく、次の `apply` で ja.json からも消えます。
  他の人が作った ja.json の訳をワークシートに取り込むときは `sheet --from-ja` を使います（`"ja"` が空の項目だけを埋めます）。
- ゲームの更新で英語が変わった項目は訳が空に戻り、それまでの訳は `"jaOld"` に残ります（`sheet` と `check` が知らせます）。
  シーン内の文章では、同じ場所で変わった訳済みの文章が 1 つだけのときに、それまでの訳を `"jaOld"` に入れます。
- ゲームから消えた（または `extract` で読めなかった）訳済みの項目は、`"removed": true` を付けてワークシートに残り、訳は適用されません
  （`sheet` と `check` が知らせます。不要になったら手で削除してください）。
- ゲームが既定以外の場所にある場合は `extract --game <ゲームのフォルダー>` を付けるか、環境変数 `TTU_GAME_DIR` を設定します。
  Steam のライブラリからビルド ID を読めない場合は `extract --build-id <数字>` で指定します。
- 出力は UTF-8 です。PowerShell で出力を変数やパイプで受け取ると文字化けする場合は、先に
  `[Console]::OutputEncoding = [Text.Encoding]::UTF8` を実行してください。

### リリース手順

1. バージョンを上げる: `Directory.Build.props` の `PatchVersion`、`src\TTU.DayOff.JP.Plugin\Plugin.cs` の `PluginVersion`、`tools\ttu_text.py` の `PATCH_VERSION`（一致しないと `build.ps1` が止まります）
2. `Directory.Build.props` の `RepositoryUrl` が配布ページ（このリポジトリ）の URL（https）であることを確認（配布 zip の README に載ります。未設定だと配布用のビルドは止まります）
3. ゲームが更新されていたら `python tools\ttu_text.py extract` → `sheet` で変わった項目を訳し直す
4. `python tools\ttu_text.py apply` → `python tools\ttu_text.py check --strict` → `pwsh -File .\build.ps1`
5. GitHub の Releases に zip を添付し、`.sha256` の値を記載

### フォルダー構成

| パス | 内容 |
| --- | --- |
| `src/TTU.DayOff.JP.Plugin` | BepInEx プラグイン（.NET Framework 4.7.2） |
| `src/TTU.DayOff.JP.Patcher` | 導入・削除ツール（Windows Forms、.NET 10、単一 exe） |
| `translation/ja.json` | 翻訳データ |
| `tools/` | 依存ファイルの取得、翻訳ツール |
| `docs/README-dist.txt` | 配布 zip に入れる説明書 |
| `third_party/` | `fetch-deps.ps1` がダウンロードする第三者ファイル（Git 管理外） |

## ライセンス

- ソースコード、スクリプト、文書: [MIT License](LICENSE)
- 翻訳テキスト（`translation/ja.json`）: MIT License の対象外です。ゲームの文章をもとにした非公式の翻訳で、元の文章の権利はゲームの権利者に帰属します。
- 同梱する第三者ソフトウェア: [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt)
