// アイテム倉庫。ツール側でアイテムを保持し、exe 隣の item\ 配下へ
// 1アイテム=1 zip（{id}_{名前}.zip、エクスポートと同じ形式）で永続化する。
// 2系統を扱う:
//   ・キャラクター個別倉庫: item\{ワールド名}\{キャラ名}\  （キャラ単位。InventoryPanel が Bind 時に生成）
//   ・全キャラ・ワールド共通倉庫: item\shared\          （静的シングルトン ItemWarehouse.Shared）
// 取り出した品の zip は、ゲームのセーブ（スロットの savedata.json）へ保存した時点で消す（CommitPending）。
// 取り出しただけで消すと、保存せずに閉じたときに、セーブにも倉庫にも残らないため。複製を別の場所へ
// 保存しただけでも消さない（本物のセーブに品が無いまま倉庫から消える）。預けた品の zip は、保存しなくても残す。
// 1インスタンス=1ディレクトリ。移動ロジック（インベントリ⇄倉庫）は InventoryPanel が担う。
using System.Text.Json.Nodes;

namespace InstantaleSaveEditor
{
    internal sealed class ItemWarehouse
    {
        // 倉庫グリッドの寸法（収まらない分はスクロール）。インベントリ2つ分を横並びにするため控えめにする。
        // Rows は最初の行数。品が入りきらなくなったら行を下へ足す（GridRows）。倉庫はツール側の保管箱で、
        // ゲームの所持品のような枠の決まりは無い。以前は満杯になると左上の同じマスへ重ねて置き、下の品が見えなくなった。
        public const int Cols = 6;
        public const int Rows = 12;

        // 今の行数（Rows 以上）。InventoryPanel が倉庫グリッドの寸法に使う。
        public int GridRows => _rows;
        private int _rows = Rows;

        private readonly string _dir;                                                    // この倉庫の zip 保存先（null/空なら無効）
        private readonly JsonObject _items = new();                                       // id -> アイテム本体
        private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal); // id -> zip パス
        private bool _loaded;

        // 取り出し済みで、セーブの保存を待って消す zip（倉庫のインスタンスをまたいで共有する）。
        private static readonly HashSet<string> Pending = new(StringComparer.OrdinalIgnoreCase);
        // 保存は済んだ（品はセーブに入った）が、消せなかった zip。別のファイルを開いても倉庫へ戻さず、次の保存でまた消す。
        private static readonly HashSet<string> Leftover = new(StringComparer.OrdinalIgnoreCase);
        // 取り出した品（所持品に入れた JsonObject そのもの）→ 元の zip。保存しないうちに預け直したとき、
        // 元の zip を消すために使う（残すと、保存しなかったときに元の zip も一覧に戻って品が2つになる）。
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JsonObject, string> TakenFrom = new();

        public ItemWarehouse(string dir) { _dir = dir; }

        // ゲームのセーブを保存した後に呼ぶ。消せなかった分は Leftover に移し、次の保存でもう一度試す。
        public static void CommitPending()
        {
            Leftover.UnionWith(Pending);
            Pending.Clear();
            DeleteLeftover();
        }

        private static void DeleteLeftover()
            => Leftover.RemoveWhere(p => { try { File.Delete(p); return true; } catch { return !File.Exists(p); } });

        // 取り出したまま、まだゲームのセーブへ保存していない品があるか。
        public static bool HasPending => Pending.Count > 0;

        // 保存せずに別のファイルへ移るときに呼ぶ。取り出した品を倉庫へ戻す
        //（個別倉庫は Bind のたびにディスクから読み直すので、共有倉庫だけここで捨てて読み直させる）。
        // 保存済みで消し損ねた zip（Leftover）は戻さない（品はセーブに入っている）。
        public static void RollbackPending()
        {
            DeleteLeftover();
            if (Pending.Count == 0) return;
            Pending.Clear();
            _shared = null;
        }

        // 全キャラ・ワールド共通の倉庫（item\shared）。
        private static ItemWarehouse _shared;
        public static ItemWarehouse Shared => _shared ??= new ItemWarehouse(Path.Combine(BaseDir(), "shared"));

        // exe 隣の item ディレクトリ。単一ファイル発行では Assembly.Location が空になるため ProcessPath を使う。
        public static string BaseDir()
        {
            string dir = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? AppContext.BaseDirectory;
            return Path.Combine(dir, "item");
        }

