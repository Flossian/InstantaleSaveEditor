// ワールドデータのクリーンアップ（ツールメニューから呼ぶ一括処理）。
// プレイ進行の痕跡を初期状態へ戻す用途:
//   - story_quests の config.status が incomplete 以外（completed 等）なら incomplete へ
//   - 全 NPC の life_log / current_log を空配列に
//   - 全 NPC の memory（記憶の要約）と knowledge を初期値に
//   - 全 NPC の relationship を初期値（player のみ）に置き換え
//   - 全 NPC の config から雇用の記録（employed_price / companion_quest_growth）を外す
// 対象はワールドデータ（world_data.json）だけ。savedata.json を開いているときも、呼び出し側が相方の
// world_data.json を読んで渡す。遊んでいるセーブを渡すと全員の記録と進み具合が消えるので、ここでも受け付けない。
// 居場所は変えない。一律に initial_location へ戻すと店から主が居なくなる世界があるため、人を選んで直す WorldFix に任せる。
// 初期値（好感度・関係・記憶の要約）はワールドの言語（GameText）で書く。
// MOD（InstantaleModLoader）が state\ に持つ世界ごとの記録はセーブの外にあり、ここでは消えない。
using System.Text.Json.Nodes;

namespace InstantaleSaveEditor
{
    internal static class WorldCleanup
    {
        // config から外す、雇用・同行で付く項目（ゲームが仲間に付ける）。
        private static readonly string[] EmploymentConfigKeys = { "employed_price", "companion_quest_growth" };

        // クリーンアップ結果の件数。
        public readonly struct Result
        {
            public readonly int Quests;   // status を incomplete に戻したストーリークエスト数
            public readonly int Npcs;      // 初期化した NPC 数
            public Result(int quests, int npcs) { Quests = quests; Npcs = npcs; }
        }

        // 遊んでいるセーブか（player_data / game_variables は savedata にだけある）。
        public static bool IsSave(JsonObject root)
            => J.Obj(root, "player_data") != null || J.Obj(root, "game_variables") != null;

        // world_data に対してクリーンアップを実行し、件数を返す。savedata を渡すと例外。
        public static Result Run(JsonObject root)
        {
            if (IsSave(root)) throw new ArgumentException("savedata は初期化しない", nameof(root));
            int quests = 0, npcs = 0;

            if (J.Obj(root, "story_quests") is JsonObject sq)
            {
                foreach (var kv in sq)
                {
                    if (kv.Value is not JsonObject q) continue;
                    var cfg = J.Obj(q, "config");
                    if (cfg == null) continue;
                    if (J.Str(cfg, "status") != "incomplete")
                    {
                        cfg["status"] = "incomplete";
                        quests++;
                    }
                }
            }

            string lang = GameText.LanguageOf(root);   // 初期値はゲームと同じくワールドの言語で書く
            if (J.Obj(root, "npcs") is JsonObject ns)
            {
                foreach (var kv in ns)
                {
                    if (kv.Value is not JsonObject npc) continue;
                    npc["life_log"] = new JsonArray();
                    npc["current_log"] = new JsonArray();
                    ResetMemory(J.Obj(npc, "memory"), lang);
                    if (npc.ContainsKey("knowledge")) npc["knowledge"] = new JsonArray();
                    npc["relationship"] = GameText.InitialRelationship(lang, affinityAsArray: true);
                    if (J.Obj(npc, "config") is JsonObject cfg)
                        foreach (var k in EmploymentConfigKeys) cfg.Remove(k);
                    npcs++;
                }
            }

            return new Result(quests, npcs);
        }

        // memory の各項目を初期値へ戻す（項目の並びは変えない。配列は空、文字列は空、brief_summary は「ゲーム開始」）。
        private static void ResetMemory(JsonObject memory, string lang)
        {
            if (memory == null) return;
            foreach (var key in memory.Select(p => p.Key).ToList())
            {
                if (key == "brief_summary") memory[key] = GameText.GameStart(lang);
                else if (memory[key] is JsonArray) memory[key] = new JsonArray();
                else if (memory[key] is JsonValue v && v.TryGetValue<string>(out _)) memory[key] = "";
            }
        }

    }
}
