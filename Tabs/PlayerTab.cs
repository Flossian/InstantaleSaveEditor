// プレイヤータブ: player_data 専用の編集UI。
// 基本値 / 説明 / キャラクター画像 / 能力値 / 身体部位 / 特性 / インベントリ・装備 / 生涯ログ / その他(JSON編集)
using System.Globalization;
using System.Text.Json.Nodes;

namespace InstantaleSaveEditor
{
    // 編集対象の構造定義（Spec 群）を先頭に置き、UI 生成と反映はそれらを回して行う。
    internal sealed class PlayerTab : UserControl
    {
        // 基本値の定義: (JSONキー, 表示名のi18nキー, 整数として扱うか)。整数欄は保存時に数値検証する。
        private static readonly (string key, string label, bool isInt)[] BasicSpec =
        {
            ("name","player.basic.name",false),
            ("category","player.basic.category",false),
            ("age","player.basic.age",true),
            ("experience_level","player.basic.level",true),
            ("experience_point","player.basic.exp",true),
            ("gold","player.basic.gold",true),
            ("current_hp","player.basic.hp",true),
            ("physical_integrity","player.basic.stamina",true),
            ("max_physical_integrity","player.basic.staminaMax",true),
            ("original_max_physical_integrity","player.basic.staminaBase",true),
            ("location","player.basic.locationId",false),
            ("current_area","player.basic.areaId",false),
            ("current_node","player.basic.nodeId",false),
        };
        // 能力値6項目: JSONキー。表示名は ability.<key>（Common.cs と共通）。
        private static readonly string[] AbilityKeys =
        { "strength", "dexterity", "constitution", "intelligence", "wisdom", "charisma" };
        // 身体部位6つ: JSONキー。表示名は player.body.<key>。各部位は injury/stage/state/description を持つ。
        private static readonly string[] BodyKeys =
        { "head", "body", "arms", "legs", "organs", "sanity" };
        // ログ・記憶など構造が複雑な項目は専用UIを作らず JSON 編集ボタンで扱う。表示名は player.opaque.<key>。
        private static readonly string[] OpaqueKeys =
        { "memory", "current_log", "image_src", "story_achievements" };

        private JsonObject _pd;                                            // player_data 本体
        private JsonObject _areas;                                         // areas データ（エリアComboBox生成用）
        private string _worldDir;                                          // worlds/{スロット}/ のパス。画像フォルダ解決に使う
        private readonly NpcImagePanel _imagePanel = new();               // 顔画像＋立ち絵パネル（NPCタブと共通）
        private readonly Panel _host = new() { Dock = DockStyle.Fill, AutoScroll = true };
        private readonly Dictionary<string, TextBox> _basic = new();       // 基本値の入力欄(キー→欄)
        private readonly Dictionary<string, ComboBox> _combos = new();    // ComboBox で表示する基本値欄
        private readonly Dictionary<string, TextBox> _abil = new();        // 能力値の入力欄(キー→欄)
        private DataGridView _bodyGrid;                                    // 身体部位の表
        private SkillListPanel _skillPanel;                               // スキル一覧（NPCと共通）
        private ListBox _traitList;                                       // 特性一覧
        private InventoryPanel _invPanel;                                 // インベントリ（グリッド＋追加/編集/削除。NPCと共通）
        private ComboBox _cbWeapon, _cbWearable;                          // 装備(アイテムID参照)
        private LifeLogGrid _lifeLog;                                      // 生涯ログ(life_log)のグリッド
        private AreaHistoryGrid _areaHistory;                             // エリア履歴(area_history)のグリッド

        // current_area=エリア / current_node=ノード / location=施設 をプルダウンで表示する。
        private static readonly HashSet<string> ComboKeys = new() { "current_area", "current_node", "location" };

        private JsonObject _root;       // 言語切替で再構築するため保持
        private string _filePath;       // 同上

        public PlayerTab()
        {
            Controls.Add(_host);
            // 言語切替で開いているタブを作り直して文言を反映する。Dispose で解除する。
            I18n.LanguageChanged += OnLanguageChanged;
        }