        // キャラクター個別倉庫のディレクトリ（item\{world}\{char}）。world/char が空なら null（無効）。
        public static string CharDir(string worldName, string charName)
        {
            if (string.IsNullOrWhiteSpace(worldName) || string.IsNullOrWhiteSpace(charName)) return null;
            return Path.Combine(BaseDir(), Safe(worldName), Safe(charName));
        }

        // ---------------- 名前を変えた主人公の個別倉庫 ----------------
        // 個別倉庫の場所は毎回いまの主人公名から決まるため、名前を変えると前の名前の倉庫が画面から見えなくなる
        //（品は item\{ワールド}\{前の名前}\ に残る）。同じワールドの別の名前のフォルダは、同じスロットの主人公の
        // 前の名前とみなし、InventoryPanel が移すかを尋ねる。

        // フォルダの中の倉庫の品（zip）の数。無い・読めないなら 0。
        public static int ZipCount(string dir)
        {
            try { return string.IsNullOrEmpty(dir) || !Directory.Exists(dir) ? 0 : Directory.GetFiles(dir, "*.zip").Length; }
            catch { return 0; }
        }

        // charDir と同じワールドの、ほかの名前の個別倉庫のうち品があるもの（フォルダ, 品の数）。
        public static List<(string dir, int count)> OtherCharDirs(string charDir)
        {
            var list = new List<(string, int)>();
            string parent = string.IsNullOrEmpty(charDir) ? null : Path.GetDirectoryName(charDir);
            if (parent == null || !Directory.Exists(parent)) return list;
            try
            {
                foreach (var d in Directory.GetDirectories(parent).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    if (string.Equals(Path.GetFullPath(d), Path.GetFullPath(charDir), StringComparison.OrdinalIgnoreCase)) continue;
                    int n = ZipCount(d);
                    if (n > 0) list.Add((d, n));
                }
            }
            catch { }
            return list;
        }

