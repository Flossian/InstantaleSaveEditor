// ツール設定（settings.json）と自動バックアップ（BackupManager）。
// 設定は exe 隣の setting フォルダの settings.json にポータブル保存する。既存の保存ロジック・各タブ挙動は変更しない。
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace InstantaleSaveEditor
{
    // ウィンドウサイズの扱い: 前回サイズを記憶する / 固定サイズで起動する。
    internal enum WindowSizeMode { RememberLast, Fixed }

    // アプリの設定。System.Text.Json で settings.json へ直列化する（既定値はプロパティ初期化子で定義）。
    internal sealed class Settings
    {
        // --- バックアップ ---
        public bool AutoBackupEnabled { get; set; } = true;          // 自動バックアップ ON/OFF
        public string BackupBaseFolderOverride { get; set; } = "";   // 空ならセーブと同じ場所の \backups\ を使う
        public bool AutoDeleteOldBackups { get; set; } = false;      // 既定オフ。蓄積し続ける
        public int BackupRetentionCount { get; set; } = 10;          // 自動削除が ON のときのみ有効

        // --- 表示 ---
        public string Language { get; set; } = "ja";                 // UI 言語コード（I18n が参照する）
        public WindowSizeMode WindowSizeMode { get; set; } = WindowSizeMode.RememberLast;
        public int FixedWindowWidth { get; set; } = 1040;            // 固定サイズ時の幅
        public int FixedWindowHeight { get; set; } = 760;            // 固定サイズ時の高さ
        public bool RememberWindowPosition { get; set; } = false;    // 起動位置も記憶するか
        public bool SkipNpcImageLoading { get; set; } = false;       // キャラ画像（顔・立ち絵）の読み込みをスキップする

        // RememberLast 用に保存する直近のサイズ/位置（0/未設定なら既定値を使う）。
        public int SavedWindowWidth { get; set; } = 0;
        public int SavedWindowHeight { get; set; } = 0;
        public int SavedWindowX { get; set; } = 0;
        public int SavedWindowY { get; set; } = 0;

        // --- インベントリ（グリッド編集） ---
        public string GameAssetRoot { get; set; } = "";             // ゲーム導入先。image_src の相対パス解決基準
        public int InventoryGridColumns { get; set; } = 4;          // グリッド列数（固定値。セーブからは読まない）
        public int InventoryGridRows { get; set; } = 6;             // グリッド行数（実容量に合わせユーザーが変更）

        // --- ModLoader 連携 ---
        public string ModLoaderRoot { get; set; } = "";             // InstantaleModLoader のフォルダ（runtime\mods と state を持つ）。空なら連携しない

        // --- NPC エクスポート ---
        public bool NpcExportPerWorld { get; set; } = true;         // true: npc\{ワールド名}\ へ / false: npc\ALL\ へ

        // --- その他 ---
        public string LastOpenedFolder { get; set; } = "";          // ファイルダイアログの初期位置
        public string LastImportNpcWorld { get; set; } = "";        // NPCインポート画面で最後に開いていたワールド
        public string LastImportFacilityWorld { get; set; } = "";   // 施設インポート画面で最後に開いていたワールド
        public List<string> RecentFiles { get; set; } = new();     // 「最近開いたファイル」の履歴（新しい順）

        public const int MaxRecentFiles = 10;   // 「最近開いたファイル」の保持件数

        // 最後に読んだ／書いた時の自分の値（項目名→JSON）。保存では、これと違う項目（この起動で変えた項目）だけを
        // ディスクの最新へ重ねる。エディタを2つ開いていても、もう一方が変えた項目を古い値で戻さないため。
        [JsonIgnore]
        private JsonObject _known;

        // 起動時に読み込んだ現在の設定インスタンス（コントロール等から参照する）。
        // SettingsForm は同一インスタンスを書き換えるため、設定変更も即ここへ反映される。
        [JsonIgnore]
        public static Settings Current { get; private set; } = new Settings();

        [JsonIgnore]
        private static readonly JsonSerializerOptions JsonOpts = new()
        { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

        // settings.json のフルパス（exe 隣の setting フォルダ）。
        // 単一ファイル発行では Assembly.Location が空になるため Environment.ProcessPath を使う。
        // v9.1 以前は exe 直下に置いていたため、旧ファイルがあれば setting フォルダへ移行する。
        public static string FilePath()
        {
            string exeDir = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? AppContext.BaseDirectory;
            string dir = Path.Combine(exeDir, "setting");
            string newPath = Path.Combine(dir, "settings.json");
            if (!File.Exists(newPath))
            {
                string oldPath = Path.Combine(exeDir, "settings.json");
                try
                {
                    Directory.CreateDirectory(dir);
                    if (File.Exists(oldPath)) File.Move(oldPath, newPath);
                }
                catch { if (File.Exists(oldPath)) return oldPath; }
            }
            return newPath;
        }

        // 設定を読み込む。ファイルが無い/壊れている場合は既定値で返す（例外は出さない）。
        public static Settings Load()
        {
            try
            {
                string p = FilePath();
                Current = !File.Exists(p)
                    ? new Settings()
                    : JsonSerializer.Deserialize<Settings>(File.ReadAllText(p, Encoding.UTF8), JsonOpts) ?? new Settings();
                // 手書きで極端な値が入っていてもグリッド確保でメモリ不足にならないよう丸める
                // （設定ダイアログ側の上下限と同じ範囲）。
                Current.InventoryGridColumns = Math.Clamp(Current.InventoryGridColumns, 1, 64);
                Current.InventoryGridRows = Math.Clamp(Current.InventoryGridRows, 1, 64);
                Current._known = Snapshot(Current);
                return Current;
            }
            catch
            {
                // 読めない値があって既定値で始めた。_known を持たせないので、次の保存では手元の全項目を書き直す
                //（変えた項目だけを重ねると、読めない値がディスクに残り、起動のたびに既定値へ戻るため）。
                Current = new Settings();
                return Current;
            }
        }

        private static JsonObject Snapshot(Settings s) => JsonSerializer.SerializeToNode(s, JsonOpts) as JsonObject;

        // 設定を保存する。書込不可の場所では致命的にせず MessageBox 表示のみで継続する。
        // 書く直前にディスクの最新を読み直し、この起動で変えた項目だけを重ねる（ほかの項目はディスクの値のまま）。
        // ディスクが読めない・無いときと、読んでいない設定（_known が無い）は、手元の全項目を書く。
        public static void Save(Settings s)
        {
            try
            {
                string path = FilePath();
                var mine = Snapshot(s);
                JsonObject disk = null;
                if (s._known != null && File.Exists(path))
                    try
                    {
                        disk = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject;
                        // 設定として読めない値（手書きの誤り・新しい版の値）があれば、重ねずに手元の全項目で書き直す
                        if (disk != null) _ = disk.Deserialize<Settings>(JsonOpts);
                    }
                    catch { disk = null; }   // 壊れていれば手元の内容で書き直す
                if (disk != null)
                {
                    foreach (var (key, value) in mine)
                    {
                        if (SameJson(value, s._known[key])) continue;   // この起動で変えていない: もう一方が書いた値を残す
                        if (key == nameof(RecentFiles)) { disk[key] = MergeRecent(s, disk[key]); continue; }
                        disk[key] = value?.DeepClone();
                    }
                    File.WriteAllText(path, disk.ToJsonString(JsonOpts), new UTF8Encoding(false));
                }
                else File.WriteAllText(path, mine.ToJsonString(JsonOpts), new UTF8Encoding(false));
                s._known = Snapshot(s);   // 履歴は MergeRecent で手元にも取り込んだので、取り直す
            }
            catch (Exception ex)
            {
                MessageBox.Show(I18n.T("msg.settingsSaveFailed") + "\n\n" + ex.Message,
                    I18n.T("title.settingsSaveFailed"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private static bool SameJson(JsonNode a, JsonNode b) => (a?.ToJsonString() ?? "null") == (b?.ToJsonString() ?? "null");

        // 設定画面に見せる値。この起動で変えていない項目は、ディスクの最新（もう一方のエディタが変えた値）にする。
        // 手元の値（s）は変えない（OK で画面の値を s へ書いたときに取り込まれる）。読めなければ s をそのまま返す。
        public static Settings Latest(Settings s)
        {
            try
            {
                string path = FilePath();
                if (s?._known == null || !File.Exists(path)) return s;
                if (JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) is not JsonObject disk) return s;
                var view = Snapshot(s);
                foreach (var key in view.Select(p => p.Key).ToList())
                    if (disk.ContainsKey(key) && SameJson(view[key], s._known[key])) view[key] = disk[key]?.DeepClone();
                return view.Deserialize<Settings>(JsonOpts) ?? s;
            }
            catch { return s; }
        }

        // 最近開いたファイルの履歴を重ねる。この起動で開いた分（前に書いた時の履歴に無い・先頭へ上げた）を先に、
        // 続けてディスクの履歴（もう一方が開いた分を含む、新しい順）、最後に手元にだけ残る分。
        // この起動で消した分（開けなかったファイル）はディスクに残っていても足さない。結果は手元の履歴にもする。
        private static JsonNode MergeRecent(Settings s, JsonNode onDisk)
        {
            var mine = (s.RecentFiles ?? new List<string>()).Where(p => !string.IsNullOrEmpty(p)).ToList();
            var cmp = StringComparer.OrdinalIgnoreCase;
            static IEnumerable<string> Paths(JsonNode n) => (n as JsonArray)?
                .Select(x => x is JsonValue v && v.TryGetValue<string>(out var str) ? str : null)
                .Where(p => !string.IsNullOrEmpty(p)) ?? Enumerable.Empty<string>();
            var known = Paths(s._known?[nameof(RecentFiles)]).ToList();
            var removed = new HashSet<string>(known.Where(p => !mine.Contains(p, cmp)), cmp);
            var merged = mine.Where((p, i) => !known.Contains(p, cmp) || (i == 0 && !cmp.Equals(p, known.FirstOrDefault() ?? ""))).ToList();
            foreach (var p in Paths(onDisk).Concat(mine))
                if (!removed.Contains(p) && !merged.Contains(p, cmp)) merged.Add(p);
            if (merged.Count > MaxRecentFiles) merged.RemoveRange(MaxRecentFiles, merged.Count - MaxRecentFiles);
            s.RecentFiles = merged;
            return JsonSerializer.SerializeToNode(merged, JsonOpts);
        }
    }

    // 自動バックアップ。保存の「上書き直前」に呼び、上書き対象のディスク上ファイルを ZIP として退避する。
    internal static class BackupManager
    {
        // 上書き直前のバックアップ。失敗しても知らせるだけで、保存は続ける（成否が要るなら TryBackup）。
        public static void BackupBeforeOverwrite(string savePath, byte[] newBytes, Settings s)
        {
            if (!TryBackup(savePath, newBytes, s, out string error))
                MessageBox.Show(I18n.T("msg.backupFailed") + "\n\n" + error,
                    I18n.T("title.backupFailed"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }

        // 上書き直前のバックアップの本体。取れなかったときだけ false（設定が OFF・元が無い・内容が同じなら true）。画面は出さない。
        //   savePath: これから上書きするファイルのパス
        //   newBytes: これから書き込む内容（差分なしならスキップ判定に使う）
        public static bool TryBackup(string savePath, byte[] newBytes, Settings s, out string error)
        {
            error = null;
            try
            {
                if (s == null || !s.AutoBackupEnabled) return true;
                if (string.IsNullOrEmpty(savePath) || !File.Exists(savePath)) return true;   // 新規保存はスキップ

                byte[] existing = File.ReadAllBytes(savePath);
                if (newBytes != null && existing.AsSpan().SequenceEqual(newBytes)) return true;   // 内容が同一ならスキップ

                // プレイヤー名（＝キャラ名）はディスク上の（上書き前の）内容から取得する。
                string player = "unknown";
                try
                {
                    var root = Codec.Load(savePath);
                    string p = J.Str(J.Obj(root, "player_data"), "name");
                    if (!string.IsNullOrWhiteSpace(p)) player = Sanitize(p);
                }
                catch { /* 解析できなくても unknown で続行 */ }

                // 出力先 = backups\ 直下。ベースは設定の上書き先か、無ければセーブと同じ場所の backups\。
                // 親フォルダ（スロット名）に既にワールド名があるため、ワールド名のサブフォルダは作らない。
                string destDir = string.IsNullOrWhiteSpace(s.BackupBaseFolderOverride)
                    ? Path.Combine(Path.GetDirectoryName(savePath) ?? ".", "backups")
                    : s.BackupBaseFolderOverride;
                Directory.CreateDirectory(destDir);

                // 出力ファイル名 = <プレイヤー名>_<スロット名>_savedata_yyyyMMdd_HHmmss.zip
                // スロット名（セーブの親フォルダ）を入れて系列を分ける。BackupBaseFolderOverride で
                // 複数ワールドを1フォルダにまとめても、世代削除が別ワールドの分を巻き込まない。
                // world_data.json（worlds\<ワールド名>\ の隣の backups\ に入る）は <スロット名>_world_data_yyyyMMdd_HHmmss.zip。
                string slot = Sanitize(Path.GetFileName(Path.GetDirectoryName(savePath)) ?? "");
                // ゲームが使う名前以外（同じフォルダに置いた複製など）は、元のファイル名も入れて系列を分ける。
                // 混ぜると、複製を何度か保存しただけで、本来のセーブの控えが世代削除で消える。
                string file = Path.GetFileNameWithoutExtension(savePath);
                bool worldFile = file.Equals("world_data", StringComparison.OrdinalIgnoreCase);
                bool standard = worldFile || file.Equals("savedata", StringComparison.OrdinalIgnoreCase);
                // world_data.json はプレイヤー名が無いので、名前で世界データの控えと分かるようにする
                // （<スロット名>_world_data_日時.zip。以前は unknown_<スロット名>_savedata_日時.zip で、世代削除ではそれも同じ系列として刈る）。
                string prefix = worldFile ? $"{slot}_world_data_"
                              : standard ? $"{player}_{slot}_savedata_" : $"{player}_{slot}_[{Sanitize(file)}]_savedata_";
                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                // 秒精度なので同一秒に2回保存すると衝突する。ZipArchiveMode.Create は内部で
                // FileMode.CreateNew を使い IOException になるため、空きが出るまで連番を足す
                // （黙ってバックアップだけ欠落するのを防ぐ）。
                string zipPath = Path.Combine(destDir, $"{prefix}{stamp}.zip");
                for (int i = 2; File.Exists(zipPath) && i < 1000; i++)
                    zipPath = Path.Combine(destDir, $"{prefix}{stamp}_{i}.zip");

                // 内部エントリ名は元ファイル名のまま。バイトは無変換で格納する（内容は同一）。
                string entryName = Path.GetFileName(savePath);
                using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
                {
                    var entry = zip.CreateEntry(entryName, CompressionLevel.Optimal);
                    using var es = entry.Open();
                    es.Write(existing, 0, existing.Length);
                }

                // 世代の自動削除（ON のときのみ）。同系列の新しい順に保持数だけ残す。
                // 既定の（セーブ隣の）backups\ は1スロット専用なので、旧命名 <プレイヤー名>_savedata_*
                // のバックアップもまとめて刈る。共有フォルダ指定時は他ワールドの分を消さないため対象外。
                // world_data.json は以前の名前（unknown_<スロット名>_savedata_）の控えも同じ系列として刈る。これも既定の
                //（world_data.json 隣の）backups\ だけ。共有フォルダでは、名前の読めないセーブの控えと同じ名前になりうる。
                bool defaultDir = string.IsNullOrWhiteSpace(s.BackupBaseFolderOverride);
                if (s.AutoDeleteOldBackups)
                    PruneOld(destDir, prefix, s.BackupRetentionCount,
                             !defaultDir ? null : worldFile ? $"unknown_{slot}_savedata_" : standard ? $"{player}_savedata_" : null);
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        // 同系列のバックアップを更新日時の新しい順に keep 件残し、超過分を削除する。
        // legacyPrefix が指定された場合は旧命名の系列も同じ枠で刈る（null なら対象外）。
        private static void PruneOld(string destDir, string prefix, int keep, string legacyPrefix)
        {
            if (keep < 1) keep = 1;
            var dir = new DirectoryInfo(destDir);
            var files = dir.GetFiles($"{prefix}*.zip").ToList();
            if (legacyPrefix != null) files.AddRange(dir.GetFiles($"{legacyPrefix}*.zip"));
            foreach (var f in files.DistinctBy(f => f.FullName)
                                   .OrderByDescending(f => f.LastWriteTimeUtc)
                                   .Skip(keep))
                try { f.Delete(); } catch { /* 削除失敗は無視 */ }
        }

        // Windows で不正な文字を _ に置換し、末尾の空白・ピリオドを除去する。空になれば unknown。
        private static string Sanitize(string name)
        {
            var sb = new StringBuilder(name.Length);
            foreach (char c in name)
                sb.Append("\\/:*?\"<>|".IndexOf(c) >= 0 ? '_' : c);
            string r = sb.ToString().TrimEnd(' ', '.');
            return r.Length == 0 ? "unknown" : r;
        }
    }

    // 設定ダイアログで開くセクション。メニューから対象を指定して開く。
    internal enum SettingsSection { Backup, Language, Misc, ModLoader }

    // 言語コンボの項目。表示名を見せ、値はコードを保持する。
    internal sealed class LangItem
    {
        public string Code { get; init; }
        public string Name { get; init; }
        public override string ToString() => Name;   // ComboBox はこの文字列を表示する
    }

    // 設定ダイアログ（モーダル）。指定セクション（バックアップ / 言語 / 全般 / ModLoader 連携）のみ表示する。OK で settings.json を保存する。
    internal sealed class SettingsForm : Form
    {
        private readonly Settings _s;
        // 欄に見せる値。エディタを2つ開いているとき、もう一方が変えた項目は最新を見せる（Settings.Latest）。
        // OK で欄の値を _s へ書く（見せた最新もこのとき取り込む）。言語は動いている画面の言語（_s）のまま。
        private readonly Settings _view;
        private readonly string _originalLang;   // キャンセル時に言語プレビューを元へ戻すため保持

        private readonly CheckBox _autoBackup = new() { AutoSize = true };
        private readonly TextBox _baseFolder = new() { Width = 300 };
        private readonly CheckBox _autoDelete = new() { AutoSize = true };
        private readonly NumericUpDown _retention = new() { Minimum = 1, Maximum = 9999, Width = 80 };

        // インベントリ（グリッド編集）。
        private readonly TextBox _assetRoot = new() { Width = 320 };
        private readonly TextBox _modLoaderRoot = new() { Width = 320 };
        private readonly NumericUpDown _invCols = new() { Minimum = 1, Maximum = 64, Width = 80 };
        private readonly NumericUpDown _invRows = new() { Minimum = 1, Maximum = 64, Width = 80 };

        // NPC エクスポート。
        private readonly CheckBox _npcPerWorld = new() { AutoSize = true };

        private readonly ComboBox _lang = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 160 };
        private readonly ComboBox _sizeMode = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 280 };
        private readonly NumericUpDown _fixedW = new() { Minimum = 400, Maximum = 10000, Width = 80 };
        private readonly NumericUpDown _fixedH = new() { Minimum = 300, Maximum = 10000, Width = 80 };
        private readonly CheckBox _rememberPos = new() { AutoSize = true };
        private readonly CheckBox _skipNpcImages = new() { AutoSize = true };

        // Localize() で文言を再適用するため、可視文言を持つ要素を保持する。
        private GroupBox _grpBackup, _grpLanguage, _grpMisc, _grpAssetRoot, _grpInventory, _grpNpc, _grpModLoader;
        private Label _lblModLoaderRoot, _lblModLoaderHint, _lblModLoaderStatus;
        private Button _btnBrowseModLoader;
        private Label _lblBaseFolder, _lblBaseHint, _lblRetention, _lblLang, _lblSizeMode, _lblFixedSize, _lblTimes;
        private Label _lblAssetRoot, _lblAssetNote, _lblAssetHint, _lblInvCols, _lblInvRows, _lblNpcHint, _lblSkipNpcHint;
        private Button _btnBrowse, _btnBrowseAsset, _btnOk, _btnCancel;

        private readonly SettingsSection _section;   // 表示するセクション

        // OK で確定された設定（呼び出し側は ShowDialog 後にこれを使う）。
        public Settings Result => _s;

        public SettingsForm(Settings current, SettingsSection section)
        {
            _s = current;
            _view = Settings.Latest(current) ?? current;
            _section = section;
            _originalLang = I18n.CurrentCode;
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;

            var root = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(10) };

            // 全グループを構築（文言再適用のため）するが、root に積むのは対象セクションのみ。
            // LoadValues/SaveValues は全項目を往復させるため、非表示セクションの値も保持される。
            BuildBackupGroup();
            BuildLanguageGroup();
            BuildMiscGroup();
            BuildAssetRootGroup();
            BuildInventoryGroup();
            BuildNpcGroup();
            BuildModLoaderGroup();
            switch (_section)
            {
                case SettingsSection.ModLoader: root.Controls.Add(_grpModLoader); Width = 600; Height = 280; break;   // 高さは FitSection が決める
                case SettingsSection.Backup: root.Controls.Add(_grpBackup); Width = 600; Height = 286; break;   // 高さは FitSection が決める
                case SettingsSection.Language: root.Controls.Add(_grpLanguage); Width = 360; Height = 166; break;
                default: root.Controls.Add(_grpMisc); root.Controls.Add(_grpAssetRoot); root.Controls.Add(_grpInventory); root.Controls.Add(_grpNpc); Width = 600; Height = 650; break;   // 高さは FitSection が決める
            }

            Controls.Add(root);
            Controls.Add(BuildButtonBar());

            LoadValues();
            WireEnableState();
            WireLanguagePreview();

            Localize();
            FitSection();
            I18n.LanguageChanged += Localize;   // コンボでの言語プレビューに自フォームも追従する
        }

        // 自フォームの可視文言を現在言語で再適用する。
        private void Localize()
        {
            // タイトルは表示中のセクションに合わせる。Misc は表示・ゲームの場所・インベントリ・NPC の出力先をまとめた
            // 画面なので「その他」ではなく「全般」と呼ぶ（メニューも同じ）。
            Text = _section switch
            {
                SettingsSection.Backup => I18n.T("settings.group.backup"),
                SettingsSection.Language => I18n.T("settings.group.language"),
                SettingsSection.ModLoader => I18n.T("settings.group.modLoader"),
                _ => I18n.T("settings.group.general"),
            };
            _grpModLoader.Text = I18n.T("settings.group.modLoader");
            _lblModLoaderRoot.Text = I18n.T("settings.modLoaderRoot");
            _btnBrowseModLoader.Text = I18n.T("btn.browse");
            _lblModLoaderHint.Text = I18n.T("settings.modLoaderHint");
            UpdateModLoaderStatus();
            _grpBackup.Text = I18n.T("settings.group.backup");
            _autoBackup.Text = I18n.T("settings.autoBackup");
            _lblBaseFolder.Text = I18n.T("settings.baseFolder");
            _btnBrowse.Text = I18n.T("btn.browse");
            _lblBaseHint.Text = I18n.T("settings.baseHint");
            _autoDelete.Text = I18n.T("settings.autoDelete");
            _lblRetention.Text = I18n.T("settings.retention");

            _grpLanguage.Text = I18n.T("settings.group.language");
            _grpMisc.Text = I18n.T("settings.group.display");
            _lblLang.Text = I18n.T("settings.language");
            _lblSizeMode.Text = I18n.T("settings.windowSize");
            _lblFixedSize.Text = I18n.T("settings.fixedSize");
            _lblTimes.Text = "×";
            _rememberPos.Text = I18n.T("settings.rememberPos");
            _skipNpcImages.Text = I18n.T("settings.skipNpcImages");
            _lblSkipNpcHint.Text = I18n.T("settings.skipNpcImagesHint");

            _grpAssetRoot.Text = I18n.T("settings.group.assetRoot");
            _lblAssetRoot.Text = I18n.T("settings.assetRoot");
            _btnBrowseAsset.Text = I18n.T("btn.browse");
            _lblAssetNote.Text = I18n.T("settings.assetNote");
            _lblAssetHint.Text = I18n.T("settings.assetHint");

            _grpInventory.Text = I18n.T("settings.group.inventory");
            _lblInvCols.Text = I18n.T("settings.invCols");
            _lblInvRows.Text = I18n.T("settings.invRows");

            _grpNpc.Text = I18n.T("settings.group.npc");
            _npcPerWorld.Text = I18n.T("settings.npcPerWorld");
            _lblNpcHint.Text = I18n.T("settings.npcPerWorldHint");

            // ウィンドウサイズモードのコンボ（選択は維持）。
            int sizeIdx = _sizeMode.SelectedIndex;
            _sizeMode.Items.Clear();
            _sizeMode.Items.AddRange(new object[] { I18n.T("settings.sizeMode.remember"), I18n.T("settings.sizeMode.fixed") });
            _sizeMode.SelectedIndex = sizeIdx >= 0 ? sizeIdx : (_s.WindowSizeMode == WindowSizeMode.Fixed ? 1 : 0);

            _btnOk.Text = I18n.T("btn.ok");
            _btnCancel.Text = I18n.T("btn.cancel");
        }

        // 言語イベントの登録解除（リーク防止）。
        protected override void Dispose(bool disposing)
        {
            if (disposing) I18n.LanguageChanged -= Localize;
            base.Dispose(disposing);
        }

        // 「バックアップ」グループ。
        private GroupBox BuildBackupGroup()
        {
            _grpBackup = new GroupBox { Width = 550, Height = 180, Margin = new Padding(3) };
            var t = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(8, 20, 8, 8) };

            int r = 0;
            t.Controls.Add(_autoBackup, 0, r); t.SetColumnSpan(_autoBackup, 2); r++;

            _lblBaseFolder = new Label { AutoSize = true, Padding = new Padding(0, 6, 4, 0) };
            t.Controls.Add(_lblBaseFolder, 0, r);
            var folderRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            _btnBrowse = new Button { AutoSize = true };
            _btnBrowse.Click += (_, _) =>
            {
                using var d = new FolderBrowserDialog { Description = I18n.T("settings.browseDesc") };
                if (Directory.Exists(_baseFolder.Text)) d.SelectedPath = _baseFolder.Text;
                if (d.ShowDialog(this) == DialogResult.OK) _baseFolder.Text = d.SelectedPath;
            };
            folderRow.Controls.Add(_baseFolder); folderRow.Controls.Add(_btnBrowse);
            t.Controls.Add(folderRow, 1, r); r++;

            _lblBaseHint = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(390, 0) };
            t.Controls.Add(_lblBaseHint, 1, r); r++;

            t.Controls.Add(_autoDelete, 0, r); t.SetColumnSpan(_autoDelete, 2); r++;

            _lblRetention = new Label { AutoSize = true, Padding = new Padding(0, 6, 4, 0) };
            t.Controls.Add(_lblRetention, 0, r);
            t.Controls.Add(_retention, 1, r); r++;

            _grpBackup.Controls.Add(t);
            return _grpBackup;
        }

        // 「言語/Language」グループ。
        private GroupBox BuildLanguageGroup()
        {
            _grpLanguage = new GroupBox { Width = 320, Height = 70, Margin = new Padding(3) };
            var t = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(8, 20, 8, 8) };

            // 言語一覧は I18n から動的生成する（lang\ に JSON を置くだけで増える）。
            PopulateLanguages();
            _lblLang = new Label { AutoSize = true, Padding = new Padding(0, 6, 4, 0) };
            t.Controls.Add(_lblLang, 0, 0);
            t.Controls.Add(_lang, 1, 0);

            _grpLanguage.Controls.Add(t);
            return _grpLanguage;
        }

        // 「表示」グループ（ウィンドウサイズなど画面表示に関する設定）。
        private GroupBox BuildMiscGroup()
        {
            _grpMisc = new GroupBox { Width = 550, Height = 190, Margin = new Padding(3) };
            var t = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(8, 20, 8, 8) };

            int r = 0;
            // サイズモードの項目は Localize() で設定する。
            _sizeMode.Items.AddRange(new object[] { "", "" });
            _lblSizeMode = new Label { AutoSize = true, Padding = new Padding(0, 6, 4, 0) };
            t.Controls.Add(_lblSizeMode, 0, r);
            t.Controls.Add(_sizeMode, 1, r); r++;

            _lblFixedSize = new Label { AutoSize = true, Padding = new Padding(0, 6, 4, 0) };
            t.Controls.Add(_lblFixedSize, 0, r);
            var sizeRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            sizeRow.Controls.Add(_fixedW);
            _lblTimes = new Label { Text = "×", AutoSize = true, Padding = new Padding(4, 6, 4, 0) };
            sizeRow.Controls.Add(_lblTimes);
            sizeRow.Controls.Add(_fixedH);
            t.Controls.Add(sizeRow, 1, r); r++;

            t.Controls.Add(_rememberPos, 0, r); t.SetColumnSpan(_rememberPos, 2); r++;

            t.Controls.Add(_skipNpcImages, 0, r); t.SetColumnSpan(_skipNpcImages, 2); r++;
            _lblSkipNpcHint = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(510, 0) };
            t.Controls.Add(_lblSkipNpcHint, 0, r); t.SetColumnSpan(_lblSkipNpcHint, 2); r++;

            _grpMisc.Controls.Add(t);
            return _grpMisc;
        }

        // 「インストールフォルダ指定」グループ（ゲーム導入先）。インベントリ以外の機能でも参照する共通設定。
        private GroupBox BuildAssetRootGroup()
        {
            _grpAssetRoot = new GroupBox { Width = 550, Height = 130, Margin = new Padding(3) };
            var t = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(8, 20, 8, 8) };

            int r = 0;
            _lblAssetRoot = new Label { AutoSize = true, Padding = new Padding(0, 6, 4, 0) };
            t.Controls.Add(_lblAssetRoot, 0, r);
            var folderRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            _assetRoot.Width = 300;   // 見出しと参照ボタンを含めて枠に収まる幅
            _btnBrowseAsset = new Button { AutoSize = true };
            _btnBrowseAsset.Click += (_, _) =>
            {
                using var d = new FolderBrowserDialog { Description = I18n.T("settings.browseAssetDesc") };
                if (Directory.Exists(_assetRoot.Text)) d.SelectedPath = _assetRoot.Text;
                if (d.ShowDialog(this) == DialogResult.OK) _assetRoot.Text = d.SelectedPath;
            };
            folderRow.Controls.Add(_assetRoot); folderRow.Controls.Add(_btnBrowseAsset);
            t.Controls.Add(folderRow, 1, r); r++;

            _lblAssetNote = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(390, 0) };
            t.Controls.Add(_lblAssetNote, 1, r); r++;

            _lblAssetHint = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(390, 0) };
            t.Controls.Add(_lblAssetHint, 1, r); r++;

            _grpAssetRoot.Controls.Add(t);
            return _grpAssetRoot;
        }

        // 「ModLoader 連携」グループ（ローダのフォルダ。装備欄 MOD の装備と、装備画像 MOD の絵を表示に使う）。
        private GroupBox BuildModLoaderGroup()
        {
            _grpModLoader = new GroupBox { Width = 550, Height = 170, Margin = new Padding(3) };
            // 見出しは入力欄の上に置く（パスが長いので入力欄を広く取る）。高さは文言の長さで決める（FitSection）。
            var t = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(8, 8, 8, 8) };

            int r = 0;
            _lblModLoaderRoot = new Label { AutoSize = true, Padding = new Padding(0, 2, 0, 0) };
            t.Controls.Add(_lblModLoaderRoot, 0, r); r++;
            _modLoaderRoot.Width = 430;
            var folderRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            _btnBrowseModLoader = new Button { AutoSize = true };
            _btnBrowseModLoader.Click += (_, _) =>
            {
                using var d = new FolderBrowserDialog { Description = I18n.T("settings.browseModLoaderDesc") };
                if (Directory.Exists(_modLoaderRoot.Text)) d.SelectedPath = _modLoaderRoot.Text;
                if (d.ShowDialog(this) == DialogResult.OK) _modLoaderRoot.Text = d.SelectedPath;
            };
            folderRow.Controls.Add(_modLoaderRoot); folderRow.Controls.Add(_btnBrowseModLoader);
            t.Controls.Add(folderRow, 0, r); r++;

            _lblModLoaderStatus = new Label { AutoSize = true, MaximumSize = new Size(510, 0), Margin = new Padding(3, 4, 3, 4) };
            t.Controls.Add(_lblModLoaderStatus, 0, r); r++;
            _lblModLoaderHint = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(510, 0) };
            t.Controls.Add(_lblModLoaderHint, 0, r); r++;
            _modLoaderRoot.TextChanged += (_, _) => UpdateModLoaderStatus();

            _grpModLoader.Controls.Add(t);
            return _grpModLoader;
        }

        // 入力中のフォルダで、ローダと連携する MOD が見つかるかを表示する。
        private void UpdateModLoaderStatus()
        {
            if (_lblModLoaderStatus == null) return;
            string text = _modLoaderRoot.Text.Trim();
            if (text.Length == 0) { _lblModLoaderStatus.Text = I18n.T("settings.modLoader.off"); _lblModLoaderStatus.ForeColor = SystemColors.GrayText; FitSection(); return; }
            string root = ModLoaderLink.Normalize(text);
            if (root == null) { _lblModLoaderStatus.Text = I18n.T("settings.modLoader.notFound"); _lblModLoaderStatus.ForeColor = Color.Firebrick; FitSection(); return; }
            bool eq = ModLoaderLink.FindMod(ModLoaderLink.EquipmentSlotsMod, root) != null;
            bool img = ModLoaderLink.FindMod(ModLoaderLink.ItemImageMod, root) != null;
            _lblModLoaderStatus.Text = I18n.T("settings.modLoader.found",
                I18n.T(eq ? "settings.modLoader.yes" : "settings.modLoader.no"),
                I18n.T(img ? "settings.modLoader.yes" : "settings.modLoader.no"));
            _lblModLoaderStatus.ForeColor = eq || img ? Color.ForestGreen : Color.DarkGoldenrod;
            FitSection();
        }

        // 画面の高さを文言に合わせる（言語や状態の文で行数が変わるので、枠の高さを固定にしない）。
        // 枠の高さ = 中身 + 枠の見出しと下端の分。画面 = 枠の合計 + 外側の余白 + ボタン列。画面に収まらなければスクロールする。
        private void FitSection()
        {
            GroupBox[] groups = _section switch
            {
                SettingsSection.ModLoader => new[] { _grpModLoader },
                SettingsSection.Backup => new[] { _grpBackup },
                SettingsSection.Language => new[] { _grpLanguage },
                _ => new[] { _grpMisc, _grpAssetRoot, _grpInventory, _grpNpc },
            };
            if (groups.Any(g => g == null)) return;
            int total = 0;
            foreach (var g in groups)
            {
                if (g.Controls.Count > 0 && g.Controls[0] is TableLayoutPanel t)
                    g.Height = t.GetPreferredSize(new Size(g.DisplayRectangle.Width, 0)).Height + (g.Height - g.DisplayRectangle.Height);
                total += g.Height + g.Margin.Vertical;
            }
            int wanted = total + 20 + 46 + 4;
            int max = (Screen.FromControl(this)?.WorkingArea.Height ?? wanted) - (Height - ClientSize.Height);
            ClientSize = new Size(ClientSize.Width, Math.Min(wanted, max));
        }

        // 「インベントリ」グループ（グリッド列数/行数）。
        private GroupBox BuildInventoryGroup()
        {
            _grpInventory = new GroupBox { Width = 550, Height = 100, Margin = new Padding(3) };
            var t = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(8, 20, 8, 8) };

            int r = 0;
            _lblInvCols = new Label { AutoSize = true, Padding = new Padding(0, 6, 4, 0) };
            t.Controls.Add(_lblInvCols, 0, r);
            t.Controls.Add(_invCols, 1, r); r++;

            _lblInvRows = new Label { AutoSize = true, Padding = new Padding(0, 6, 4, 0) };
            t.Controls.Add(_lblInvRows, 0, r);
            t.Controls.Add(_invRows, 1, r); r++;

            _grpInventory.Controls.Add(t);
            return _grpInventory;
        }

        // 「NPCエクスポート」グループ（ワールド毎に分けるか）。
        private GroupBox BuildNpcGroup()
        {
            _grpNpc = new GroupBox { Width = 550, Height = 90, Margin = new Padding(3) };
            var t = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(8, 20, 8, 8) };

            t.Controls.Add(_npcPerWorld, 0, 0);
            _lblNpcHint = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, MaximumSize = new Size(510, 0) };
            t.Controls.Add(_lblNpcHint, 0, 1);

            _grpNpc.Controls.Add(t);
            return _grpNpc;
        }

        // 言語コンボを I18n.GetAvailableLanguages() で（再）構築する。現在の選択コードを維持する。
        private void PopulateLanguages()
        {
            string keep = (_lang.SelectedItem as LangItem)?.Code ?? _s.Language;
            _lang.Items.Clear();
            LangItem sel = null;
            foreach (var (code, name) in I18n.GetAvailableLanguages())
            {
                var item = new LangItem { Code = code, Name = name };
                _lang.Items.Add(item);
                if (code == keep) sel = item;
            }
            if (sel != null) _lang.SelectedItem = sel;
            else if (_lang.Items.Count > 0) _lang.SelectedIndex = 0;
        }

        // コンボの言語変更で即時プレビューする（OK で確定保存、キャンセルで元へ戻す）。
        private void WireLanguagePreview()
        {
            _lang.SelectedIndexChanged += (_, _) =>
            {
                if (_lang.SelectedItem is LangItem li) I18n.SetLanguage(li.Code);
            };
        }

        // 下部の OK / キャンセル。
        private Panel BuildButtonBar()
        {
            var bar = new Panel { Dock = DockStyle.Bottom, Height = 46, Padding = new Padding(0, 8, 8, 10) };
            _btnOk = new Button { Dock = DockStyle.Right, Width = 90, DialogResult = DialogResult.OK };
            _btnCancel = new Button { Dock = DockStyle.Right, Width = 90, DialogResult = DialogResult.Cancel };
            _btnOk.Click += (_, _) => { SaveValues(); Settings.Save(_s); };
            bar.Controls.Add(_btnOk); bar.Controls.Add(_btnCancel);
            AcceptButton = _btnOk; CancelButton = _btnCancel;
            return bar;
        }

        // キャンセルで閉じたときは言語プレビューを元へ戻す（OK 時は選択言語のまま）。
        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (DialogResult != DialogResult.OK && I18n.CurrentCode != _originalLang)
                I18n.SetLanguage(_originalLang);
            base.OnFormClosed(e);
        }

        // 設定値をウィジェットへ反映する（もう一方のエディタが変えた項目は最新。_view）。
        private void LoadValues()
        {
            _autoBackup.Checked = _view.AutoBackupEnabled;
            _baseFolder.Text = _view.BackupBaseFolderOverride;
            _autoDelete.Checked = _view.AutoDeleteOldBackups;
            _retention.Value = Math.Clamp(_view.BackupRetentionCount, (int)_retention.Minimum, (int)_retention.Maximum);

            // 言語は PopulateLanguages() で現在コードに合わせて選択済み。
            _sizeMode.SelectedIndex = _view.WindowSizeMode == WindowSizeMode.Fixed ? 1 : 0;
            _fixedW.Value = Math.Clamp(_view.FixedWindowWidth, (int)_fixedW.Minimum, (int)_fixedW.Maximum);
            _fixedH.Value = Math.Clamp(_view.FixedWindowHeight, (int)_fixedH.Minimum, (int)_fixedH.Maximum);
            _rememberPos.Checked = _view.RememberWindowPosition;
            _skipNpcImages.Checked = _view.SkipNpcImageLoading;

            _assetRoot.Text = _view.GameAssetRoot;
            _modLoaderRoot.Text = _view.ModLoaderRoot;
            _invCols.Value = Math.Clamp(_view.InventoryGridColumns, (int)_invCols.Minimum, (int)_invCols.Maximum);
            _invRows.Value = Math.Clamp(_view.InventoryGridRows, (int)_invRows.Minimum, (int)_invRows.Maximum);

            _npcPerWorld.Checked = _view.NpcExportPerWorld;
        }

        // ウィジェットの値を設定へ書き戻す。
        private void SaveValues()
        {
            _s.AutoBackupEnabled = _autoBackup.Checked;
            _s.BackupBaseFolderOverride = _baseFolder.Text.Trim();
            _s.AutoDeleteOldBackups = _autoDelete.Checked;
            _s.BackupRetentionCount = (int)_retention.Value;

            _s.Language = (_lang.SelectedItem as LangItem)?.Code ?? "ja";
            _s.WindowSizeMode = _sizeMode.SelectedIndex == 1 ? WindowSizeMode.Fixed : WindowSizeMode.RememberLast;
            _s.FixedWindowWidth = (int)_fixedW.Value;
            _s.FixedWindowHeight = (int)_fixedH.Value;
            _s.RememberWindowPosition = _rememberPos.Checked;
            _s.SkipNpcImageLoading = _skipNpcImages.Checked;

            _s.GameAssetRoot = _assetRoot.Text.Trim();
            _s.ModLoaderRoot = _modLoaderRoot.Text.Trim();
            _s.InventoryGridColumns = (int)_invCols.Value;
            _s.InventoryGridRows = (int)_invRows.Value;

            _s.NpcExportPerWorld = _npcPerWorld.Checked;
        }

        // チェック状態に応じて関連ウィジェットの有効/無効を切り替える。
        private void WireEnableState()
        {
            void Update()
            {
                _retention.Enabled = _autoDelete.Checked;
                bool fixedMode = _sizeMode.SelectedIndex == 1;
                _fixedW.Enabled = _fixedH.Enabled = fixedMode;
            }
            _autoDelete.CheckedChanged += (_, _) => Update();
            _sizeMode.SelectedIndexChanged += (_, _) => Update();
            Update();
        }
    }
}
