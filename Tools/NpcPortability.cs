// NPC のエクスポート/インポート。
// エクスポート: NPC レコード(JSON)＋ characters/{名前}/ の画像を 1 つの zip にまとめる。
// インポート: zip から取り込み、配置先(ダンジョン以外の area + facility)・登録先(住人/冒険者)を
// 指定して world へ挿入する。画像は対象ワールドの characters/ へ展開し、image_src を貼り替える。
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;

namespace InstantaleSaveEditor
{
    // zip から読み出した NPC パッケージ。
    internal sealed class NpcPackage
    {
        public JsonObject Npc;                              // NPC 本体（クローン済み）
        public string OriginalName = "";                   // 出力時の名前（画像フォルダ名）
        public string SourceWorld = "";                    // 出典ワールド名
        public Dictionary<string, byte[]> Images = new();  // 画像ファイル名 → 中身
    }

    // npc\ ライブラリ一覧の表示用メタ情報（NPC 本体は読まず、名前・出典・顔画像のみ）。
    internal sealed class NpcPackageInfo
    {
        public string Path = "";          // zip のフルパス
        public string Name = "";          // 表示名
        public string SourceWorld = "";   // 出典ワールド名
        public string Job = "";           // 職業
        public byte[] FaceImage;          // 顔画像（あれば）
    }

    // NPC 移植（エクスポート/インポート）の入出力ロジック。UI は NpcImportDialog 側。
    internal static class NpcPortability
    {
        public const string Format = "instantale_npc";

        // ---------------- npc\ ライブラリ ----------------
        // ワールド名が不明なときに使うフォルダ名。
        public const string UnknownWorld = "unknown";

        // ワールド毎に分けない設定のときの集約フォルダ名。
        public const string AllWorld = "ALL";

        // エクスポート先のフォルダ名を設定に従って決める（ワールド毎=source / まとめる=ALL）。
        public static string ExportWorldName(string source)
            => (Settings.Current?.NpcExportPerWorld ?? true) ? source : AllWorld;

        // exe 隣の npc ディレクトリ（エクスポート先＝インポート一覧の親）。配下を npc\{ワールド名}\ で分ける。
        // 単一ファイル発行では Assembly.Location が空になるため ProcessPath を使う。
        public static string BaseDir()
        {
            string dir = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? AppContext.BaseDirectory;
            return Path.Combine(dir, "npc");
        }

        // npc\{ワールド名}\ のフルパス（空なら unknown フォルダ）。
        public static string WorldDir(string worldName)
            => Path.Combine(BaseDir(), SafeFileName(string.IsNullOrWhiteSpace(worldName) ? UnknownWorld : worldName));

        // npc\{ワールド名}\ 配下の重複しないエクスポート先パスを返す（name.zip, name(2).zip, ...）。
        public static string FreeExportPath(string name, string worldName)
        {
            string dir = WorldDir(worldName);
            Directory.CreateDirectory(dir);
            string safe = SafeFileName(name);
            string path = Path.Combine(dir, safe + ".zip");
            for (int i = 2; File.Exists(path) && i < 1000; i++)
                path = Path.Combine(dir, $"{safe}({i}).zip");
            return path;
        }

        // npc\ 直下の、zip を1つ以上含むワールドフォルダ名を列挙する（名前順）。
        public static List<string> ListWorlds()
        {
            var list = new List<string>();
            string dir = BaseDir();
            if (!Directory.Exists(dir)) return list;
            foreach (var sub in Directory.EnumerateDirectories(dir))
                try { if (Directory.EnumerateFiles(sub, "*.zip").Any()) list.Add(Path.GetFileName(sub)); }
                catch { /* 走査失敗フォルダは飛ばす */ }
            return list.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        }

        // npc\{ワールド名}\ 配下の全 zip の概要を列挙する（壊れた zip は飛ばす。名前順）。
        public static List<NpcPackageInfo> ListLibrary(string worldName)
        {
            var list = new List<NpcPackageInfo>();
            string dir = WorldDir(worldName);
            if (!Directory.Exists(dir)) return list;
            foreach (var zipPath in Directory.EnumerateFiles(dir, "*.zip"))
                try { list.Add(ReadInfo(zipPath)); } catch { /* 壊れた zip は無視 */ }
            return list.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        // zip のメタ情報＋顔画像だけを読む（一覧表示用。NPC 本体は読み込まない）。
        public static NpcPackageInfo ReadInfo(string zipPath)
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var jsonEntry = zip.GetEntry("npc.json")
                ?? throw new InvalidDataException(I18n.T("npcpkg.err.noJson"));
            // 本体の JSON にも上限を付ける（膨らませた npc.json の zip を置くだけで、一覧を作るときに全部展開されないように）。
            var wrapper = JsonNode.Parse(ZipSafe.ReadAllText(jsonEntry))?.AsObject();
            if (wrapper == null || J.Str(wrapper, "format") != Format)
                throw new InvalidDataException(I18n.T("npcpkg.err.badFormat"));
            var npc = J.Obj(wrapper, "npc");
            var info = new NpcPackageInfo
            {
                Path = zipPath,
                Name = J.Str(wrapper, "original_name", npc != null ? J.Str(npc, "name") : ""),
                SourceWorld = J.Str(wrapper, "source_world"),
                Job = npc != null ? J.Str(npc, "job") : "",
            };
            var face = zip.GetEntry("images/face_image.png");
            if (face != null) info.FaceImage = ZipSafe.ReadAllBytes(face);
            return info;
        }

