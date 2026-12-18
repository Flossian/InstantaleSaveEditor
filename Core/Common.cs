// 共通部品: コーデック / JSON ヘルパ / JSON編集ダイアログ / 汎用オブジェクトフォーム
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace InstantaleSaveEditor
{
    // ---------------- ゲーム互換 JSON エンコーダ ----------------
    // ゲーム(= Python の json.dumps(ensure_ascii=False) 相当)と同じ最小エスケープだけを行う。
    // エスケープするのは " と \ と制御文字(U+0000–U+001F)のみ。それ以外（全角スペース U+3000、
    // 行区切り U+2028/U+2029、< > & など全ての非制御文字）は生のまま UTF-8 で出力する。
    // 標準の UnsafeRelaxedJsonEscaping は U+3000 等をエスケープしてしまい、セーブを編集なしで
    // 保存し直すだけでもバイト列がゲーム出力と食い違う。これを使ってバイト再現性を保つ。
    internal sealed class GameJsonEncoder : JavaScriptEncoder
    {
        public static readonly GameJsonEncoder Instance = new();

        public override int MaxOutputCharactersPerInputCharacter => 6;   // "\uXXXX"

        // エスケープが必要なのは " と \ と制御文字だけ。
        public override bool WillEncode(int unicodeScalar)
            => unicodeScalar == '"' || unicodeScalar == '\\' || unicodeScalar < 0x20;

        public override unsafe int FindFirstCharacterToEncode(char* text, int textLength)
        {
            for (int i = 0; i < textLength; i++)
            {
                char c = text[i];
                if (c == '"' || c == '\\' || c < 0x20) return i;
            }
            return -1;
        }

        // WillEncode が true を返した文字（" \ 制御文字）だけがここへ来る。
        // 制御文字は \b \f \n \r \t の短縮形、その他は \u00XX（小文字）で出力する（Python と同形式）。
        public override unsafe bool TryEncodeUnicodeScalar(int unicodeScalar, char* buffer, int bufferLength, out int numberOfCharactersWritten)
        {
            string s = unicodeScalar switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\b' => "\\b",
                '\f' => "\\f",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ => "\\u" + unicodeScalar.ToString("x4"),
            };
            if (s.Length > bufferLength) { numberOfCharactersWritten = 0; return false; }
            for (int i = 0; i < s.Length; i++) buffer[i] = s[i];
            numberOfCharactersWritten = s.Length;
            return true;
        }
    }

    // ---------------- コーデック ----------------
    // セーブ/ワールドデータとアプリ内部表現(JSON)を相互変換する。
    internal static class Codec
    {
        private static readonly byte[] S =
            Convert.FromBase64String("SW5zdGFudGFsZV9TYXZlX0tleV8yMDI2");

        // ゲームが書き出すのと同じ形式: 最小化(空白なし) / UTF-8 / 非ASCIIをそのまま出す。
        // これと一致しないとバイト単位での再現性が崩れるため Encoder/WriteIndented を固定。
        // 標準の UnsafeRelaxedJsonEscaping は全角スペース U+3000 や U+2028/U+2029 をエスケープしてしまい
        // ゲーム出力とバイト単位で食い違うため、ゲーム(Python の ensure_ascii=False 相当)と同じ最小
        // エスケープを行う GameJsonEncoder を使う。
        public static readonly JsonSerializerOptions Compact = new()
        { Encoder = GameJsonEncoder.Instance, WriteIndented = false, TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        // 確認用エクスポート向けの整形(インデント付き)出力。ゲームには使わない。
        public static readonly JsonSerializerOptions Pretty = new()
        { Encoder = GameJsonEncoder.Instance, WriteIndented = true, TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

        // バイト列を相互変換する（同じ処理を二度かければ元に戻る）。
        private static byte[] Transform(byte[] data)
        {
            var o = new byte[data.Length];
            for (int i = 0; i < data.Length; i++) o[i] = (byte)(data[i] ^ S[i % S.Length]);
            return o;
        }
        // ファイルを読み込み、JSON オブジェクトへ変換する。
        // 通常はゲームの難読化ファイルだが、復号済み(エクスポート)JSON もそのまま読み込めるよう
        // 先に平文 JSON として解釈を試み、失敗したら XOR 復号する。
        public static JsonObject Load(string path)
        {
            var bytes = File.ReadAllBytes(path);
            // BOM を除いた先頭の非空白文字が '{' / '[' なら平文 JSON とみなす。
            if (LooksLikePlainJson(bytes))
            {
                try { return JsonNode.Parse(StripBom(Encoding.UTF8.GetString(bytes))).AsObject(); }
                catch { /* 平文解釈に失敗したら難読化として扱う */ }
            }
            return JsonNode.Parse(Encoding.UTF8.GetString(Transform(bytes))).AsObject();
        }

        // ファイルが（難読化ではなく）平文 JSON かどうか。開いた形式を保って保存するために使う。
        public static bool IsPlainJsonFile(string path)
        {
            try { return LooksLikePlainJson(File.ReadAllBytes(path)); } catch { return false; }
        }

        // UTF-8 BOM を含む先頭空白を読み飛ばし、最初の文字が JSON の開始記号かを判定。
        private static bool LooksLikePlainJson(byte[] bytes)
        {
            int i = 0;
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) i = 3;
            while (i < bytes.Length && (bytes[i] == ' ' || bytes[i] == '\t' || bytes[i] == '\r' || bytes[i] == '\n')) i++;
            return i < bytes.Length && (bytes[i] == '{' || bytes[i] == '[');
        }

        private static string StripBom(string s) => s.Length > 0 && s[0] == '﻿' ? s.Substring(1) : s;
        // JSON を最小化 UTF-8 にし、ゲームが読める形式（XOR 難読化）のバイト列へ変換する。
        // 保存とバックアップ前の差分判定で同じ出力を使うため、Save から分離している。
        public static byte[] Encode(JsonNode root)
            => Transform(Encoding.UTF8.GetBytes(root.ToJsonString(Compact)));
        // JSON を最小化 UTF-8 にしてファイルへ書き出す（ゲームが読める形式）。
        public static void Save(string path, JsonNode root)
            => WriteAtomic(path, Encode(root));

        // 同じフォルダの一時ファイルへ書き切ってから置き換える。
        // 直接上書きすると、書込中にクラッシュ・電源断が起きたときセーブ本体が壊れる。
        public static void WriteAtomic(string path, byte[] bytes)
        {
            string dir = Path.GetDirectoryName(path);
            string tmp = Path.Combine(string.IsNullOrEmpty(dir) ? "." : dir,
                                      Path.GetFileName(path) + $".tmp{Environment.ProcessId}");
            File.WriteAllBytes(tmp, bytes);
            try
            {
                // File.Replace は元ファイルの属性を引き継ぎ、置換自体は不可分に行われる。
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch
            {
                try { File.Delete(tmp); } catch { /* 後始末の失敗は握りつぶす */ }
                throw;   // 元ファイルは無傷。呼び出し側がエラーを表示する
            }
        }
    }

    // ---------------- 信頼できないパスの検証 ----------------
    // zip パッケージ（NPC/施設/アイテム）は利用者間で配布されるため、同梱 JSON の image_src や
    // original_name、zip のエントリ名をそのまま Path.Combine に渡すと基準フォルダの外へ書き出せる。
    //   ・Path.Combine は第2引数が絶対パスだと第1引数を捨てる（"C:\..." で任意の場所に着弾）
    //   ・".." で親へ遡れる
    //   ・"名前:ADS" は代替データストリームとして書き込める
    // 書き出し先を作る前に必ずここを通し、基準フォルダ配下に収まることを確認する。
    internal static class SafePath
    {
        private static readonly string[] Reserved =
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        };

        // relative を baseDir 配下として解決する。配下に収まらなければ null（呼び出し側でスキップする）。
        public static string ResolveUnder(string baseDir, string relative)
        {
            if (string.IsNullOrWhiteSpace(baseDir) || string.IsNullOrWhiteSpace(relative)) return null;
            if (relative.Contains(':')) return null;   // ドライブ指定・代替データストリーム
            try
            {
                string root = Path.GetFullPath(baseDir);
                string full = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
                string prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                              + Path.DirectorySeparatorChar;
                return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? full : null;
            }
            catch { return null; }
        }

        // 単一のファイル／フォルダ名に落とす。
        // Windows の GetInvalidFileNameChars は区切り文字 '/' '\' と ':' を含むため、従来どおり '_' へ
        // 置換するだけで階層・ドライブ指定・代替データストリームは消える（"..\..\x" → ".._.._x"）。
        // 加えて "." ".."・末尾のドットと空白・予約デバイス名を潰す。
        public static string FileName(string name, string fallback)
        {
            string s = name ?? "";
            foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            s = s.TrimEnd('.', ' ');
            if (s.Length == 0 || s == "." || s == "..") return fallback;
            string stem = s.Split('.')[0];
            if (Reserved.Contains(stem, StringComparer.OrdinalIgnoreCase)) s = "_" + s;
            return s;
        }

        // ゲームがキャラクタ名・施設名からフォルダ名を作る規則（main_024 以降の sanitize_path_name）。
        // パスに使えない < > : " / \ | ? * を見た目の近い全角へ写し、制御文字を落とし、
        // Windows が黙って切る末尾の空白・ピリオドを先に落とす。'_' へ置き換える FileName とは結果が違うため、
        // worlds\{スロット}\characters\{名前}\ や backgrounds\{施設名}\ を指すときは必ずこちらを使う。
        // 写した結果が空・予約名になるとき（ゲームでも作れない名前）だけ FileName に倒す。
        private const string GameInvalid = "<>:\"/\\|?*";
        private const string GameFullWidth = "＜＞：”／＼｜？＊";

        public static string GameName(string name)
        {
            var sb = new System.Text.StringBuilder();
            foreach (char c in name ?? "")
            {
                int i = GameInvalid.IndexOf(c);
                if (i >= 0) sb.Append(GameFullWidth[i]);
                else if (c >= 0x20 && c != 0x7f) sb.Append(c);
            }
            string s = sb.ToString().TrimEnd(' ', '.');
            if (s.Length == 0 || s == "." || s == ".." || Reserved.Contains(s.Split('.')[0], StringComparer.OrdinalIgnoreCase))
                return FileName(name, "_");
            return s;
        }

        // parent 配下の、名前に対応するフォルダ。ゲームの規則で写した名前を先に見て、無ければ
        // 写す前の名前（規則ができる前にゲームが作ったフォルダ）、どちらも無ければ写した名前のパスを返す。
        public static string GameDir(string parent, string name)
        {
            string dir = Path.Combine(parent, GameName(name));
            if (Directory.Exists(dir)) return dir;
            try
            {
                if (!string.IsNullOrEmpty(name) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
                {
                    string raw = Path.Combine(parent, name);
                    if (Directory.Exists(raw)) return raw;
                }
            }
            catch { }
            return dir;
        }
    }

    // ---------------- 複数行テキストの改行変換 ----------------
    // WinForms の TextBox は CRLF しか改行として扱わないが、実データの改行は LF 単独
    //（life_log.content 240件中228件、quest.client_statement 118件中111件が LF のみ）。
    // そのまま流し込むと全文が1行に潰れて実質編集できず、ユーザーが改行を1つ足すだけで
    // CRLF が混入して LF/CRLF 混在になる。表示時に CRLF へ、書き戻し時に LF へ揃える。
    internal static class LineEnds
    {
        public static string ToBox(string s)
            => s?.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\n", "\r\n");
        public static string FromBox(string s)
            => s?.Replace("\r\n", "\n").Replace('\r', '\n');
    }

    // ---------------- JSON 値の安全な取得 ----------------
    // JsonObject から型を指定して値を取り出すヘルパ。キーが無い/型違い/null のときは既定値を返し、
    // 例外を投げない。GetValue<T>() は型不一致で例外になるため TryGetValue で包んでいる。
    internal static class J
    {
        // 文字列を取得（無ければ def）。
        public static string Str(JsonObject o, string k, string def = "")
            => o != null && o.TryGetPropertyValue(k, out var n) && n is JsonValue v && v.TryGetValue<string>(out var s) ? s : def;
        // 整数を取得（無ければ def）。
        // ファイル由来の値（JsonElement）は TryGetValue<long> で読めるが、コード側で int を代入して作った
        // JsonValue（index[key] = cur + 1 等）は型が一致しないと読めないため、int / 整数値の double も拾う。
        // これを落とすと、採番直後にカウンタが 0 に見えて、空き番からの再採番でカウンタが巻き戻る。
        public static long Int(JsonObject o, string k, long def = 0)
        {
            if (o == null || !o.TryGetPropertyValue(k, out var n) || n is not JsonValue v) return def;
            if (v.TryGetValue<long>(out var l)) return l;
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<double>(out var d) && d == Math.Floor(d) && Math.Abs(d) < 9e18) return (long)d;
            return def;
        }
        // 真偽値を取得（無ければ def）。
        public static bool Bool(JsonObject o, string k, bool def = false)
            => o != null && o.TryGetPropertyValue(k, out var n) && n is JsonValue v && v.TryGetValue<bool>(out var b) ? b : def;
        // NPC が死亡扱いか（config.is_dead == true）。
        public static bool NpcIsDead(JsonObject npc) => Bool(Obj(npc, "config"), "is_dead");
        // 数値を取得（整数で入っていても double として返す。無ければ def）。
        public static double Dbl(JsonObject o, string k, double def = 0)
        {
            if (o != null && o.TryGetPropertyValue(k, out var n) && n is JsonValue v)
            {
                if (v.TryGetValue<double>(out var d)) return d;
                if (v.TryGetValue<long>(out var l)) return l;
                if (v.TryGetValue<int>(out var i)) return i;
            }
            return def;
        }
        // 子オブジェクト/子配列を取得（型違いや null は null を返す）。
        public static JsonObject Obj(JsonObject o, string k) => o != null && o.TryGetPropertyValue(k, out var n) ? n as JsonObject : null;
        public static JsonArray Arr(JsonObject o, string k) => o != null && o.TryGetPropertyValue(k, out var n) ? n as JsonArray : null;

        // 文字列配列を組み立てる。
        public static JsonArray StrArr(IEnumerable<string> items)
        {
            var a = new JsonArray();
            foreach (var s in items) a.Add(s);
            return a;
        }

        // JSON編集ボタン横などに出す短い要約表示（"null" / "[配列 n件]" / "{辞書 nキー}" / スカラ値）。
        public static string Preview(JsonNode v)
            => v is null ? "null"
             : v is JsonArray a ? I18n.T("preview.array", a.Count)
             : v is JsonObject ob ? I18n.T("preview.dict", ob.Count)
             : v.ToString();
    }

    // ---------------- コントロールの破棄・再構築 ----------------
    // Controls.Clear() は子を切り離すだけで破棄しない。再構築のたびに TextBox や画像の
    // ネイティブ/GDI ハンドルが溜まり、枯渇するとアプリが落ちる。破棄手順はここに集約する。
    internal static class Ui
    {
        // parent の子をすべて破棄する。keep を渡すと、それだけは（入れ子にあっても）親から
        // 外して破棄せずに残す（使い回す差し込みパネル用）。
        // Dispose() は親からの取り外しも行うため、一覧を控えてから破棄する。
        public static void DisposeChildren(Control parent, Control keep = null)
        {
            if (parent == null) return;
            keep?.Parent?.Controls.Remove(keep);
            var children = parent.Controls.Cast<Control>().ToArray();
            parent.SuspendLayout();   // Controls.Clear() 相当のレイアウト抑止（1つ外すたびの再計算を防ぐ）
            try { foreach (var c in children) c.Dispose(); }
            finally { parent.ResumeLayout(); }
        }

        // 再構築をメッセージ処理の後まで遅らせる。ボタンの Click や入力欄の Leave の中から
        // 自分自身を含む親を作り直すと、処理が破棄済みハンドルへ戻って ObjectDisposedException
        // になる。anchor には作り直しで破棄されないコントロールを渡すこと。
        public static void Defer(Control anchor, Action action)
        {
            if (anchor != null && anchor.IsHandleCreated && !anchor.IsDisposed && !anchor.Disposing)
                anchor.BeginInvoke(action);
            else action();
        }
    }

    // ---------------- 画像の原寸表示 ----------------
    // PictureBox にクリックハンドラを登録し、画像を別ウィンドウで原寸（スクロール付き）表示する。
    // NpcImagePanel / BackgroundImagePanel など複数のパネルから共通で使う。
    internal static class ImageViewer
    {
        public static void RegisterClickViewer(PictureBox pb, string title)
        {
            pb.Click += (_, _) =>
            {
                if (pb.Image == null) return;
                // Image.Clone() はストリーム由来画像の浅い複製で、ビューアを開いたまま元画像が
                // 破棄される（別レコード選択・立ち絵切替等）と再描画時に GDI+ 例外で落ちる。
                // ピクセルごと複製して元と完全に独立させる。
                var img = ClonePixels(pb.Image);
                var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1200, 800);
                var f = new Form
                {
                    Text = title + I18n.T("viewer.actualSizeSuffix"),
                    StartPosition = FormStartPosition.CenterScreen,
                    Width = Math.Min(img.Width + 40, area.Width - 40),
                    Height = Math.Min(img.Height + 60, area.Height - 40),
                };
                f.FormClosed += (_, _) => img.Dispose();
                var inner = new PictureBox { SizeMode = PictureBoxSizeMode.AutoSize, Image = img };
                var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
                scroll.Controls.Add(inner);
                f.Controls.Add(scroll);
                f.Show();
            };
        }

        // 元画像から独立した複製を作る。new Bitmap(Image) は既定の補間で描き直すため
        // 原寸表示がぼやけて縁に半透明の縁取りが出るうえ、常に 32bppArgb へ変換される
        // （ピクセルアートの確認用途では実ファイルと見た目が変わってしまう）。
        // Clone(矩形, 元の形式) はピクセルデータごと複製するため見た目と形式を保てる。
        private static Image ClonePixels(Image src)
        {
            if (src is Bitmap bmp)
            {
                try { return bmp.Clone(new Rectangle(0, 0, bmp.Width, bmp.Height), bmp.PixelFormat); }
                catch { /* 複製できない形式は下の描き写しにフォールバックする */ }
            }
            var copy = new Bitmap(src.Width, src.Height);
            using var g = Graphics.FromImage(copy);
            g.InterpolationMode = InterpolationMode.NearestNeighbor;   // 原寸なので補間しない
            g.PixelOffsetMode = PixelOffsetMode.Half;                  // 半ピクセルずれを防ぐ
            g.DrawImage(src, 0, 0, src.Width, src.Height);
            return copy;
        }
    }

    // JSON編集ダイアログで編集中の値を保持する箱。Preview=一覧の表示ラベル。
    internal sealed class JsonHolder { public JsonNode Node; public Label Preview; }

    // ---------------- 任意の JSON 値を編集するダイアログ ----------------
    // 配列/オブジェクト/null など、フォームで扱いにくい値を生の JSON テキストで編集する。
    // OK 時にパースして ResultNode に格納（"null" も有効な結果）。パース失敗時は閉じずに警告。
    internal sealed class JsonEditDialog : Form
    {
        private readonly TextBox _t;
        public JsonNode ResultNode { get; private set; }
        public JsonEditDialog(string title, JsonNode value)
        {
            Text = title; Width = 680; Height = 520; StartPosition = FormStartPosition.CenterParent;
            // 等幅フォントの複数行テキスト。初期値は整形した JSON（null は文字列 "null"）。
            _t = new TextBox
            {
                Multiline = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                Dock = DockStyle.Fill,
                Font = new Font("Consolas", 10f),
                AcceptsReturn = true,
                AcceptsTab = true,
                MaxLength = int.MaxValue,   // 既定の 32767 文字だと、それより長い JSON に1文字も打ち込めない
                Text = value is null ? "null" : value.ToJsonString(Codec.Pretty),
            };
            var ok = new Button { Text = I18n.T("btn.ok"), Dock = DockStyle.Right, Width = 90 };
            var cancel = new Button { Text = I18n.T("btn.cancel"), Dock = DockStyle.Right, Width = 90 };
            ok.Click += (_, _) =>
            {
                // 入力テキストを JSON としてパース。成功すれば確定、失敗すれば閉じずにエラー表示。
                JsonNode node;
                try { node = JsonNode.Parse(_t.Text); }
                catch (JsonException ex)
                {
                    MessageBox.Show(this, I18n.T("msg.jsonError") + "\n" + ex.Message, I18n.T("title.error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                // 同じキーの重複はパースでは弾かれず、中身をたどったときに初めて例外になる（保存後に開けなくなる）。
                if (DuplicateKey(_t.Text) is string dup)
                {
                    MessageBox.Show(this, I18n.T("msg.jsonDuplicateKey", dup), I18n.T("title.error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                ResultNode = node; DialogResult = DialogResult.OK; Close();
            };
            cancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
            var bar = new Panel { Dock = DockStyle.Bottom, Height = 40 };
            bar.Controls.Add(ok); bar.Controls.Add(cancel);
            Controls.Add(_t); Controls.Add(bar);
        }

        // 同じ辞書に2回書かれたキーがあれば、その場所（"a.b.キー"）を返す。無ければ null。
        internal static string DuplicateKey(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return Find(doc.RootElement, "");

            static string Find(JsonElement e, string path)
            {
                if (e.ValueKind == JsonValueKind.Object)
                {
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var p in e.EnumerateObject())
                    {
                        string here = path.Length == 0 ? p.Name : path + "." + p.Name;
                        if (!seen.Add(p.Name)) return here;
                        if (Find(p.Value, here) is string d) return d;
                    }
                }
                else if (e.ValueKind == JsonValueKind.Array)
                {
                    int i = 0;
                    foreach (var v in e.EnumerateArray())
                        if (Find(v, $"{path}[{i++}]") is string d) return d;
                }
                return null;
            }
        }
    }

    // ---------------- グリッド系コントロールの共通基底 ----------------
    // life_log / area_history / relationship の各 Grid が共有する部分をまとめる:
    //   ・DataGridView の生成設定（行追加削除なし・行ヘッダなし・Fill・単一選択・行選択）
    //   ・下端グリップによる高さリサイズ（CreateGrip）
    //   ・列・セル値のヘルパ（IntCol / ParseLong）
    // 各派生クラスは列定義・ダブルクリック編集・Bind/ToArray(ToObject) など固有処理だけを持つ。
    internal abstract class ResizableGridPanel : Panel
    {
        protected readonly DataGridView _grid = new()
        {
            Dock = DockStyle.Fill,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            RowHeadersVisible = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            MultiSelect = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
        };

        protected ResizableGridPanel()
        {
            // 行の並びがそのままセーブに書かれるため、見出しのクリックで並び替わらないようにする。
            _grid.ColumnAdded += (_, e) => e.Column.SortMode = DataGridViewColumnSortMode.NotSortable;
            // 整数の列はセルの確定時に確かめる。全角数字は半角に直し、読めない値は知らせて元の値へ戻す
            //（書き戻しの ParseLong は読めない値を 0 にするため、黙って 0 で保存されるのを防ぐ）。
            // CellValidating は EndEdit（保存前の CommitEdit）では起きないため、確定のたびに起きる CellParsing で見る。
            _grid.CellParsing += ParseIntCell;
        }

        // 整数の列の印（IntCol で作った列と、ParseLong で読まれた列に付ける）。
        private static readonly object IntColumnTag = new();
        private static bool IsIntColumn(DataGridViewColumn c) => c != null && ReferenceEquals(c.Tag, IntColumnTag);
        private static void MarkIntColumn(DataGridViewColumn c) { if (c != null && c.Tag == null) c.Tag = IntColumnTag; }

        // 整数の列の編集を確定するとき、読めれば半角の数字にそろえ、読めなければ元の値のまま確定して後で知らせる
        //（確定の途中でメッセージを出すとフォーカスの移動と重なるため、表示は遅らせる）。
        private void ParseIntCell(object sender, DataGridViewCellParsingEventArgs e)
        {
            if (e.RowIndex < 0 || e.ColumnIndex < 0) return;
            var col = _grid.Columns[e.ColumnIndex];
            if (!IsIntColumn(col)) return;
            string text = e.Value?.ToString() ?? "";
            if (TryParseInteger(text, out long v))
            {
                e.Value = v.ToString(CultureInfo.InvariantCulture);
                e.ParsingApplied = true;
                return;
            }
            object before = _grid.Rows[e.RowIndex].Cells[e.ColumnIndex].Value;
            e.Value = before;
            e.ParsingApplied = true;
            string header = col.HeaderText, shown = before?.ToString() ?? "";
            Ui.Defer(this, () => MessageBox.Show(FindForm(), I18n.T("msg.gridNotInteger", header, text, shown),
                I18n.T("title.typeError"), MessageBoxButtons.OK, MessageBoxIcon.Warning));
        }

        // 整数として読む。全角の数字・符号と前後の空白（全角を含む）は半角に直してから読む。空は読めない扱い。
        internal static bool TryParseInteger(string s, out long v)
        {
            v = 0;
            if (s == null) return false;
            var sb = new StringBuilder(s.Length);
            foreach (char ch in s)
                sb.Append(ch switch
                {
                    >= '０' and <= '９' => (char)('0' + (ch - '０')),
                    '－' or '−' => '-',
                    '＋' => '+',
                    '\u3000' => ' ',
                    _ => ch,
                });
            string t = sb.ToString().Trim();
            return t.Length > 0 && long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out v);
        }

        // 入力途中のセルを確定する。Ctrl+S はフォーカスを移さないため、値を読み出す前に呼ぶ。
        protected void CommitEdit() { if (_grid.IsCurrentCellInEditMode) _grid.EndEdit(); }

        private bool _drag;             // グリップをドラッグ中か
        private int _startY, _startH;   // ドラッグ開始時のカーソルY座標と高さ

        // 下端グリップを生成して返す。上下ドラッグでパネル全体の高さを変える。
        // Controls への追加順は呼び出し側が制御する（最後に追加すると最下端を確保する）。
        protected Panel CreateGrip(int minHeight = 120)
        {
            var grip = new Panel { Dock = DockStyle.Bottom, Height = 8, Cursor = Cursors.SizeNS, BackColor = SystemColors.ControlDark };
            grip.MouseDown += (_, _) => { _drag = true; _startY = Cursor.Position.Y; _startH = Height; };
            grip.MouseMove += (_, _) =>
            {
                if (!_drag) return;
                Height = Math.Max(minHeight, _startH + (Cursor.Position.Y - _startY));
                Parent?.PerformLayout();
                Parent?.Parent?.PerformLayout();
            };
            grip.MouseUp += (_, _) => { _drag = false; Parent?.PerformLayout(); Parent?.Parent?.PerformLayout(); };
            return grip;
        }

        // 整数欄向けの狭い列。
        // 整数の列として確定時に検証する（ValidateIntCell）。
        protected static DataGridViewTextBoxColumn IntCol(string h, int weight = 20)
            => new() { HeaderText = h, FillWeight = weight, Tag = IntColumnTag };

        // セル値を long として読む（全角数字も読む）。ロケール非依存で解釈する。
        // 読んだ列は整数の列として以後の編集を検証する（IntCol を使わない列も、表示時の読み出しで印が付く）。
        // 読めない値は確定時に元へ戻すためここへは来ない。空・不正のときだけ 0。
        protected static long ParseLong(DataGridViewRow r, int col)
        {
            MarkIntColumn(r.DataGridView?.Columns[col]);
            return TryParseInteger(r.Cells[col].Value?.ToString(), out long v) ? v : 0;
        }
    }

    // ---------------- ComboBox のホイール誤操作ガード ----------------
    // WinForms はフォーカスの残った ComboBox にマウスホイールを届けるため、画面をスクロールした
    // つもりで値が変わってしまう。ドロップダウンが閉じている ComboBox へのホイールは値を変えず、
    // 包んでいるスクロール領域のスクロールへ回す（ドロップダウン展開中は従来通り候補移動に使える）。
    // Application.AddMessageFilter で登録し、アプリ内の全 ComboBox に一括で効く。
    internal sealed class ComboWheelGuard : IMessageFilter
    {
        private const int WM_MOUSEWHEEL = 0x020A;

        public bool PreFilterMessage(ref Message m)
        {
            if (m.Msg != WM_MOUSEWHEEL) return false;
            // 宛先（フォーカス中コントロール）が閉じた ComboBox のときだけ横取りする。
            // DropDown スタイルは内部エディット子ウィンドウが宛先になるため FromChildHandle で親を引く。
            if (Control.FromChildHandle(m.HWnd) is not ComboBox cb || cb.DroppedDown) return false;

            // 包んでいるスクロール可能な親を代わりにスクロールする（ScrollableControl 標準と同じ delta ピクセル）。
            int delta = unchecked((short)((long)m.WParam >> 16));
            for (Control c = cb.Parent; c != null; c = c.Parent)
            {
                if (c is ScrollableControl sc && sc.VerticalScroll.Visible)
                {
                    var p = sc.AutoScrollPosition;
                    sc.AutoScrollPosition = new Point(-p.X, -p.Y - delta);
                    break;
                }
            }
            return true;   // ComboBox には届けない（値を変えない）
        }
    }

    // ---------------- 高さをドラッグで変えられるテキスト欄（幅はコンテナ幅に追従） ----------------
    // 呼び出し側で Dock=Top を指定すると幅は親いっぱいになり、ウィンドウ幅に連動する。
    // 下端のグリップを上下にドラッグすると高さが変わる。
    internal sealed class ResizableTextBox : Panel
    {
        public TextBox Box { get; }     // 実際の入力欄。
        // モデルとの読み書きはこちらを使う（改行コードを実データの LF 単独へ揃える）。
        public string Value
        {
            get => LineEnds.FromBox(Box.Text);
            set => Box.Text = LineEnds.ToBox(value);
        }
        private bool _drag;             // グリップをドラッグ中か
        private int _startY, _startH;   // ドラッグ開始時のカーソルY座標と高さ

        public ResizableTextBox(int width, int height)
        {
            Size = new Size(width, height);
            // MaxLength の既定（32767文字）より長い値がある（ゲーム変数の to_save_texts 等）。超えると入力できなくなるため外す。
            // AcceptsReturn: Enter で改行する。無いと、OK を AcceptButton にしたダイアログ（アイテム編集）では
            // Enter が OK として働き、改行できずに書きかけのまま閉じる。
            Box = new TextBox { Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Vertical, WordWrap = true, Dock = DockStyle.Fill, MaxLength = int.MaxValue };
            // 下端の細い帯。これを上下にドラッグして高さを変える。
            var grip = new Panel { Dock = DockStyle.Bottom, Height = 8, Cursor = Cursors.SizeNS, BackColor = SystemColors.ControlDark };
            // 追加順が重要: Fill を先に、Bottom を後に入れると Bottom が先に下端を確保し Box が残りを埋める。
            Controls.Add(Box);     // Fill（先に追加 → 残り領域を埋める）
            Controls.Add(grip);    // Bottom（後に追加 → 先に下端を確保）

            // ドラッグ開始時の基準を記録。
            grip.MouseDown += (_, _) => { _drag = true; _startY = Cursor.Position.Y; _startH = Height; };
            grip.MouseMove += (_, _) =>
            {
                if (!_drag) return;
                // 高さのみ変更（最小44px）。幅は Dock=Top に任せて親=ウィンドウ幅に追従させる。
                Height = Math.Max(44, _startH + (Cursor.Position.Y - _startY));
                Parent?.PerformLayout();          // 親(セル/テーブル)に再レイアウトを促す
                Parent?.Parent?.PerformLayout();  // さらに上位(GroupBox等)も
            };
            grip.MouseUp += (_, _) => { _drag = false; Parent?.PerformLayout(); Parent?.Parent?.PerformLayout(); };
        }
    }

    // ---------------- 折りたたみグループ ----------------
    // 見出しボタンを押すと中身(Content)の表示/非表示を切り替えるパネル。
    // AutoSize なので中身の高さに追従し、Dock=Top で縦に積むと折りたたみで自動的に詰まる。
    internal sealed class CollapsibleGroup : Panel
    {
        private readonly Button _header;
        private readonly Panel _content;
        private readonly string _title;
        private bool _open;

        public Control Content => _content;   // 呼び出し側はここに中身コントロールを追加する

        public CollapsibleGroup(string title, bool open)
        {
            _title = title;
            Dock = DockStyle.Top; AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Margin = new Padding(0, 0, 0, 4);

            _content = new Panel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Visible = open };
            _header = new Button
            {
                Dock = DockStyle.Top,
                Height = 30,
                FlatStyle = FlatStyle.Flat,
                TextAlign = ContentAlignment.MiddleLeft,
                BackColor = SystemColors.ControlLight,
            };
            var boldFont = new Font(_header.Font, FontStyle.Bold);
            _header.Font = boldFont;
            _header.Disposed += (_, _) => boldFont.Dispose();   // 自前で作った Font は自動では解放されない
            _open = open;
            _header.Click += (_, _) => { _open = !_open; _content.Visible = _open; UpdateHeader(); };

            // Dock=Top は後から追加した方が上に来る。見出しを上、中身を下にする。
            Controls.Add(_content);
            Controls.Add(_header);
            UpdateHeader();
        }

        private void UpdateHeader() => _header.Text = (_open ? "▼ " : "▶ ") + _title;
    }

    // フォーム上の1項目とその編集ウィジェットの対応。Kind により使うウィジェットが決まる:
    //   bool→Chk / int,dbl,text,strlist→Tb / abilities→Sub(6つの能力値欄) /
    //   json→Holder / combo→Combo / lifelog→Life / relationship→Rel
    internal sealed class FieldRef { public string Name, Kind; public TextBox Tb; public CheckBox Chk; public JsonHolder Holder; public Dictionary<string, TextBox> Sub; public ComboBox Combo; public bool IdCombo; public bool NullWhenEmpty; public LifeLogGrid Life; public RelationshipGrid Rel;
        // 最後にモデルと一致していた時の画面の内容。これと同じ間は「触っていない」とみなして書き戻さない
        //（表示した後に別の所で変わった値を、画面の古い値で巻き戻さないため）。
        public string Shown;

        // 画面の今の内容（書き戻しの要否の判定用）。即時に反映する部品（bool / json）は null。
        public string Current() => Kind switch
        {
            "lifelog" => Life.ToArray().ToJsonString(),
            "relationship" => Rel.Snapshot(),
            "abilities" => string.Join("\n", Sub.Values.Select(b => b.Text)),
            "combo" => Combo.Text,
            "bool" or "json" => null,
            _ => Tb.Text,
        };
    }

    // 1つの JsonObject の各プロパティを自動でフォーム化する汎用コントロール。
    // 値の型ごとに最適なウィジェットを割り当て、編集はフォーカスアウト時に即モデルへ反映する。
    internal sealed class ObjectForm : UserControl
    {
        // この名前のフィールド、または60文字超の文字列は複数行のリサイズ枠で表示する。
        private static readonly HashSet<string> LongText = new()
        { "overview","structure_description","story","descriptions","description","profile","personality",
          "look_description","request_summary","client_statement","speech_style","combat_log","to_save_texts" };

        // 小数を取りうる数値の項目。今の値がたまたま整数（0 など）でも小数欄にする（整数欄だと 12.5 を入れられない）。
        // 実セーブでは NPC の experience_point の約3割が小数。書き戻すときは、整数で書ける値は整数で書く。
        private static readonly HashSet<string> FractionalFields = new() { "experience_point" };

        // 能力値(6項目)とその日本語表示。ability_scores / original_ability_scores を専用欄として埋め込む。
        private static readonly (string key, string jp)[] AbilityKeys =
        { ("strength","筋力"), ("dexterity","敏捷"), ("constitution","耐久"),
          ("intelligence","知力"), ("wisdom","判断力"), ("charisma","魅力") };

        // 対象フィールドが能力値オブジェクト(6キーすべてを持つ)かどうか。null や欠けた場合は false。
        private static bool IsAbilityObject(string field, JsonNode val)
        {
            if (field != "ability_scores" && field != "original_ability_scores") return false;
            if (val is not JsonObject o) return false;
            foreach (var (k, _) in AbilityKeys) if (!o.ContainsKey(k)) return false;
            return true;
        }

        private JsonObject _obj;                                          // 現在バインド中のオブジェクト
        private readonly Panel _host = new() { Dock = DockStyle.Fill, AutoScroll = true };  // スクロール領域
        private readonly List<FieldRef> _fields = new();                 // 生成した各項目の参照
        // Leave（フォーカスアウト）でしかモデルへ書かない部品（config / attributes / 文字列辞書）の確定処理。
        // メニューのショートカット（Ctrl+S）はフォーカスを移さないため Leave が発火せず、
        // これらの編集が保存に乗らない。Apply() から同じ処理を呼べるよう登録しておく。
        // 型エラーなら (項目, 期待する型) を返す（null は成功）。保存を中断する。
        private readonly List<Func<(string field, string type)?>> _commits = new();
        private Control _injected;   // 呼び出し側が所有する差し込みコントロール（破棄対象外）
        // フィールド名 → ComboBox ファクトリ。Bind 前に RegisterComboField で登録し Bind 後にクリアしないこと。
        // idPrefixed=true は "ID: 名前" 形式の表示から ID 部分だけを保存するコンボ（エリア/施設/NPC 参照）。
        private readonly Dictionary<string, (Func<string, ComboBox> factory, bool idPrefixed, bool nullWhenEmpty)> _comboFactories = new();

        // relationship の対象キー（"player" 以外は NPC ID 等）を見出し表示名へ変換する任意のフック。
        // 未設定/空文字を返す場合はキーをそのまま表示する。WorldTab が NPC 一覧を引いて名前を返す。
        public Func<string, string> RelationshipTargetNamer { get; set; }

        // party（["player", NPC ID...]）専用 GUI のためのフック。PartyNpcCandidates が設定されている時のみ有効。
        // PartyNpcNamer: NPC ID → 表示名（未解決なら null）。PartyNpcIsDead: その NPC が死亡扱いか。
        // PartyNpcCandidates: 追加候補に出す全 NPC の (ID, 名前, 死亡フラグ) 一覧。
        public Func<string, string> PartyNpcNamer { get; set; }
        public Func<string, bool> PartyNpcIsDead { get; set; }
        public Func<IEnumerable<(string id, string name, bool dead)>> PartyNpcCandidates { get; set; }
        // PartyChanging: 出し入れの直前に呼ぶ（false なら中止）。PartyChanged: 出し入れの直後に呼ぶ。
        // 同じ NPC を表示中のワールドタブの入力を先に確定し、後で表示し直すのに使う。
        public Func<bool> PartyChanging { get; set; }
        public Action PartyChanged { get; set; }
        // PartyNpcResolver: NPC ID → NPC 本体（無ければ null）。出し入れに合わせた "同行中" の付け外しと追加前の確認に使う。
        public Func<string, JsonObject> PartyNpcResolver { get; set; }
        // ワールドの言語（GameText.LanguageOf）。relationship の無い NPC をパーティへ入れるときの初期値と、
        // ApplyAttributeSchema で書くアイテムの能力値の鍵の綴りに使う。
        public string GameLanguage { get; set; } = "ja";

        // connections（接続先ID配列）専用 GUI のためのフック。ConnectionCandidates が設定されている時のみ有効。
        // ConnectionNamer: ID → 表示名（未解決なら null）。ConnectionCandidates: 追加候補の (ID, 名前) 一覧
        //（自分自身の除外は呼び出し側の責務）。WorldTab が area（他エリア）/facility（同一エリア内施設）を渡す。
        // ConnectionAdded / ConnectionRemoved: 追加・削除の確定後に相手 ID を通知する
        //（相手側の connections も書き換えて双方向を保つ等の後処理用）。
        public Func<string, string> ConnectionNamer { get; set; }
        public Func<IEnumerable<(string id, string name)>> ConnectionCandidates { get; set; }
        public Action<string> ConnectionAdded { get; set; }
        public Action<string> ConnectionRemoved { get; set; }

        // attributes 内の item_detail プルダウン候補を、現在の item_type から供給する任意フック。
        // 設定時は item_detail を item_type 連動のプルダウンとして表示する（ItemEditDialog が設定）。
        // 未設定なら item_detail は通常のテキスト欄になる。
        public Func<string, IReadOnlyList<string>> AttributeDetailOptions { get; set; }

        // attributes に表示すべき属性キー（item_detail を除く・表示順）を item_type から供給する任意フック。
        // 設定時、item_type 変更で ApplyAttributeSchema を呼ぶと attributes をこの集合へ作り替える
        // （既存値は保持・スキーマ外キーは削除・不足キーは 0 で追加）。空（未知の type）なら作り替えない。
        public Func<string, IReadOnlyList<string>> AttributeStatKeys { get; set; }

        // inventory（アイテム辞書）をグリッド＋ボタンの InventoryPanel で表示するか。
        // 既定は false（従来通り JSON 編集ボタン）。WorldTab が NPC 編集時に true にする。
        public bool InventoryGridEnabled { get; set; }

        // InventoryPanel に渡す、セーブのルート（index.item を含む）を返すフック。
        // item の採番をゲームと同じ index.item カウンタ方式にするために使う（WorldTab が設定）。
        // 未設定ならインベントリ内 最大+1 の従来採番になる。
        public Func<JsonObject> SaveRootProvider { get; set; }

        // skills フィールドを一覧＋追加/編集/削除（SkillListPanel）にするか。
        // 既定は false（従来通り JSON 編集ボタン）。WorldTab が NPC 編集時に true にする。
        public bool SkillsGridEnabled { get; set; }

        // quest / story_quest をクエスト作成と同じように直せる欄にするか。true のとき:
        //   enemies / boss / events … 構造化編集パネル（QuestComponentListPanel / QuestBossPanel）
        //   area（舞台）            … 名前・描写・場所・雰囲気の欄（QuestStagePanel。null や形の違うものは JSON 編集のまま）
        //   題名・依頼主名・依頼概要・依頼主の心情 … 欄の右に「テンプレ」ボタン（QuestTemplateUi）
        // 既定は false（従来通り JSON 編集ボタン）。WorldTab が quest / story_quest 編集時に true にする。
        public bool QuestComponentsEnabled { get; set; }

        // free 施設プログラム（free_facility_programs の1件）の steps / prices / payouts を
        // 専用パネル（FreeProgramStepsPanel / FreeProgramRatePanel）で編集するか。
        // 既定は false（従来通り JSON 編集ボタン）。WorldTab がプログラム編集時に true にする。
        public bool FreeProgramEnabled { get; set; }

        // image_src フィールドを「プレビュー＋パス欄＋参照ボタン」にし、画像一覧から選べるようにするか。
        // 既定は false（従来通りのテキスト欄）。ItemEditDialog が true にする。
        public bool ImageSrcPickerEnabled { get; set; }

        // item_detail → 既定の image_src（相対パス）を供給する任意フック。
        // 設定時、item_type 変更や item_detail の選択で image_src を該当フォルダの先頭画像へ自動更新する。
        // ItemEditDialog が設定する。空文字を返せば image_src をクリアする。
        public Func<string, string> DefaultImageForDetail { get; set; }

        private ComboBox _itemDetailCombo;   // attributes 展開時に生成した item_detail プルダウン（item_type 連動更新用）
        private FieldRef _imageSrcField;     // image_src の入力欄（既定画像の自動反映先）
        private Action _itemDetailSynced;    // item_detail 欄の「最後に見せた値」を今の内容にそろえる（Track の戻り値）
        private Action _imageSrcRefresh;     // image_src プレビューの再描画
        private bool _suppressDetailEvents;  // item_detail 候補の再構築中にイベント連動を抑止するフラグ
        private TableLayoutPanel _attrsInner;  // attributes 展開先の内側テーブル（作り替え時に差し替える）
        private TableLayoutPanel _attrsOuter;  // _attrsInner を載せている外側テーブル
        private int _attrsRow;                 // 外側テーブル上の attributes 行
        private JsonObject _attrsObj;          // 現在表示中の attributes オブジェクト

        public ObjectForm() { Controls.Add(_host); }

        // autoSize=true: 自身を内容に合わせて伸縮させる（外側でスクロールを用意する前提）。
        // 折りたたみグループの中身として複数並べる用途で使う。
        public ObjectForm(bool autoSize)
        {
            if (autoSize)
            {
                AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink;
                _host.Dock = DockStyle.Top; _host.AutoScroll = false;
                _host.AutoSize = true; _host.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            }
            Controls.Add(_host);
        }

        // 表示をクリアし、バインドを解除する。
        public void Clear() { _obj = null; DisposeHost(); _fields.Clear(); _commits.Clear(); }

        // 表示中のコントロールを破棄して取り除く。
        // Controls.Clear() は切り離すだけで破棄しないため、レコードを選び直すたびに
        // TextBox やプレビュー画像のネイティブ/GDI ハンドルが溜まり続ける。
        // ただし呼び出し側が使い回す差し込みコントロール（NPC 画像・背景画像パネル）は破棄しない。
        private void DisposeHost()
        {
            Ui.DisposeChildren(_host, keep: _injected);
            _injected = null;
        }

        // 指定フィールドをプルダウン式にする。factory は現在値を受け取り ComboBox を返す。
        // 毎回の Bind 前に呼ぶか、あるいは常時登録しておくこと。
        // idPrefixed=true のとき、保存時に "ID: 名前" 形式のテキストから ID 部分だけを取り出す。
        // 既定 false は値そのものを保存する（category/job/rarity 等。":" を含む値も壊さない）。
        // nullWhenEmpty=true のとき、空欄は "" ではなく JSON null で保存する（未設定を null で表す
        // owner/tier/current_area などの実データ規約に合わせる）。ID プルダウンは "" が有効な ID に
        // ならないため常に null 扱いにする。
        public void RegisterComboField(string fieldName, Func<string, ComboBox> factory, bool idPrefixed = false,
                                       bool nullWhenEmpty = false)
            => _comboFactories[fieldName] = (factory, idPrefixed, nullWhenEmpty || idPrefixed);

        // 登録済みのすべての ComboBox ファクトリを削除する。
        public void ClearComboFields() => _comboFactories.Clear();

        // Bind 済みフィールドの ComboBox を取得する（連動プルダウンの配線に使う）。なければ null。
        public ComboBox GetCombo(string field)
            => _fields.FirstOrDefault(f => f.Kind == "combo" && f.Name == field)?.Combo;

        // 指定オブジェクトの各プロパティをフォーム化して表示する。
        // injectControl / injectAfterKey を指定すると、該当フィールドの直後にコントロールを差し込む。
        // reorder を指定すると、モデルの並びは変えずに表示順だけ move を after の直後へ移動する。
        // WinForms の DockStyle.Top は後から追加したコントロールが上に来るため、逆順で追加する。
        // keyOrder を指定すると、その順序・その集合のキーだけを表示する（obj に無いキーは無視）。
        // 同じ obj を別々のキー集合で複数のフォームに分割表示する（カテゴリ分け）用途で使う。
        public void Bind(JsonObject obj, Control injectControl = null, string injectAfterKey = null,
                         (string move, string after)? reorder = null, IEnumerable<string> keyOrder = null)
        {
            // Controls.Clear() はフォーカス中の入力欄に Leave を発火させる。先に _obj を差し替えると
            // CommitField が旧レコードの入力値を新レコードへ書き込むため、必ず _obj を外してから破棄する。
            _obj = null; DisposeHost(); _fields.Clear(); _commits.Clear();
            _obj = obj;
            _itemDetailCombo = null; _attrsInner = null; _attrsOuter = null; _attrsObj = null;
            _imageSrcField = null; _imageSrcRefresh = null; _itemDetailSynced = null;
            if (obj == null) return;
            BuildRows(obj, injectControl, injectAfterKey, reorder, keyOrder);
            // 以後の Apply() は、ここから変わった欄だけを書き戻す。
            foreach (var f in _fields) f.Shown = f.Current();
        }

        // Bind の本体。項目の並びを決めて行を組み立てる。
        private void BuildRows(JsonObject obj, Control injectControl, string injectAfterKey,
                               (string move, string after)? reorder, IEnumerable<string> keyOrder)
        {

            // 表示するキーの並び。keyOrder 指定時はその集合・順序、未指定なら obj の全キー。
            // reorder 指定時はモデルを変えずに表示順だけ入れ替える。
            var keys = keyOrder != null
                ? keyOrder.Where(obj.ContainsKey).ToList()
                : obj.Select(p => p.Key).ToList();
            if (reorder is { } rr && keys.Contains(rr.after) && keys.Remove(rr.move))
                keys.Insert(keys.IndexOf(rr.after) + 1, rr.move);

            bool useInject = injectControl != null && injectAfterKey != null;

            if (!useInject)
            {
                var t = NewTable();
                int row = 0;
                foreach (var k in keys) AddRow(t, row++, k, obj[k]);
                _host.Controls.Add(t);
                return;
            }

            // injectAfterKey の前後でテーブルを分割する。
            var t1 = NewTable(); // injectAfterKey までのフィールド
            var t2 = NewTable(); // それ以降のフィールド
            int r1 = 0, r2 = 0;
            bool past = false;

            foreach (var k in keys)
            {
                if (!past)
                {
                    AddRow(t1, r1++, k, obj[k]);
                    if (k == injectAfterKey) past = true;
                }
                else
                {
                    AddRow(t2, r2++, k, obj[k]);
                }
            }

            // 逆順追加: 最後に追加したものが上に来る。
            // 目的の表示順: [t1(上)] → [injectControl] → [t2(下)]
            if (r2 > 0) _host.Controls.Add(t2);
            injectControl.Dock = DockStyle.Top;
            _injected = injectControl;   // 呼び出し側が使い回すため DisposeHost で破棄しない
            _host.Controls.Add(injectControl);
            _host.Controls.Add(t1);
        }

        // 保存前・表示の切り替え前の最終確定。画面で変わった欄だけをモデルへ書き戻す。型エラーがあれば false。
        // 通常はフォーカスアウト時に反映済みだが、未確定のまま保存した場合の保険でもある。
        // 型エラーの欄があっても残りは最後まで書き戻す（途中で止めると、後ろにある life_log や
        // relationship の編集が、別のレコードへ切り替えたときに失われるため）。
        public bool Apply()
        {
            if (_obj == null) return true;
            (string field, string type)? error = null;
            // 即時反映のみの部品を先に確定する（Ctrl+S では Leave が発火しないため）。
            foreach (var c in _commits.ToList()) error = c() is { } e && error == null ? e : error;
            foreach (var f in _fields)
            {
                string now = f.Current();
                if (now == null || now == f.Shown) { if (f.Tb != null) Ok(f.Tb); continue; }
                string before = f.Shown;
                f.Shown = now;
                switch (f.Kind)
                {
                    // 数値は表示（InvariantCulture）と同じ表記で解釈する。OS のロケールに依存させない。
                    case "int":
                        if (long.TryParse(f.Tb.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long lv)) { _obj[f.Name] = lv; Ok(f.Tb); }
                        else { f.Shown = before; Bad(f.Tb); error ??= (f.Name, I18n.T("type.integer")); }
                        break;
                    case "dbl":
                        if (ParseNumber(f.Tb.Text) is JsonNode dn) { _obj[f.Name] = dn; Ok(f.Tb); }
                        else { f.Shown = before; Bad(f.Tb); error ??= (f.Name, I18n.T("type.number")); }
                        break;
                    case "text": _obj[f.Name] = LineEnds.FromBox(f.Tb.Text); break;
                    case "strlist": _obj[f.Name] = ToStringArray(f.Tb.Text); break;
                    case "abilities":
                        CommitAbilities(f.Name, f.Sub);   // 各欄の入力をそのまま反映（非破壊。空欄は null、構造は維持）
                        break;
                    case "lifelog": _obj[f.Name] = f.Life.ToArray(); break;
                    case "relationship": _obj[f.Name] = f.Rel.ToObject(); break;
                    case "combo":
                        // ID プルダウン（"ID: 名前" 形式）のみ ID 部分を取り出す。
                        // 値プルダウン（category/job/rarity 等）は ":" を含む値を壊さないよう全文を保存する。
                        string raw = f.Combo.Text.Trim();
                        // 未設定を null で表すフィールド（owner/tier/current_area 等）は空欄を null で書く。
                        if (raw.Length == 0 && f.NullWhenEmpty) { _obj[f.Name] = null; break; }
                        if (f.IdCombo)
                        {
                            // 名前だけを打った欄も、候補が1件に決まれば ID へ直す。決まらなければ知らせて表示した時の値へ戻し、
                            // モデルは変えない（元から入っていた未知の値も残る）。
                            string match = AreaComboHelper.MatchItem(f.Combo, raw, out int hits);
                            if (match == null)
                            {
                                f.Shown = before;
                                f.Combo.Text = before ?? "";
                                AreaComboHelper.NotifyUnresolved(f.Combo, raw, hits);
                                break;
                            }
                            if (f.Combo.Text != match) { f.Combo.Text = match; f.Shown = match; }
                            int col = match.IndexOf(':');
                            _obj[f.Name] = col > 0 ? match[..col].Trim() : match;
                        }
                        else _obj[f.Name] = raw;
                        break;
                }
            }
            return error is not { } bad || Fail(bad.field, bad.type);
        }

        // Leave でしかモデルへ書かない欄を登録する。画面の内容が変わったときだけ write を呼び、
        // false（型エラー）なら赤くして書き戻さない。Apply() からも同じ確定処理を呼ぶ。
        // 戻り値は「欄の今の内容をモデルと一致したものとみなす」処理。Leave を経ずにモデルへ直接書いたら呼ぶ
        //（呼ばないと、手で元の値に戻したときに「触っていない」と判定されて書き戻されない）。
        private Action Track(Control c, Func<bool> write, string field = null, string type = null)
            => Track(c, write, out _, field, type);
        // commit に確定処理そのもの（Leave と同じ。欄の内容が変わっていれば write を呼ぶ）を返す版。
        // Leave を経ずに欄の内容を入れ替えたとき（「テンプレ」で流し込んだ等）に、その場でモデルへ確定するのに使う。
        private Action Track(Control c, Func<bool> write, out Func<bool> commit, string field = null, string type = null)
        {
            string shown = c.Text;
            bool Commit()
            {
                if (_obj == null || c.IsDisposed) return true;
                if (c.Text != shown)
                {
                    if (!write()) { if (c is TextBox b) Bad(b); return false; }
                    shown = c.Text;
                }
                if (c is TextBox ok) Ok(ok);
                return true;
            }
            c.Leave += (_, _) => Commit();
            _commits.Add(() => Commit() ? null : (field, type));
            commit = Commit;
            return () => shown = c.Text;
        }

        // 型エラー時の共通メッセージ表示（false を返して呼び出し側で中断させる）。
        private static bool Fail(string field, string type)
        { MessageBox.Show(I18n.T("msg.typeError", field, type), I18n.T("title.typeError"), MessageBoxButtons.OK, MessageBoxIcon.Warning); return false; }

        // 2列(ラベル / 入力)の表を作る。左列は固定幅、右列は残り全部=ウィンドウ幅に追従。
        private TableLayoutPanel NewTable()
        {
            var t = new TableLayoutPanel
            { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top, Padding = new Padding(6) };
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 200));
            t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            return t;
        }

        // フィールド名に対する表示用ラベル。lang の "field.<キー名>" を最優先で引き、
        // 無ければ旧来の個別キー（label.*）、それも無ければキー名をそのまま表示する。
        private static string LabelOf(string field) => I18n.Opt("field." + field) ?? field switch
        {
            "look" => I18n.T("label.look"),
            "status" => I18n.T("label.config.status"),
            "level_of_detail" => I18n.T("label.config.levelOfDetail"),
            "is_dead" => I18n.T("label.config.isDead"),
            "is_player" => I18n.T("label.config.isPlayer"),
            "difficulty_level" => I18n.T("label.config.difficultyLevel"),
            "attributes" => I18n.T("label.attributes"),
            "item_detail" => I18n.T("label.itemDetail"),
            "skills" => I18n.T("label.skills"),
            _ => field,
        };

        // 1プロパティ分の行を生成する。値の型・フィールド名に応じてウィジェットを振り分ける:
        //   能力値オブジェクト→6欄 / life_log→グリッド / relationship→グリッド / look→1行1タグ欄 /
        //   登録済みコンボ→プルダウン / bool→チェック / 整数・小数→数値欄 / 文字列→(長文はリサイズ枠) /
        //   文字列だけの辞書→キーごとの枠 / それ以外(配列・複雑な辞書・null)→JSON編集ボタン
        private void AddRow(TableLayoutPanel t, int row, string field, JsonNode val)
        {
            t.Controls.Add(new Label { Text = LabelOf(field), AutoSize = true }, 0, row);
            if (IsAbilityObject(field, val)) { AddAbilityRow(t, row, field, (JsonObject)val); return; }
            // life_log は配列だが専用グリッドで表示・編集する。
            if (field == "life_log" && val is JsonArray la)
            {
                var grid = new LifeLogGrid { Dock = DockStyle.Top };
                grid.Bind(la);
                t.Controls.Add(grid, 1, row);
                _fields.Add(new FieldRef { Name = field, Kind = "lifelog", Life = grid });
                return;
            }
            // relationship（対象→{好感度/状態/関係/会話回数}の辞書）は専用の見やすい欄で表示する。
            if (field == "relationship" && IsRelationshipObject(val))
            { AddRelationshipRow(t, row, (JsonObject)val); return; }
            // look（外見タグの文字列配列）は「1行1タグ」の複数行欄で編集する。
            if (field == "look" && IsStringArray(val))
            { AddStringListRow(t, row, field, (JsonArray)val); return; }
            // party（メンバーID配列）はメンバーの追加/削除を GUI で行う専用欄で表示する。
            if (field == "party" && PartyNpcCandidates != null && val is JsonArray pa)
            { AddPartyRow(t, row, pa); return; }
            // connections（接続先ID配列）はフック設定時のみ "ID: 名前" 一覧＋追加/削除で表示する（area/facility 共通）。
            if (field == "connections" && ConnectionCandidates != null && val is JsonArray)
            { AddConnectionsRow(t, row); return; }
            // config（status / level_of_detail などのスカラ設定）は JSON 編集ボタンにせず、
            // 中身を項目ごとの欄に展開する（quest/story_quest/NPC/area の config 共通）。
            // free 施設の config は free_flags（進行フラグの辞書）を含むためスカラだけとは限らない。
            // 入れ子の値だけを個別の JSON 編集ボタンに落として、他のキーは欄に展開する。
            if (field == "config" && val is JsonObject cfgMap && cfgMap.Count > 0 && cfgMap.Count <= 12)
            { AddConfigRow(t, row, cfgMap); return; }
            // attributes（item_detail＋数値ステータス等のスカラ辞書）は config 同様に項目ごとの欄へ展開する。
            // item_detail は現在の item_type に応じた候補のプルダウンにする（空の attributes でも欄を出す）。
            if (field == "attributes" && val is JsonObject ao && (ao.Count == 0 || IsScalarMap(val)))
            { AddAttributesRow(t, row, ao); return; }
            // inventory（アイテム辞書）は専用のグリッド＋ボタン（プレイヤーと共通の InventoryPanel）で表示・編集する。
            // 有効時のみ。値は InventoryPanel が即時に辞書へ反映するため Apply() の対象外。
            if (field == "inventory" && InventoryGridEnabled && val is JsonObject invObj)
            { AddInventoryRow(t, row, invObj); return; }
            // skills（スキル名→スキルの辞書）は専用の一覧＋ボタン（プレイヤーと共通の SkillListPanel）で編集する。
            // 有効時のみ。値は SkillListPanel が即時に辞書へ反映するため Apply() の対象外。
            if (field == "skills" && SkillsGridEnabled && val is JsonObject skillObj)
            { AddSkillsRow(t, row, skillObj); return; }
            // enemies / events（クエスト部品の配列）はライブラリ追加＋構造化編集の一覧パネルで編集する。
            // 有効時のみ。値はパネルが即時に配列へ反映するため Apply() の対象外。
            if (QuestComponentsEnabled && (field == "enemies" || field == "events") && val is JsonArray qcArr)
            { AddQuestComponentRow(t, row, field == "events", qcArr); return; }
            // boss（単一の敵。なしは空オブジェクト）は選択/編集/なしのパネルで編集する（有効時のみ）。
            if (QuestComponentsEnabled && field == "boss" && val is not JsonValue)
            { AddQuestBossRow(t, row); return; }
            // area（舞台。name / layout_description / locations / atomosphere）は項目ごとの欄にする（有効時のみ）。
            // null（舞台がまだ無い story_quest）や形の違うものは JSON 編集のまま。
            if (QuestComponentsEnabled && field == "area" && QuestStagePanel.CanShow(val))
            { AddQuestStageRow(t, row, (JsonObject)val); return; }
            // steps（free 施設プログラムの命令列）は行番号付き一覧＋並べ替えのパネルで編集する。
            // prices / payouts（キー→{unit, mult}）は行編集パネル。いずれも有効時のみ・Apply() の対象外。
            if (FreeProgramEnabled && field == "steps" && val is JsonArray fpSteps)
            { AddFreeProgramStepsRow(t, row, fpSteps); return; }
            if (FreeProgramEnabled && (field == "prices" || field == "payouts") && val is JsonObject fpRates)
            { AddFreeProgramRateRow(t, row, field, fpRates); return; }
            // image_src（画像の相対パス）は、画像一覧から選べるプレビュー付き欄で表示する（有効時のみ）。
            if (field == "image_src" && ImageSrcPickerEnabled && val is JsonValue)
            { AddImageSrcRow(t, row, field, val.ToString()); return; }
            // ComboBox ファクトリが登録されていれば優先して使う（文字列値のみ対象）。
            // 値が JSON null のフィールドもプルダウンで編集できるようにする（未設定の owner/tier/
            // current_area などが JSON 編集ボタンに落ちると、実データの大半で選択 UI が使えなくなる）。
            if (_comboFactories.TryGetValue(field, out var combo) && (val is JsonValue || val is null))
            {
                var cb = combo.factory(val?.ToString() ?? "");
                cb.Dock = DockStyle.Fill;
                t.Controls.Add(cb, 1, row);
                _fields.Add(new FieldRef
                {
                    Name = field, Kind = "combo", Combo = cb,
                    IdCombo = combo.idPrefixed, NullWhenEmpty = combo.nullWhenEmpty,
                });
                return;
            }
            if (val is JsonValue jv)
            {
                if (jv.TryGetValue<bool>(out bool b))
                {
                    var c = new CheckBox { Checked = b, AutoSize = true };
                    string fld = field;
                    c.CheckedChanged += (_, _) => { if (_obj != null) _obj[fld] = c.Checked; };
                    t.Controls.Add(c, 1, row); _fields.Add(new FieldRef { Name = field, Kind = "bool", Chk = c });
                }
                else if (jv.GetValueKind() == JsonValueKind.Number)
                {
                    // メモリ生成値（C# の int リテラル由来。BuildNpc など）は long/double バッキングでは
                    // ないため TryGetValue<long>/<double> がいずれも false になる。ここで文字列欄に落とすと
                    // Apply() が数値を文字列として書き戻し（例: age "22"）、ゲームの読込で弾かれて登場しない。
                    // GetValueKind で数値と判定し、整数として取れれば整数欄・無理なら小数欄にする。
                    // 小数を取りうる項目（FractionalFields）は、今の値が整数でも小数欄にする。
                    if (!FractionalFields.Contains(field) && TryGetInteger(jv, out long lv))
                    {
                        var tb = new TextBox { Text = lv.ToString(), Width = 160 };
                        var fr = new FieldRef { Name = field, Kind = "int", Tb = tb };
                        tb.Leave += (_, _) => CommitField(fr);
                        t.Controls.Add(tb, 1, row); _fields.Add(fr);
                    }
                    else
                    {
                        // 整数の値は整数のまま見せる（double を経ると大きな整数が指数表記になる）。
                        string shown = TryGetInteger(jv, out long whole) ? whole.ToString(CultureInfo.InvariantCulture)
                                                                        : GetNumber(jv).ToString(CultureInfo.InvariantCulture);
                        var tb = new TextBox { Text = shown, Width = 160 };
                        var fr = new FieldRef { Name = field, Kind = "dbl", Tb = tb };
                        tb.Leave += (_, _) => CommitField(fr);
                        t.Controls.Add(tb, 1, row); _fields.Add(fr);
                    }
                }
                else
                {
                    string s = jv.ToString();
                    bool multi = LongText.Contains(field) || s.Length > 60;
                    if (multi)
                    {
                        var rtb = new ResizableTextBox(520, 96) { Dock = DockStyle.Top, Margin = new Padding(3, 3, 3, 8) };
                        rtb.Value = s;   // LF 単独の改行を CRLF に直して表示する
                        var fr = new FieldRef { Name = field, Kind = "text", Tb = rtb.Box };
                        rtb.Box.Leave += (_, _) => CommitField(fr);
                        t.Controls.Add(WithQuestTemplate(field, rtb, v => { rtb.Value = v; CommitField(fr); }), 1, row); _fields.Add(fr);
                    }
                    else
                    {
                        var tb = new TextBox { Text = s, Dock = DockStyle.Fill };
                        var fr = new FieldRef { Name = field, Kind = "text", Tb = tb };
                        tb.Leave += (_, _) => CommitField(fr);
                        t.Controls.Add(WithQuestTemplate(field, tb, v => { tb.Text = v; CommitField(fr); }), 1, row); _fields.Add(fr);
                    }
                }
            }
            else if (val is JsonObject mo && mo.Count > 0 && mo.Count <= 12 && AllStrings(mo))
                AddStringMapRow(t, row, field, mo);
            else { AddJsonRow(t, row, field, val); }
        }

        // image_src を画像一覧ダイアログから選べる行（プレビュー＋パス欄＋参照ボタン）。
        // パス欄は通常の text フィールドとして登録し、Apply() でモデルへ書き戻す。
        // 参照ボタンは ImagePickerDialog を開き、選択結果（アセット先からの相対パス）を欄へ反映する。
        private void AddImageSrcRow(TableLayoutPanel t, int row, string field, string src)
        {
            var inner = new TableLayoutPanel { ColumnCount = 3, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top };
            inner.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 56));
            inner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            inner.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 96));

            var pic = new PictureBox { Width = 48, Height = 48, SizeMode = PictureBoxSizeMode.Zoom, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(2) };
            // PictureBox.Dispose() は Image を破棄しない。レコードを選び直すたびに
            // プレビュー画像の GDI ハンドルが残るため、破棄時に明示的に片付ける。
            pic.Disposed += (_, _) => { pic.Image?.Dispose(); pic.Image = null; };
            var tb = new TextBox { Text = src, Dock = DockStyle.Fill };
            var fr = new FieldRef { Name = field, Kind = "text", Tb = tb };
            var btn = new Button { Text = I18n.T("btn.browse"), Width = 88, Margin = new Padding(2) };

            void RefreshPreview()
            {
                var old = pic.Image;
                pic.Image = LoadAssetImage(tb.Text);
                old?.Dispose();
            }
            tb.Leave += (_, _) => { CommitField(fr); RefreshPreview(); };
            btn.Click += (_, _) =>
            {
                // 画像の探し先（ゲーム導入先と ModLoader の絵の置き場）が1つも無いときだけ止める。
                // ModLoader だけを設定していても、MOD の絵は選べる。
                if (ModLoaderLink.AssetRoots().Count == 0)
                { MessageBox.Show(I18n.T("imgpick.noAssetRoots"), I18n.T("imgpick.title"), MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
                using var dlg = new ImagePickerDialog(Settings.Current?.GameAssetRoot ?? "", tb.Text);
                if (dlg.ShowDialog(FindForm()) == DialogResult.OK && !string.IsNullOrEmpty(dlg.ResultPath))
                { tb.Text = dlg.ResultPath; CommitField(fr); RefreshPreview(); }
            };

            inner.Controls.Add(pic, 0, 0);
            inner.Controls.Add(tb, 1, 0);
            inner.Controls.Add(btn, 2, 0);
            t.Controls.Add(inner, 1, row);
            _fields.Add(fr);
            _imageSrcField = fr; _imageSrcRefresh = RefreshPreview;   // item_detail 連動で書き換える対象
            RefreshPreview();
        }

        // item_detail に対応する既定画像を image_src 欄・モデル・プレビューへ反映する（フック設定時のみ）。
        private void ApplyDefaultImageForDetail(string detail)
        {
            if (DefaultImageForDetail == null || _imageSrcField == null || _obj == null) return;
            string img = DefaultImageForDetail(detail) ?? "";
            // ゲームの場所が未設定だと画像を探せない。今のパスを空で潰さずに残す。
            if (img.Length == 0 && string.IsNullOrEmpty(Settings.Current?.GameAssetRoot)) return;
            _imageSrcField.Tb.Text = img;
            _obj["image_src"] = img;
            _imageSrcField.Shown = img;   // モデルと一致した。手で元の値に戻したら書き戻されるように
            _imageSrcRefresh?.Invoke();
        }

        // アセット先からの相対パスで画像を読み込む（プレビュー用）。解決不能・未設定・例外時は null。
        // 元PNGをロックしないよう ReadAllBytes→MemoryStream 経由で複製を返す。
        // image_src をゲーム導入先（と ModLoader の絵の置き場）から解決して読む（ModLoaderLink.ShownAsset。描き直しが入ならその絵）。
        // ゲーム導入先が空でも、ModLoader の絵の置き場で見つかれば読む（GameAssetRoot を直接は見ない）。
        private static Image LoadAssetImage(string rel)
        {
            if (string.IsNullOrEmpty(rel)) return null;
            try
            {
                string full = ModLoaderLink.ShownAsset(rel);
                if (full == null) return null;
                byte[] bytes = File.ReadAllBytes(full);
                using var ms = new MemoryStream(bytes);
                using var tmp = Image.FromStream(ms);
                return new Bitmap(tmp);
            }
            catch { return null; }
        }

        // 辞書の値がすべて文字列か（= キーごとのテキスト枠で表示できるか）。
        private static bool AllStrings(JsonObject o)
        {
            foreach (var kv in o)
                if (kv.Value is not JsonValue v || !v.TryGetValue<string>(out _)) return false;
            return true;
        }

        // 文字列だけの辞書(例: area の descriptions)を、キーごとのリサイズ枠で表示する。
        private void AddStringMapRow(TableLayoutPanel t, int row, string field, JsonObject map)
        {
            var inner = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top };
            inner.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 140));
            inner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            int r = 0;
            foreach (var kv in map)
            {
                inner.Controls.Add(new Label { Text = LabelOf(kv.Key), AutoSize = true, Padding = new Padding(2, 6, 4, 0) }, 0, r);
                var rtb = new ResizableTextBox(480, 72) { Dock = DockStyle.Top, Margin = new Padding(3, 3, 3, 8) };
                rtb.Value = J.Str(map, kv.Key);
                string k = kv.Key;
                Track(rtb.Box, () => { map[k] = rtb.Value; return true; });
                inner.Controls.Add(rtb, 1, r);
                r++;
            }
            t.Controls.Add(inner, 1, row);
        }

        // スカラ値（文字列/数値/真偽）だけの小さな辞書か（= 項目ごとの欄に展開できるか）。
        private static bool IsScalarMap(JsonNode val)
        {
            if (val is not JsonObject o || o.Count == 0 || o.Count > 12) return false;
            foreach (var kv in o) if (kv.Value is not JsonValue) return false;
            return true;
        }

        // config（スカラ設定の辞書）を、キーごとに型に応じた欄(チェック/数値/プルダウン/テキスト)で展開する。
        // 値は各ウィジェットの確定時に config オブジェクトへ直接書き戻すため Apply() の対象外。
        private void AddConfigRow(TableLayoutPanel t, int row, JsonObject cfg)
        {
            var inner = MakeScalarMapTable();
            int r = 0;
            foreach (var kv in cfg)
            {
                string k = kv.Key;
                inner.Controls.Add(new Label { Text = LabelOf(k), AutoSize = true, Padding = new Padding(2, 6, 4, 0) }, 0, r);
                AddScalarValueCell(inner, r, cfg, k, v => MakeConfigStringBox(cfg, k, v));
                r++;
            }
            t.Controls.Add(inner, 1, row);
        }

        // attributes（item_detail＋数値ステータス等のスカラ辞書）を項目ごとの欄に展開する。
        // item_type 連動の作り替えに対応するため、外側テーブル・行・対象を控えて BuildAttributesInner で構築する。
        private void AddAttributesRow(TableLayoutPanel t, int row, JsonObject attrs)
        {
            _attrsOuter = t; _attrsRow = row; _attrsObj = attrs; _attrsInner = null;
            BuildAttributesInner();
        }

        // attributes 展開の内側テーブルを（再）構築する。既存があれば破棄して差し替える。
        // item_detail は item_type 連動のプルダウン（AttributeDetailOptions 設定時。空の attributes でも先頭に出す）、
        // 数値ステータス等は config と同じ型別の欄。値は各ウィジェットの確定時に attributes へ直接書き戻す。
        private void BuildAttributesInner()
        {
            if (_attrsOuter == null || _attrsObj == null) return;
            if (_attrsInner != null) { _attrsOuter.Controls.Remove(_attrsInner); _attrsInner.Dispose(); }
            _itemDetailCombo = null;
            var inner = MakeScalarMapTable();
            int r = 0;
            bool detailDropdown = AttributeDetailOptions != null;
            if (detailDropdown)
            {
                inner.Controls.Add(new Label { Text = LabelOf("item_detail"), AutoSize = true, Padding = new Padding(2, 6, 4, 0) }, 0, r);
                var cb = new ComboBox
                { DropDownStyle = ComboBoxStyle.DropDown, Width = 220, AutoCompleteMode = AutoCompleteMode.SuggestAppend, AutoCompleteSource = AutoCompleteSource.ListItems };
                cb.Text = J.Str(_attrsObj, "item_detail");
                // _attrsObj は ApplyAttributeSchema で差し替わるため、フィールドを都度読む。
                _itemDetailSynced = Track(cb, () => { if (_attrsObj != null) _attrsObj["item_detail"] = cb.Text.Trim(); return true; });
                _itemDetailCombo = cb;
                inner.Controls.Add(cb, 1, r);
                PopulateItemDetail();   // 初期候補を現在の item_type から流し込む
                // item_detail をユーザーが選び直したら image_src を該当画像へ更新する。
                // 構築・候補再構築中の自動発火は _suppressDetailEvents で抑止する（配線は PopulateItemDetail の後）。
                cb.SelectedIndexChanged += (_, _) =>
                {
                    if (_obj == null || _suppressDetailEvents) return;
                    string d = cb.Text.Trim();
                    _attrsObj["item_detail"] = d;
                    _itemDetailSynced?.Invoke();
                    ApplyDefaultImageForDetail(d);
                };
                r++;
            }
            foreach (var kv in _attrsObj)
            {
                if (kv.Key == "item_detail" && detailDropdown) continue;   // 上で専用欄として出した
                inner.Controls.Add(new Label { Text = LabelOf(kv.Key), AutoSize = true, Padding = new Padding(2, 6, 4, 0) }, 0, r);
                AddScalarValueCell(inner, r, _attrsObj, kv.Key, v => MakePlainStringBox(_attrsObj, kv.Key, v));
                r++;
            }
            _attrsInner = inner;
            _attrsOuter.Controls.Add(inner, 1, _attrsRow);
        }

        // item_type 変更時に attributes をスキーマ（AttributeStatKeys）へ合わせて作り替え、表示を更新する。
        // 既存値は保持、スキーマに無いキー（item_detail を除く）は削除、不足キーは 0 で追加する。
        // 表示順は [item_detail, スキーマのキー…]。item_detail が新 type の候補外ならクリアする。
        // スキーマ不明（候補が空＝未知の item_type）の場合は作り替えず、item_detail 候補のみ更新する。
        public void ApplyAttributeSchema()
        {
            if (_attrsObj == null || _obj == null) return;
            string type = J.Str(_obj, "item_type");
            var statKeys = AttributeStatKeys?.Invoke(type) ?? Array.Empty<string>();
            if (statKeys.Count == 0) { PopulateItemDetail(); return; }   // 未知の type は壊さない

            bool detailDropdown = AttributeDetailOptions != null;
            // item_type 変更時は item_detail を新 type の候補の先頭（プルダウン一番上）へ初期化する。
            // 旧 type 由来の item_detail は別カテゴリのため引き継がない。
            string detail = J.Str(_attrsObj, "item_detail");
            if (detailDropdown)
            {
                var opts = AttributeDetailOptions(type);
                detail = opts != null && opts.Count > 0 ? opts[0] : "";
            }

            // 新しい attributes を [item_detail, スキーマのキー…] の順で組み直す（既存値は複製で保持）。
            // スキーマの鍵は日本語の原文。ゲームは品の能力値の鍵をワールドの言語で書くため、GameLanguage の綴りで書く。
            // 値は同じ意味の鍵を綴り（言語）を問わず探して引き継ぐ（英語の品の Sell Price を 売価 の値として残す）。
            var rebuilt = new JsonObject();
            if (detailDropdown || _attrsObj.ContainsKey("item_detail"))
                rebuilt["item_detail"] = detail;
            foreach (var key in statKeys)
            {
                string src = GameText.AttrSource(key) ?? key;
                string spelled = GameText.Tr(src, GameLanguage);
                if (rebuilt.ContainsKey(spelled)) continue;
                string have = _attrsObj.ContainsKey(spelled) ? spelled : GameText.AttrKey(_attrsObj, src);
                rebuilt[spelled] = have != null && _attrsObj[have] is JsonValue v ? v.DeepClone() : JsonValue.Create(0L);
            }

            _obj["attributes"] = rebuilt;
            _attrsObj = rebuilt;
            BuildAttributesInner();

            // item_detail の初期値に対応する画像を image_src へ反映する。
            ApplyDefaultImageForDetail(detail);
        }

        // inventory（アイテム辞書）を InventoryPanel（グリッド＋追加/編集/削除）で表示・編集する。
        // 追加/削除/編集は inv へ即時反映されるため FieldRef は登録しない（Apply() の対象外）。
        private void AddInventoryRow(TableLayoutPanel t, int row, JsonObject inv)
        {
            // 装備欄 MOD の控えでの持ち主。NPC（id を持つキャラ）は "npc:<id>"。
            string ownerId = _obj != null && _obj.ContainsKey("category") ? J.Str(_obj, "id") : null;
            // パーティにいる仲間は、装備が無くても装備欄を出す（402_ の受け渡しの窓で装備欄が付くのは同行中の仲間）。
            bool inParty = ownerId != null && J.Arr(J.Obj(SaveRootProvider?.Invoke(), "game_variables"), "party") is JsonArray party
                && party.Any(n => (n?.ToString() ?? "") == ownerId);
            var panel = new InventoryPanel { Dock = DockStyle.Top, SaveRootProvider = SaveRootProvider, EquipOwner = ModLoaderLink.NpcOwner(ownerId), EquipAlways = inParty };
            panel.Bind(inv);
            t.Controls.Add(panel, 1, row);
        }

        // skills（スキル辞書）を SkillListPanel（一覧＋追加/編集/削除。プレイヤーと共通）で表示・編集する。
        // 追加/削除/編集は辞書へ即時反映されるため FieldRef は登録しない（Apply() の対象外）。
        private void AddSkillsRow(TableLayoutPanel t, int row, JsonObject skills)
        {
            var panel = new SkillListPanel { Dock = DockStyle.Top };
            panel.Bind(skills);
            t.Controls.Add(panel, 1, row);
        }

        // enemies / events（クエスト部品の配列）を QuestComponentListPanel で表示・編集する。
        // 追加/削除/編集は配列へ即時反映されるため FieldRef は登録しない（Apply() の対象外）。
        private void AddQuestComponentRow(TableLayoutPanel t, int row, bool isEvent, JsonArray arr)
        {
            var panel = new QuestComponentListPanel(isEvent);
            panel.Bind(arr);
            t.Controls.Add(panel, 1, row);
        }

        // steps を FreeProgramStepsPanel で表示・編集する。編集は配列へ即時反映（Apply() の対象外）。
        private void AddFreeProgramStepsRow(TableLayoutPanel t, int row, JsonArray steps)
        {
            var panel = new FreeProgramStepsPanel();
            panel.Bind(steps);
            t.Controls.Add(panel, 1, row);
        }

        // prices / payouts を FreeProgramRatePanel で表示・編集する（辞書へ即時反映）。
        private void AddFreeProgramRateRow(TableLayoutPanel t, int row, string field, JsonObject rates)
        {
            var panel = new FreeProgramRatePanel();
            panel.Bind(rates);
            _commits.Add(() => panel.Commit() ? null : (field, I18n.T("type.number")));   // 欄を離れる前の Ctrl+S 用
            t.Controls.Add(panel, 1, row);
        }

        // boss を QuestBossPanel で表示・編集する。差し替えは _obj["boss"] へ即時反映（Apply() の対象外）。
        private void AddQuestBossRow(TableLayoutPanel t, int row)
        {
            var panel = new QuestBossPanel();
            panel.Bind(_obj);
            t.Controls.Add(panel, 1, row);
        }

        // area（舞台）を QuestStagePanel の4つの欄で表示する。各欄は Track で登録し、変えた欄だけを area へ書く
        //（Leave と Apply の両方で確定。触っていない欄は書かないので、ほかで変わった値を巻き戻さない）。
        // area は差し替えず中身だけを書くため、4項目以外のキーがあっても残る。
        private void AddQuestStageRow(TableLayoutPanel t, int row, JsonObject area)
        {
            var p = new QuestStagePanel(area);
            var commits = new Dictionary<Control, Func<bool>>();
            Track(p.NameBox, () => { area["name"] = p.NameBox.Text.Trim(); return true; }, out var c1);
            commits[p.NameBox] = c1;
            Track(p.LayoutBox.Box, () => { area["layout_description"] = p.LayoutBox.Value; return true; }, out var c2);
            commits[p.LayoutBox.Box] = c2;
            Track(p.LocationsBox, () =>
            {
                var arr = new JsonArray();
                foreach (var loc in QuestCreator.SplitLocations(p.LocationsBox.Text)) arr.Add(loc);
                area["locations"] = arr;
                return true;
            }, out var c3);
            commits[p.LocationsBox] = c3;
            Track(p.AtmosphereBox, () => { area["atomosphere"] = p.AtmosphereBox.Text.Trim(); return true; });
            p.TemplateApplied = c => { if (commits.TryGetValue(c, out var commit)) commit(); };
            t.Controls.Add(p, 1, row);
        }

        // quest の文章欄（QuestTemplateUi.TextFields）なら、欄の右に「テンプレ」ボタンを付けた枠を返す（有効時のみ）。
        // setter は流し込んだ値を欄へ入れてモデルへ確定する。対象外の欄は input をそのまま返す。
        private Control WithQuestTemplate(string field, Control input, Action<string> setter)
        {
            if (!QuestComponentsEnabled || !QuestTemplateUi.TextFields.TryGetValue(field, out var tf)) return input;
            return QuestTemplateUi.WithButton(input, I18n.T(tf.labelKey), tf.getter, setter);
        }

        // ラベル列固定・値列可変の2列テーブル（config / attributes の展開で共用）。
        private static TableLayoutPanel MakeScalarMapTable()
        {
            var inner = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top };
            inner.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 200));
            inner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            return inner;
        }

        // スカラ値1件分の編集ウィジェットを inner の値列(r行)に追加する。
        // bool→チェック / 整数・小数→数値欄（確定時に map へ直接反映） / それ以外→stringWidget(現在値)。
        // 数値の JsonValue を long として取り出す。メモリ生成値（int リテラル由来）は int バッキングで
        // TryGetValue<long> が false を返すため int も試す。小数（非整数）は false。
        private static bool TryGetInteger(JsonValue jv, out long value)
        {
            if (jv.TryGetValue<long>(out value)) return true;
            if (jv.TryGetValue<int>(out int i)) { value = i; return true; }
            value = 0; return false;
        }

        // 小数欄の入力を数値ノードにする（表示と同じ InvariantCulture）。整数で書ける値は整数（long）で書く
        //（小数を取りうる項目でも、整数の値はゲームも整数で持つ。long を先に試すので大きな整数も桁を落とさない）。読めなければ null。
        private static JsonNode ParseNumber(string text)
        {
            if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l)) return l;
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) || double.IsNaN(d) || double.IsInfinity(d)) return null;
            if (d == Math.Floor(d) && Math.Abs(d) < 9e15) return (long)d;
            return d;
        }

        // 数値の JsonValue を double として取り出す（バッキング型に依らず数値を得る）。
        private static double GetNumber(JsonValue jv)
        {
            if (jv.TryGetValue<double>(out double d)) return d;
            if (jv.TryGetValue<long>(out long l)) return l;
            if (jv.TryGetValue<int>(out int i)) return i;
            if (jv.TryGetValue<decimal>(out decimal m)) return (double)m;
            return 0;
        }

        private void AddScalarValueCell(TableLayoutPanel inner, int r, JsonObject map, string key, Func<string, Control> stringWidget)
        {
            var jv = map[key] as JsonValue;
            if (jv != null && jv.TryGetValue<bool>(out bool b))
            {
                var c = new CheckBox { Checked = b, AutoSize = true };
                c.CheckedChanged += (_, _) => { if (_obj != null) map[key] = c.Checked; };
                inner.Controls.Add(c, 1, r);
            }
            else if (jv != null && jv.GetValueKind() == JsonValueKind.Number && TryGetInteger(jv, out long lv))
            {
                var tb = new TextBox { Text = lv.ToString(), Width = 160 };
                // 不正値は赤くするだけで書き込まない。Apply（保存直前）では型エラーとして中断させる。
                Track(tb, () =>
                {
                    if (!long.TryParse(tb.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n)) return false;
                    map[key] = n; return true;
                }, key, I18n.T("type.integer"));
                inner.Controls.Add(tb, 1, r);
            }
            else if (jv != null && jv.GetValueKind() == JsonValueKind.Number)
            {
                var tb = new TextBox { Text = GetNumber(jv).ToString(CultureInfo.InvariantCulture), Width = 160 };
                Track(tb, () =>
                {
                    if (!double.TryParse(tb.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double n)) return false;
                    map[key] = n; return true;
                }, key, I18n.T("type.number"));
                inner.Controls.Add(tb, 1, r);
            }
            else if (map[key] is not JsonValue)
            {
                // 入れ子（free 施設の config.free_flags 等）や null は、文字列欄に落とすと中身を潰す/
                // null を "" に変えてしまうため JSON 編集にする。
                inner.Controls.Add(MakeNestedJsonBtn(map, key), 1, r);
            }
            else
            {
                inner.Controls.Add(stringWidget(jv?.ToString() ?? ""), 1, r);
            }
        }

        // スカラ辞書の中の入れ子の値を JSON で編集するボタン（プレビュー付き）。結果は map[key] へ即時反映。
        private Control MakeNestedJsonBtn(JsonObject map, string key)
        {
            var panel = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
            var lbl = new Label { Text = J.Preview(map[key]), AutoSize = true, ForeColor = Color.DimGray, Padding = new Padding(0, 6, 8, 0) };
            var btn = new Button { Text = I18n.T("btn.jsonEdit"), Width = 100 };
            btn.Click += (_, _) =>
            {
                using var d = new JsonEditDialog(I18n.T("title.editField", LabelOf(key)), map[key]);
                if (d.ShowDialog(this) != DialogResult.OK) return;
                map[key] = d.ResultNode;
                lbl.Text = J.Preview(map[key]);
            };
            panel.Controls.Add(lbl); panel.Controls.Add(btn);
            return panel;
        }

        // スカラ辞書の文字列値を編集する素のテキスト欄（フォーカスアウトで map へ反映）。
        private Control MakePlainStringBox(JsonObject map, string key, string val)
        {
            var tb = new TextBox { Text = val, Dock = DockStyle.Fill };
            Track(tb, () => { map[key] = tb.Text; return true; });
            return tb;
        }

        // item_detail プルダウンの候補を、現在の item_type に応じて入れ替える。現在値は候補外でも保持する。
        // item_type 変更時に ItemEditDialog から RefreshAttributeDetailOptions 経由で呼ぶ。
        public void RefreshAttributeDetailOptions() => PopulateItemDetail();

        private void PopulateItemDetail()
        {
            if (_itemDetailCombo == null || AttributeDetailOptions == null || _obj == null) return;
            var opts = AttributeDetailOptions(J.Str(_obj, "item_type")) ?? Array.Empty<string>();
            string cur = _itemDetailCombo.Text;
            // 候補の入れ替え・Text 再設定が SelectedIndexChanged を誘発し image_src を巻き込むのを抑止する。
            _suppressDetailEvents = true;
            try
            {
                _itemDetailCombo.BeginUpdate();
                _itemDetailCombo.Items.Clear();
                foreach (var o in opts) _itemDetailCombo.Items.Add(o);
                _itemDetailCombo.EndUpdate();
                _itemDetailCombo.Text = cur;   // 既存値は保持（候補外でも消さない）
            }
            finally { _suppressDetailEvents = false; }
        }

        // config の文字列値の欄。status は incomplete/completed の編集可プルダウン、その他はテキスト枠。
        private Control MakeConfigStringBox(JsonObject cfg, string key, string val)
        {
            if (key == "status")
            {
                var cb = new ComboBox { DropDownStyle = ComboBoxStyle.DropDown, Width = 200 };
                cb.Items.AddRange(new object[] { "incomplete", "completed" });
                cb.Text = val;
                Track(cb, () => { cfg[key] = cb.Text.Trim(); return true; });
                return cb;
            }
            var tb = new TextBox { Text = val, Dock = DockStyle.Fill };
            Track(tb, () => { cfg[key] = tb.Text; return true; });
            return tb;
        }

        // 値がすべて文字列の配列か（= 1行1タグの複数行欄で表示できるか）。空配列も対象とする。
        private static bool IsStringArray(JsonNode val)
        {
            if (val is not JsonArray a) return false;
            foreach (var n in a)
                if (n is not JsonValue v || !v.TryGetValue<string>(out _)) return false;
            return true;
        }

        // 文字列配列(look)を「1行1タグ」のリサイズ枠で表示する。保存は ToStringArray で配列へ戻す。
        private void AddStringListRow(TableLayoutPanel t, int row, string field, JsonArray arr)
        {
            var rtb = new ResizableTextBox(520, 110) { Dock = DockStyle.Top, Margin = new Padding(3, 3, 3, 8) };
            rtb.Box.Text = string.Join(Environment.NewLine, arr.Select(n => n?.ToString() ?? ""));
            var fr = new FieldRef { Name = field, Kind = "strlist", Tb = rtb.Box };
            rtb.Box.Leave += (_, _) => CommitField(fr);
            t.Controls.Add(rtb, 1, row);
            _fields.Add(fr);
        }

        // 複数行テキストを「1行1要素・前後空白除去・空行除外」で文字列配列へ変換する。
        private static JsonArray ToStringArray(string text)
        {
            var a = new JsonArray();
            foreach (var line in text.Split('\n'))
            {
                string s = line.Trim();
                if (s.Length > 0) a.Add(s);
            }
            return a;
        }

        // relationship の各対象が持つ既知のキー。これ以外を含む場合は専用表示せず JSON 編集に回す。
        private static readonly HashSet<string> RelInnerKeys = new()
        { "affinity", "affinity_text", "relationship", "conversation_count" };

        // relationship が「対象→既知キーだけの辞書」の形か判定する。未知の形は false（JSON編集にフォールバック）。
        private static bool IsRelationshipObject(JsonNode val)
        {
            if (val is not JsonObject o || o.Count == 0) return false;
            foreach (var kv in o)
            {
                if (kv.Value is not JsonObject inner) return false;
                foreach (var ik in inner)
                    if (!RelInnerKeys.Contains(ik.Key)) return false;
            }
            return true;
        }

        // relationship を対象1行ずつのグリッドで表示する。player を先頭固定、対象が増えても自動で増える。
        // life_log と同様に編集はグリッド内に保持し、保存直前の Apply() で辞書へ書き戻す。
        private void AddRelationshipRow(TableLayoutPanel t, int row, JsonObject rel)
        {
            var grid = new RelationshipGrid { Dock = DockStyle.Top, TargetNamer = RelationshipTargetNamer };
            grid.Bind(rel);
            t.Controls.Add(grid, 1, row);
            _fields.Add(new FieldRef { Name = "relationship", Kind = "relationship", Rel = grid });
        }

        // フォーカスが外れた時点で 1 項目だけ検証して即反映する。
        // 不正値は赤くして書き込まない（保存時の Apply で最終的に弾く）。
        private void CommitField(FieldRef f)
        {
            if (_obj == null) return;
            if (f.Tb.Text == f.Shown) { Ok(f.Tb); return; }   // 触っていない欄は書き戻さない
            switch (f.Kind)
            {
                // 数値は表示（InvariantCulture）と同じ表記で解釈する。OS のロケールに依存させない。
                case "int":
                    if (long.TryParse(f.Tb.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long lv)) { _obj[f.Name] = lv; Ok(f.Tb); } else { Bad(f.Tb); return; }
                    break;
                case "dbl":
                    if (ParseNumber(f.Tb.Text) is JsonNode dn) { _obj[f.Name] = dn; Ok(f.Tb); } else { Bad(f.Tb); return; }
                    break;
                case "text":
                    _obj[f.Name] = LineEnds.FromBox(f.Tb.Text); Ok(f.Tb);
                    break;
                case "strlist":
                    _obj[f.Name] = ToStringArray(f.Tb.Text); Ok(f.Tb);
                    break;
            }
            f.Shown = f.Tb.Text;
        }

        // 検証結果の背景色（Ok=通常色 / Bad=不正値を赤系で示す）。
        private static void Ok(TextBox tb) => tb.BackColor = System.Drawing.SystemColors.Window;
        private static void Bad(TextBox tb) => tb.BackColor = Color.MistyRose;

        // 能力値6項目を 2列×3行の数値欄として表示する。各欄はフォーカスアウトで一括確定。
        private void AddAbilityRow(TableLayoutPanel t, int row, string field, JsonObject abil)
        {
            var inner = new TableLayoutPanel { AutoSize = true, ColumnCount = 4, Dock = DockStyle.Fill }; // ラベル,欄,ラベル,欄
            var boxes = new Dictionary<string, TextBox>();
            int c = 0, r = 0;
            foreach (var (key, _) in AbilityKeys)
            {
                inner.Controls.Add(new Label { Text = $"{I18n.T("ability." + key)} ({key})", AutoSize = true, Padding = new Padding(2, 6, 4, 0) }, c, r);
                // 数値が入っていれば表示、未設定(null 等)は空欄にする。
                // 未生成NPCの雛形は各能力値が null のため、これを "0" と表示して 0 と誤確定させない。
                string disp = "";
                if (abil[key] is JsonValue v)
                {
                    if (v.TryGetValue<long>(out long lvv)) disp = lvv.ToString();
                    else if (v.TryGetValue<double>(out double dvv)) disp = dvv.ToString(CultureInfo.InvariantCulture);
                }
                var tb = new TextBox { Width = 64, Text = disp };
                tb.Leave += (_, _) => CommitAbilities(field, boxes);   // どれか1つ離れたら6項目まとめて確定
                inner.Controls.Add(tb, c + 1, r);
                boxes[key] = tb;
                c += 2; if (c >= 4) { c = 0; r++; }   // 2項目で次の行へ
            }
            t.Controls.Add(inner, 1, row);
            _fields.Add(new FieldRef { Name = field, Kind = "abilities", Sub = boxes });
        }

        // 能力値6項目を一括で確定する。各欄の入力をそのまま反映する（0 や負値も有効な能力値として保持する）。
        // 空欄は JSON null（未設定）として書き戻し、ability_scores オブジェクトの構造（6キー）は常に維持する。
        //
        // 旧実装は「1つでも 0/空/不正なら ability_scores オブジェクト全体を null（未生成扱い）」にしていた。
        // 未生成NPCの雛形は ability_scores = {strength:null, ...}（各値 null の6キーオブジェクト）であり、
        // 旧実装ではツリー切替時の Apply() でこのオブジェクトごと null へ化け、ゲームの生成処理が
        // dict 参照（ability_scores[...] / .items()）で落ちていた。閲覧して切り替えるだけでも壊れる。
        // ここではオブジェクトを壊さず、各値を入力のまま（未入力は null）で書き戻すことで雛形を完全保持する。
        private void CommitAbilities(string field, Dictionary<string, TextBox> boxes)
        {
            if (_obj == null) return;
            // 既存の ability_scores オブジェクトを基に書き戻す（無ければ新規オブジェクト）。オブジェクトの null 化はしない。
            var result = _obj[field] is JsonObject cur ? (JsonObject)cur.DeepClone() : new JsonObject();
            foreach (var kv in boxes)
            {
                string txt = kv.Value.Text.Trim();
                if (txt.Length == 0) { result[kv.Key] = null; Ok(kv.Value); }      // 空欄は未設定(null)として保持
                else if (long.TryParse(txt, NumberStyles.Integer, CultureInfo.InvariantCulture, out long lv)) { result[kv.Key] = lv; Ok(kv.Value); }
                else if (double.TryParse(txt, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv)) { result[kv.Key] = dv; Ok(kv.Value); }
                else Bad(kv.Value);                                                // 数値でない入力は反映しない（既存値を維持）
            }
            _obj[field] = result;
        }

        // party（["player", NPC ID...]）のメンバーを GUI で追加/削除する。
        // 各メンバーは1行で "ID: 名前" と「削除」ボタン（player は固定で削除不可）。
        // 末尾に未参加 NPC のプルダウン＋「追加」ボタンを置く。編集は即 _obj["party"] へ反映し一覧を作り直す。
        // 値は即反映のため FieldRef は登録せず、Apply() の対象にしない。
        private void AddPartyRow(TableLayoutPanel t, int row, JsonArray arr)
        {
            var outer = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, Dock = DockStyle.Fill, WrapContents = false };

            // 現在の party 配列（無ければ作って _obj に差し込む）。
            JsonArray Party() => (_obj?["party"] as JsonArray) ?? (JsonArray)(_obj != null ? (_obj["party"] = new JsonArray()) : new JsonArray());

            void Fill()
            {
                // 行のハンドルが溜まらないよう破棄して作り直す。削除/追加ボタンは自分自身が
                // この中で破棄されるため、呼び出し側は Ui.Defer 経由で呼ぶこと。
                Ui.DisposeChildren(outer);
                var party = Party();
                var members = party.Select(n => n?.ToString() ?? "").ToList();

                foreach (var id in members)
                {
                    var line = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 2) };
                    if (id == "player")
                    {
                        line.Controls.Add(new Label { Text = I18n.T("party.player"), AutoSize = true, Padding = new Padding(2, 6, 8, 0) });
                    }
                    else
                    {
                        string name = PartyNpcNamer?.Invoke(id);
                        bool dead = PartyNpcIsDead?.Invoke(id) ?? false;
                        string txt = (name != null ? $"{id}: {name}" : I18n.T("party.unknownNpc", id)) + (dead ? I18n.T("suffix.dead") : "");
                        line.Controls.Add(new Label
                        { Text = txt, AutoSize = true, ForeColor = dead ? Color.Firebrick : SystemColors.ControlText, Padding = new Padding(2, 6, 8, 0) });
                        string cid = id;
                        var del = new Button { Text = I18n.T("btn.delete"), AutoSize = true };
                        del.Click += (_, _) =>
                        {
                            if (PartyChanging?.Invoke() == false) return;
                            int idx = FindIndex(Party(), cid);
                            if (idx >= 0) Party().RemoveAt(idx);
                            // ゲームの会話・移動の分岐は名簿ではなく relationship の "同行中" を見るため、一緒に外す。
                            PartyMembers.MarkLeft(PartyNpcResolver?.Invoke(cid));
                            PartyChanged?.Invoke();
                            // Fill() はこのボタン自身を破棄するため、クリック処理が終わってから作り直す。
                            Ui.Defer(outer, Fill);
                        };
                        line.Controls.Add(del);
                    }
                    outer.Controls.Add(line);
                }

                // 追加行: まだ party にいない NPC をプルダウンで選んで「追加」。死亡 NPC は「（死亡）」付き。
                var addLine = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 6, 0, 0) };
                var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 240 };
                var candidates = (PartyNpcCandidates?.Invoke() ?? Enumerable.Empty<(string, string, bool)>())
                    .Where(c => !members.Contains(c.Item1))
                    .OrderBy(c => c.Item1.Length).ThenBy(c => c.Item1)
                    .ToList();
                foreach (var (cid, cname, dead) in candidates)
                    combo.Items.Add($"{cid}: {cname}" + (dead ? I18n.T("suffix.dead") : ""));
                if (combo.Items.Count > 0) combo.SelectedIndex = 0;

                var add = new Button { Text = I18n.T("btn.add"), AutoSize = true, Enabled = combo.Items.Count > 0 };
                add.Click += (_, _) =>
                {
                    int idx = combo.SelectedIndex;
                    if (idx < 0 || idx >= candidates.Count) return;
                    var (id, cname, dead) = candidates[idx];
                    // 死亡 NPC の追加はゲームが壊れる恐れがあるため確認する。
                    if (dead && MessageBox.Show(this,
                            I18n.T("msg.addDeadConfirm", cname),
                            I18n.T("title.addDead"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                        return;
                    // 詳細未生成・立ち絵のパス切れは、会話を経ずに加えた仲間でだけ起きる不具合のため確認する。
                    var npc = PartyNpcResolver?.Invoke(id);
                    var warns = PartyMembers.JoinWarnings(npc);
                    if (warns.Count > 0 && MessageBox.Show(this,
                            I18n.T("party.warn.header", cname) + "\n\n" + string.Join("\n\n", warns.Select(k => I18n.T(k))) + "\n\n" + I18n.T("party.warn.confirm"),
                            I18n.T("title.confirm"), MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                        return;
                    if (PartyChanging?.Invoke() == false) return;
                    if (FindIndex(Party(), id) < 0) Party().Add(id);
                    PartyMembers.MarkJoined(npc, GameLanguage);
                    PartyChanged?.Invoke();
                    // 画面のパーティ欄は枠が3つしかなく、超えた分は表示されない（会話・戦闘には加わる）。
                    if (Party().Count(n => (n?.ToString() ?? "") != "player") == PartyMembers.HudSlots + 1)
                        MessageBox.Show(this, I18n.T("party.info.hudLimit"), I18n.T("title.confirm"), MessageBoxButtons.OK, MessageBoxIcon.Information);
                    // 追加ボタン・プルダウンごと作り直すため、クリック処理が終わってから行う。
                    Ui.Defer(outer, Fill);
                };
                addLine.Controls.Add(new Label { Text = I18n.T("label.addColon"), AutoSize = true, Padding = new Padding(2, 6, 4, 0) });
                addLine.Controls.Add(combo);
                addLine.Controls.Add(add);
                outer.Controls.Add(addLine);
            }

            Fill();
            t.Controls.Add(outer, 1, row);
        }

        // connections（接続先ID配列）を、スキル一覧と同じ「一覧＋ボタンバー」形式で編集する。
        // 上段に候補プルダウン＋「追加」「削除」ボタン、下段に "ID: 名前" の ListBox。
        // 追加・削除は即 _obj["connections"] へ反映し、ConnectionAdded/Removed で相手側にも通知して双方向を保つ。
        // FieldRef は登録せず Apply() の対象にしない。
        private void AddConnectionsRow(TableLayoutPanel t, int row)
        {
            var panel = new Panel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top };
            var list = new ListBox { Dock = DockStyle.Top, Height = 110 };
            var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 4, 0, 4) };
            var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 240, Margin = new Padding(2) };
            var add = new Button { Text = I18n.T("btn.add"), Width = 70, Margin = new Padding(2) };
            var del = new Button { Text = I18n.T("btn.delete"), Width = 70, Margin = new Padding(2) };

            // 現在の connections 配列（無ければ作って _obj に差し込む）。
            JsonArray Conns() => (_obj?["connections"] as JsonArray) ?? (JsonArray)(_obj != null ? (_obj["connections"] = new JsonArray()) : new JsonArray());
            var ids = new List<string>();                       // 一覧の行 → 接続先 ID
            var candidates = new List<(string id, string name)>();  // プルダウンの行 → 候補

            void Refresh()
            {
                list.Items.Clear(); ids.Clear();
                foreach (var n in Conns())
                {
                    string id = n?.ToString() ?? "";
                    ids.Add(id);
                    string name = ConnectionNamer?.Invoke(id);
                    list.Items.Add(name != null ? $"{id}: {name}" : I18n.T("conn.unknown", id));
                }
                combo.Items.Clear(); candidates.Clear();
                foreach (var c in (ConnectionCandidates?.Invoke() ?? Enumerable.Empty<(string, string)>())
                    .Where(c => !ids.Contains(c.Item1))
                    .OrderBy(c => c.Item1.Length).ThenBy(c => c.Item1))
                {
                    candidates.Add(c);
                    combo.Items.Add($"{c.Item1}: {c.Item2}");
                }
                if (combo.Items.Count > 0) combo.SelectedIndex = 0;
                add.Enabled = combo.Items.Count > 0;
            }

            add.Click += (_, _) =>
            {
                int i = combo.SelectedIndex;
                if (i < 0 || i >= candidates.Count) return;
                string id = candidates[i].id;
                if (FindIndex(Conns(), id) < 0) Conns().Add(id);
                ConnectionAdded?.Invoke(id);   // 相手側へも接続を張る（双方向化。WorldTab が実装）
                Refresh();
            };
            del.Click += (_, _) =>
            {
                int i = list.SelectedIndex;
                if (i < 0 || i >= ids.Count) return;
                string id = ids[i];
                int idx = FindIndex(Conns(), id);
                if (idx >= 0) Conns().RemoveAt(idx);
                ConnectionRemoved?.Invoke(id);   // 相手側の接続も外す（双方向化。WorldTab が実装）
                Refresh();
            };

            bar.Controls.Add(combo); bar.Controls.Add(add); bar.Controls.Add(del);
            // Dock=Top は後入れが上。下から: 一覧 → ボタン列。
            panel.Controls.Add(list);
            panel.Controls.Add(bar);
            Refresh();
            t.Controls.Add(panel, 1, row);
        }

        // JsonArray 内で文字列値が id に一致する最初の位置を返す（無ければ -1）。
        private static int FindIndex(JsonArray arr, string id)
        {
            for (int i = 0; i < arr.Count; i++)
                if ((arr[i]?.ToString() ?? "") == id) return i;
            return -1;
        }

        // 配列・複雑な辞書・null など、フォーム化しにくい値は「JSON編集...」ボタンで開く。
        // ダイアログ OK 時にその場でモデルへ反映する（保存を待たない）。
        private void AddJsonRow(TableLayoutPanel t, int row, string field, JsonNode val)
        {
            var holder = new JsonHolder { Node = val };
            var panel = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
            var lbl = new Label { Text = J.Preview(val), AutoSize = true, ForeColor = Color.DimGray, Padding = new Padding(0, 6, 8, 0) };
            holder.Preview = lbl;
            var btn = new Button { Text = I18n.T("btn.jsonEdit"), Width = 100 };
            string captured = field;
            btn.Click += (_, _) =>
            {
                using var d = new JsonEditDialog(I18n.T("title.editField", LabelOf(captured)), holder.Node);
                if (d.ShowDialog(this) == DialogResult.OK)
                {
                    holder.Node = d.ResultNode; lbl.Text = J.Preview(holder.Node);
                    if (_obj != null) _obj[captured] = d.ResultNode;
                }
            };
            panel.Controls.Add(lbl); panel.Controls.Add(btn);
            t.Controls.Add(panel, 1, row);
            _fields.Add(new FieldRef { Name = field, Kind = "json", Holder = holder });
        }
    }

    // エリア/ノード の ComboBox 生成ヘルパ。
    // 表示形式 "ID: 名前"、出力は ID 部分のみ（Apply() 側で分割）。
    // フォーカスアウト時に純粋な数値を入力した場合は自動補完する。
    internal static class AreaComboHelper
    {
        // areas 辞書からエリア一覧の ComboBox を作る。
        public static ComboBox MakeAreaCombo(JsonObject areas, string currentVal)
        {
            var cb = MakeBase();
            if (areas != null)
                foreach (var kv in areas.OrderBy(p => p.Key.Length).ThenBy(p => p.Key))
                {
                    string name = kv.Value is JsonObject o ? J.Str(o, "name", kv.Key) : kv.Key;
                    cb.Items.Add($"{kv.Key}: {name}");
                }
            AutoFill(cb, currentVal);
            TrackLeave(cb);
            return cb;
        }

        // 集落（町・村・都市。クエスト作成の発注拠点の候補と同じ）だけのエリア一覧の ComboBox を作る（quest の neighboring_settlement_id 用）。
        // 今の値のエリアは集落でなくても候補に残す（名前を出し、選び直さない限りそのままにするため）。
        public static ComboBox MakeSettlementCombo(JsonObject areas, string currentVal)
        {
            var cb = MakeBase();
            string cur = ExtractId(currentVal ?? "");
            if (areas != null)
                foreach (var kv in areas.OrderBy(p => p.Key.Length).ThenBy(p => p.Key))
                {
                    var o = kv.Value as JsonObject;
                    if (!IsSettlement(o) && kv.Key != cur) continue;
                    cb.Items.Add($"{kv.Key}: {J.Str(o, "name", kv.Key)}");
                }
            AutoFill(cb, currentVal);
            TrackLeave(cb);
            return cb;
        }
        public static bool IsSettlement(JsonObject area) => J.Str(area, "size") is "town" or "village" or "city";

        // areas 配下のノード一覧の ComboBox を作る。
        // matchArea が指定されていれば該当エリアのノードのみ、なければ全エリアのノードを列挙する。
        public static ComboBox MakeNodeCombo(JsonObject areas, string matchArea, string currentVal)
        {
            var cb = MakeBase();
            FillNodeItems(cb, areas, matchArea);
            AutoFill(cb, currentVal);
            TrackLeave(cb);
            return cb;
        }

        // 既存の ComboBox のノード一覧を作り直す（current_area 変更時の再構築に使う）。
        // matchArea が指定されていれば該当エリアのノードのみ、なければ全エリアのノードを列挙する。
        // 単一エリアに絞れた場合は "ID: 名前"、全エリア列挙時のみ末尾に [エリア名] を付ける。
        public static void FillNodeItems(ComboBox cb, JsonObject areas, string matchArea)
        {
            cb.Items.Clear();
            if (areas == null) return;
            bool single = !string.IsNullOrEmpty(matchArea) && areas[matchArea] is JsonObject;
            IEnumerable<KeyValuePair<string, JsonNode>> targets =
                single ? new[] { KeyValuePair.Create(matchArea, areas[matchArea]) } : areas;
            foreach (var akv in targets)
            {
                if (akv.Value is not JsonObject ao) continue;
                string areaName = J.Str(ao, "name", akv.Key);
                var nodes = J.Obj(ao, "nodes");
                if (nodes == null) continue;
                foreach (var nkv in nodes.OrderBy(p => p.Key.Length).ThenBy(p => p.Key))
                {
                    string nodeName = nkv.Value is JsonObject no ? J.Str(no, "name", nkv.Key) : nkv.Key;
                    cb.Items.Add(single ? $"{nkv.Key}: {nodeName}" : $"{nkv.Key}: {nodeName} [{areaName}]");
                }
            }
        }

        // current_location の候補から除外する施設種別（入口/出口/区画ハブなど移動用の構造）。
        private static readonly HashSet<string> StructuralFacilityTypes = new() { "entrance", "exit", "ward" };

        // 指定エリア配下の施設一覧の ComboBox を作る（NPC の current_location 用）。
        public static ComboBox MakeFacilityCombo(JsonObject areas, string matchArea, string currentVal)
        {
            var cb = MakeBase();
            FillFacilityItems(cb, areas, matchArea, ExtractId(currentVal));
            AutoFill(cb, currentVal);
            TrackLeave(cb);
            return cb;
        }

        // 既存の ComboBox の施設一覧を作り直す（current_area 変更時の再構築に使う）。
        // matchArea のエリア配下（全ノード）の施設を列挙し、入口/出口/区画などの構造施設は除外する。
        // ただし ensureId に一致する施設は構造施設でも残す（現在設定中の値を消さず名前を表示するため）。
        // 単一エリアに絞れた場合は "ID: 名前"、全エリア列挙時のみ末尾に [エリア名] を付ける。
        public static void FillFacilityItems(ComboBox cb, JsonObject areas, string matchArea, string ensureId = null)
        {
            cb.Items.Clear();
            if (areas == null) return;
            bool single = !string.IsNullOrEmpty(matchArea) && areas[matchArea] is JsonObject;
            IEnumerable<KeyValuePair<string, JsonNode>> targets =
                single ? new[] { KeyValuePair.Create(matchArea, areas[matchArea]) } : areas;
            foreach (var akv in targets)
            {
                if (akv.Value is not JsonObject ao) continue;
                string areaName = J.Str(ao, "name", akv.Key);
                if (J.Obj(ao, "nodes") is not JsonObject nodes) continue;
                foreach (var nkv in nodes)
                {
                    if (J.Obj(nkv.Value as JsonObject, "facilities") is not JsonObject facs) continue;
                    foreach (var fkv in facs.OrderBy(p => p.Key.Length).ThenBy(p => p.Key))
                    {
                        if (fkv.Value is not JsonObject fo) continue;
                        if (StructuralFacilityTypes.Contains(J.Str(fo, "facility_type")) && fkv.Key != ensureId) continue;
                        string fname = J.Str(fo, "name", fkv.Key);
                        cb.Items.Add(single ? $"{fkv.Key}: {fname}" : $"{fkv.Key}: {fname} [{areaName}]");
                    }
                }
            }
        }

        // "ID: 名前" 形式の項目一覧から ID が一致するインデックスを返す（無ければ -1）。
        // インポート/新規作成ダイアログの配置先プルダウンの事前選択に使う。
        public static int FindIndexById(ComboBox cb, string id)
        {
            if (string.IsNullOrEmpty(id)) return -1;
            for (int i = 0; i < cb.Items.Count; i++)
                if (cb.Items[i] is string s && ExtractId(s) == id) return i;
            return -1;
        }

        // テキストから ID 部分（":"の前）を抽出する。セパレータがなければテキスト全体を返す。
        public static string ExtractId(string text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            int col = text.IndexOf(':');
            return col > 0 ? text[..col].Trim() : text.Trim();
        }

        // エリア/施設選択コンボの共通形（自由入力可＋候補からの入力補完付き）。
        private static ComboBox MakeBase() => new()
        {
            DropDownStyle = ComboBoxStyle.DropDown,
            Dock = DockStyle.Fill,
            AutoCompleteMode = AutoCompleteMode.SuggestAppend,
            AutoCompleteSource = AutoCompleteSource.ListItems,
        };

        // テキストが純粋な ID なら対応する "ID: 名前" 形式へ補完する（初期表示用。未知の値はそのまま残す）。
        private static void AutoFill(ComboBox cb, string val)
        {
            if (string.IsNullOrEmpty(val)) { cb.Text = ""; return; }
            string id = ExtractId(val);
            foreach (string item in cb.Items)
                if (item.Split(':')[0].Trim() == id) { cb.Text = item; return; }
            cb.Text = val;
        }

        // 最後に受け入れた欄の内容（コンボごと）。確定できない入力はこれへ戻す。
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ComboBox, AcceptedText> Accepted = new();
        private sealed class AcceptedText { public string Value; }

        // 初期表示の後に呼ぶ。今の内容を受け入れ済みとし、欄を離れたら Commit で確かめる。
        private static void TrackLeave(ComboBox cb)
        {
            Accepted.AddOrUpdate(cb, new AcceptedText { Value = cb.Text });
            cb.Leave += (_, _) => Commit(cb);
        }

        // 欄の入力を確定する。ID か "ID: 名前" か名前の完全一致で候補が1件に決まれば "ID: 名前" にする。
        // 決まらなければ知らせて、最後に受け入れた内容（元から入っていた未知の値を含む）へ戻す。空欄はそのまま受け入れる。
        // 保存前の確定（Ctrl+S は Leave を起こさない）でも呼ぶ。戻り値は確定後の欄の内容。
        public static string Commit(ComboBox cb)
        {
            if (cb == null || cb.IsDisposed) return cb?.Text ?? "";
            var box = Accepted.GetValue(cb, c => new AcceptedText { Value = c.Text });
            string text = cb.Text.Trim();
            if (text == (box.Value ?? "").Trim()) return cb.Text;
            if (text.Length == 0) { box.Value = cb.Text = ""; return ""; }
            string match = MatchItem(cb, text, out int hits);
            if (match != null)
            {
                if (cb.Text != match) cb.Text = match;
                box.Value = match;
                return match;
            }
            cb.Text = box.Value ?? "";
            NotifyUnresolved(cb, text, hits);
            return cb.Text;
        }

        // 入力を候補の項目へ解決する。項目そのもの → ID（":" の前）→ 名前の完全一致の順に見る。
        // 名前は "ID: 名前"・"ID: 名前 [エリア名]"・死亡の印つきのどれでも、印や [エリア名] を除いた名前でも一致とする。
        // 1件に決まらなければ null（nameHits に名前で当たった件数。2以上なら同名が複数）。
        // 候補が1つも無いコンボ（一覧を作れない）は入力をそのまま返す。
        public static string MatchItem(ComboBox cb, string text, out int nameHits)
        {
            nameHits = 0;
            text = (text ?? "").Trim();
            var items = cb.Items.OfType<string>().ToList();
            if (text.Length == 0 || items.Count == 0) return text;
            string exact = items.FirstOrDefault(it => it.Trim() == text);
            if (exact != null) return exact;
            string id = ExtractId(text);
            string byId = items.FirstOrDefault(it => ExtractId(it) == id);
            if (byId != null) return byId;
            var named = items.Where(it => NamesOf(it).Contains(text)).ToList();
            nameHits = named.Count;
            return named.Count == 1 ? named[0] : null;
        }

        // 項目 "ID: 名前[ [エリア名]][（死亡）]" の名前の書き方の候補。
        private static HashSet<string> NamesOf(string item)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            int col = item.IndexOf(':');
            if (col < 0) return set;
            string name = item[(col + 1)..].Trim();
            set.Add(name);
            string dead = I18n.T("suffix.dead");
            if (!string.IsNullOrEmpty(dead) && name.EndsWith(dead, StringComparison.Ordinal))
                set.Add(name = name[..^dead.Length].Trim());
            if (name.EndsWith(']') && name.LastIndexOf(" [", StringComparison.Ordinal) is int b and > 0)
                set.Add(name[..b].Trim());
            return set;
        }

        // 確定できない入力を知らせる（Leave の中から出すとフォーカスの移動と重なるため、表示は後に回す）。
        public static void NotifyUnresolved(Control anchor, string text, int nameHits)
        {
            string msg = nameHits > 1 ? I18n.T("msg.idCombo.ambiguous", text, nameHits) : I18n.T("msg.idCombo.noMatch", text);
            Ui.Defer(anchor, () => MessageBox.Show(anchor?.FindForm(), msg, I18n.T("title.confirm"), MessageBoxButtons.OK, MessageBoxIcon.Warning));
        }
    }
}
