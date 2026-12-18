// 列挙的フィールド（NPC の category / job など）の候補テンプレートを供給する。
// 候補値はソースに直書きせず、JSON から読む:
//   - 既定: 埋め込みリソース field_options.json（サンプルデータから抽出した固定候補）
//   - 追加: exe 隣の setting フォルダの外部 field_options.json（あればフィールド単位で既定へ追記）
// { "フィールド名": ["候補1", "候補2", ...], ... } 形式。外部ファイルを編集すれば
// 候補の追加や他フィールドへの汎用化ができる（再ビルド不要）。
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;

namespace InstantaleSaveEditor
{
    internal static class FieldOptions
    {
        private static Dictionary<string, string[]> _map;   // フィールド名 → 候補配列（初回アクセス時に構築）

        // exe 隣の setting フォルダの外部ファイルパス。単一ファイル発行では Assembly.Location が空のため ProcessPath を使う。
        // v9.1 以前は exe 直下に置いていたため、旧ファイルがあれば setting フォルダへ移行する。
        private static string ExternalPath()
        {
            string exeDir = Path.GetDirectoryName(Environment.ProcessPath ?? "") ?? AppContext.BaseDirectory;
            string dir = Path.Combine(exeDir, "setting");
            string newPath = Path.Combine(dir, "field_options.json");
            if (!File.Exists(newPath))
            {
                string oldPath = Path.Combine(exeDir, "field_options.json");
                try
                {
                    Directory.CreateDirectory(dir);
                    if (File.Exists(oldPath)) File.Move(oldPath, newPath);
                }
                catch { if (File.Exists(oldPath)) return oldPath; }
            }
            return newPath;
        }

        // 起動時に一度だけ呼ぶ。外部ファイルの exe 直下 → setting フォルダへの移行だけを済ませておく
        // （中身の読込・パースは Get() 初回呼び出し時まで遅延する。未使用のまま終了しても移行は済ませたいため分離）。
        public static void EnsureMigrated() => ExternalPath();

        // 指定フィールドの候補一覧。未定義なら空配列（呼び出し側は自由入力として扱える）。
        public static IReadOnlyList<string> Get(string field)
        {
            _map ??= Build();
            return _map.TryGetValue(field, out var v) ? v : Array.Empty<string>();
        }

        // 埋め込み既定に外部ファイルをフィールド単位で上書きマージして候補表を作る。
        private static Dictionary<string, string[]> Build()
        {
            EnsureExternalSeed();
            var dict = new Dictionary<string, string[]>(StringComparer.Ordinal);
            MergeInto(dict, Parse(LoadEmbedded()));   // 既定
            MergeInto(dict, Parse(LoadExternal()));   // 外部の候補を追記
            foreach (var (field, olds) in Obsolete)
                if (dict.TryGetValue(field, out var vals))
                    dict[field] = vals.Where(v => !olds.Contains(v, StringComparer.Ordinal)).ToArray();
            return dict;
        }

        // 以前の既定にあったが誤りだった候補。古い外部ファイルから追記されても候補に出さない。
        // category の young_boy / young_girl はゲームに無い綴り（正しくは空白区切りの young boy / young girl）。
        private static readonly (string field, string[] values)[] Obsolete =
        {
            ("category", new[] { "young_boy", "young_girl" }),
        };

        // 外部ファイルの候補は「差し替え」ではなく既定への追記としてマージする（重複は除く・既定の順を先に保つ）。
        // 差し替えにすると、ゲーム側の更新で増えた候補（例: facility_type の free）が、
        // 初回起動時に書き出された古い外部ファイルを持つ環境では出てこないため。
        private static void MergeInto(Dictionary<string, string[]> dest, Dictionary<string, string[]> src)
        {
            if (src == null) return;
            foreach (var kv in src)
            {
                if (!dest.TryGetValue(kv.Key, out var baseVals)) { dest[kv.Key] = kv.Value; continue; }
                var merged = new List<string>(baseVals);
                foreach (var v in kv.Value)
                    if (!merged.Contains(v, StringComparer.Ordinal)) merged.Add(v);
                dest[kv.Key] = merged.ToArray();
            }
        }

        // { フィールド名: [文字列...] } をパースする。配列でない値・非文字列要素は無視。例外時は null。
        private static Dictionary<string, string[]> Parse(string json)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(json)) return null;
                if (JsonNode.Parse(json) is not JsonObject obj) return null;
                var d = new Dictionary<string, string[]>(StringComparer.Ordinal);
                foreach (var kv in obj)
                {
                    if (kv.Value is not JsonArray arr) continue;
                    var list = new List<string>();
                    foreach (var n in arr)
                        if (n is JsonValue jv && jv.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s))
                            list.Add(s);
                    d[kv.Key] = list.ToArray();
                }
                return d;
            }
            catch { return null; }
        }

        // 埋め込みリソース field_options.json を読む（無ければ null）。
        private static string LoadEmbedded()
        {
            try
            {
                var asm = typeof(FieldOptions).Assembly;
                string name = asm.GetManifestResourceNames()
                    .FirstOrDefault(n => n.EndsWith("field_options.json", StringComparison.OrdinalIgnoreCase));
                if (name == null) return null;
                using var st = asm.GetManifestResourceStream(name);
                if (st == null) return null;
                using var sr = new StreamReader(st, Encoding.UTF8);
                return sr.ReadToEnd();
            }
            catch { return null; }
        }

        // exe 隣の外部 field_options.json を読む（無ければ null）。
        private static string LoadExternal()
        {
            try
            {
                string p = ExternalPath();
                return File.Exists(p) ? File.ReadAllText(p, Encoding.UTF8) : null;
            }
            catch { return null; }
        }

        // 外部ファイルが無ければ埋め込み既定を書き出す（編集して候補を拡張できるように）。既存は触らない。
        private static void EnsureExternalSeed()
        {
            try
            {
                string p = ExternalPath();
                if (File.Exists(p)) return;
                string seed = LoadEmbedded();
                if (seed != null) File.WriteAllText(p, seed, new UTF8Encoding(false));
            }
            catch { /* 書込不可でも埋め込みで継続 */ }
        }
    }
}
