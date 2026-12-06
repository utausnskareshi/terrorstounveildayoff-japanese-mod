using System.ComponentModel;
using System.Diagnostics;

namespace TTU.DayOff.JP.Patcher;

internal sealed class MainForm : Form
{
    private const int ContentWidth = 540;
    private const int MaxListedFiles = 8;

    private readonly GameInstall _game;
    private readonly Payload _payload;
    private readonly Options _options;
    private readonly Installer _installer;
    /// <summary>
    /// Runs as administrator: relaunched by this tool, or started that way by the player ("管理者として実行", or UAC
    /// turned off).
    /// </summary>
    private readonly bool _elevated;

    // UseMnemonic = false: paths in these texts are shown as they are ("&" is not an access-key prefix).
    private readonly Label _status = new() { AutoSize = true, Margin = new Padding(0, 2, 0, 0), UseMnemonic = false };
    private readonly Label _notice = new()
    {
        AutoSize = true,
        MaximumSize = new Size(ContentWidth, 0),
        ForeColor = Color.FromArgb(150, 80, 0),
        Margin = new Padding(0, 8, 0, 0),
        UseMnemonic = false,
        Visible = false,
    };
    private readonly Button _action = new()
    {
        Size = new Size(ContentWidth, 52),
        Margin = new Padding(0, 16, 0, 0),
        UseVisualStyleBackColor = true,
    };
    private readonly Label _progress = new()
    {
        AutoSize = true,
        ForeColor = SystemColors.GrayText,
        Margin = new Padding(0, 6, 0, 0),
    };
    private readonly Button _launch = new() { Text = "ゲームを起動", AutoSize = true, Padding = new Padding(8, 2, 8, 2) };
    private readonly Button _close = new() { Text = "閉じる", AutoSize = true, Padding = new Padding(8, 2, 8, 2) };

    private InspectResult _state = new(PatchState.NotInstalled, null, null);
    private bool _busy;

    public MainForm(GameInstall game, Payload payload, Options options)
    {
        _game = game;
        _payload = payload;
        _options = options;
        _elevated = options.Elevated || Environment.IsPrivilegedProcess;
        _installer = new Installer(game.Directory);

        // Layout stays suspended until every control is added, so that DPI scaling applies to all of them.
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = AppInfo.Title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(20, 16, 20, 14);
        try
        {
            Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        }
        catch (Exception)
        {
            // default icon
        }

        var layout = new TableLayoutPanel
        {
            ColumnCount = 1,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            Dock = DockStyle.Fill,
        };
        Controls.Add(layout);

        layout.Controls.Add(new Label
        {
            Text = AppInfo.Title,
            AutoSize = true,
            Font = new Font(Font.FontFamily, 13f, FontStyle.Bold),
        });
        layout.Controls.Add(new Label
        {
            Text = $"非公式のファン翻訳　バージョン {payload.PatchVersion}",
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Margin = new Padding(0, 2, 0, 12),
        });

        layout.Controls.Add(Caption("ゲームの場所"));
        layout.Controls.Add(new TextBox
        {
            Text = game.Directory,
            ReadOnly = true,
            BorderStyle = BorderStyle.None,
            BackColor = BackColor,
            Width = ContentWidth,
            TabStop = false,
            Margin = new Padding(0, 2, 0, 10),
        });

        layout.Controls.Add(Caption("状態"));
        layout.Controls.Add(_status);
        layout.Controls.Add(_notice);

        _action.Font = new Font(Font.FontFamily, 12f, FontStyle.Bold);
        _action.Click += async (_, _) => await RunAsync(_state.State is PatchState.NotInstalled or PatchState.BepInEx5Present);
        layout.Controls.Add(_action);
        layout.Controls.Add(_progress);

        var buttons = new TableLayoutPanel
        {
            ColumnCount = 2,
            AutoSize = true,
            Anchor = AnchorStyles.Left | AnchorStyles.Right, // full width, so 閉じる sits at the right edge
            Margin = new Padding(0, 14, 0, 0),
        };
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
        _launch.Anchor = AnchorStyles.Left;
        _close.Anchor = AnchorStyles.Right;
        // An administrator instance never starts the game: it (and Steam, if not running yet) would run as administrator.
        _launch.Visible = !_elevated;
        _launch.Click += (_, _) => LaunchGame();
        _close.Click += (_, _) => Close();
        buttons.Controls.Add(_launch, 0, 0);
        buttons.Controls.Add(_close, 1, 0);
        layout.Controls.Add(buttons);

        layout.Controls.Add(new Label
        {
            Text = "これは非公式のファン翻訳です。ゲームの開発元・販売元とは関係ありません。\n" +
                   "日本語化すると、ゲームのフォルダに MOD ローダー「BepInEx」と日本語化プラグインを追加します" +
                   "（ゲーム本体のファイルは書き換えません）。「元に戻す」で追加したファイルをすべて削除できます。",
            AutoSize = true,
            MaximumSize = new Size(ContentWidth, 0),
            ForeColor = SystemColors.GrayText,
            Font = new Font(Font.FontFamily, 8.25f),
            Margin = new Padding(0, 14, 0, 0),
        });

        CancelButton = _close;
        FormClosing += (_, e) =>
        {
            if (_busy) e.Cancel = true;
        };
        // The folder can change while the window is open (by hand, another program): shown anew whenever the window
        // comes back to the front.
        Activated += (_, _) =>
        {
            if (!_busy) RefreshState();
        };
        RefreshState();
        ResumeLayout(false);
        PerformLayout();
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _action.Focus();
        if (_options.Action == AutoAction.Apply && _state.State is PatchState.NotInstalled or PatchState.BepInEx5Present)
            await RunAsync(apply: true);
        else if (_options.Action == AutoAction.Restore && IsRestorable(_state.State))
            await RunAsync(apply: false);
    }

