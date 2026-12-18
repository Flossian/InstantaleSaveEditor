// ワールドタブの quest / story_quest の文章欄を、クエスト作成（QuestCreator）と同じように直すための部品。
//   QuestTemplateUi … 題名・依頼主名・依頼概要・依頼主の心情の欄の右に置く「テンプレ」ボタン
//                      （templates/quests の該当値を選んで流し込む。テンプレは押すたびに読む）
//   QuestStagePanel … 舞台（quest の area：name / layout_description / locations / atomosphere）の欄
// どちらも欄（コントロール）を作るだけで、モデルへの書き込みは ObjectForm が受け持つ
// （表示した時から変わっていない欄は書き戻さない・Ctrl+S でも確定する、の決まりを ObjectForm の Track / CommitField に揃えるため）。
using System.Text.Json.Nodes;

namespace InstantaleSaveEditor
{
    internal static class QuestTemplateUi
    {
        // 「テンプレ」ボタンを付ける quest の文章欄 → (ピッカーの見出しの文言キー, テンプレから値を取り出す処理)。
        // 見出しの文言はクエスト作成画面と同じキー。
        public static readonly IReadOnlyDictionary<string, (string labelKey, Func<JsonObject, string> getter)> TextFields =
            new Dictionary<string, (string, Func<JsonObject, string>)>
            {
                ["quest_title"] = ("quest.fieldTitle", q => J.Str(q, "quest_title")),
                ["client_name"] = ("quest.clientName", q => J.Str(q, "client_name")),
                ["request_summary"] = ("quest.summary", q => J.Str(q, "request_summary")),
                ["client_statement"] = ("quest.statement", q => J.Str(q, "client_statement")),
            };

        // 「テンプレ」ボタン。押すと templates/quests を読み、選んだテンプレの値を setter へ渡す。
        public static Button MakeButton(string label, Func<JsonObject, string> getter, Action<string> setter)
        {
            var b = new Button { Text = I18n.T("quest.templateBtn"), Width = 92, Margin = new Padding(3, 2, 3, 2) };
            b.Click += (_, _) =>
            {
                if (QuestCreator.PickTemplateValue(b.FindForm(), QuestCreator.ReadTemplates(), label, getter) is string v) setter(v);
            };
            return b;
        }

        // 入力欄の右に「テンプレ」ボタンを並べた枠。
        public static Control WithButton(Control input, string label, Func<JsonObject, string> getter, Action<string> setter)
        {
            var wrap = new TableLayoutPanel { ColumnCount = 2, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Top, Margin = Padding.Empty };
            wrap.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            wrap.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
            if (input is TextBox) input.Dock = DockStyle.Fill;   // 1行の欄は枠の幅いっぱい（複数行の枠は Dock=Top のまま）
            wrap.Controls.Add(input, 0, 0);
            wrap.Controls.Add(MakeButton(label, getter, setter), 1, 0);
            return wrap;
        }
    }

    // quest の area（舞台）の欄。クエスト作成画面の「舞台（ダンジョン）」と同じ4項目を並べる。
    // 場所（locations）は「,」「、」「，」区切りの1行で見せる（QuestCreator.SplitLocations で配列へ戻す）。
    internal sealed class QuestStagePanel : TableLayoutPanel
    {
        public TextBox NameBox { get; }
        public ResizableTextBox LayoutBox { get; }
        public TextBox LocationsBox { get; }
        public ComboBox AtmosphereBox { get; }
        // 「テンプレ」で欄の内容を入れ替えた直後に呼ぶ（引数は入れ替えた欄。ObjectForm がモデルへ確定する）。
        public Action<Control> TemplateApplied { get; set; }

