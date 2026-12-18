// 人物の画像を書き換える前の控えと、途中で失敗したときの取り消し。
// 画像はセーブの保存を待たずにその場で書き換わり、自動バックアップ（BackupManager）の対象にも入らない。
// そのため、上書きする前の画像を exe 隣の image_backup\{ワールド}\{キャラ}\ に残す。
using System.Drawing.Imaging;

namespace InstantaleSaveEditor
{
    internal static class ImageBackup
    {
        public static string RootDir =>
            Path.Combine(Path.GetDirectoryName(Environment.ProcessPath) ?? ".", "image_backup");

        // path を next の中身で上書きする前に、今のファイルを控える。控えたファイルのパスを返す。
        // ファイルが無い・中身が同じなら何もせず null。next を省くと必ず控える。
        // 控えられないときは例外のまま通し、呼び出し元に上書きさせない。
        public static string Keep(string path, byte[] next = null)
        {
            if (!File.Exists(path)) return null;
            byte[] cur = File.ReadAllBytes(path);
            if (next != null && cur.AsSpan().SequenceEqual(next)) return null;

            string dir = DirFor(Path.GetDirectoryName(path));
            Directory.CreateDirectory(dir);
            string stem = $"{DateTime.Now:yyyyMMdd_HHmmss_fff}_{Path.GetFileNameWithoutExtension(path)}", ext = Path.GetExtension(path);
            string dest = Path.Combine(dir, stem + ext);
            for (int n = 2; File.Exists(dest); n++) dest = Path.Combine(dir, $"{stem}_{n}{ext}");
            File.WriteAllBytes(dest, cur);
            return dest;
        }

        // 控えてから書く。中身が同じなら書かない。
        public static void Write(string path, byte[] bytes)
        {
            Keep(path, bytes);
            if (!SameBytes(path, bytes)) File.WriteAllBytes(path, bytes);
        }

        public static byte[] ToPng(Image img)
        {
            using var ms = new MemoryStream();
            img.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }

        public static bool SameBytes(string path, byte[] bytes)
            => File.Exists(path) && bytes.AsSpan().SequenceEqual(File.ReadAllBytes(path));

        // ...\{ワールド}\characters\{キャラ} から控えの置き場所を決める。
        private static string DirFor(string charDir)
        {
            string chara = Path.GetFileName(charDir);
            string world = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(charDir)) ?? "");
            return Path.Combine(RootDir, string.IsNullOrEmpty(world) ? "_" : world, string.IsNullOrEmpty(chara) ? "_" : chara);
        }
    }

    // ディスクの変更を、途中で失敗したときに逆順で元へ戻す。
    internal sealed class DiskUndo
    {
        private readonly Stack<Action> _steps = new();

        public void Add(Action step) => _steps.Push(step);

        // 1件でも戻せなければ false（残りは続けて戻す）。
        public bool Run()
        {
            bool ok = true;
            while (_steps.Count > 0)
                try { _steps.Pop()(); } catch { ok = false; }
            return ok;
        }
    }
}