        // 言語切替時に同じデータで再バインドして文言を更新する。
        // 作り直すと画面の入力は消えるため、先に確定する。型エラーがあれば作り直さない（入力を失わせない）。
        private void OnLanguageChanged() { if (_root != null && Apply()) Bind(_root, _filePath); }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                I18n.LanguageChanged -= OnLanguageChanged;
                // player_data 無しのファイルを開いた後は _imagePanel が親から外れたままのため、
                // コントロールツリー経由では破棄されない。ここで明示的に破棄する。
                _imagePanel.Dispose();
            }
            base.Dispose(disposing);
        }

        // player_data を読み込み、各セクションを縦に並べて表示する。player_data 無しなら案内のみ。
        public void Bind(JsonObject root, string filePath = null)
        {
            // 旧セクションの破棄はフォーカス中の入力欄に Leave を発火させ、コミット処理が走る。
            // 先に新しいモデルを入れると旧ファイルの入力値が新ファイルへ書き込まれるため、
            // 必ずモデルを外してから破棄する（ObjectForm.Bind と同じ手順）。
            _pd = null; _root = null; _areas = null;
            // Controls.Clear() は切り離すだけで破棄しない。再バインドのたびに旧セクション
            // （インベントリの画像キャッシュ含む）のハンドルが溜まり、枯渇でクラッシュするため破棄する。
            // _imagePanel は使い回すため破棄対象から除外する。
            Ui.DisposeChildren(_host, keep: _imagePanel);
            _basic.Clear(); _abil.Clear(); _combos.Clear(); _descs.Clear();

            _root = root; _filePath = filePath;
            _areas = J.Obj(root, "areas");
            _pd = J.Obj(root, "player_data");
            _worldDir = WorldTab.ResolveWorldDir(filePath);
            if (_pd == null)
            {
                // このパスでは _imagePanel を作り直さないため、抱えている画像だけ先に解放する
                // （外したまま放置すると GDI ハンドルが終了まで残る）。
                _imagePanel.LoadImages(null);
                _host.Controls.Add(new Label { Text = I18n.T("msg.noPlayerData"), AutoSize = true, Padding = new Padding(12) });
                return;
            }

            try
            {
                // 1列レイアウト。各セクションを Dock=Top で横幅いっぱい（ウィンドウ幅に追従）に。
                var stack = new NonJumpingScrollPanel { Dock = DockStyle.Fill, ColumnCount = 1, AutoScroll = true, Padding = new Padding(8) };
                stack.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

                var sections = new Control[]
                {
                    BuildJsonEdit(),
                    BuildBasic(), BuildDescriptions(), BuildImages(), BuildAbilities(), BuildBody(),
                    BuildSkills(), BuildTraits(), BuildInventoryAndEquip(), BuildLifeLog(), BuildAreaHistory(), BuildOpaque(),
                };
                for (int i = 0; i < sections.Length; i++)
                {
                    sections[i].Dock = DockStyle.Top;
                    stack.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                    stack.Controls.Add(sections[i], 0, i);
                }

                _host.Controls.Add(stack);
                LinkAreaCombos();
            }
            catch (Exception ex)
            {
                // 途中で失敗すると、破棄済みコントロールを指したままの中途半端なタブが残る。
                // そのまま保存すると Apply() が破棄済みの欄を読んで失敗し続けるため、
                // 表示を捨てて _pd も外し（Apply() は何もしない）、原因を出して開き直しを促す。
                Ui.DisposeChildren(_host, keep: _imagePanel);
                _basic.Clear(); _abil.Clear(); _combos.Clear(); _descs.Clear();
                _pd = null;
                _imagePanel.LoadImages(null);
                _host.Controls.Add(new Label
                { Text = I18n.T("msg.tabBuildFailed", ex.Message), AutoSize = true, Padding = new Padding(12), ForeColor = Color.Firebrick });
            }
        }

        // current_area の選択変更に追従して location(施設)・current_node(ノード)の候補を作り直す。
        // 変更後のエリアに無いIDを指していた場合は選択をクリアする。
        private void LinkAreaCombos()
        {
            if (!_combos.TryGetValue("current_area", out var areaCb)) return;
            areaCb.SelectedIndexChanged += (_, _) =>
            {
                string area = AreaComboHelper.ExtractId(areaCb.Text);
                if (_combos.TryGetValue("location", out var locCb))
                    RefillCombo(locCb, id => AreaComboHelper.FillFacilityItems(locCb, _areas, area, id));
                if (_combos.TryGetValue("current_node", out var nodeCb))
                    RefillCombo(nodeCb, _ => AreaComboHelper.FillNodeItems(nodeCb, _areas, area));
            };
        }

        // コンボの候補を fill(旧ID) で作り直し、旧IDが残っていれば "ID: 名前" に補完、無ければクリアする。
        private static void RefillCombo(ComboBox cb, Action<string> fill)
        {
            string id = AreaComboHelper.ExtractId(cb.Text);
            fill(id);
            string match = cb.Items.Cast<string>()
                .FirstOrDefault(it => AreaComboHelper.ExtractId(it) == id);
            cb.Text = match ?? "";
        }

        // 各ウィジェットの値を player_data に書き戻す（保存前に呼ばれる）。
        // 一覧系(特性/インベントリ)は操作時に即反映済みなのでここでは扱わない。型エラー時は false。
        public bool Apply()
        {
            if (_pd == null) return true;

            // 基本値: 整数項目はパース検証、それ以外は文字列としてそのまま。
            // ComboBox 欄は "ID: 名前" から ID 部分だけを取り出して保存する。
            foreach (var (key, _, isInt) in BasicSpec)
            {
                if (_combos.TryGetValue(key, out var cb))
                {
                    // Ctrl+S は Leave を起こさないので、名前で打った値もここで ID へ解決する。
                    _pd[key] = AreaComboHelper.ExtractId(AreaComboHelper.Commit(cb));
                    continue;
                }
                if (!_basic.TryGetValue(key, out var tb)) continue;
                if (isInt)
                {
                    // 整数ならそのまま。小数が入っていたら小数点以下切り捨てで整数化。
                    // 数値として解釈できない（文字列等）場合のみ型エラー。ロケール非依存で解釈する。
                    if (long.TryParse(tb.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long lv)) _pd[key] = lv;
                    else if (double.TryParse(tb.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv)) _pd[key] = (long)dv;
                    else return Fail(key, I18n.T("type.integer"));
                }
                else _pd[key] = tb.Text;
            }
            // 説明3項目（複数行）。欄が無い（構築に失敗した）場合は触らない。
            foreach (var key in new[] { "profile", "personality", "look_description" })
                if (_descs.TryGetValue(key, out var box))
                    _pd[key] = LineEnds.FromBox(box.Text);   // 改行は実データに合わせて LF で書き戻す

            // 基礎能力値（小数で保持）。無ければ作る。
            var oas = J.Obj(_pd, "original_ability_scores");
            if (oas == null) { oas = new JsonObject(); _pd["original_ability_scores"] = oas; }
            foreach (var key in AbilityKeys)
            {
                if (!_abil.TryGetValue(key, out var abox)) continue;   // 欄が無い（構築に失敗した）場合は触らない
                if (!double.TryParse(abox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv)) return Fail(key, I18n.T("type.number"));
                oas[key] = dv;
            }

            // 身体部位: 表の各行を対応する部位オブジェクトへ反映（列1=損傷,2=段階,3=状態,4=説明）。
            var bp = J.Obj(_pd, "body_parts");
            if (_bodyGrid is { IsDisposed: false, IsCurrentCellInEditMode: true }) _bodyGrid.EndEdit();   // 入力途中のセル（Ctrl+S）
            if (bp != null)
                foreach (DataGridViewRow r in _bodyGrid.Rows)
                {
                    string part = r.Cells[0].Tag as string;   // 行に保持した内部キー
                    if (part == null || bp[part] is not JsonObject po) continue;
                    if (!long.TryParse(Cell(r, 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out long inj)) return Fail(I18n.T("player.injuryOf", part), I18n.T("type.integer"));
                    po["injury"] = inj;
                    po["stage"] = Cell(r, 2);
                    po["state"] = Cell(r, 3);
                    po["description"] = Cell(r, 4);
                }

            // 装備: コンボの選択をアイテムID(なし=スロットのキーを持たせない)として反映。
            // 未装備スロットを null キーで増やすと、装備なしの元データ（空辞書 {}）と差分が出る。
            // 値があるスロットだけキーを持たせ、無ければキーを削除して元データと同一に保つ。
            CommitEquipments();

            // 生涯ログ: グリッドの行内容を life_log 配列へ反映。
            if (_lifeLog != null) _pd["life_log"] = _lifeLog.ToArray();

            // エリア履歴: グリッドの行内容を area_history 辞書へ反映。
            if (_areaHistory != null) _pd["area_history"] = _areaHistory.ToObject();

            return true;
        }

        private readonly Dictionary<string, TextBox> _descs = new();   // 説明欄(キー→欄)

        // ---------------- 各セクション ----------------
        // player_data 全体を生 JSON で直接編集するボタン。OK なら差し替えてタブを再構築する。
        private Control BuildJsonEdit()
        {
            var flow = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(4) };
            var btn = new Button { Text = I18n.T("btn.editJsonDirect"), AutoSize = true, Margin = new Padding(4) };
            btn.Click += (_, _) =>
            {
                if (!Apply()) return;   // 表示中の編集を反映してから開く
                using var d = new JsonEditDialog(I18n.T("title.editField", "player_data"), _pd);
                if (d.ShowDialog(this) != DialogResult.OK) return;
                if (d.ResultNode is not JsonObject obj)
                {
                    // player_data はオブジェクトでなければセーブが壊れるため差し替えを拒否する。
                    MessageBox.Show(this, I18n.T("msg.jsonNotObject", "player_data"), I18n.T("title.error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
                _root["player_data"] = obj;
                // Bind() はこのボタンごとタブを作り直すため、クリック処理が終わってから行う
                // （実行中のボタンを破棄すると破棄済みハンドルへ処理が戻って落ちる）。
                var root = _root; var path = _filePath;
                Ui.Defer(this, () => Bind(root, path));   // 差し替え後のデータでUIを再構築
            };
            flow.Controls.Add(btn);
            return flow;
        }

        // 基本値セクション。BasicSpec の各項目を1行ずつ生成し、位置系(ComboKeys)はプルダウンにする。
        private GroupBox BuildBasic()
        {
            var g = Group(I18n.T("player.group.basic"), 440);
            var t = Grid(2);
            int row = 0;
            foreach (var (key, label, _) in BasicSpec)
            {
                t.Controls.Add(L(I18n.T(label)), 0, row);
                if (ComboKeys.Contains(key))
                {
                    // current_area: エリア一覧 / current_node: 現在エリアのノード一覧 /
                    // location: 現在エリアの施設一覧(NPCのcurrent_locationと同様、入口/出口/区画は除外)。
                    string curVal = ValAsText(key);
                    string curArea = ValAsText("current_area");
                    var cb = key switch
                    {
                        "current_area" => AreaComboHelper.MakeAreaCombo(_areas, curVal),
                        "location" => AreaComboHelper.MakeFacilityCombo(_areas, curArea, curVal),
                        _ => AreaComboHelper.MakeNodeCombo(_areas, curArea, curVal),
                    };
                    cb.Dock = DockStyle.Fill;
                    t.Controls.Add(cb, 1, row); _combos[key] = cb;
                }
                else
                {
                    var tb = new TextBox { Dock = DockStyle.Fill, Text = ValAsText(key) };
                    t.Controls.Add(tb, 1, row); _basic[key] = tb;
                }
                row++;
            }
            // 体力（physical_integrity）の目安。上限はレベルで決まり（100 は既定値で、遊んで到達する値ではない）、
            // 依頼は体力が上限の半分より多いときしか受けられない。
            var hint = new Label { AutoSize = true, ForeColor = SystemColors.GrayText, Padding = new Padding(2, 4, 2, 4), MaximumSize = new Size(420, 0) };
            t.Controls.Add(hint, 0, row); t.SetColumnSpan(hint, 2);
            void UpdateHint()
            {
                long Read(string k) => _basic.TryGetValue(k, out var tb) && long.TryParse(tb.Text.Trim(), out long v) ? v : -1;
                long lv = Read("experience_level"), max = Read("max_physical_integrity"), cur = Read("physical_integrity");
                if (lv < 1) { hint.Text = ""; return; }
                int est = EstimateMaxStamina(lv);
                var lines = new List<string> { I18n.T("player.staminaHint", lv, est) };
                bool off = max >= 0 && Math.Abs(max - est) > Math.Max(3, est / 4);
                if (off) lines.Add(I18n.T("player.staminaHint.off", max));
                if (max > 0 && cur >= 0 && cur * 2 <= max) lines.Add(I18n.T("player.staminaHint.tired", cur, max));
                hint.Text = string.Join("\n", lines);
                hint.ForeColor = off || lines.Count > 1 ? Color.DarkGoldenrod : SystemColors.GrayText;
            }
            foreach (var k in new[] { "experience_level", "max_physical_integrity", "physical_integrity" })
                if (_basic.TryGetValue(k, out var tb)) tb.TextChanged += (_, _) => UpdateHint();
            UpdateHint();
            g.Controls.Add(t);
            return g;
        }

        // レベルに対する体力上限の目安。ゲームの get_max_physical_integrity の実測値（ModLoader GAME.md §2.19）を
        // 線形に補間し、範囲外は端の傾きで延ばす。式そのものは分かっていないため目安として出す。
        private static readonly (int lv, int max)[] StaminaSamples =
        { (1, 10), (5, 11), (8, 12), (15, 15), (22, 19), (25, 22), (30, 26), (41, 34), (49, 39), (50, 40), (55, 42), (58, 43), (73, 50) };

        internal static int EstimateMaxStamina(long level)
        {
            var s = StaminaSamples;
            if (level <= s[0].lv) return s[0].max;
            int i = 1;
            while (i < s.Length - 1 && level > s[i].lv) i++;
            var (l0, m0) = s[i - 1]; var (l1, m1) = s[i];
            return (int)Math.Round(m0 + (double)(m1 - m0) * (level - l0) / (l1 - l0));
        }

        // 説明3項目（プロフィール/性格/外見）の複数行リサイズ欄。
        private GroupBox BuildDescriptions()
        {
            var g = new GroupBox { Text = I18n.T("player.group.descriptions"), AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = new Padding(4), Padding = new Padding(8) };
            var t = Grid(1);
            int row = 0;
            foreach (var (key, label) in new[] { ("profile", "player.desc.profile"), ("personality", "player.desc.personality"), ("look_description", "player.desc.look") })
            {
                t.Controls.Add(L(I18n.T(label)), 0, row++);
                var rtb = new ResizableTextBox(520, 90) { Dock = DockStyle.Top, Margin = new Padding(3, 3, 3, 8) };
                rtb.Value = J.Str(_pd, key);   // LF 単独の改行を CRLF に直して表示する
                t.Controls.Add(rtb, 0, row++); _descs[key] = rtb.Box;
            }
            g.Controls.Add(t);
            return g;
        }

        // キャラクター画像（顔＋立ち絵3種）。NPCタブと共通の NpcImagePanel を使う。
        // 画像は worlds/{スロット}/characters/{プレイヤー名}/ から読み込む。
        private GroupBox BuildImages()
        {
            var g = new GroupBox { Text = I18n.T("player.group.images"), AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Width = 760, Margin = new Padding(4), Padding = new Padding(8) };
            _imagePanel.Dock = DockStyle.Top;
            g.Controls.Add(_imagePanel);
            string name = J.Str(_pd, "name");
            string charDir = _worldDir != null && !string.IsNullOrEmpty(name)
                ? SafePath.GameDir(Path.Combine(_worldDir, "characters"), name)
                : null;
            _imagePanel.LoadImages(charDir != null && Directory.Exists(charDir) ? charDir : null);
            return g;
        }

        // 基礎能力値6項目（original_ability_scores）。小数のまま編集する。
        private GroupBox BuildAbilities()
        {
            var g = Group(I18n.T("player.group.abilities"), 230);
            var t = Grid(2);
            int row = 0;
            var oas = J.Obj(_pd, "original_ability_scores");
            foreach (var key in AbilityKeys)
            {
                t.Controls.Add(L($"{I18n.T("ability." + key)} ({key})"), 0, row);
                var tb = new TextBox { Width = 100, Text = J.Dbl(oas, key).ToString(CultureInfo.InvariantCulture) };
                t.Controls.Add(tb, 1, row); _abil[key] = tb; row++;
            }
            g.Controls.Add(t);
            return g;
        }

        // 身体部位の表。6行固定（追加/削除不可）。1列目に内部キーを Tag で保持し読み取り専用にする。
        private GroupBox BuildBody()
        {
            var g = Group(I18n.T("player.group.body"), 250);
            _bodyGrid = new DataGridView
            {
                Dock = DockStyle.Top,
                Height = 200,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                RowHeadersVisible = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            };
            _bodyGrid.Columns.Add(Col(I18n.T("player.bodyCol.part"), true));
            _bodyGrid.Columns.Add(Col(I18n.T("player.bodyCol.injury"), false));
            _bodyGrid.Columns.Add(Col(I18n.T("player.bodyCol.stage"), false));
            _bodyGrid.Columns.Add(Col(I18n.T("player.bodyCol.state"), false));
            _bodyGrid.Columns.Add(Col(I18n.T("player.bodyCol.description"), false));
            var bp = J.Obj(_pd, "body_parts");
            foreach (var key in BodyKeys)
            {
                var po = bp != null ? bp[key] as JsonObject : null;
                if (po == null) continue;
                int idx = _bodyGrid.Rows.Add(I18n.T("player.body." + key), J.Int(po, "injury").ToString(), J.Str(po, "stage"), J.Str(po, "state"), J.Str(po, "description"));
                _bodyGrid.Rows[idx].Cells[0].Tag = key;          // 内部キーを保持
                _bodyGrid.Rows[idx].Cells[0].ReadOnly = true;
            }
            g.Controls.Add(_bodyGrid);
            return g;
        }

        // スキル一覧。skills はスキル名をキーにした辞書。一覧＋追加/編集/削除は NPC と共通の
        // SkillListPanel に委譲する（辞書を直接書き換えるため別途 Apply 不要＝即反映）。
        private GroupBox BuildSkills()
        {
            var g = Group(I18n.T("player.group.skills"), 200);
            _skillPanel = new SkillListPanel { Dock = DockStyle.Top };
            _skillPanel.Bind(EnsureObj("skills"));   // 無ければ作る（追加操作の受け皿）
            g.Controls.Add(_skillPanel);
            return g;
        }

        // 特性一覧。追加は最小テンプレを足し、編集/削除は選択行に対して JSON ダイアログ等で行う。
        // 配列を直接書き換えるため別途 Apply 不要（即反映）。
        private GroupBox BuildTraits()
        {
            var g = Group(I18n.T("player.group.traits"), 190);
            _traitList = new ListBox { Dock = DockStyle.Top, Height = 100 };
            RefreshTraits();
            var bar = ButtonBar(
                (I18n.T("btn.add"), () => { EnsureArr("traits").Add(new JsonObject { ["name"] = I18n.T("player.newTrait"), ["description"] = "", ["severity"] = 0 }); RefreshTraits(); }
            ),
                (I18n.T("btn.edit"), () => EditListItem(_traitList, J.Arr(_pd, "traits"), RefreshTraits)),
                (I18n.T("btn.delete"), () => RemoveListItem(_traitList, J.Arr(_pd, "traits"), RefreshTraits)));
            g.Controls.Add(bar); g.Controls.Add(_traitList);
            return g;
        }

        // インベントリ（グリッド式）＋装備コンボ。
        // グリッドはゲーム同様の格子にアイテムを配置し、ドラッグで移動/入れ替え、ダブルクリックで編集する。
        // 追加/削除はグリッド外のボタンで行い（v1 スコープ外の機能を維持）、選択は単一クリックで行う。
        private GroupBox BuildInventoryAndEquip()
        {
            // 倉庫付き InventoryPanel と装備コンボの合計高は可変なので、中身に追従する AutoSize 枠にする
            // （固定高だと下端の装備コンボが見切れる）。
            var g = new GroupBox { Text = I18n.T("player.group.invEquip"), AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Width = 760, Margin = new Padding(4), Padding = new Padding(8) };

            // インベントリは NPC と共通の InventoryPanel（グリッド＋追加/編集/削除）。
            // プレイヤーのみアイテム倉庫を併設する（NPC では無効）。
            // 変更時は装備コンボを作り直す（削除したアイテムを装備していた場合の追従）。
            _invPanel = new InventoryPanel(warehouseEnabled: true) { Dock = DockStyle.Top };
            // item の採番をセーブの index.item と同期させる（インベントリ内 最大+1 ではゲームの採番と衝突する）。
            _invPanel.SaveRootProvider = () => _root;
            _invPanel.EquipOwner = ModLoaderLink.PlayerOwner(_root);   // 装備欄 MOD の控えでの持ち主（主人公は名前）
            _invPanel.EquipAlways = true;   // 装備が無くても装備欄を出す（所持品から装備できるように）
            // インベントリを操作すると装備コンボを作り直すが、その復元元はモデル（_pd["equipments"]）。
            // 先に現在の選択をモデルへ書いておかないと、まだ Apply() していない装備変更が
            // 無言で元の値へ巻き戻る。
            _invPanel.InventoryChanged += () => { CommitEquipments(); RefreshEquipCombos(); };
            // 装備欄（MOD）の操作で本体の装備を選び直したら、武器・防具の欄をモデルから作り直す
            //（InventoryChanged の書き戻しより先に走るので、古い選択で上書きされない）。
            _invPanel.EquipmentsChanged += RefreshEquipCombos;
            // 個別倉庫(item\{world}\{char})の場所決定にワールド名（_worldDir 末尾）とキャラ名（player_data.name）を渡す。
            string worldName = string.IsNullOrEmpty(_worldDir) ? null : Path.GetFileName(_worldDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            _invPanel.Bind(EnsureObj("inventory"), worldName, J.Str(_pd, "name"));   // 無ければ作る（追加操作の受け皿）

            var eqPanel = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = 2, AutoSize = true, Padding = new Padding(0, 6, 0, 0) };
            eqPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120));
            eqPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            eqPanel.Controls.Add(L(I18n.T("player.equip.weapon")), 0, 0);
            _cbWeapon = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
            eqPanel.Controls.Add(_cbWeapon, 1, 0);
            eqPanel.Controls.Add(L(I18n.T("player.equip.wearable")), 0, 1);
            _cbWearable = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
            eqPanel.Controls.Add(_cbWearable, 1, 1);
            RefreshEquipCombos();

            // Dock=Top は後から追加したものが上に来る（ResizableTextBox/LifeLogGrid と同規則）。
            g.Controls.Add(eqPanel);
            g.Controls.Add(_invPanel);
            return g;
        }

        // 生涯ログ(life_log)をグリッドで表示・編集する。各行は開始日/終了日/要約回数/内容。
        private GroupBox BuildLifeLog()
        {
            // グリップで高さを変えられるよう、枠はグリッド高に追従する AutoSize にする。
            var g = new GroupBox { Text = I18n.T("player.group.lifeLog"), AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Width = 760, Margin = new Padding(4), Padding = new Padding(8) };
            _lifeLog = new LifeLogGrid(250) { Dock = DockStyle.Top };
            _lifeLog.Bind(J.Arr(_pd, "life_log"));
            g.Controls.Add(_lifeLog);
            return g;
        }

        // エリア履歴(area_history)をグリッドで表示・編集する。各行は滞在日数/最終滞在/治安/実績。
        private GroupBox BuildAreaHistory()
        {
            // グリップで高さを変えられるよう、枠はグリッド高に追従する AutoSize にする。
            var g = new GroupBox { Text = I18n.T("player.group.areaHistory"), AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Width = 760, Margin = new Padding(4), Padding = new Padding(8) };
            _areaHistory = new AreaHistoryGrid(250) { Dock = DockStyle.Top };
            _areaHistory.Bind(J.Obj(_pd, "area_history"), _areas);
            g.Controls.Add(_areaHistory);
            return g;
        }

        // 構造が複雑な項目（記憶・ログ等）を JSON 編集ボタンとして並べる。押すと丸ごと JSON 編集。
        private GroupBox BuildOpaque()
        {
            var g = Group(I18n.T("player.group.opaque"), 120);
            var flow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(4) };
            foreach (var key in OpaqueKeys)
            {
                string label = I18n.T("player.opaque." + key);
                var btn = new Button { Text = label, AutoSize = true, Margin = new Padding(4) };
                string k = key;
                btn.Click += (_, _) =>
                {
                    using var d = new JsonEditDialog(label, _pd.TryGetPropertyValue(k, out var cur) ? cur : null);
                    if (d.ShowDialog(this) == DialogResult.OK) _pd[k] = d.ResultNode;
                };
                flow.Controls.Add(btn);
            }
            g.Controls.Add(flow);
            return g;
        }

        // ---------------- リスト操作（一覧の再描画 / 追加・編集・削除） ----------------
        // 特性一覧を traits 配列から作り直す（名前と severity を表示）。
        private void RefreshTraits()
        {
            _traitList.Items.Clear();
            var arr = J.Arr(_pd, "traits");
            if (arr == null) return;
            foreach (var n in arr) _traitList.Items.Add(n is JsonObject o ? I18n.T("player.traitItem", J.Str(o, "name", I18n.T("label.unnamed")), J.Int(o, "severity")) : n?.ToString() ?? "null");
        }

        // 装備コンボの候補を作り直す。武器は item_type=weapon、防具は wearable のアイテムのみを候補にし、
        // 既存の装備値を選択状態にする（種別が一致しない現装備はデータ消失を防ぐため例外的に残す）。
        private void RefreshEquipCombos()
        {
            var inv = J.Obj(_pd, "inventory");
            var eq = _pd != null ? J.Obj(_pd, "equipments") : null;
            FillEquipCombo(_cbWeapon, inv, "weapon", J.Str(eq, "weapon"));
            FillEquipCombo(_cbWearable, inv, "wearable", J.Str(eq, "wearable"));
        }

        // ---------------- 小ヘルパ ----------------
        // 基本値欄の初期テキスト。整数/文字列いずれでも表示用文字列にして返す。
        private string ValAsText(string key)
        {
            if (_pd == null || !_pd.TryGetPropertyValue(key, out var n) || n is not JsonValue v) return "";
            if (v.TryGetValue<long>(out long l)) return l.ToString();
            if (v.TryGetValue<string>(out string s)) return s;
            return v.ToString();
        }

        // 指定キーの配列/辞書を取得（無ければ作って入れてから返す）。
        private JsonArray EnsureArr(string key)
        {
            var a = J.Arr(_pd, key); if (a == null) { a = new JsonArray(); _pd[key] = a; }
            return a;
        }
        private JsonObject EnsureObj(string key)
        {
            var o = J.Obj(_pd, key); if (o == null) { o = new JsonObject(); _pd[key] = o; }
            return o;
        }

        // 配列の選択要素を JSON ダイアログで編集 / 削除。辞書版も同様（キー単位）。
        private void EditListItem(ListBox lb, JsonArray arr, Action refresh)
        {
            int i = lb.SelectedIndex; if (arr == null || i < 0 || i >= arr.Count) return;
            using var d = new JsonEditDialog(I18n.T("title.editItem"), arr[i]);
            if (d.ShowDialog(this) == DialogResult.OK) { arr[i] = d.ResultNode; refresh(); }
        }
        private void RemoveListItem(ListBox lb, JsonArray arr, Action refresh)
        {
            int i = lb.SelectedIndex; if (arr == null || i < 0 || i >= arr.Count) return;
            if (MessageBox.Show(I18n.T("msg.confirmDelete"), I18n.T("title.confirm"), MessageBoxButtons.YesNo) == DialogResult.Yes) { arr.RemoveAt(i); refresh(); }
        }
        // 装備コンボの1候補。表示は "id：名前"、保持する値は id。先頭の「なし」は Id=null。
        private sealed class EquipChoice
        {
            public string Id;
            public string Label;
            public override string ToString() => Label;
        }

        // inv から item_type==type のアイテムだけを "id：名前" 候補にして詰める。先頭は「なし」。
        // current（現装備ID）が種別不一致でインベントリに存在する場合も、その項目だけは残して選択する。
        private static void FillEquipCombo(ComboBox cb, JsonObject inv, string type, string current)
        {
            cb.Items.Clear();
            cb.Items.Add(new EquipChoice { Id = null, Label = I18n.T("label.none") });
            int sel = 0;
            if (inv != null)
                foreach (var kv in inv)
                {
                    if (kv.Value is not JsonObject o) continue;
                    bool isType = string.Equals(J.Str(o, "item_type"), type, StringComparison.Ordinal);
                    bool isCurrent = kv.Key == current;
                    if (!isType && !isCurrent) continue;   // 種別不一致でも現装備は残す（データ消失防止）
                    cb.Items.Add(new EquipChoice { Id = kv.Key, Label = $"{kv.Key}：{J.Str(o, "name")}" });
                    if (isCurrent) sel = cb.Items.Count - 1;
                }
            cb.SelectedIndex = sel;
        }
        // コンボ選択をJSON値へ。「なし」(Id=null)は null、それ以外はアイテムID文字列。
        private static JsonNode ComboVal(ComboBox cb)
            => cb.SelectedItem is EquipChoice c && c.Id != null ? JsonValue.Create(c.Id) : null;

        // 装備コンボの選択をモデルへ反映する。Apply() のほか、コンボを作り直す前にも呼ぶ。
        private void CommitEquipments()
        {
            if (_pd == null || _cbWeapon == null || _cbWearable == null) return;
            var weapon = ComboVal(_cbWeapon);
            var wearable = ComboVal(_cbWearable);
            var eq = J.Obj(_pd, "equipments");
            if (eq == null && (weapon != null || wearable != null))
            { eq = new JsonObject(); _pd["equipments"] = eq; }   // 装備が付くときだけ辞書を新設
            if (eq == null) return;
            SetEquipSlot(eq, "weapon", weapon);
            SetEquipSlot(eq, "wearable", wearable);
        }

        // 装備スロットを反映する。値があればキーへ設定、なし(null)ならキー自体を削除する。
        // （未装備を null キーとして残すと、装備なしの元データ {} との差分になるため。）
        private static void SetEquipSlot(JsonObject eq, string slot, JsonNode val)
        {
            if (val != null) eq[slot] = val;
            else eq.Remove(slot);
        }

        // 表セルの文字列取得（null安全）。
        private static string Cell(DataGridViewRow r, int c) => r.Cells[c].Value?.ToString() ?? "";

        // 型エラー表示（false を返す）。
        private static bool Fail(string f, string type)
        { MessageBox.Show(I18n.T("msg.typeError", f, type), I18n.T("title.typeError"), MessageBoxButtons.OK, MessageBoxIcon.Warning); return false; }

        // --- UI 部品ファクトリ ---
        // 固定幅760・固定高のグループ枠（Dock=Top で実幅は窓に追従）。
        private static GroupBox Group(string title, int height)
            => new() { Text = title, AutoSize = false, Width = 760, Height = height, Margin = new Padding(4), Padding = new Padding(8) };
        // ラベル。
        private static Label L(string t) => new() { Text = t, AutoSize = true, Anchor = AnchorStyles.Left, Padding = new Padding(2, 6, 4, 0) };
        // 表の列（読み取り専用指定可）。
        private static DataGridViewTextBoxColumn Col(string h, bool ro) => new() { HeaderText = h, ReadOnly = ro };
        // ラベル+入力の表。cols=2 はラベル列固定、1 は単一列。いずれも右側はウィンドウ幅に追従。
        private TableLayoutPanel Grid(int cols)
        {
            var t = new TableLayoutPanel { Dock = DockStyle.Top, ColumnCount = cols == 2 ? 2 : 1, AutoSize = true, Padding = new Padding(6) };
            if (cols == 2) { t.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 160)); t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); }
            else t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            return t;
        }
        // (ラベル,処理) の並びからボタン列を作る。
        private FlowLayoutPanel ButtonBar(params (string text, Action act)[] btns)
        {
            var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 4, 0, 4) };
            foreach (var (text, act) in btns)
            {
                var b = new Button { Text = text, Width = 70, Margin = new Padding(2) };
                b.Click += (_, _) => act();
                bar.Controls.Add(b);
            }
            return bar;
        }

        // 通常の TableLayoutPanel(AutoScroll)は、どこかの欄にフォーカスが残ったまま別の場所へマウスを
        // 動かしただけで、WinForms内部がフォーカス中コントロールを可視範囲へ強制スクロールし直すことがある
        // （ScrollControlIntoView。protected だが virtual ではないため上書きできず、OnLayout 経由でもない）。
        // このタブは基本値欄（先頭付近）にフォーカスを残したままインベントリ等を操作することが多く、
        // マウスを乗せるだけで先頭に戻されてしまうため、スクロールバー/ホイール以外での位置変化を巻き戻す。
        internal sealed class NonJumpingScrollPanel : TableLayoutPanel
        {
            private Point _desired;
            private const int WM_VSCROLL = 0x0115, WM_HSCROLL = 0x0114, WM_MOUSEWHEEL = 0x020A;

            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                if (m.Msg == WM_VSCROLL || m.Msg == WM_HSCROLL || m.Msg == WM_MOUSEWHEEL)
                    _desired = AutoScrollPosition;
                else if (AutoScrollPosition != _desired)
                    AutoScrollPosition = new Point(-_desired.X, -_desired.Y);
            }
        }
    }
}