    private static bool IsRestorable(PatchState state) =>
        state is PatchState.Installed or PatchState.Incomplete or PatchState.Damaged or PatchState.Unreadable or PatchState.InstalledUnmanaged;

    private static Label Caption(string text) => new()
    {
        Text = text,
        AutoSize = true,
        Font = new Font(Control.DefaultFont, FontStyle.Bold),
        Margin = new Padding(0, 4, 0, 0),
    };

    private void RefreshState()
    {
        _state = _installer.Inspect();
        var notices = new List<string>();
        bool enabled = true;
        switch (_state.State)
        {
            case PatchState.NotInstalled:
                _status.Text = "日本語化されていません（英語）";
                _action.Text = "日本語化する";
                break;
            case PatchState.BepInEx5Present:
                _status.Text = "日本語化されていません";
                _action.Text = "日本語化する";
                notices.Add($"導入済みの {_state.Detail} をそのまま使い、日本語化プラグインだけを追加します。");
                break;
            case PatchState.Installed:
                _status.Text = $"日本語化済み（バージョン {_state.Manifest!.PatchVersion}）";
                _action.Text = "元に戻す";
                if (_state.Manifest.PatchVersion != _payload.PatchVersion)
                    notices.Add($"このツール（バージョン {_payload.PatchVersion}）とは別のバージョンが導入されています。" +
                                "入れ替えるには「元に戻す」を押してから、もう一度「日本語化する」を押してください。");
                break;
            case PatchState.Incomplete when _state.Manifest == null:
                _status.Text = "前回の処理が途中で中断されています";
                _action.Text = "元に戻す";
                notices.Add("「元に戻す」を押すと、途中で残ったこのツールのファイルを削除します（ゲームのファイルは変更しません）。");
                break;
            case PatchState.Incomplete:
                _status.Text = _state.Manifest!.State is Installer.RestoringState or Installer.RestoredState
                    ? "元に戻す処理が途中で中断されています"
                    : "日本語化が途中で中断されています";
                _action.Text = "元に戻す";
                notices.Add("「元に戻す」を押すと、日本語化する前の状態に戻します。");
                break;
            case PatchState.Damaged:
                _status.Text = "日本語化の記録ファイルが壊れています";
                _action.Text = "元に戻す";
                if (_state.Detail != null) notices.Add(_state.Detail);
                notices.Add("「元に戻す」を押すと、置き換えていたファイルを元に戻し、このパッチのファイルのうち内容が変わっていないものを削除します。");
                break;
            case PatchState.Unreadable:
                _status.Text = "日本語化の記録ファイルを読み込めません";
                _action.Text = "元に戻す";
                if (_state.Detail != null) notices.Add(_state.Detail);
                break;
            case PatchState.NewerVersion:
                _status.Text = "新しいバージョンのツールで日本語化されています";
                _action.Text = "元に戻す";
                enabled = false;
                notices.Add("元に戻すときや入れ替えるときは、日本語化に使った新しいバージョンのツールを使ってください。");
                break;
            case PatchState.InstalledUnmanaged:
                _status.Text = "日本語化プラグインが導入されています（このツール以外の方法で導入）";
                _action.Text = "元に戻す";
                notices.Add("日本語化プラグインのファイルだけを削除します（BepInEx 本体は削除しません）。");
                break;
            default:
                _status.Text = "日本語化できません";
                _action.Text = "日本語化する";
                enabled = false;
                if (_state.Detail != null) notices.Add(_state.Detail);
                break;
        }
        if (_state.Warning != null) notices.Add(_state.Warning);
        if (_state.State is PatchState.NotInstalled or PatchState.BepInEx5Present or PatchState.Installed &&
            !string.IsNullOrEmpty(_game.BuildId) && _game.BuildId != _payload.GameBuild)
        {
            notices.Add($"ゲームが更新されているようです（ビルド {_game.BuildId}／パッチ作成時 {_payload.GameBuild}）。" +
                        "新しく追加された文章などは英語のまま表示されることがあります。");
        }
        _notice.Text = string.Join("\n", notices);
        _notice.Visible = notices.Count > 0;
        _action.Enabled = enabled && !_busy;
    }

