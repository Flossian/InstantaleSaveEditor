// quest_event_log の圧縮（ツールメニューから呼ぶ）。
// ゲーム側の既知バグでこのログが際限なく肥大化するため、修正待ちの間の緩和策として
// セーブエディタ側で最新分以外を切り捨てる。
// quest_event_log は配列ではなく、"〈プレイヤーの入力〉..." で始まる区切りが連なった1本の文字列。
// 区切り単位（＝プレイヤーの入力から次の入力の直前まで）を1ターンとし、末尾側の新しいターンを残す。
//
// 区切りの中の語はゲームが訳の表に通して書く（英語のワールドは「〈Player input〉」。実データで確認）。
// 囲みの「〈」「〉」はどの言語でも同じ（ModLoader の 103_fix_eventlog_trim の SEPARATOR_FORM と同じ形）。
// そのため区切りは、ワールドの言語 → 日本語 → ほかの言語の順に探し、本文に在る最初のものを使う
// （ModLoader と同じく、別の言語で途中まで遊んだログでも日本語の区切りを拾えるように）。
using System.Linq;
using System.Text.Json.Nodes;

namespace InstantaleSaveEditor
{
    internal static class QuestEventLogCompactor
    {
        // 区切りの中の語（GameText の訳の表の原文）と囲みの形。
        private const string MarkerWord = "プレイヤーの入力";
        private const string MarkerForm = "〈{0}〉";
        // 日本語の区切り（「〈プレイヤーの入力〉」）。
        public static readonly string TurnMarker = string.Format(MarkerForm, MarkerWord);
        public const int KeepCount = 3;

        // Run の結果の種類。
        public enum Outcome
        {
            Compacted,     // 切り詰めた（戻り値 > 0）
            AlreadyShort,  // 区切りは在るが KeepCount ターン以内（何もしない）
            NoLog,         // game_variables・quest_event_log が無い、文字列でない、または空
            NoMarker,      // ログは在るが、どの言語の区切りも見つからない（切り詰められない）
        }

        // 区切りの候補（探す順）。ワールドの言語 → 日本語 → ほかのゲームの言語。重複は除く。
        public static IReadOnlyList<string> Markers(string lang)
        {
            var list = new List<string>();
            foreach (var l in new[] { lang ?? "ja", "ja" }.Concat(GameText.Languages))
            {
                string m = string.Format(MarkerForm, GameText.Tr(MarkerWord, l));
                if (!list.Contains(m)) list.Add(m);
            }
            return list;
        }

        // game_variables.quest_event_log を末尾 KeepCount ターンのみへ切り詰める。戻り値は削除したターン数。
        // 対象が無い・区切りが見つからない・既に KeepCount ターン以内なら何もせず 0 を返し、outcome で理由を知らせる
        // （区切りが見つからないときに「0 件圧縮した」と見せないため）。
        public static int Run(JsonObject root, out Outcome outcome)
        {
            outcome = Outcome.NoLog;
            var gv = J.Obj(root, "game_variables");
            if (gv == null) return 0;
            if (!gv.TryGetPropertyValue("quest_event_log", out var node) || node is not JsonValue v || !v.TryGetValue<string>(out var text))
                return 0;
            if (string.IsNullOrEmpty(text)) return 0;

            string marker = Markers(GameText.LanguageOf(root)).FirstOrDefault(m => text.Contains(m, StringComparison.Ordinal));
            if (marker == null) { outcome = Outcome.NoMarker; return 0; }

            var turns = SplitTurns(text, marker);
            if (turns.Count <= KeepCount) { outcome = Outcome.AlreadyShort; return 0; }

            int removed = turns.Count - KeepCount;
            gv["quest_event_log"] = string.Concat(turns.Skip(removed));
            outcome = Outcome.Compacted;
            return removed;
        }

        // marker の出現位置ごとに区切ってターン単位のリストにする（marker は本文に1つ以上在ること）。
        // 最初の区切りより前に文章がある場合（通常は無いはずの前置き）は、1ターン目に含めて情報を失わないようにする。
        private static List<string> SplitTurns(string text, string marker)
        {
            var indices = new List<int>();
            for (int pos = 0; (pos = text.IndexOf(marker, pos, StringComparison.Ordinal)) >= 0; pos += marker.Length)
                indices.Add(pos);

            var turns = new List<string>(indices.Count);
            for (int i = 0; i < indices.Count; i++)
            {
                int segStart = indices[i];
                int segEnd = i + 1 < indices.Count ? indices[i + 1] : text.Length;
                turns.Add(text.Substring(segStart, segEnd - segStart));
            }
            if (indices.Count > 0 && indices[0] > 0) turns[0] = text.Substring(0, indices[0]) + turns[0];
            return turns;
        }
    }
}