        // ファイル名に使えない文字を '_' に置き換える。区切り文字・".."・予約デバイス名も潰すため
        // SafePath.FileName に委譲する（名前は zip 由来＝信頼できない値でもフォルダ名に使われる）。
        public static string SafeFileName(string s) => SafePath.FileName(s, "npc");

        // ---------------- エクスポート ----------------
        // NPC 本体 + characters/{名前}/*.png を destZip に書き出す。返り値は入れた画像の数。
        public static int Export(JsonObject npc, string worldDir, string sourceWorld, string originalId, string destZip)
        {
            string name = J.Str(npc, "name");
            // 名前は開いたワールド JSON 由来。ゲームがフォルダ名を作るのと同じ規則で引く。
            string charDir = (worldDir != null && name.Length > 0)
                ? SafePath.GameDir(Path.Combine(worldDir, "characters"), name) : null;
            // 名前のフォルダが無ければ、image_src が指す画像のフォルダ（別の PC のパスなら手元に読み替えたもの）。
            if (worldDir != null && (charDir == null || !Directory.Exists(charDir)))
                charDir = ImageFolderOf(npc, worldDir) ?? charDir;

            var clone = (JsonObject)npc.DeepClone();
            SanitizeForExport(clone);

            var wrapper = new JsonObject
            {
                ["format"] = Format,
                ["version"] = 1,
                ["source_world"] = sourceWorld ?? "",
                ["original_id"] = originalId ?? "",
                ["original_name"] = name,
                ["npc"] = clone,
            };

            if (File.Exists(destZip)) File.Delete(destZip);
            using var zip = ZipFile.Open(destZip, ZipArchiveMode.Create);
            var entry = zip.CreateEntry("npc.json");
            using (var w = new StreamWriter(entry.Open(), new UTF8Encoding(false)))
                w.Write(wrapper.ToJsonString(Codec.Pretty));

            int images = 0;
            if (charDir != null && Directory.Exists(charDir))
                foreach (var file in Directory.EnumerateFiles(charDir, "*.png"))
                { zip.CreateEntryFromFile(file, "images/" + Path.GetFileName(file)); images++; }
            return images;
        }

        // image_src が指す画像のうち、手元で見つかった最初のもののフォルダ。見つからなければ null。
        private static string ImageFolderOf(JsonObject npc, string worldDir)
        {
            if (J.Obj(npc, "image_src") is not JsonObject src) return null;
            foreach (var kv in src)
            {
                if (kv.Value is not JsonValue v || !v.TryGetValue<string>(out var path) || string.IsNullOrEmpty(path)) continue;
                string found = Path.IsPathRooted(path) && File.Exists(path) ? path
                    : ImagePathRepair.LocalPath(path, worldDir, J.Str(npc, "name"));
                if (found != null) return Path.GetDirectoryName(found);
            }
            return null;
        }

        // エクスポート用にNPCを加工する（取込先で持ち越したくない固有状態を初期化する）。
        // relationship / life_log は保持したまま出力し、引き継ぐかはインポート時に選ぶ。
        // display_position_in_battle のみ null にする。
        private static void SanitizeForExport(JsonObject npc)
        {
            if (npc.ContainsKey("display_position_in_battle")) npc["display_position_in_battle"] = null;
        }

        // relationship を引き継がない場合に使う既定値（player のみ・好感度0）。
        // lang は取り込み先ワールドの言語（ゲームは初期値を訳して書く）。
        public static JsonObject DefaultRelationship(string lang) => GameText.InitialRelationship(lang, affinityAsArray: true);

        // ---------------- インポート(読込) ----------------
        // zip を解析して NpcPackage を返す。形式が不正なら例外。
        public static NpcPackage ReadPackage(string zipPath)
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var jsonEntry = zip.GetEntry("npc.json")
                ?? throw new InvalidDataException(I18n.T("npcpkg.err.noJson"));
            // 本体の JSON にも上限を付ける（膨らませた npc.json の zip を置くだけで、一覧を作るときに全部展開されないように）。
            var wrapper = JsonNode.Parse(ZipSafe.ReadAllText(jsonEntry))?.AsObject();
            if (wrapper == null || J.Str(wrapper, "format") != Format)
                throw new InvalidDataException(I18n.T("npcpkg.err.badFormat"));
            if (wrapper["npc"] is not JsonObject npc)
                throw new InvalidDataException(I18n.T("npcpkg.err.noNpcData"));

            var pkg = new NpcPackage
            {
                Npc = (JsonObject)npc.DeepClone(),
                OriginalName = J.Str(wrapper, "original_name", J.Str(npc, "name")),
                SourceWorld = J.Str(wrapper, "source_world"),
            };
            foreach (var e in zip.Entries)
            {
                if (!e.FullName.StartsWith("images/") || e.Name.Length == 0) continue;
                if (ZipSafe.ReadAllBytes(e) is byte[] bytes) pkg.Images[e.Name] = bytes;
            }
            return pkg;
        }