        // dir の中に、取り出したまま保存を待っている品の zip があるか（あるうちはフォルダを動かさない。
        // 動かすと、保存のときに消すはずの zip が新しい場所に残り、品が所持品と倉庫の両方に出る）。
        public static bool HasPendingIn(string dir)
        {
            if (string.IsNullOrEmpty(dir)) return false;
            string prefix = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return Pending.Concat(Leftover).Any(p => Path.GetFullPath(p).StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }

        // 前の名前の個別倉庫 from を、いまの名前の場所 to へ移す。to に品があるときは移さない（例外）。
        // to が品の無い空のフォルダなら消してから移す。
        public static void MoveCharDir(string from, string to)
        {
            if (ZipCount(to) > 0) throw new IOException(I18n.T("msg.warehouse.targetNotEmpty", to));
            if (HasPendingIn(from)) throw new IOException(I18n.T("msg.warehouse.pendingInOld"));
            if (Directory.Exists(to))
            {
                if (Directory.EnumerateFileSystemEntries(to).Any()) throw new IOException(I18n.T("msg.warehouse.targetNotEmpty", to));
                Directory.Delete(to);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(to));
            Directory.Move(from, to);
        }

        // この倉庫が利用可能か（保存先ディレクトリが定まっているか）。
        public bool Available => !string.IsNullOrEmpty(_dir);

        // 倉庫アイテム辞書（グリッド表示用。InventoryPanel が Bind する）。
        public JsonObject Items => _items;

        // 初回のみ保存先 zip を読み込む（id は読み込み順に採番。grid_pos は左上から詰める）。
        public void EnsureLoaded()
        {
            if (_loaded) return;
            _loaded = true;
            if (!Available || !Directory.Exists(_dir)) return;
            // 一覧の取得自体が失敗する（権限なし・列挙中に削除された）場合もファイル読込を
            // 止めないよう、ここで確定させて例外を吸収する。
            string[] zips;
            try { zips = Directory.GetFiles(_dir, "*.zip"); }
            catch { return; }
            foreach (var zip in zips)
            {
                if (Pending.Contains(zip) || Leftover.Contains(zip)) continue;   // 取り出し済み（保存待ち・消し損ね）
                try
                {
                    var pkg = ItemPortability.ReadPackage(zip);
                    string id = NextId();
                    PlaceInGrid(pkg.Item);
                    _items[id] = pkg.Item;
                    _files[id] = zip;
                }
                catch { /* 壊れた zip は無視して読み込みを継続 */ }
            }
        }

        // インベントリから受け取ったアイテムを倉庫へ追加し、zip を書き出す。返り値=新 id（無効なら null）。
        public string Add(JsonObject item)
        {
            if (!Available) return null;
            EnsureLoaded();
            var clone = (JsonObject)item.DeepClone();
            string id = NextId();
            PlaceInGrid(clone);

            Directory.CreateDirectory(_dir);
            // id は読み込みのたびに振り直すため、別の品の zip が同じ名前で残っていることがある。空いた名前にする。
            string stem = $"{id}_{Safe(J.Str(clone, "name", "item"))}";
            string path = Path.Combine(_dir, stem + ".zip");
            for (int n = 2; File.Exists(path); n++) path = Path.Combine(_dir, $"{stem}({n}).zip");
            ItemPortability.Export(clone, id, path);

            // 保存待ちの取り出しを預け直した: 新しい zip がこの品を表すので、元の zip はもう要らない。
            if (TakenFrom.TryGetValue(item, out string from))
            {
                TakenFrom.Remove(item);
                if (Pending.Remove(from))
                    try { File.Delete(from); } catch { Pending.Add(from); }   // 消せなければ次の保存で消す
            }

            _items[id] = clone;
            _files[id] = path;
            return id;
        }

        // 倉庫からアイテムを取り出す。zip から再読込して画像を assetRoot へ復元し、辞書から取り除く。
        // zip はセーブの保存時に消す。
        // 返り値=インベントリへ挿入するアイテム本体（grid_pos は呼び出し側で再設定する）。無ければ null。
        public JsonObject TakeOut(string id, string assetRoot)
        {
            EnsureLoaded();
            if (!_items.ContainsKey(id)) return null;

            JsonObject result = null;
            if (_files.TryGetValue(id, out var path) && File.Exists(path))
            {
                try
                {
                    var pkg = ItemPortability.ReadPackage(path);
                    try { ItemPortability.PlaceImage(assetRoot ?? "", pkg.ImageRelPath, pkg.ImageBytes); } catch { }
                    result = pkg.Item;
                }
                catch { /* zip 読込失敗時は in-memory を使う */ }
            }
            result ??= (JsonObject)((JsonObject)_items[id]).DeepClone();
            if (path != null) { Pending.Add(path); TakenFrom.AddOrUpdate(result, path); }
            _files.Remove(id);
            _items.Remove(id);
            return result;
        }

        // 倉庫内の空き位置を grid_pos へ設定する（画面の左上から読み順に詰める）。空きが無ければ行を下へ足す。
        private void PlaceInGrid(JsonObject item)
        {
            int w = Math.Max(1, (int)J.Int(item, "width_slots", 1));
            int h = Math.Max(1, (int)J.Int(item, "height_slots", 1));
            JsonArray pos;
            while ((pos = ItemPortability.TryFindFreeGridPosTopLeft(_items, w, h, Cols, _rows)) == null) AddRows(h);
            item["grid_pos"] = pos;
        }

        // 行を n 行、画面の下へ足す。grid_pos の y は下から数えるので、今ある品の y を n 増やして画面上の位置を保つ
        //（倉庫の grid_pos はツールの中だけの値。取り出すときは所持品の空きへ置き直す）。
        private void AddRows(int n)
        {
            n = Math.Max(1, n);
            foreach (var kv in _items)
                if (kv.Value is JsonObject o && J.Arr(o, "grid_pos") is JsonArray gp && gp.Count >= 2)
                    o["grid_pos"] = new JsonArray(Num(gp[0]), Num(gp[1]) + n);
            _rows += n;
        }

        // grid_pos の要素を整数で読む（読み込んだ値は long、こちらで書いた値は int で入っている）。
        private static long Num(JsonNode n)
        {
            if (n is not JsonValue v) return 0;
            if (v.TryGetValue<long>(out long l)) return l;
            if (v.TryGetValue<int>(out int i)) return i;
            if (v.TryGetValue<double>(out double d)) return (long)d;
            return 0;
        }

        // 倉庫に追加する新 id（item_N の N=既存最大+1。インベントリと同じ採番）。
        private string NextId() => InventoryPanel.NextItemId(_items);

        // ファイル/フォルダ名に使えない文字を '_' に置き換える（".." や予約デバイス名も潰す）。
        private static string Safe(string s) => SafePath.FileName(s, "item");
    }
}