        // この area を専用の欄で見せられるか。オブジェクトで、4項目が（あれば）文字列・文字列の配列であること。
        // null（まだ舞台の無い story_quest）や形の違うものは今までどおり「JSON編集...」にする
        //（null の舞台を欄から作ると、ゲームが舞台を作る前に中途半端な舞台を置いてしまうため）。
        public static bool CanShow(JsonNode val)
        {
            if (val is not JsonObject o) return false;
            foreach (var k in new[] { "name", "layout_description", "atomosphere" })
                if (o[k] is JsonNode n && !IsString(n)) return false;
            if (o["locations"] is JsonNode l && !(l is JsonArray a && a.All(IsString))) return false;
            return true;
        }
        private static bool IsString(JsonNode n) => n is JsonValue v && v.TryGetValue<string>(out _);

        public QuestStagePanel(JsonObject area)
        {
            ColumnCount = 3; AutoSize = true; AutoSizeMode = AutoSizeMode.GrowAndShrink; Dock = DockStyle.Top; Margin = Padding.Empty;
            ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 140));
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
            int r = 0;

            // 行き先のエリアは別のレコード。ここを直してもそちらは変わらないことを書いておく（文言があるときだけ）。
            if (I18n.Opt("quest.stageNote") is string note)
            {
                var l = new Label { Text = note, AutoSize = true, ForeColor = Color.DimGray, Padding = new Padding(2, 4, 0, 4), MaximumSize = new Size(640, 0) };
                Controls.Add(l, 0, r); SetColumnSpan(l, 3); r++;
            }

            NameBox = new TextBox { Text = J.Str(area, "name"), Dock = DockStyle.Fill };
            AddRow(ref r, "quest.dungeonName", NameBox, q => J.Str(J.Obj(q, "area"), "name"),
                   v => { NameBox.Text = v; TemplateApplied?.Invoke(NameBox); });

            LayoutBox = new ResizableTextBox(460, 72) { Dock = DockStyle.Top, Margin = new Padding(3, 3, 3, 8) };
            LayoutBox.Value = J.Str(area, "layout_description");
            AddRow(ref r, "quest.layout", LayoutBox, q => J.Str(J.Obj(q, "area"), "layout_description"),
                   v => { LayoutBox.Value = v; TemplateApplied?.Invoke(LayoutBox.Box); });

            LocationsBox = new TextBox { Text = QuestCreator.LocationsCsv(area), Dock = DockStyle.Fill };
            AddRow(ref r, "quest.locations", LocationsBox, q => QuestCreator.LocationsCsv(J.Obj(q, "area")),
                   v => { LocationsBox.Text = v; TemplateApplied?.Invoke(LocationsBox); });

            // 雰囲気は自由入力のプルダウン。候補は既定の4種で始め、開いたときにテンプレの実値を足す（テンプレを読むのは開いたときだけ）。
            AtmosphereBox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDown, Width = 200 };
            foreach (var a in QuestCreator.AtmosphereOptions(Enumerable.Empty<QuestCreator.Template>())) AtmosphereBox.Items.Add(a);
            AtmosphereBox.Text = J.Str(area, "atomosphere");
            AtmosphereBox.DropDown += (_, _) =>
            {
                foreach (var a in QuestCreator.AtmosphereOptions(QuestCreator.ReadTemplates()))
                    if (!AtmosphereBox.Items.Contains(a)) AtmosphereBox.Items.Add(a);   // 足すだけ（欄の内容は変えない）
            };
            AddRow(ref r, "quest.atmosphere", AtmosphereBox, null, null);
        }

        // 1行（見出し / 欄 / 「テンプレ」ボタン）。getter が null なら3列目は空。
        private void AddRow(ref int r, string labelKey, Control input, Func<JsonObject, string> getter, Action<string> setter)
        {
            string label = I18n.T(labelKey);
            Controls.Add(new Label { Text = label, AutoSize = true, Padding = new Padding(2, 6, 4, 0) }, 0, r);
            Controls.Add(input, 1, r);
            if (getter != null) Controls.Add(QuestTemplateUi.MakeButton(label, getter, setter), 2, r);
            r++;
        }
    }
}
