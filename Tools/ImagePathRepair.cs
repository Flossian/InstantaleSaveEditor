// 立ち絵のパス（image_src）の張り替え。
//
// image_src は書いた PC の絶対パスで入っているため、別の PC で作られた世界を持ってくると
// 他人のユーザーフォルダを指したまま画像が見つからない（パーティ欄の顔が白い枠になる等）。
// ゲーム自身は、その人物に話しかけたとき（会話の始まり）に手元の場所へ繋ぎ直すだけで、
// 読み込み時にまとめて直すことはしない。ここでは全 NPC とプレイヤーをまとめて張り替える。
//
// 張り替え先は、まず開いている世界の中（元のパスの「\worlds\{スロット}\」より後ろをこの世界のフォルダへ繋いだもの、
// 次に characters\{名前}\ の同じファイル名）。それでも無いときだけ、元のスロット名の世界（「\worlds\」より後ろを
// 手元の worlds フォルダへ繋いだもの）を見る。先に元のスロット名を見ると、同じ名前の別の世界が手元にあるとき、
// そこにいる同じ名前の人の画像を選んでしまう。
// どちらも無いパスは書き換えない（存在しないパスを別の存在しないパスに変えても意味がないため）。
using System.Text.Json.Nodes;

namespace InstantaleSaveEditor
{
    internal static class ImagePathRepair
    {
        public readonly record struct Result(int Fixed, int Unresolved, int Characters);

        // worldDir: 手元の worlds\{スロット}\（WorldTab.ResolveWorldDir の結果）。
        public static Result Run(JsonObject root, string worldDir)
        {
            int fixedCount = 0, unresolved = 0, chars = 0;
            if (root == null || string.IsNullOrEmpty(worldDir)) return new Result(0, 0, 0);

            void Repair(JsonObject character)
            {
                if (character == null) return;
                string name = J.Str(character, "name");
                int before = fixedCount;
                switch (character["image_src"])
                {
                    case JsonObject src:
                        foreach (var key in src.Select(p => p.Key).ToList())
                            if (Fix(src[key], name) is string np) { src[key] = np; fixedCount++; }
                        break;
                    case JsonValue v:
                        if (Fix(v, name) is string single) { character["image_src"] = single; fixedCount++; }
                        break;
                }
                if (fixedCount > before) chars++;
            }

            // 張り替え先のパス。張り替え不要・見つからないときは null（見つからないものは unresolved に数える）。
            string Fix(JsonNode node, string name)
            {
                if (node is not JsonValue v || !v.TryGetValue<string>(out var path) || string.IsNullOrEmpty(path)) return null;
                if (!Path.IsPathRooted(path) || File.Exists(path)) return null;
                string candidate = LocalPath(path, worldDir, name);
                if (candidate == null) unresolved++;
                return candidate;
            }

            if (J.Obj(root, "npcs") is JsonObject npcs)
                foreach (var kv in npcs) Repair(kv.Value as JsonObject);
            Repair(J.Obj(root, "player_data"));
            return new Result(fixedCount, unresolved, chars);
        }

        // 手元に無い画像のパス path を、手元で見つかるファイルへ読み替える。見つからなければ null。
        // 探す順: この世界のフォルダ（「\worlds\{スロット}\」より後ろ）→ この世界の characters\{名前}\ の同じファイル名
        // → 元のスロット名の世界（「\worlds\」より後ろを手元の worlds へ）。
        public static string LocalPath(string path, string worldDir, string name)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(worldDir)) return null;
            string worldsRoot = Path.GetDirectoryName(worldDir);
            string norm = path.Replace('/', '\\');
            int i = norm.IndexOf(@"\worlds\", StringComparison.OrdinalIgnoreCase);
            string tail = i >= 0 ? norm.Substring(i + 8) : null;   // {スロット}\characters\…
            string Existing(string root, string rel)
            {
                string c = rel == null ? null : SafePath.ResolveUnder(root, rel);
                return c != null && File.Exists(c) ? c : null;
            }
            int slash = tail?.IndexOf('\\') ?? -1;
            return (slash > 0 ? Existing(worldDir, tail[(slash + 1)..]) : null)
                ?? (string.IsNullOrEmpty(name) ? null
                    : Existing(SafePath.GameDir(Path.Combine(worldDir, "characters"), name), Path.GetFileName(norm)))
                ?? (worldsRoot != null ? Existing(worldsRoot, tail) : null);
        }
    }
}
