// ワールドデータの修正（ツールメニュー）。NPC に残った記録と居場所の食い違いを、人と項目を選んで直す。
// 全員を一括で戻すのは WorldCleanup。こちらは選んだ分だけで、依頼の進み具合とパーティには触らない。
//
// 項目は人ごとに3つ:
//   - 関係（Relation）        relationship.player を初期値へ。雇用の記録（config）も外す。ほかの人への欄は残す
//   - 会話と出来事（Records）  life_log / current_log / memory の記録を空に。brief_summary と knowledge は触らない
//   - 居場所と一覧（Place）    current_area / current_location を initial_location へ。冒険者は街の一覧
//                             （areas[id].adventurer_npcs。居場所とは独立している）も元の街へ揃える
//
// 食い違いに見えても正しい人が居る（旅の途中・別れた元の仲間・世界の初めからの配置）ため、自動では選ばない。
//
// 対象は2つあり、書き込みの時点が違う:
//   - 相方の world_data.json … 初めの対象。その場で書く。新しい主人公のセーブはここから組み直されるので、
//                             前の主人公の記録が残っていると、初対面のはずの相手が続きから始まる
//   - 開いているデータ  … モデルを書き換えるだけ（ファイルへは上書き保存のとき）。savedata は自分で選んだときだけ
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace InstantaleSaveEditor
{
    internal static class WorldFix
    {
        [Flags]
        public enum Item { None = 0, Relation = 1, Records = 2, Place = 4 }

        public static readonly Item[] AllItems = { Item.Relation, Item.Records, Item.Place };

        private const string AdventurerJob = "adventure", GuildType = "guild";

        // 雇用・同行で config に付く項目（WorldCleanup と同じ）。
        private static readonly string[] EmploymentConfigKeys = { "employed_price", "companion_quest_growth" };
        // memory のうち遊んだ記録が入る項目。brief_summary はゲームの初期値から動かないので含めない。
        private static readonly string[] MemoryRecordKeys = { "life_log", "prior_area_summary", "memory_archive", "session_log" };

        // 直す所のある NPC 1人分。
        public sealed class Entry
        {
            public string Id;
            public JsonObject Npc;
            public Item Fixable;           // 直す所のある項目
            public PlacePlan Place;        // Place が Fixable のときだけ非 null
            public bool Dead;
            public bool Travelling;        // 326_npc_travel の旅の途中（直しても次の読み込みで行き先へ戻る）
            public string Name => J.Str(Npc, "name", Id);
            public bool Adventurer => J.Str(Npc, "job") == AdventurerJob;
            // 居場所と一覧の食い違いとして挙げるか。死者は死んだ場所に居るのが普通なので挙げない。
            public bool Mismatch => Place is { Mismatch: true } && !Dead;
        }

        // 居場所と一覧の直し方。
        public sealed class PlacePlan
        {
            public string Area, Facility;             // 今の居場所（未設定なら null）
            public string HomeArea, HomeFacility;     // 元の場所
            public bool Move;                         // 居場所を戻す
            public List<string> Listed = new();       // 今載っている街
            public List<string> RemoveFrom = new();   // 外す街
            public bool AddHome;                      // 元の街の一覧へ足す
            public bool NativeRoster;                 // 外す街に、出身の冒険者が1人も居ない（世界の初めからの配置かもしれない）
            public bool Mismatch;
            public bool ListedAfter(string area) => area == HomeArea ? AddHome || Listed.Contains(area)
                                                                     : Listed.Contains(area) && !RemoveFrom.Contains(area);
        }

        // ---------------- 調べる ----------------

        // 直す所のある NPC を id 順に返す。読むだけ。
        // root がセーブなら、いまの仲間は除く（同行中の印を消すと会話・移動の分岐が食い違う。
        // 居場所と一覧が元の街と違うのも、仲間では正しい状態）。編成が一時的に差し替わっている間の本来の仲間
        //（original_party）も同じ。original_party には別れた人の id も残るので、仲間の印がある人に限る。
        public static List<Entry> Scan(JsonObject root)
        {
            var result = new List<Entry>();
            if (J.Obj(root, "npcs") is not JsonObject npcs) return result;
            var areas = J.Obj(root, "areas");
            bool isSave = WorldCleanup.IsSave(root);

            var party = new HashSet<string>(StringComparer.Ordinal);
            JsonObject trips = null;
            if (isSave)
            {
                if (J.Arr(J.Obj(root, "game_variables"), "party") is JsonArray p)
                    foreach (var n in p) party.Add(Id(n) ?? "");
                if (J.Arr(J.Obj(root, "game_variables"), "original_party") is JsonArray o)
                    foreach (var n in o)
                        if (Id(n) is string oid && J.Obj(npcs, oid) is JsonObject member
                            && Marks(member).Any(m => m == PartyMembers.Accompany || GameText.IsAnyOf(PartyMembers.Family, m)))
                            party.Add(oid);
                trips = J.Obj(ModLoaderLink.ReadPlaythroughState(root, "npc_travel", false), "trips");
            }

            // 一覧の逆引き（NPC → 載っている街）と、冒険者の出身の街。
            var listed = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            if (areas != null)
                foreach (var (aid, node) in areas)
                    if (J.Arr(node as JsonObject, "adventurer_npcs") is JsonArray roster)
                        foreach (var n in roster)
                        {
                            if (Id(n) is not string nid) continue;
                            if (!listed.TryGetValue(nid, out var l)) listed[nid] = l = new();
                            if (!l.Contains(aid)) l.Add(aid);
                        }
            var homeTowns = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (_, node) in npcs)
                if (node is JsonObject n && J.Str(n, "job") == AdventurerJob && Id(J.Obj(n, "initial_location")?["area"]) is string h)
                    homeTowns.Add(h);

            foreach (var (id, node) in npcs)
            {
                if (node is not JsonObject npc || party.Contains(id)) continue;
                if (id.StartsWith("mod:", StringComparison.Ordinal)) continue;   // MOD が持つ人物（ModLoader の modnpc）。実体は MOD の控え
                var e = new Entry { Id = id, Npc = npc, Dead = J.NpcIsDead(npc), Travelling = trips?.ContainsKey(id) == true };
                if (RelationDirty(npc)) e.Fixable |= Item.Relation;
                if (RecordCount(npc) > 0) e.Fixable |= Item.Records;
                e.Place = PlanPlace(areas, e, listed.TryGetValue(id, out var l) ? l : new(), homeTowns);
                if (e.Place != null) e.Fixable |= Item.Place;
                if (e.Fixable != Item.None) result.Add(e);
            }
            return result.OrderBy(e => long.TryParse(e.Id, out var v) ? v : long.MaxValue)
                         .ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
        }

        private static JsonObject PlayerRelation(JsonObject npc) => J.Obj(J.Obj(npc, "relationship"), "player");

        // 主人公への欄が、誰とも話していない人の形でないか。欄の無い人は対象にしない（足さない）。
        private static bool RelationDirty(JsonObject npc)
        {
            if (PlayerRelation(npc) is not JsonObject p) return false;
            return J.Dbl(p, "affinity") != 0 || J.Dbl(p, "conversation_count") != 0 || Marks(npc).Count > 0;
        }

        // 初対面のほかに付いている印（同行中・家族など）。
        public static List<string> Marks(JsonObject npc)
        {
            var r = new List<string>();
            switch (PlayerRelation(npc)?["relationship"])
            {
                case JsonArray a: foreach (var n in a) Add(n); break;
                case JsonValue v: Add(v); break;
            }
            return r;

            void Add(JsonNode n)
            {
                string s = n?.ToString();
                if (!string.IsNullOrWhiteSpace(s) && !GameText.IsAnyOf("初対面", s)) r.Add(s);
            }
        }

        public static double Affinity(JsonObject npc) => J.Dbl(PlayerRelation(npc), "affinity");
        public static double Conversations(JsonObject npc) => J.Dbl(PlayerRelation(npc), "conversation_count");

        // 会話と出来事の記録を (日付の見出し, 本文) の並びで返す。見出しの無い記録は null。
        public static List<(string day, string text)> Records(JsonObject npc)
        {
            var r = new List<(string, string)>();
            AddAll(npc["life_log"]);
            AddAll(npc["current_log"]);
            var memory = J.Obj(npc, "memory");
            foreach (var k in MemoryRecordKeys) AddAll(memory?[k]);
            return r;

            void AddAll(JsonNode node)
            {
                if (node is JsonArray a) foreach (var n in a) AddOne(n);
                else AddOne(node);
            }
            void AddOne(JsonNode n)
            {
                if (n is JsonObject o && o.ContainsKey("content"))
                {
                    long s = J.Int(o, "day_start"), t = J.Int(o, "day_end");
                    r.Add((s == t ? I18n.T("worldfix.day", s) : I18n.T("worldfix.days", s, t), J.Str(o, "content").Trim()));
                }
                else if (n is JsonValue v && v.TryGetValue<string>(out var text)) { if (text.Length > 0) r.Add((null, text.Trim())); }
                else if (n != null) r.Add((null, n.ToJsonString(Codec.Pretty)));
            }
        }

        public static int RecordCount(JsonObject npc) => Records(npc).Count;

        // 居場所と一覧の直し方。直す所が無い・元の場所が分からないときは null。
        private static PlacePlan PlanPlace(JsonObject areas, Entry e, List<string> listed, HashSet<string> homeTowns)
        {
            if (areas == null || J.Obj(e.Npc, "initial_location") is not JsonObject il) return null;
            var plan = new PlacePlan
            {
                Area = Id(e.Npc["current_area"]), Facility = Id(e.Npc["current_location"]),
                HomeArea = Id(il["area"]), HomeFacility = Id(il["facility"]), Listed = listed,
            };
            if (FindFacility(areas, plan.HomeArea, plan.HomeFacility) is not JsonObject home) return null;

            // 自分が主の施設に居る人は動かさない（一覧だけ直す）。initial_location が別の人の施設を指している世界があり
            //（実データで確認）、戻すと店から主が居なくなる。
            bool ownPlace = Id(FindFacility(areas, plan.Area, plan.Facility)?["owner"]) == e.Id;

            // 居場所が未設定（null）なのは、まだ遊んでいない世界の普通の状態。そのままにする。
            plan.Move = !ownPlace && plan.Area != null && (plan.Area != plan.HomeArea || plan.Facility != plan.HomeFacility);
            if (e.Adventurer)
            {
                // ほかの街の一覧から外す人は、元の施設の種類を問わず元の街へ載せる（外すだけだと、どの街にも出なくなる）。
                // どの一覧にも居ない人を載せるのは、元の場所がギルドのときだけ。元の街に一覧が無ければ触らない。
                if (J.Arr(areas[plan.HomeArea] as JsonObject, "adventurer_npcs") != null)
                {
                    plan.RemoveFrom = listed.Where(a => a != plan.HomeArea).ToList();
                    plan.AddHome = !listed.Contains(plan.HomeArea)
                        && (plan.RemoveFrom.Count > 0 || !e.Dead && J.Str(home, "facility_type") == GuildType);
                }
                plan.NativeRoster = plan.RemoveFrom.Any(a => !homeTowns.Contains(a));
                // 元の街に居ないか、載っている街が「元の街ただ1つ」でなければ食い違い。
                // ダンジョンやもう無いエリアに居る人も、元の場所が街なら前者に入る。自分の施設に居る人は居場所を問わない。
                plan.Mismatch = !ownPlace && (plan.Area ?? plan.HomeArea) != plan.HomeArea
                    || listed.Count != 1 || listed[0] != plan.HomeArea;
            }
            else plan.Mismatch = plan.Move;
            return plan.Move || plan.RemoveFrom.Count > 0 || plan.AddHome ? plan : null;
        }

        private static string Id(JsonNode n)
        {
            string s = (n as JsonValue)?.ToString();
            return string.IsNullOrEmpty(s) ? null : s;
        }

        // 施設 id は土地の中でしか一意でないので、エリアの中だけを探す。
        private static JsonObject FindFacility(JsonObject areas, string area, string facility)
        {
            if (area == null || facility == null || J.Obj(J.Obj(areas, area), "nodes") is not JsonObject nodes) return null;
            foreach (var (_, node) in nodes)
                if (J.Obj(J.Obj(node as JsonObject, "facilities"), facility) is JsonObject f) return f;
            return null;
        }

        public static string AreaName(JsonObject root, string area)
            => area == null ? null
             : J.Obj(J.Obj(root, "areas"), area) is JsonObject a ? J.Str(a, "name", area)
             : I18n.T("worldfix.missingArea");

        public static string PlaceName(JsonObject root, string area, string facility)
        {
            if (area == null) return I18n.T("worldfix.noPlace");
            string a = AreaName(root, area);
            var f = FindFacility(J.Obj(root, "areas"), area, facility);
            return f == null ? a : I18n.T("worldfix.areaFacility", a, J.Str(f, "name", facility));
        }

        // ---------------- 直す ----------------

        // 選んだ項目を直し、(人数, 項目数) を返す。直す所が無くなっている項目は飛ばす。
        public static (int people, int items) Apply(JsonObject root, IReadOnlyDictionary<string, Item> selected)
        {
            string lang = GameText.LanguageOf(root);
            var areas = J.Obj(root, "areas");
            int people = 0, items = 0;
            foreach (var e in Scan(root))
            {
                if (!selected.TryGetValue(e.Id, out var want)) continue;
                want &= e.Fixable;
                if (want == Item.None) continue;
                if (want.HasFlag(Item.Relation)) FixRelation(e.Npc, lang);
                if (want.HasFlag(Item.Records)) FixRecords(e.Npc);
                if (want.HasFlag(Item.Place)) FixPlace(areas, e);
                people++;
                items += Count(want);
            }
            return (people, items);
        }

        public static int Count(Item v) => AllItems.Count(i => v.HasFlag(i));

        // 項目の並びを変えないよう、欄ごと差し替えずに値だけを書く。
        private static void FixRelation(JsonObject npc, string lang)
        {
            var p = PlayerRelation(npc);
            var init = J.Obj(GameText.InitialRelationship(lang, affinityAsArray: p["affinity_text"] is JsonArray), "player");
            foreach (var (k, v) in init) p[k] = v?.DeepClone();
            if (J.Obj(npc, "config") is JsonObject cfg)
                foreach (var k in EmploymentConfigKeys) cfg.Remove(k);
        }

        private static void FixRecords(JsonObject npc)
        {
            foreach (var k in new[] { "life_log", "current_log" })
                if (npc.ContainsKey(k)) npc[k] = new JsonArray();
            if (J.Obj(npc, "memory") is not JsonObject memory) return;
            foreach (var k in MemoryRecordKeys)
            {
                if (memory[k] is JsonArray) memory[k] = new JsonArray();
                else if (memory[k] is JsonValue) memory[k] = "";
            }
        }

        private static void FixPlace(JsonObject areas, Entry e)
        {
            var plan = e.Place;
            if (plan.Move)
            {
                var il = J.Obj(e.Npc, "initial_location");
                e.Npc["current_area"] = il["area"]?.DeepClone();
                e.Npc["current_location"] = il["facility"]?.DeepClone();
            }
            foreach (var a in plan.RemoveFrom)
                if (J.Arr(J.Obj(areas, a), "adventurer_npcs") is JsonArray roster)
                    for (int i = roster.Count - 1; i >= 0; i--)
                        if (Id(roster[i]) == e.Id) roster.RemoveAt(i);
            if (plan.AddHome) J.Arr(J.Obj(areas, plan.HomeArea), "adventurer_npcs").Add(e.Id);
        }

        // ゲームが動いているか。ゲームは保存のたびに savedata と world_data の両方を書くので、起動中に直しても上書きされる。
        public static bool GameRunning()
        {
            try
            {
                var found = Process.GetProcessesByName("instantale");
                foreach (var p in found) p.Dispose();
                return found.Length > 0;
            }
            catch { return false; }
        }
    }

    // ---------------- 画面 ----------------
    // 左に直す所のある NPC の一覧（項目ごとにチェック）、右に選んだ人の詳細と「修正した後」、記録の本文。
    // 直した後も開いたままにし、続けてもう一方の対象も直せるようにする。
    internal sealed class WorldFixDialog : Form
    {
        // 相方の world_data.json の読み書き（MainForm が渡す）。失敗の知らせは渡した側が出し、null / false を返す。
        private readonly Func<JsonObject> _loadWorld;
        private readonly Func<JsonObject, bool> _writeWorld;
        private readonly bool _backupOn;
        private readonly JsonObject _open;      // 開いているデータ
        private readonly bool _openIsSave;      // 開いているのがセーブか（false は world_data.json を直接開いている）
        private JsonObject _partner;            // 相方の world_data.json（初めて選んだときに読む）

        private JsonObject _target;             // いま一覧に出しているデータ（_open か _partner。まだ選ばれていなければ null）
        private List<WorldFix.Entry> _entries = new();
        private readonly Dictionary<string, WorldFix.Item> _selected = new(StringComparer.Ordinal);
        private bool _filling;

        // 開いているデータを書き換えたか（呼び出し側がタブを出し直す）。
        public bool OpenDataChanged { get; private set; }

        private readonly RadioButton _rbSave = new() { AutoSize = true }, _rbWorld = new() { AutoSize = true };
        private readonly Label _targetNote = new() { AutoSize = true, ForeColor = SystemColors.GrayText };
        private readonly Label _running = new() { AutoSize = true, Visible = false, BackColor = Color.FromArgb(255, 243, 205), Padding = new Padding(6, 4, 6, 4) };
        private readonly TextBox _search = new() { Width = 150 };
        private readonly ComboBox _filter = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 210 };
        private readonly Label _shown = new() { AutoSize = true, ForeColor = SystemColors.GrayText };
        private readonly DataGridView _grid = new();
        private readonly RichTextBox _detail = new() { Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.FixedSingle, BackColor = SystemColors.Window, DetectUrls = false };
        private readonly Label _count = new() { AutoSize = true };
        private readonly Button _apply = new() { AutoSize = true };
        private readonly SplitContainer _split = new() { Dock = DockStyle.Fill, FixedPanel = FixedPanel.Panel2 };

        private const int ColName = 0, ColFirstItem = 1;   // 項目ごとに「チェック・今の値」の2列
        private static int CheckCol(int item) => ColFirstItem + item * 2;

        public WorldFixDialog(JsonObject open, Func<JsonObject> loadWorld, Func<JsonObject, bool> writeWorld, bool backupOn)
        {
            _open = open; _loadWorld = loadWorld; _writeWorld = writeWorld; _backupOn = backupOn;
            _openIsSave = WorldCleanup.IsSave(open);

            Text = I18n.T("title.worldFix");
            Width = 1180; Height = 760; MinimumSize = new Size(860, 480);
            StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false; ShowIcon = false;

            _rbSave.Text = I18n.T("worldfix.target.save");
            _rbWorld.Text = I18n.T("worldfix.target.world");
            _rbSave.Enabled = _openIsSave;
            _rbWorld.Enabled = !_openIsSave || loadWorld != null;
            _running.Text = I18n.T("worldfix.running");
            _filter.Items.AddRange(new object[] { I18n.T("worldfix.filter.mismatch"), I18n.T("worldfix.filter.all") });

            BuildGrid();
            BuildLayout();

            // 相方が使えないときは何も選ばない。savedata を黙って対象にしない。
            if (_rbWorld.Enabled) _rbWorld.Checked = true;
            _rbWorld.CheckedChanged += (_, _) => { if (!_filling && _rbWorld.Checked) SwitchTarget(); };
            _rbSave.CheckedChanged += (_, _) => { if (!_filling && _rbSave.Checked) SwitchTarget(); };
            _search.TextChanged += (_, _) => FillGrid();
            _filter.SelectedIndexChanged += (_, _) => { if (!_filling) FillGrid(); };
            _apply.Click += (_, _) => ApplySelected();
            Activated += (_, _) => _running.Visible = WorldFix.GameRunning();
            Load += (_, _) =>
            {
                _split.SplitterDistance = Math.Max(_split.Panel1MinSize, _split.Width - Math.Max(340, _split.Width / 3));
                _split.Panel2MinSize = 220;
            };
            SwitchTarget();
            // ラジオボタンは、どれも選ばれていないと、フォーカスを受けただけで選ばれる。
            if (_target == null) ActiveControl = _search;
        }

        private void BuildGrid()
        {
            _grid.Dock = DockStyle.Fill;
            _grid.AllowUserToAddRows = _grid.AllowUserToDeleteRows = _grid.AllowUserToResizeRows = false;
            _grid.RowHeadersVisible = false;
            _grid.MultiSelect = false;
            _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            _grid.BackgroundColor = SystemColors.Window;
            _grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
            _grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;

            _grid.Columns.Add(TextCol(I18n.T("worldfix.col.name"), 26));
            foreach (var (key, weight) in new[] { ("relation", 30), ("records", 18), ("place", 34) })
            {
                _grid.Columns.Add(new DataGridViewCheckBoxColumn
                {
                    AutoSizeMode = DataGridViewAutoSizeColumnMode.None, Width = 28, Resizable = DataGridViewTriState.False,
                    SortMode = DataGridViewColumnSortMode.NotSortable,
                });
                _grid.Columns.Add(TextCol(I18n.T("worldfix.col." + key), weight));
            }
            _grid.CurrentCellDirtyStateChanged += (_, _) => { if (_grid.IsCurrentCellDirty) _grid.CommitEdit(DataGridViewDataErrorContexts.Commit); };
            _grid.CellValueChanged += OnCellValueChanged;
            _grid.SelectionChanged += (_, _) => { if (!_filling) ShowDetail(); };

            static DataGridViewTextBoxColumn TextCol(string header, int weight)
                => new() { HeaderText = header, FillWeight = weight, ReadOnly = true };
        }

        private void BuildLayout()
        {
            var middle = new Padding(0, 6, 12, 0);
            var head = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10, 6, 10, 0) };
            _rbSave.Margin = _rbWorld.Margin = new Padding(0, 4, 12, 0);
            _targetNote.Margin = new Padding(36, 4, 0, 0);
            head.Controls.AddRange(new Control[]
            {
                new Label { Text = I18n.T("worldfix.target"), AutoSize = true, Margin = middle }, _rbWorld, _rbSave, _targetNote,
            });
            head.SetFlowBreak(_rbSave, true);   // 説明は次の行に

            var warn = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10, 2, 10, 0) };
            warn.Controls.Add(_running);

            var tools = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10, 4, 10, 6) };
            var all = new Button { Text = I18n.T("worldfix.selectShown"), AutoSize = true };
            var none = new Button { Text = I18n.T("worldsync.selectNone"), AutoSize = true };
            all.Click += (_, _) => SelectShown();
            none.Click += (_, _) => { _selected.Clear(); FillGrid(); };
            _search.Margin = _filter.Margin = new Padding(0, 3, 12, 0);
            _shown.Margin = middle;
            tools.Controls.AddRange(new Control[]
            {
                new Label { Text = I18n.T("worldfix.search"), AutoSize = true, Margin = middle }, _search,
                new Label { Text = I18n.T("worldfix.show"), AutoSize = true, Margin = middle }, _filter, _shown, all, none,
            });

            var foot = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(8) };
            var close = new Button { Text = I18n.T("worldfix.close"), AutoSize = true, DialogResult = DialogResult.Cancel };
            _apply.Text = I18n.T("worldfix.apply");
            _count.Margin = new Padding(0, 8, 12, 0);
            foot.Controls.AddRange(new Control[] { close, _apply, _count });
            CancelButton = close;

            _split.Panel1.Controls.Add(_grid);
            _split.Panel2.Controls.Add(_detail);
            var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(10, 0, 10, 0) };
            body.Controls.Add(_split);

            // Fill を先に、端の帯を後に（後に足した Top ほど上に来る）。
            Controls.Add(body);
            Controls.Add(tools);
            Controls.Add(warn);
            Controls.Add(head);
            Controls.Add(foot);
        }

        // ---------------- 対象と一覧 ----------------

        private bool TargetIsOpen => ReferenceEquals(_target, _open);

        // 対象を切り替える。チェックは対象ごとのものなので捨てる。
        private void SwitchTarget()
        {
            bool open = !_openIsSave || _rbSave.Checked;
            if (!open)
            {
                _partner ??= _loadWorld?.Invoke();
                if (_partner == null)   // 無いか、読めなかった（知らせは出ている）。元の対象へ戻す
                {
                    _filling = true;
                    _rbWorld.Checked = false;
                    _rbSave.Checked = _target != null;
                    _filling = false;
                    if (_target == null)
                    {
                        _targetNote.Text = I18n.T("worldfix.note.noWorld");
                        _filter.SelectedIndex = 1;
                        Rescan();
                    }
                    return;
                }
            }
            _target = open ? _open : _partner;
            _targetNote.Text = I18n.T(!open ? "worldfix.note.world" : _openIsSave ? "worldfix.note.save" : "worldfix.note.worldOpen");
            _filling = true;
            _filter.SelectedIndex = open && _openIsSave ? 0 : 1;   // セーブは居場所の食い違う人から見せる
            _filling = false;
            _selected.Clear();
            Rescan();
        }

        private void Rescan()
        {
            _entries = _target == null ? new() : WorldFix.Scan(_target);
            FillGrid();
        }

        private void FillGrid()
        {
            string keep = Current?.Id;
            string word = _search.Text.Trim();
            bool mismatchOnly = _filter.SelectedIndex == 0;
            _filling = true;
            try
            {
                _grid.Rows.Clear();
                foreach (var e in _entries)
                {
                    if (mismatchOnly && !e.Mismatch) continue;
                    if (word.Length > 0 && e.Name.IndexOf(word, StringComparison.CurrentCultureIgnoreCase) < 0) continue;
                    AddRow(e);
                }
                DataGridViewRow row = null;
                foreach (DataGridViewRow r in _grid.Rows)
                    if (((WorldFix.Entry)r.Tag).Id == keep) { row = r; break; }
                row ??= _grid.Rows.Count > 0 ? _grid.Rows[0] : null;
                if (row != null) _grid.CurrentCell = row.Cells[ColName];
            }
            finally { _filling = false; }
            _shown.Text = I18n.T("worldfix.people", _grid.Rows.Count);
            UpdateCount();
            ShowDetail();
        }

        private void AddRow(WorldFix.Entry e)
        {
            var row = _grid.Rows[_grid.Rows.Add()];
            row.Tag = e;
            row.Cells[ColName].Value = e.Name + (e.Dead ? I18n.T("suffix.dead") : "");
            var picked = _selected.GetValueOrDefault(e.Id);
            for (int i = 0; i < WorldFix.AllItems.Length; i++)
            {
                var item = WorldFix.AllItems[i];
                if (e.Fixable.HasFlag(item))
                {
                    row.Cells[CheckCol(i)].Value = picked.HasFlag(item);
                    row.Cells[CheckCol(i) + 1].Value = Summary(e, item);
                }
                else
                {
                    // 直す所が無い項目にはチェックを出さない。値は null にせず空文字を入れる
                    //（null だとチェック列の既定の NullValue（false）が文字のセルで書式エラーになり、描画が止まる）。
                    row.Cells[CheckCol(i)] = new DataGridViewTextBoxCell { Value = "" };
                    row.Cells[CheckCol(i)].ReadOnly = true;
                }
            }
        }

        private WorldFix.Entry Current => _grid.CurrentRow?.Tag as WorldFix.Entry;

        private void OnCellValueChanged(object sender, DataGridViewCellEventArgs e)
        {
            if (_filling || e.RowIndex < 0) return;
            int i = Array.FindIndex(WorldFix.AllItems, x => CheckCol(Array.IndexOf(WorldFix.AllItems, x)) == e.ColumnIndex);
            if (i < 0 || _grid.Rows[e.RowIndex].Tag is not WorldFix.Entry entry) return;
            bool on = _grid.Rows[e.RowIndex].Cells[e.ColumnIndex].Value is true;
            var v = _selected.GetValueOrDefault(entry.Id);
            v = on ? v | WorldFix.AllItems[i] : v & ~WorldFix.AllItems[i];
            if (v == WorldFix.Item.None) _selected.Remove(entry.Id); else _selected[entry.Id] = v;
            UpdateCount();
            ShowDetail();
        }

        private void SelectShown()
        {
            foreach (DataGridViewRow r in _grid.Rows)
                if (r.Tag is WorldFix.Entry e) _selected[e.Id] = e.Fixable;
            FillGrid();
        }

        private void UpdateCount()
        {
            _count.Text = I18n.T("worldfix.selected", _selected.Count, _selected.Values.Sum(WorldFix.Count));
            _apply.Enabled = _selected.Count > 0;
        }

        // ---------------- 文にする ----------------

        private string Summary(WorldFix.Entry e, WorldFix.Item item) => item switch
        {
            WorldFix.Item.Relation => RelationText(e.Npc),
            WorldFix.Item.Records => I18n.T("worldfix.records", WorldFix.RecordCount(e.Npc)),
            _ => PlaceSummary(e) + (e.Travelling ? I18n.T("worldfix.mark.travel") : e.Place.NativeRoster ? I18n.T("worldfix.mark.native") : ""),
        };

        private static string RelationText(JsonObject npc)
        {
            var parts = new List<string>();
            double a = WorldFix.Affinity(npc), c = WorldFix.Conversations(npc);
            if (a != 0) parts.Add(I18n.T("worldfix.affinity", a.ToString("+0.##;-0.##")));
            parts.AddRange(WorldFix.Marks(npc));
            if (c != 0) parts.Add(I18n.T("worldfix.talks", c));
            return string.Join(I18n.T("worldfix.sep"), parts);
        }

        // 居場所の違い（別の街 → 同じ街の別の施設）、一覧の違いの順で、いちばん目立つもの1つ。
        private string PlaceSummary(WorldFix.Entry e)
        {
            var p = e.Place;
            if (p.Move && p.Area != p.HomeArea) return I18n.T("worldfix.at", WorldFix.AreaName(_target, p.Area));
            if (e.Adventurer && p.Listed.Count == 0 && p.AddHome) return I18n.T("worldfix.unlisted");
            if (p.Listed.Count > 1) return I18n.T("worldfix.listedMany", p.Listed.Count);
            if (p.RemoveFrom.Count > 0) return I18n.T("worldfix.listedIn", WorldFix.AreaName(_target, p.RemoveFrom[0]));
            return I18n.T("worldfix.at", WorldFix.PlaceName(_target, p.Area, p.Facility));
        }

        private string RosterText(IEnumerable<string> areas)
        {
            var names = areas.Select(a => WorldFix.AreaName(_target, a)).ToList();
            return names.Count == 0 ? I18n.T("worldfix.unlisted") : string.Join(I18n.T("worldfix.sep"), names);
        }

        // 記録には Python の並びの表記（['…\\n…']）のまま入った文がある。見せるときだけ読める形にする。
        private static string Readable(string s)
            => s.Length > 4 && s.StartsWith("['") && s.EndsWith("']") ? s[2..^2].Replace("\\n", "\n") : s;

        private void ShowDetail()
        {
            _detail.Clear();
            var e = Current;
            if (e == null) { _detail.Text = _target == null ? "" : I18n.T("worldfix.none"); return; }
            var picked = _selected.GetValueOrDefault(e.Id);

            Line(e.Name + (e.Dead ? I18n.T("suffix.dead") : ""), bold: true, bigger: 3);
            string home = WorldFix.AreaName(_target, J.Str(J.Obj(e.Npc, "initial_location"), "area", null));
            string job = e.Adventurer ? I18n.T("worldfix.adventurer") : J.Str(e.Npc, "job");
            Line(string.Join(" / ", new[] { job, home }.Where(s => !string.IsNullOrEmpty(s))), gray: true);

            if (e.Travelling) Line(I18n.T("worldfix.why.travel"), gray: true);
            if (e.Place is { NativeRoster: true }) Line(I18n.T("worldfix.why.native"), gray: true);

            if (e.Fixable.HasFlag(WorldFix.Item.Relation))
            {
                Head("worldfix.col.relation");
                Line(I18n.T("worldfix.now", RelationText(e.Npc)));
                if (picked.HasFlag(WorldFix.Item.Relation))
                    Line(I18n.T("worldfix.after", GameText.Stranger(GameText.LanguageOf(_target))));
            }
            if (e.Place is { } p)
            {
                Head("worldfix.col.place");
                bool fix = picked.HasFlag(WorldFix.Item.Place);
                Line(I18n.T("worldfix.now", WorldFix.PlaceName(_target, p.Area, p.Facility)));
                if (fix && p.Move) Line(I18n.T("worldfix.after", WorldFix.PlaceName(_target, p.HomeArea, p.HomeFacility)));
                if (e.Adventurer)
                {
                    Head("worldfix.roster");
                    Line(I18n.T("worldfix.now", RosterText(p.Listed)));
                    if (fix && (p.AddHome || p.RemoveFrom.Count > 0))
                        Line(I18n.T("worldfix.after", RosterText(p.Listed.Append(p.HomeArea).Distinct().Where(p.ListedAfter))));
                }
            }
            if (e.Fixable.HasFlag(WorldFix.Item.Records))
            {
                var records = WorldFix.Records(e.Npc);
                Head("worldfix.col.records");
                Line(I18n.T("worldfix.now", I18n.T("worldfix.records", records.Count)));
                if (picked.HasFlag(WorldFix.Item.Records)) Line(I18n.T("worldfix.after", I18n.T("worldfix.records", 0)));
                foreach (var (day, text) in records)
                {
                    Line("");
                    if (day != null) Line(day, gray: true);
                    Line(Readable(text));
                }
            }
            _detail.Select(0, 0);
            _detail.ScrollToCaret();

            void Head(string key) { Line(""); Line(I18n.T(key), bold: true); }
            void Line(string s, bool bold = false, bool gray = false, int bigger = 0)
            {
                _detail.Select(_detail.TextLength, 0);
                using var font = new Font(Font.FontFamily, Font.Size + bigger, bold ? FontStyle.Bold : FontStyle.Regular);
                _detail.SelectionFont = font;
                _detail.SelectionColor = gray ? SystemColors.GrayText : SystemColors.WindowText;
                _detail.AppendText(s + "\n");
            }
        }

        // ---------------- 直す ----------------

        private void ApplySelected()
        {
            if (_selected.Count == 0) return;
            var msg = new StringBuilder();
            msg.Append(I18n.T("worldfix.confirm", _selected.Count, _selected.Values.Sum(WorldFix.Count)));
            // 検索や絞り込みで隠れている人も直すので、名前を出す。
            const int MaxNames = 12;
            var names = _entries.Where(e => _selected.ContainsKey(e.Id)).Select(e => e.Name).ToList();
            msg.Append("\n\n").Append(string.Join(I18n.T("worldfix.sep"), names.Take(MaxNames)));
            if (names.Count > MaxNames) msg.Append(I18n.T("worldfix.more", names.Count - MaxNames));
            msg.Append("\n\n").Append(I18n.T(TargetIsOpen ? "worldfix.confirm.open" : "worldfix.confirm.world"));
            if (!_backupOn) msg.Append("\n\n").Append(I18n.T("worldfix.confirm.noBackup"));
            bool running = _running.Visible = WorldFix.GameRunning();
            if (running) msg.Append("\n\n").Append(I18n.T("worldfix.running"));
            if (MessageBox.Show(this, msg.ToString(), I18n.T("title.confirm"), MessageBoxButtons.OKCancel,
                    running || !_backupOn ? MessageBoxIcon.Warning : MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2) != DialogResult.OK) return;

            (int people, int items) res;
            if (TargetIsOpen)
            {
                res = WorldFix.Apply(_open, _selected);
                OpenDataChanged |= res.items > 0;
            }
            else
            {
                // 画面を開いている間にゲームが書いた内容を潰さないよう、書く直前に読み直したものへ当てる。
                var fresh = _loadWorld();
                if (fresh == null) return;
                res = WorldFix.Apply(fresh, _selected);
                if (res.items > 0 && !_writeWorld(fresh)) return;
                _target = _partner = fresh;
            }
            _selected.Clear();
            Rescan();
            MessageBox.Show(this, I18n.T(TargetIsOpen ? "worldfix.done.open" : "worldfix.done.world", res.people, res.items),
                I18n.T("title.worldFix"), MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }
}