    private async Task RunAsync(bool apply)
    {
        if (_busy) return;
        // The button shows the state of the last look at the folder, which may have changed since (outside this tool).
        var shown = _state.State;
        RefreshState();
        if (_state.State != shown)
        {
            MessageBox.Show(this, "ゲームのフォルダの状態が変わっていたため、表示を更新しました。\n内容を確認してから、もう一度お試しください。",
                AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (GameLocator.IsGameRunning())
        {
            MessageBox.Show(this, "ゲームが起動しています。\nゲームを終了してから、もう一度お試しください。", AppInfo.Title,
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (!_installer.CanWrite())
        {
            if (_elevated)
            {
                MessageBox.Show(this, "ゲームのフォルダに書き込めませんでした。\nフォルダのアクセス権を確認してください。", AppInfo.Title,
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            if (RelaunchElevated(apply, "ゲームのフォルダに書き込むには管理者の権限が必要です。")) Close();
            return;
        }

        var before = _state.State;
        bool relaunched = false;
        SetBusy(true);
        var progress = new Progress<string>(s => _progress.Text = s);
        try
        {
            if (apply)
            {
                await Task.Run(() => _installer.Apply(_payload, _game.BuildId, progress));
                SetBusy(false);
                const string done = "日本語化しました。\n\nゲームを起動したら、言語選択の画面で\n日本の国旗を選んでください。";
                if (_elevated)
                {
                    MessageBox.Show(this, done + "\n\nゲームは Steam から起動してください。", AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                else
                {
                    var answer = MessageBox.Show(this, done + "\n\n今すぐゲームを起動しますか？", AppInfo.Title, MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                    if (answer == DialogResult.Yes) LaunchGame();
                }
            }
            else
            {
                var result = await Task.Run(() => _installer.Restore(_payload, progress));
                SetBusy(false);
                bool complete = result.NotRestored.Count == 0 && result.BehindLinks.Count == 0;
                MessageBox.Show(this, RestoreMessage(result, before), AppInfo.Title, MessageBoxButtons.OK,
                    complete ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            }
        }
        catch (UnauthorizedAccessException e) when (!_elevated)
        {
            SetBusy(false);
            string what = apply ? FailedApplyMessage() : "元に戻す処理を完了できませんでした。";
            relaunched = RelaunchElevated(apply,
                $"{what}\nアクセスが拒否されたファイルがあります。\n\n詳細: {e.Message}\n\n管理者の権限があれば完了できる可能性があります。");
        }
        catch (Exception e)
        {
            SetBusy(false);
            string what = apply
                ? FailedApplyMessage()
                : "元に戻す処理を完了できませんでした。\nゲームを終了していることを確認して、\nもう一度「元に戻す」を押してください。";
            MessageBox.Show(this, $"{what}\n\n詳細: {e.Message}", AppInfo.Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            SetBusy(false);
            RefreshState();
        }
        if (relaunched) Close();
    }

    private string FailedApplyMessage() => _installer.Inspect().State is PatchState.Incomplete or PatchState.Damaged or PatchState.Unreadable
        ? "日本語化できませんでした。\n「元に戻す」を押して、\n途中までの変更を取り消してください。"
        : "日本語化できませんでした。\nゲームのフォルダは日本語化する前の状態のままです。";

    private static string RestoreMessage(RestoreResult result, PatchState before)
    {
        bool complete = result.NotRestored.Count == 0 && result.BehindLinks.Count == 0;
        string message;
        string keptReason;
        switch (before)
        {
            case PatchState.InstalledUnmanaged:
                message = result.BehindLinks.Count == 0
                    ? "日本語化プラグインを削除しました（BepInEx 本体は残しています）。"
                    : "日本語化プラグインは削除していません（BepInEx 本体も残しています）。";
                keptReason = "次のファイルは日本語化プラグインのものではないため、削除せずに残しています";
                break;
            case PatchState.Damaged:
                message = "元に戻しました。";
                keptReason = "次のファイルは、このパッチが追加したものと確認できなかったため、削除せずに残しています";
                break;
            default:
                message = complete ? "元に戻しました。\nゲームは日本語化する前の状態に戻っています。" : "元に戻しました。";
                keptReason = "次のファイルは日本語化した後に追加されたものなので、削除せずに残しています";
                break;
        }
        if (result.NotRestored.Count > 0)
            message += "\n\n次のファイルは、控え（バックアップ）が見つからないため、日本語化する前の内容に戻せませんでした:\n" + FileList(result.NotRestored);
        if (result.BehindLinks.Count > 0)
        {
            message += "\n\n次のファイルは、途中のフォルダがリンク（ジャンクションなど）に置き換えられていたため、削除も復元もしていません" +
                       "（このツールはリンクの先を変更しません）:\n" + FileList(result.BehindLinks);
        }
        if (result.KeptFiles.Count > 0)
        {
            message += $"\n\n{keptReason}:\n" + FileList(result.KeptFiles);
            if (result.LoaderRemoved && result.KeptFiles.Any(f => f.StartsWith(@"BepInEx\", StringComparison.OrdinalIgnoreCase)))
                message += "\n\nBepInEx を削除したため、BepInEx のフォルダに残したファイルは読み込まれなくなります。";
        }
        return message;
    }

    private static string FileList(IReadOnlyList<string> files) =>
        string.Join("\n", files.Take(MaxListedFiles)) + (files.Count > MaxListedFiles ? $"\n…ほか {files.Count - MaxListedFiles} 件" : "");

    private bool RelaunchElevated(bool apply, string reason)
    {
        var answer = MessageBox.Show(this,
            $"{reason}\n「はい」を押すと、管理者としてこのツールを\n起動し直します。",
            AppInfo.Title, MessageBoxButtons.YesNo, MessageBoxIcon.Information);
        if (answer != DialogResult.Yes) return false;
        // The folder as Windows resolves it: the administrator instance may not see drive letters made by SUBST or a
        // network mapping, which belong to this logon.
        string path = GameLocator.FinalPath(_game.Directory);
        // A trailing backslash (drive root) must be doubled, or it would escape the closing quote.
        string dir = path.EndsWith('\\') ? path + "\\" : path;
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = true,
                Verb = "runas",
                Arguments = $"{(apply ? "--apply" : "--restore")} --elevated --game-dir \"{dir}\"",
            });
            return true;
        }
        catch (Win32Exception e)
        {
            if (e.NativeErrorCode != 1223) // 1223: the UAC prompt was cancelled
            {
                MessageBox.Show(this, "管理者としてツールを起動できませんでした。\n\n詳細: " + e.Message, AppInfo.Title,
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            return false;
        }
    }

    private void LaunchGame()
    {
        try
        {
            Process.Start(new ProcessStartInfo($"steam://rungameid/{GameLocator.AppId}") { UseShellExecute = true });
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(this, "Steam からゲームを起動できませんでした。\nSteam のライブラリから起動してください。", AppInfo.Title,
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        UseWaitCursor = busy;
        _action.Enabled = !busy;
        _launch.Enabled = !busy;
        _close.Enabled = !busy;
        if (!busy) _progress.Text = string.Empty;
    }
}
