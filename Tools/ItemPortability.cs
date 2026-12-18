// アイテムのエクスポート/インポート。NPC 移植(NpcPortability)のアイテム版。
// エクスポート: 1アイテムのレコード(JSON)＋ image_src が指す画像を 1 つの zip にまとめる。
// インポート: zip から取り込み、対象インベントリへ新しい item ID として追加する。
//   画像は GameAssetRoot 配下の元の相対パスへ復元し（既存があれば触らない）、image_src はそのまま使う。
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;

namespace InstantaleSaveEditor
{
    // 配布 zip（NPC/施設/アイテム）から中身を読むときの共通ガード。
    // エントリを無制限に MemoryStream へ展開すると、圧縮率の高い細工 zip（zip bomb）1 つで
    // メモリを食い潰せる。一覧画面は npc\ / facility\ / item\ 配下の全 zip を無条件に走査するため、
    // 置いておくだけで画面を開いた瞬間に落とせてしまう。上限を超えるエントリは読まない。
    internal static class ZipSafe
    {
        public const long MaxEntryBytes = 32L * 1024 * 1024;   // 画像1枚として十分な上限

        // エントリを丸ごと読む。宣言サイズが上限超過、または実際の読み出しが上限を超えたら null。
        public static byte[] ReadAllBytes(ZipArchiveEntry e, long max = MaxEntryBytes)
        {
            if (e == null || e.Length > max) return null;
            try
            {
                using var s = e.Open();
                using var ms = new MemoryStream();
                var buf = new byte[81920];
                int n;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    if (ms.Length + n > max) return null;   // 宣言サイズを偽っている場合の保険
                    ms.Write(buf, 0, n);
                }
                return ms.ToArray();
            }
            catch { return null; }
        }

        // 本体の JSON（npc.json / facility.json / item.json）を文字列で読む。画像と同じ上限を付ける
        //（JSON 自体を膨らませた zip も、一覧を作るだけで全部展開されてしまうため）。
        // 上限を超えたら InvalidDataException（一覧はその zip を飛ばし、取り込みは理由を出して止まる）。
        // 壊れた zip などの読み出しの失敗はそのまま例外にする（ReadAllBytes と違い null にしない）。
        public static string ReadAllText(ZipArchiveEntry e, long max = MaxEntryBytes)
        {
            if (e == null) throw new ArgumentNullException(nameof(e));
            if (e.Length > max) throw TooLarge(e, max);
            using var s = e.Open();
            using var ms = new MemoryStream();
            var buf = new byte[81920];
            int n;
            while ((n = s.Read(buf, 0, buf.Length)) > 0)
            {
                if (ms.Length + n > max) throw TooLarge(e, max);   // 宣言サイズを偽っている場合
                ms.Write(buf, 0, n);
            }
            ms.Position = 0;
            using var r = new StreamReader(ms, Encoding.UTF8);   // BOM 付きも読む（以前の StreamReader と同じ）
            return r.ReadToEnd();
        }