        // 画像を対象キャラフォルダへ書き出す。上書きする画像は image_backup へ控え、戻し方を undo に積む。
        private static void PlaceImages(string charDir, Dictionary<string, byte[]> images, DiskUndo undo)
        {
            bool created = !Directory.Exists(charDir);
            Directory.CreateDirectory(charDir);
            if (created) undo.Add(() => Directory.Delete(charDir));   // 中のファイルは先に消えている

            // zip のエントリ名は信頼できない（Unix 製 zip では ZipArchiveEntry.Name に "\" が残り、
            // "..\..\evil.png" のような値で charDir の外へ書けてしまう）。ファイル名だけに落とす。
            var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in images)
            {
                string file = SafePath.FileName(kv.Key, null);
                if (file == null) continue;
                string dest = SafePath.ResolveUnder(charDir, file);
                if (dest == null) continue;
                byte[] old = File.Exists(dest) ? File.ReadAllBytes(dest) : null;
                undo.Add(() => { if (old != null) File.WriteAllBytes(dest, old); else File.Delete(dest); });
                ImageBackup.Write(dest, kv.Value);
                placed.Add(file);
            }

            // 縮小色だけが新しくなると、前の人の退避画像が「元の縮小色」として残り、次の切替で戻ってしまう。
            string stale = Path.Combine(charDir, NpcImagePanel.BackupFile);
            if (placed.Contains("reduced_color_image.png") && !placed.Contains(NpcImagePanel.BackupFile) && File.Exists(stale))
            {
                byte[] old = File.ReadAllBytes(stale);
                ImageBackup.Keep(stale);
                undo.Add(() => File.WriteAllBytes(stale, old));
                File.Delete(stale);
            }
        }

        // image_src の各パス(文字列値)を charDir/{元ファイル名} へ貼り替える。charDir が null なら null にする。
        public static void RewriteImageSrc(JsonObject npc, string charDir)
        {
            if (J.Obj(npc, "image_src") is not JsonObject src) return;
            foreach (var key in src.Select(p => p.Key).ToList())
                if (src[key] is JsonValue v && v.TryGetValue<string>(out var path) && !string.IsNullOrEmpty(path))
                    src[key] = charDir != null ? Path.Combine(charDir, Path.GetFileName(path)) : null;
        }

        // index.npc から未使用の NPC ID を採番する(既存キーは飛ばす)。
        public static string NextNpcId(JsonObject index, JsonObject npcs)
        {
            int cur = (int)J.Int(index, "npc", 0);
            while (npcs.ContainsKey(cur.ToString())) cur++;
            index["npc"] = cur + 1;
            return cur.ToString();
        }

        // 画像フォルダの改名（renames＝既存 NPC と新しい名前）と、取り込む画像の展開をまとめて行う。
        // フォルダ名はゲームと同じ規則で名前から作る（名前に < > : " 等が入ってもゲームと同じ場所を指す）。
        // 途中で失敗したら、そこまでの変更を戻してから例外を通す（戻し切れなければ restored=false）。
        // データ（npcs）には触らない。返り値は、改名できた NPC の新しい画像フォルダ（元が無かった人は含まない）。
        public static Dictionary<JsonObject, string> ApplyImages(string worldDir, string incomingName,
            Dictionary<string, byte[]> images, List<(JsonObject npc, string newName)> renames, out bool restored)
        {
            restored = true;
            var moved = new Dictionary<JsonObject, string>();
            string baseDir = Path.Combine(worldDir, "characters");
            var undo = new DiskUndo();
            try
            {
                // 同名の NPC どうしは1つのフォルダを共有している。最初の1人へ移し、2人目からは移動先を複製する。
                var newHome = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var (npc, newName) in renames)
                {
                    string oldDir = SafePath.GameDir(baseDir, J.Str(npc, "name"));
                    string newDir = Path.Combine(baseDir, SafePath.GameName(newName));
                    if (newHome.TryGetValue(oldDir, out string home))
                    {
                        undo.Add(() => { if (Directory.Exists(newDir)) Directory.Delete(newDir, recursive: true); });
                        Directory.CreateDirectory(newDir);
                        foreach (var f in Directory.GetFiles(home)) File.Copy(f, Path.Combine(newDir, Path.GetFileName(f)));
                    }
                    else if (Directory.Exists(oldDir))
                    {
                        Directory.Move(oldDir, newDir);
                        undo.Add(() => Directory.Move(newDir, oldDir));
                        newHome[oldDir] = newDir;
                    }
                    else continue;   // 元から画像が無い
                    moved[npc] = newDir;
                }
                PlaceImages(Path.Combine(baseDir, SafePath.GameName(incomingName)), images, undo);
                return moved;
            }
            catch { restored = undo.Run(); throw; }
        }

        // 名前が違っても、ゲームの規則で同じ画像フォルダになるか（Windows は大文字小文字を区別しない）。
        public static bool SameFolder(string a, string b)
            => string.Equals(SafePath.GameName(a), SafePath.GameName(b), StringComparison.OrdinalIgnoreCase);

        // 同じ画像フォルダを使う NPC が居るか。
        // フォルダだけが残っていても、使う人が居なければ重複には数えない（上書き前の画像は控える）。
        public static bool NameExists(JsonObject npcs, string name)
            => !string.IsNullOrEmpty(name) && npcs != null
               && npcs.Any(p => p.Value is JsonObject o && SameFolder(J.Str(o, "name"), name));
    }

    // ---------------- インポート設定ダイアログ ----------------
    // 上部のプルダウンで npc\ 配下のワールドを選び、そのワールドの NPC 一覧から1体を選んで、
    // 配置先(ダンジョン以外の area + facility)・登録先(住人/冒険者)・名前重複の解決を指定し、
    // OK で world へ挿入する。開いていたワールドは settings.json に保存し次回復元する。
    internal sealed class NpcImportDialog : Form
    {
        private readonly JsonObject _root;
        private readonly string _worldDir;
        private readonly List<string> _worlds;          // npc\ 配下のワールド名一覧
        private List<NpcPackageInfo> _infos = new();    // 選択中ワールドの NPC 一覧
        private NpcPackage _pkg;                         // 選択中パッケージ（未選択なら null）
        private readonly JsonObject _areas, _npcs, _index;

        private readonly ComboBox _cbWorld = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        private readonly ListBox _lstPackages = new() { Dock = DockStyle.Fill, IntegralHeight = false };
        private PictureBox _pbFace;                      // プレビュー顔画像
        private TextBox _tbPreview;                      // プレビュー本文

        private readonly ComboBox _cbArea = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        private readonly ComboBox _cbFac = new() { DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
        private readonly CheckBox _chkAdventurer = new() { Text = I18n.T("npcimport.adventurer"), AutoSize = true, Checked = true };
        private readonly CheckBox _chkRelationship = new() { Text = I18n.T("npcimport.inheritRel"), AutoSize = true, Checked = true };
        private readonly CheckBox _chkLifeLog = new() { Text = I18n.T("npcimport.inheritLog"), AutoSize = true, Checked = true };

        private readonly GroupBox _grpCollision = new() { Text = I18n.T("npcimport.collision"), Dock = DockStyle.Fill, Visible = false, Height = 210 };
        private readonly RadioButton _rbRenameNew = new() { Text = I18n.T("npcimport.renameNew"), AutoSize = true, Checked = true };
        private readonly RadioButton _rbRenameExisting = new() { Text = I18n.T("npcimport.renameExisting"), AutoSize = true };
        private readonly RadioButton _rbOverwrite = new() { Text = I18n.T("npcimport.overwrite"), AutoSize = true };
        private readonly TextBox _tbName = new();          // 取込NPCの名前
        private readonly TextBox _tbExistingNew = new();   // 既存NPCの新しい名前
        private readonly Label _lblOverwrite = new() { ForeColor = Color.DimGray, AutoSize = true, Padding = new Padding(2, 4, 0, 0) };
        private readonly Label _lblWarn = new() { ForeColor = Color.Firebrick, AutoSize = false, Dock = DockStyle.Fill };

        public string ResultSummary { get; private set; }
        // 取り込んだ NPC の ID（ワールドタブがツリーで新規ノードを選択するのに使う）。
        public string ImportedId { get; private set; }

        // presetAreaId を指定すると配置エリアをその area で初期化する
        //（ワールドタブのツリー右クリックから、右クリックした所属エリアを引き継ぐ用）。
        public NpcImportDialog(JsonObject root, string worldDir, List<string> worlds, string presetAreaId = null)
        {
            _root = root; _worldDir = worldDir; _worlds = worlds ?? new List<string>();
            _areas = J.Obj(_root, "areas"); _npcs = J.Obj(_root, "npcs"); _index = J.Obj(_root, "index");

            Text = I18n.T("npcimport.title");
            Width = 860; Height = 660; StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false; MaximizeBox = false;

            // 左：一覧 / 右：プレビュー＋設定＋ボタン
            var main = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Padding = new Padding(10) };
            main.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 220));
            main.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            main.Controls.Add(BuildList(), 0, 0);

            var right = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(8, 0, 0, 0) };
            right.RowStyles.Add(new RowStyle(SizeType.Absolute, 150));   // プレビュー
            right.RowStyles.Add(new RowStyle(SizeType.Percent, 100));    // 設定
            right.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));    // ボタン
            right.Controls.Add(BuildPreview(), 0, 0);
            right.Controls.Add(BuildSettings(), 0, 1);
            right.Controls.Add(BuildButtons(), 0, 2);
            main.Controls.Add(right, 1, 0);
            Controls.Add(main);

            // 非ダンジョン area を列挙
            if (_areas != null)
                foreach (var kv in _areas.OrderBy(p => p.Key.Length).ThenBy(p => p.Key))
                    if (kv.Value is JsonObject a && J.Str(a, "size") != "dungeon")
                        _cbArea.Items.Add($"{kv.Key}: {J.Str(a, "name", kv.Key)}");
            _cbArea.SelectedIndexChanged += (_, _) => RefillFacilities();
            int presetIdx = AreaComboHelper.FindIndexById(_cbArea, presetAreaId);
            if (_cbArea.Items.Count > 0) _cbArea.SelectedIndex = presetIdx >= 0 ? presetIdx : 0;

            _rbRenameNew.CheckedChanged += (_, _) => UpdateCollisionUi();
            _rbRenameExisting.CheckedChanged += (_, _) => UpdateCollisionUi();
            _rbOverwrite.CheckedChanged += (_, _) => UpdateCollisionUi();

            // 一覧の選択ハンドラを先に張る（ワールド選択→一覧再構築で発火するため）。
            _lstPackages.SelectedIndexChanged += (_, _) => OnSelectPackage();

            // ワールド一覧を載せ、前回のワールド（無ければ先頭）を選ぶ。
            foreach (var w in _worlds) _cbWorld.Items.Add(w);
            _cbWorld.SelectedIndexChanged += (_, _) => ReloadList();
            int initial = 0;
            string last = Settings.Current?.LastImportNpcWorld;
            if (!string.IsNullOrEmpty(last))
            {
                int idx = _worlds.FindIndex(w => string.Equals(w, last, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) initial = idx;   // 見つからなければ先頭(0)
            }
            if (_cbWorld.Items.Count > 0) _cbWorld.SelectedIndex = initial; else ReloadList();
        }

        // 一覧行の表示文字列（名前）。ワールドは上のプルダウンで選ぶため名前のみ。
        private static string FormatListItem(NpcPackageInfo info) => info.Name;

        // 選択中ワールドの NPC 一覧を読み直して反映する（先頭を選択）。
        private void ReloadList()
        {
            string world = _cbWorld.SelectedItem as string;
            _infos = world != null ? NpcPortability.ListLibrary(world) : new List<NpcPackageInfo>();
            _lstPackages.Items.Clear();
            foreach (var info in _infos) _lstPackages.Items.Add(FormatListItem(info));
            if (_lstPackages.Items.Count > 0) _lstPackages.SelectedIndex = 0; else OnSelectPackage();
        }

        // ---- 一覧（ワールド選択＋NPC一覧） ----
        private Control BuildList()
        {
            var p = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
            p.RowStyles.Add(new RowStyle(SizeType.Absolute, 18));   // ワールドラベル
            p.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));   // ワールドプルダウン
            p.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));   // 一覧ヘッダ
            p.RowStyles.Add(new RowStyle(SizeType.Percent, 100));   // NPC一覧
            p.Controls.Add(new Label { Text = I18n.T("npcimport.world"), AutoSize = true, Padding = new Padding(2, 2, 0, 0) }, 0, 0);
            p.Controls.Add(_cbWorld, 0, 1);
            p.Controls.Add(new Label { Text = I18n.T("npcimport.listHeader"), AutoSize = true, Padding = new Padding(2, 2, 0, 2) }, 0, 2);
            p.Controls.Add(_lstPackages, 0, 3);
            return p;
        }

        // 終了時：開いていたワールドを settings.json に保存する（OK/キャンセル問わず）。
        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            try
            {
                if (Settings.Current != null && _cbWorld.SelectedItem is string w)
                {
                    Settings.Current.LastImportNpcWorld = w;
                    Settings.Save(Settings.Current);
                }
            }
            catch { /* 設定保存失敗は致命的にしない */ }
            base.OnFormClosed(e);
        }

        // ---- プレビュー（顔画像＋テキスト要約） ----
        private Control BuildPreview()
        {
            var p = new Panel { Dock = DockStyle.Fill };
            _pbFace = new PictureBox
            {
                SizeMode = PictureBoxSizeMode.Zoom, Width = 100, Height = 130,
                Dock = DockStyle.Left, BorderStyle = BorderStyle.FixedSingle,
                BackColor = Color.FromArgb(230, 230, 230),
            };
            _tbPreview = new TextBox
            {
                Multiline = true, ReadOnly = true, Dock = DockStyle.Fill,
                ScrollBars = ScrollBars.Vertical, WordWrap = true, BackColor = SystemColors.Window,
            };
            // Dock.Fill は残り領域を占めるよう Dock.Left より先に追加する（後だと画像の裏に回り先頭行が隠れる）。
            p.Controls.Add(_tbPreview);
            p.Controls.Add(_pbFace);
            return p;
        }

        // 選択中パッケージの内容をプレビューへ反映する（未選択なら空表示）。
        private void RefreshPreview()
        {
            var old = _pbFace.Image;
            _pbFace.Image = null;
            old?.Dispose();
            if (_pkg != null && _pkg.Images.TryGetValue("face_image.png", out var face))
                try { _pbFace.Image = Image.FromStream(new MemoryStream(face)); } catch { }

            var sb = new StringBuilder();
            if (_pkg != null)
            {
                sb.AppendLine("■ " + J.Str(_pkg.Npc, "name"));
                if (_pkg.SourceWorld.Length > 0) sb.AppendLine(I18n.T("npcimport.sourcePrefix") + _pkg.SourceWorld);
                string job = J.Str(_pkg.Npc, "job");
                if (job.Length > 0) sb.AppendLine(I18n.T("npcimport.jobPrefix") + job);
                sb.AppendLine();
                sb.Append(J.Str(_pkg.Npc, "look_description"));
            }
            _tbPreview.Text = sb.ToString();
        }

        // 一覧の選択が変わったとき：パッケージ本体を読み込み、プレビューと名前重複UIを更新する。
        private void OnSelectPackage()
        {
            int i = _lstPackages.SelectedIndex;
            _pkg = null;
            if (i >= 0 && i < _infos.Count)
            {
                try { _pkg = NpcPortability.ReadPackage(_infos[i].Path); }
                catch (Exception ex)
                {
                    MessageBox.Show(this, I18n.T("msg.loadFailed") + "\n\n" + ex.Message,
                        I18n.T("title.failed"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
            RefreshPreview();
            InitCollisionForPackage();
        }

        private bool _clashPlayer;   // 取り込む NPC が主人公と同じ画像フォルダになる

        // 主人公と同じ画像フォルダ（characters\{名前}\）になる名前か。主人公は npcs に居ないので別に見る。
        private bool IsPlayerName(string name)
            => J.Str(J.Obj(_root, "player_data"), "name") is { Length: > 0 } p && NpcPortability.SameFolder(p, name);

        // 既に使われている名前か（NPC・主人公）。
        private bool NameTaken(string name) => IsPlayerName(name) || NpcPortability.NameExists(_npcs, name);

        // その名前の画像フォルダが既にあるか。改名先に使うと、残っていた別の人の画像と混ざる。
        private bool FolderTaken(string name)
            => _worldDir != null && Directory.Exists(Path.Combine(_worldDir, "characters", SafePath.GameName(name)));

        // 選択中パッケージの名前重複を判定し、解決UIの初期状態を整える。
        private void InitCollisionForPackage()
        {
            if (_pkg == null) { _grpCollision.Visible = false; UpdateCollisionUi(); return; }
            _clashPlayer = IsPlayerName(_pkg.OriginalName);
            bool collide = _clashPlayer || NpcPortability.NameExists(_npcs, _pkg.OriginalName);
            _grpCollision.Visible = collide;
            _rbRenameNew.Checked = true;
            // 主人公の画像と名前は動かせないので、取り込む側の名前を変えるしかない。
            _rbRenameExisting.Enabled = _rbOverwrite.Enabled = !_clashPlayer;
            _tbName.Text = collide ? SuggestFree(_pkg.OriginalName, avoidFolder: false) : _pkg.OriginalName;
            if (collide)
                _tbExistingNew.Text = SuggestFree(_pkg.OriginalName + I18n.T("npcimport.oldSuffix"), avoidFolder: true);
            UpdateCollisionUi();
        }

        // ---- 配置設定 ----
        private Control BuildSettings()
        {
            var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, AutoScroll = true };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            int r = 0;

            t.Controls.Add(Lbl(I18n.T("npcimport.area")), 0, r); t.Controls.Add(_cbArea, 1, r++);
            t.Controls.Add(Lbl(I18n.T("npcimport.facility")), 0, r); t.Controls.Add(_cbFac, 1, r++);

            var regPanel = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
            regPanel.Controls.Add(_chkAdventurer);
            t.Controls.Add(Lbl(I18n.T("npcimport.register")), 0, r); t.Controls.Add(regPanel, 1, r++);

            var inheritPanel = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.TopDown };
            inheritPanel.Controls.Add(_chkRelationship); inheritPanel.Controls.Add(_chkLifeLog);
            t.Controls.Add(Lbl(I18n.T("npcimport.inherit")), 0, r); t.Controls.Add(inheritPanel, 1, r++);

            BuildCollisionGroup();
            t.Controls.Add(_grpCollision, 0, r); t.SetColumnSpan(_grpCollision, 2); r++;

            if (_worldDir == null)
            {
                t.Controls.Add(new Label
                {
                    Text = I18n.T("npcimport.noWorldDir"),
                    ForeColor = Color.Firebrick, AutoSize = true, Padding = new Padding(2, 6, 0, 0),
                }, 1, r++);
            }
            return t;
        }

        private void BuildCollisionGroup()
        {
            var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, Padding = new Padding(8, 4, 8, 4) };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            _tbName.Dock = DockStyle.Fill; _tbExistingNew.Dock = DockStyle.Fill;
            int r = 0;
            t.Controls.Add(_rbRenameNew, 0, r); t.Controls.Add(_tbName, 1, r++);
            t.Controls.Add(_rbRenameExisting, 0, r); t.Controls.Add(_tbExistingNew, 1, r++);
            t.Controls.Add(_rbOverwrite, 0, r); t.Controls.Add(_lblOverwrite, 1, r++);
            t.Controls.Add(_lblWarn, 0, r); t.SetColumnSpan(_lblWarn, 2);
            _grpCollision.Controls.Add(t);
        }

        // ラジオ状態に応じて入力欄の有効/無効と警告表示を更新する。
        private void UpdateCollisionUi()
        {
            if (_pkg == null) { _lblOverwrite.Text = ""; _lblWarn.Text = ""; return; }
            bool renameExisting = _rbRenameExisting.Checked;
            bool overwrite = _rbOverwrite.Checked;
            _tbName.Enabled = !renameExisting && !overwrite;
            _tbExistingNew.Enabled = renameExisting;
            if (renameExisting || overwrite) _tbName.Text = _pkg.OriginalName;
            int dup = _npcs == null ? 0
                : _npcs.Count(p => p.Value is JsonObject o && NpcPortability.SameFolder(J.Str(o, "name"), _pkg.OriginalName));
            _lblOverwrite.Text = overwrite
                ? (dup > 1 ? I18n.T("npcimport.dupOverwrite", dup) : "")
                : "";
            string warn = renameExisting ? I18n.T("npcimport.warnRename")
                        : overwrite ? I18n.T("npcimport.warnOverwrite")
                        : _clashPlayer ? I18n.T("npcimport.warnPlayer") : "";
            if ((renameExisting || overwrite) && _worldDir != null) warn += "\n" + I18n.T("npcimport.warnImages");
            _lblWarn.Text = warn;
        }

        private Control BuildButtons()
        {
            var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(4) };
            var ok = new Button { Text = I18n.T("npcimport.import"), Width = 110 };
            var cancel = new Button { Text = I18n.T("btn.cancel"), Width = 110, DialogResult = DialogResult.Cancel };
            ok.Click += (_, _) => Create();
            bar.Controls.AddRange(new Control[] { ok, cancel });
            CancelButton = cancel;
            return bar;
        }

        // 選択エリアの施設一覧を作り直す。
        private void RefillFacilities()
        {
            string aid = AreaComboHelper.ExtractId(_cbArea.Text);
            AreaComboHelper.FillFacilityItems(_cbFac, _areas, aid);
            if (_cbFac.Items.Count > 0) _cbFac.SelectedIndex = 0; else _cbFac.Text = "";
        }

        // 重複しない名前候補を返す（base, base(2), base(3)...）。
        // avoidFolder なら、画像フォルダだけが残っている名前も避ける。
        private string SuggestFree(string baseName, bool avoidFolder)
        {
            bool Free(string s) => !NameTaken(s) && !(avoidFolder && FolderTaken(s));
            if (Free(baseName)) return baseName;
            for (int i = 2; i < 100; i++)
            {
                string cand = $"{baseName}({i})";
                if (Free(cand)) return cand;
            }
            return baseName + "(" + Guid.NewGuid().ToString("N")[..4] + ")";
        }

        // 入力を検証し、NPC を world へ挿入する。
        // 画像（ディスク）を先に書き、成功してからデータを変える。失敗したら何も変わっていない状態に戻る。
        private void Create()
        {
            if (_pkg == null)
            { MessageBox.Show(this, I18n.T("npcimport.errSelectPackage")); return; }
            if (_areas == null || _npcs == null || _index == null)
            { MessageBox.Show(this, I18n.T("npcimport.errNoContainers")); return; }
            string areaId = AreaComboHelper.ExtractId(_cbArea.Text);
            if (string.IsNullOrEmpty(areaId) || _areas[areaId] is not JsonObject area)
            { MessageBox.Show(this, I18n.T("npcimport.errSelectArea")); return; }
            string facId = AreaComboHelper.ExtractId(_cbFac.Text);

            bool overwrite = _grpCollision.Visible && _rbOverwrite.Checked;
            bool renameExisting = _grpCollision.Visible && _rbRenameExisting.Checked;
            string incomingName, existingNewName = null, overwriteId = null;
            if (overwrite)
            {
                incomingName = _pkg.OriginalName;
                // 同じ名前の人を優先し、居なければ同じ画像フォルダになる名前の人。
                overwriteId = _npcs.FirstOrDefault(p => p.Value is JsonObject o && J.Str(o, "name") == incomingName).Key
                           ?? _npcs.FirstOrDefault(p => p.Value is JsonObject o && NpcPortability.SameFolder(J.Str(o, "name"), incomingName)).Key;
                if (overwriteId == null)
                { MessageBox.Show(this, I18n.T("npcimport.errOverwriteNotFound", incomingName)); return; }
            }
            else if (renameExisting)
            {
                incomingName = _pkg.OriginalName;
                existingNewName = _tbExistingNew.Text.Trim();
                if (string.IsNullOrEmpty(existingNewName))
                { MessageBox.Show(this, I18n.T("npcimport.errExistingName")); return; }
                if (NameTaken(existingNewName))
                { MessageBox.Show(this, I18n.T("npcimport.errNameTaken2", existingNewName)); return; }
                if (FolderTaken(existingNewName))
                { MessageBox.Show(this, I18n.T("npcimport.errFolderTaken", existingNewName)); return; }
            }
            else
            {
                incomingName = _tbName.Text.Trim();
                if (string.IsNullOrEmpty(incomingName))
                { MessageBox.Show(this, I18n.T("npcimport.errIncomingName")); return; }
                if (IsPlayerName(incomingName))
                { MessageBox.Show(this, I18n.T("npcimport.warnPlayer")); return; }
                if (NameTaken(incomingName))
                { MessageBox.Show(this, I18n.T("npcimport.errNameTaken", incomingName)); return; }
            }

            // 既存NPCのリネーム（同名すべて）の割り当て。
            // 元々同名の NPC が複数いる場合、全員を同じ新名にすると別の重複を作ってしまうため連番で分ける。
            var renames = new List<(JsonObject npc, string newName)>();
            if (renameExisting)
                foreach (var kv in _npcs)
                {
                    if (kv.Value is not JsonObject o || !NpcPortability.SameFolder(J.Str(o, "name"), _pkg.OriginalName)) continue;
                    string newName = existingNewName;
                    for (int i = 2; NameTaken(newName) || FolderTaken(newName) || renames.Any(x => NpcPortability.SameFolder(x.newName, newName)); i++)
                        newName = $"{existingNewName}({i})";
                    renames.Add((o, newName));
                }

            // 画像（フォルダの改名・展開）。incomingName は zip の original_name 由来のことがある
            //（衝突が無いと入力欄は非表示のまま）ため、フォルダ名は ApplyImages が GameName で安全な名前にする。
            var moved = new Dictionary<JsonObject, string>();
            if (_worldDir != null)
            {
                bool restored = true;
                try { moved = NpcPortability.ApplyImages(_worldDir, incomingName, _pkg.Images, renames, out restored); }
                catch (Exception ex)
                {
                    MessageBox.Show(this, I18n.T("npcimport.errImageExtract") + "\n" + ex.Message
                        + (restored ? "" : "\n\n" + I18n.T("npcimport.errUndo")), I18n.T("title.error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
            }

            // ここからデータの変更。
            // 画像フォルダの無かった人も、新しい名前のフォルダへ張り替える。元の名前のままだと、
            // そこへ取り込んだ NPC の画像が書かれ、その絵を指してしまう。
            foreach (var (o, newName) in renames)
            {
                o["name"] = newName;
                if (moved.TryGetValue(o, out string dir)) NpcPortability.RewriteImageSrc(o, dir);
                else if (_worldDir != null)
                    NpcPortability.RewriteImageSrc(o, Path.Combine(_worldDir, "characters", SafePath.GameName(newName)));
            }

            // 取込NPCの組み立て。上書き時は既存 id を再利用する。
            var npc = (JsonObject)_pkg.Npc.DeepClone();
            string newId = overwrite ? overwriteId : NpcPortability.NextNpcId(_index, _npcs);
            npc["id"] = newId;
            npc["name"] = incomingName;
            // 上書きする人がいま仲間なら、仲間のまま入れ替える（名簿には残るので、印と居場所も今のままにする）。
            var oldNpc = overwrite ? _npcs[overwriteId] as JsonObject : null;
            bool inParty = overwrite && (J.Arr(J.Obj(_root, "game_variables"), "party")?.Any(x => x?.ToString() == overwriteId) ?? false);
            // 施設未選択は空文字ではなく null（実 NPC のスキーマは未設定を null で持つ。PlayerToNpc と同じ規則）。
            npc["current_area"] = areaId;
            npc["current_location"] = string.IsNullOrEmpty(facId) ? null : JsonValue.Create(facId);
            npc["initial_location"] = new JsonObject
            { ["area"] = areaId, ["node"] = null, ["facility"] = string.IsNullOrEmpty(facId) ? null : JsonValue.Create(facId) };
            npc["location"] = new JsonObject { ["area"] = null, ["node"] = null, ["facility"] = null };
            if (inParty && oldNpc != null)
                foreach (var key in new[] { "current_area", "current_location", "location" })
                    npc[key] = oldNpc[key]?.DeepClone();
            // プロフィール等が空だと、ゲームの読み込みが終わらないことがある。空なら既定の文で補う（PlayerToNpc と同じ）。
            string lang = GameText.LanguageOf(_root);
            if (string.IsNullOrWhiteSpace(J.Str(npc, "profile"))) npc["profile"] = GameText.DefaultProfile(lang);
            if (string.IsNullOrWhiteSpace(J.Str(npc, "personality"))) npc["personality"] = GameText.DefaultPersonality(lang);
            if (string.IsNullOrWhiteSpace(J.Str(npc, "look_description")))
                npc["look_description"] = WorldRecordFactory.DefaultLookDescription(J.Str(npc, "category"), J.Arr(npc, "look"));

            // relationship / life_log は取込データの値を保持（引き継ぐ）。チェックを外したものは既定値に戻す。
            if (!_chkRelationship.Checked) npc["relationship"] = NpcPortability.DefaultRelationship(GameText.LanguageOf(_root));
            if (!_chkLifeLog.Checked) npc["life_log"] = new JsonArray();
            // 元の世界で仲間だった NPC も、取込先ではパーティにいない。"同行中" の印だけ外す（会話の分岐が食い違うため）。
            // ただし仲間を上書きしたときは名簿に残るので、印を付け直す。
            PartyMembers.MarkLeft(npc);
            if (inParty) PartyMembers.MarkJoined(npc, lang);

            // 上書き時は旧配置の登録から外す（id を再利用するため）。
            if (overwrite) RemoveFromAreaLists(overwriteId);

            NpcPortability.RewriteImageSrc(npc, _worldDir != null
                ? Path.Combine(_worldDir, "characters", SafePath.GameName(incomingName)) : null);

            // インベントリの item ID を取込先セーブの index.item で採番し直す（元ワールドの ID の
            // ままだと、ゲームが index.item から配り直す ID と衝突して上書き消滅する）。
            InventoryPanel.ReassignItemIds(_root, npc);
            _npcs[newId] = npc;

            // 冒険者として登録する場合のみ adventurer_npcs へ id を追加
            if (_chkAdventurer.Checked)
            {
                var arr = J.Arr(area, "adventurer_npcs");
                if (arr == null) { arr = new JsonArray(); area["adventurer_npcs"] = arr; }
                if (!arr.Any(x => x?.ToString() == newId)) arr.Add(newId);
            }

            string role = _chkAdventurer.Checked ? I18n.T("npcimport.roleAdventurer") : I18n.T("npcimport.roleNone");
            ImportedId = newId;
            ResultSummary = (overwrite ? I18n.T("npcimport.summary.overwritePrefix", newId, incomingName)
                                       : I18n.T("npcimport.summary.newPrefix", newId, incomingName))
                          + I18n.T("npcimport.summary.area", areaId, J.Str(area, "name", areaId))
                          + (string.IsNullOrEmpty(facId) ? "" : I18n.T("npcimport.summary.facility", facId))
                          + I18n.T("npcimport.summary.placed", role)
                          + (renameExisting ? I18n.T("npcimport.summary.renamed", existingNewName) : "");
            DialogResult = DialogResult.OK;
            Close();
        }

        // 全 area の resident_npcs / adventurer_npcs から指定 id を取り除く（上書き時の旧配置解除）。
        private void RemoveFromAreaLists(string id)
        {
            if (_areas == null) return;
            foreach (var kv in _areas)
            {
                if (kv.Value is not JsonObject a) continue;
                foreach (var key in new[] { "resident_npcs", "adventurer_npcs" })
                {
                    var arr = J.Arr(a, key);
                    if (arr == null) continue;
                    for (int i = arr.Count - 1; i >= 0; i--)
                        if (arr[i]?.ToString() == id) arr.RemoveAt(i);
                }
            }
        }

        private static Label Lbl(string s) => new() { Text = s, AutoSize = true, Padding = new Padding(2, 6, 4, 0) };
    }
}