        private static InvalidDataException TooLarge(ZipArchiveEntry e, long max)
            => new(I18n.T("zip.err.entryTooLarge", e.FullName, max / (1024 * 1024)));
    }

    // zip から読み出したアイテムパッケージ。
    internal sealed class ItemPackage
    {
        public JsonObject Item;            // アイテム本体（クローン済み）
        public string OriginalName = "";   // 出力時の名前
        public string ImageRelPath = "";   // image_src（GameAssetRoot からの相対パス）
        public byte[] ImageBytes;          // 同梱画像（無ければ null）
    }

    // アイテム移植（エクスポート/インポート）の入出力ロジック。UI は InventoryPanel 側。
    internal static class ItemPortability
    {
        public const string Format = "instantale_item";

        // ---------------- エクスポート ----------------
        // アイテム本体 + image_src が指す画像(あれば)を destZip に書き出す。
        // 画像は ModLoaderLink.ResolveAsset（ゲーム導入先 → ModLoader の絵の置き場）で探す。ゲーム導入先が空でも、
        // MOD の絵が見つかれば同梱する（MOD の無い相手にも絵が届くように）。
        public static void Export(JsonObject item, string originalId, string destZip)
        {
            var clone = (JsonObject)item.DeepClone();
            string imageRel = J.Str(clone, "image_src");

            var wrapper = new JsonObject
            {
                ["format"] = Format,
                ["version"] = 1,
                ["original_id"] = originalId ?? "",
                ["original_name"] = J.Str(item, "name"),
                ["image_src"] = imageRel,
                ["item"] = clone,
            };

            if (File.Exists(destZip)) File.Delete(destZip);
            using var zip = ZipFile.Open(destZip, ZipArchiveMode.Create);
            var entry = zip.CreateEntry("item.json");
            using (var w = new StreamWriter(entry.Open(), new UTF8Encoding(false)))
                w.Write(wrapper.ToJsonString(Codec.Pretty));

            if (!string.IsNullOrEmpty(imageRel))
            {
                // ModLoader（装備画像 MOD）の絵もゲームと同じ順で探して同梱する。
                string full = ModLoaderLink.ResolveAsset(imageRel);
                if (full != null)
                    zip.CreateEntryFromFile(full, "image/" + Path.GetFileName(full));
            }
        }

        // ---------------- インポート(読込) ----------------
        // zip を解析して ItemPackage を返す。形式が不正なら例外。
        public static ItemPackage ReadPackage(string zipPath)
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var jsonEntry = zip.GetEntry("item.json")
                ?? throw new InvalidDataException(I18n.T("itempkg.err.noJson"));
            var wrapper = JsonNode.Parse(ZipSafe.ReadAllText(jsonEntry))?.AsObject();
            if (wrapper == null || J.Str(wrapper, "format") != Format)
                throw new InvalidDataException(I18n.T("itempkg.err.badFormat"));
            if (wrapper["item"] is not JsonObject item)
                throw new InvalidDataException(I18n.T("itempkg.err.noItemData"));

            var pkg = new ItemPackage
            {
                Item = (JsonObject)item.DeepClone(),
                OriginalName = J.Str(wrapper, "original_name", J.Str(item, "name")),
                ImageRelPath = J.Str(wrapper, "image_src", J.Str(item, "image_src")),
            };
            foreach (var e in zip.Entries)
            {
                if (!e.FullName.StartsWith("image/") || e.Name.Length == 0) continue;
                pkg.ImageBytes = ZipSafe.ReadAllBytes(e);
                break;   // アイテムの画像は1枚のみ
            }
            return pkg;
        }

        // 同梱画像を GameAssetRoot 配下の元の相対パスへ書き出す。
        // 既に同名ファイルがある（ゲーム標準アセット等）場合は触らない。
        // imageRel は配布 zip 由来（＝信頼できない）ため、assetRoot 配下に収まる場合のみ書き出す。
        public static void PlaceImage(string assetRoot, string imageRel, byte[] bytes)
        {
            if (string.IsNullOrEmpty(assetRoot) || string.IsNullOrEmpty(imageRel) || bytes == null) return;
            string full = SafePath.ResolveUnder(assetRoot, imageRel);
            if (full == null) return;   // assetRoot の外を指す細工されたパスは無視する
            if (File.Exists(full)) return;
            // ModLoader の絵の置き場に同じ絵があれば、ゲームはそちらを見つけるのでゲームのフォルダへは書かない。
            if (ModLoaderLink.ResolveAsset(imageRel) != null) return;
            string dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(full, bytes);
        }

        // 指定インベントリで footprint(w×h) が収まる空き位置(grid_pos)を返す。
        // grid_pos はゲームと同じモデル座標のまま扱う（表示の上下反転は無関係。重なり判定だけ行う）。
        // 空きが無ければ (0,0) を返す（ユーザーがドラッグで移動できる）。
        public static JsonArray FindFreeGridPos(JsonObject inv, int w, int h, int cols, int rows)
        {
            cols = Math.Max(1, cols); rows = Math.Max(1, rows);
            w = Math.Clamp(w, 1, cols); h = Math.Clamp(h, 1, rows);

            var occ = new bool[cols, rows];
            if (inv != null)
                foreach (var kv in inv)
                {
                    if (kv.Value is not JsonObject o) continue;
                    int iw = Math.Max(1, (int)J.Int(o, "width_slots", 1));
                    int ih = Math.Max(1, (int)J.Int(o, "height_slots", 1));
                    var gp = J.Arr(o, "grid_pos");
                    int x = 0, y = 0;
                    if (gp != null && gp.Count >= 2) { x = (int)ParseInt(gp[0]); y = (int)ParseInt(gp[1]); }
                    for (int cx = x; cx < x + iw && cx < cols; cx++)
                        for (int cy = y; cy < y + ih && cy < rows; cy++)
                            if (cx >= 0 && cy >= 0) occ[cx, cy] = true;
                }

            for (int y = 0; y <= rows - h; y++)
                for (int x = 0; x <= cols - w; x++)
                    if (IsFree(occ, x, y, w, h)) return new JsonArray(x, y);
            return new JsonArray(0, 0);
        }

        // FindFreeGridPos の「画面の左上から詰める」版。返り値はゲームのモデル座標(grid_pos)。
        // 表示は上下反転（ゲームは grid_pos の y を下端起点とする）のため、画面の読み順
        // （上段から、各段は左→右、埋まったら一つ下の段の左端）で空きを探し、見つけた画面座標を
        // モデル座標へ戻して返す。占有判定は InventoryGridControl.CellRect と同じクランプで合わせる。
        // 空きが無ければ null（呼び出し側が知らせる。以前は左上へ重ねて置いていたため、下の品が見えなくなった）。
        // 位置（grid_pos）をまだ持たない品はマスを占めないものとして数える（ゲームは位置のある品を先に置き、
        // 位置なしの品を残りの空きへ置く。エディタの表示も同じ）。
        public static JsonArray TryFindFreeGridPosTopLeft(JsonObject inv, int w, int h, int cols, int rows)
        {
            cols = Math.Max(1, cols); rows = Math.Max(1, rows);
            w = Math.Clamp(w, 1, cols); h = Math.Clamp(h, 1, rows);

            // 画面座標（上端起点）での占有マップ。
            var occ = new bool[cols, rows];
            if (inv != null)
                foreach (var kv in inv)
                {
                    if (kv.Value is not JsonObject o) continue;
                    int iw = Math.Min(cols, Math.Max(1, (int)J.Int(o, "width_slots", 1)));
                    int ih = Math.Min(rows, Math.Max(1, (int)J.Int(o, "height_slots", 1)));
                    var gp = J.Arr(o, "grid_pos");
                    if (gp == null || gp.Count < 2) continue;   // 位置なし（店の品など）はマスを占めない
                    int x = (int)ParseInt(gp[0]), y = (int)ParseInt(gp[1]);
                    x = Math.Clamp(x, 0, Math.Max(0, cols - iw));
                    y = Math.Clamp(y, 0, Math.Max(0, rows - ih));
                    int sy0 = rows - ih - y;   // モデル y(下端起点) → 画面 y(上端起点)
                    for (int cx = x; cx < x + iw; cx++)
                        for (int cy = sy0; cy < sy0 + ih; cy++)
                            if (cx >= 0 && cy >= 0 && cx < cols && cy < rows) occ[cx, cy] = true;
                }

            // 画面の読み順（上段→下段、各段は左→右）で空きを探す。
            for (int sy = 0; sy <= rows - h; sy++)
                for (int sx = 0; sx <= cols - w; sx++)
                    if (IsFree(occ, sx, sy, w, h)) return new JsonArray(sx, rows - h - sy);
            return null;
        }

        // 装備欄 MOD（333_equipment_slots）の装備中だった品を、所持品のマスの空きへ置き直す。
        // 装備中の品の grid_pos は装備欄の座標で書かれている。持ち主が変わると（主人公の NPC 化・NPC の書き出し）
        // 控えの装備は付いて行かず、装備欄の座標のまま所持品に並んでほかの品と重なるため。
        // equipped は装備中の品の鍵（ModLoaderLink.EquippedOf の鍵）。空きが無い品は元の値のまま残す。置き直した数を返す。
        public static int UnstackEquipped(JsonObject inv, ICollection<string> equipped, int cols, int rows)
        {
            if (inv == null || equipped == null || equipped.Count == 0) return 0;
            var view = new JsonObject();   // 置き場所が決まっている品（装備していなかった品と、置き直した品）
            foreach (var kv in inv)
                if (!equipped.Contains(kv.Key)) view[kv.Key] = kv.Value?.DeepClone();
            int moved = 0;
            foreach (var kv in inv.ToList())
            {
                if (!equipped.Contains(kv.Key) || kv.Value is not JsonObject item) continue;
                int w = Math.Max(1, (int)J.Int(item, "width_slots", 1));
                int h = Math.Max(1, (int)J.Int(item, "height_slots", 1));
                if (TryFindFreeGridPosTopLeft(view, w, h, cols, rows) is not JsonArray pos) continue;
                item["grid_pos"] = pos;
                view[kv.Key] = item.DeepClone();
                moved++;
            }
            return moved;
        }

        // 画面座標 (x,y) から w×h の範囲がすべて空きセルか。
        private static bool IsFree(bool[,] occ, int x, int y, int w, int h)
        {
            for (int cx = x; cx < x + w; cx++)
                for (int cy = y; cy < y + h; cy++)
                    if (occ[cx, cy]) return false;
            return true;
        }

        // grid_pos 要素を安全に long として読む（JsonElement 格納と書き戻し int 格納の双方に対応）。
        private static long ParseInt(JsonNode n)
        {
            if (n is JsonValue v)
            {
                if (v.TryGetValue<long>(out long l)) return l;
                if (v.TryGetValue<int>(out int i)) return i;
                if (v.TryGetValue<double>(out double d)) return (long)d;
                if (v.TryGetValue<decimal>(out decimal m)) return (long)m;
                if (v.TryGetValue<string>(out string s) && long.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long ls)) return ls;
            }
            return 0;
        }
    }
}
