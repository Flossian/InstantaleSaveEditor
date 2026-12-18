// NPC選択時に look_description の直下へ差し込む画像パネル。
// 顔画像 + 立ち絵3種の表示、顔画像の取込み・矩形切り抜き指定を提供する。
// 立ち絵の「使用する」はゲームが読む reduced_color_image.png へ反映する。
namespace InstantaleSaveEditor
{
    internal sealed class NpcImagePanel : Panel
    {
        // ---------------- サイズ定数 ----------------
        private const int FaceW = 120, FaceH = 160;
        private const int StandW = 162, StandH = 324;
        private const int ColGap = 10;

        // 立ち絵の定義。インデックス0がゲーム使用ファイル(reduced_color_image.png)。
        // 末尾(ExternalIdx)は外部から取り込んだ任意画像を保持する枠。
        private static readonly string[] StandFiles =
            { "reduced_color_image.png", "pixelated_image_original.png", "no_bg_image.png", "external_image.png" };
        // 立ち絵ラベルの i18n キー（表示時に T() で解決する）。
        private static readonly string[] StandLabelKeys =
            { "npc.stand.reduced", "npc.stand.pixelated", "npc.stand.original", "npc.stand.external" };
        private static readonly int StandCount = StandFiles.Length;
        // 外部読み込み枠のインデックス（取込ボタンを持つ）。
        private static readonly int ExternalIdx = StandFiles.Length - 1;

        // 元の縮小色を退避する固定バックアップ名。縮小色枠はこれを参照する。
        internal const string BackupFile = "reduced_color_image_bk.png";

        // ---------------- ウィジェット ----------------
        // 枠は言語を変えると作り直す（拡大表示の窓の題名が登録時の文言で決まるため。RenewPb）。
        private PictureBox _pbFace = MakePb(FaceW, FaceH);
        private readonly PictureBox[] _pbStand;
        private readonly Button[] _useBtns;
        // 文言を持つ見出し・ボタンと、その i18n キー（言語の切替で Localize が入れ直す）。
        private readonly List<(Control ctl, string key)> _texts = new();

        // ---------------- 状態 ----------------
        private int _activeIdx = 0;
        // 人物の画像フォルダ（worlds\{ワールド}\characters\{名前}）。名前から決まるが、まだ無いこともある
        //（新しく作った・改名した・立ち絵がまだ作られていない人物）。ワールドのフォルダか名前が分からなければ null。
        private string _charDir;
        private bool _skip;   // 設定によるスキップ中（LoadImages 時に確定）。各枠に「読み込みスキップ中」を表示する

        public NpcImagePanel()
        {
            _pbStand = new PictureBox[StandCount];
            _useBtns = new Button[StandCount];
            for (int i = 0; i < StandCount; i++)
                _pbStand[i] = MakePb(StandW, StandH);
            _pbFace.Paint += PaintSkipNotice;
            foreach (var pb in _pbStand) pb.Paint += PaintSkipNotice;
            Height = 22 + StandH + 34 + 16;
            BackColor = SystemColors.Control;
            Padding = new Padding(8, 6, 8, 6);
            Build();
        }

        // スキップ中は画像の代わりに状態文言を枠の中央へ描く。
        private void PaintSkipNotice(object sender, PaintEventArgs e)
        {
            if (!_skip || sender is not PictureBox pb || pb.Image != null) return;
            using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            e.Graphics.DrawString(I18n.T("npc.skipLoading"), Font, SystemBrushes.GrayText, pb.ClientRectangle, fmt);
        }

        private static PictureBox MakePb(int w, int h) => new()
        {
            SizeMode = PictureBoxSizeMode.Zoom,
            Width = w, Height = h,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.FromArgb(220, 220, 220),
            Cursor = Cursors.Hand,
        };

        // 顔画像列＋立ち絵4列を横一列に並べる（収まらない分は横スクロール）。
        private void Build()
        {
            var flow = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                AutoScroll = true,
            };
            flow.Controls.Add(BuildFaceColumn());
            for (int i = 0; i < StandCount; i++)
                flow.Controls.Add(BuildStandColumn(i));
            Controls.Add(flow);
        }

        // 顔画像の列（サムネイル＋顔切り抜き・取込み・フォルダを開くボタン）。
        private Panel BuildFaceColumn()
        {
            const int btnY = 22 + FaceH + 4;          // 顔画像の直下
            int useY = 22 + StandH + 4;               // 立ち絵列の「使用する」と同じ高さ
            var p = new Panel
            {
                Width = FaceW + 4,
                Height = useY + 30,
                Margin = new Padding(0, 0, ColGap, 0),
            };
            p.Controls.Add(Texted(new Label { AutoSize = true, Location = new Point(0, 2) }, "npc.face"));
            _pbFace.Location = new Point(0, 22);
            ImageViewer.RegisterClickViewer(_pbFace, I18n.T("npc.face"));
            p.Controls.Add(_pbFace);

            // 顔画像指定は顔画像の直下。
            var btnCrop = Texted(new Button { Width = FaceW, Height = 26, Location = new Point(0, btnY) }, "npc.cropFace");
            btnCrop.Click += (_, _) => CropFace();
            p.Controls.Add(btnCrop);

            // 下部に取込み系を縦に並べ、最下段を「使用する」の高さに揃える。
            var btnImport = Texted(new Button { Width = FaceW, Height = 26, Location = new Point(0, useY - 60) }, "npc.import");
            btnImport.Click += (_, _) => ImportFace();
            p.Controls.Add(btnImport);

            var btnStandImport = Texted(new Button { Width = FaceW, Height = 26, Location = new Point(0, useY - 30) }, "npc.importStand");
            btnStandImport.Click += (_, _) => ImportExternal();
            p.Controls.Add(btnStandImport);

            var btnFolder = Texted(new Button { Width = FaceW, Height = 26, Location = new Point(0, useY) }, "npc.openFolder");
            btnFolder.Click += (_, _) => OpenCharDir();
            p.Controls.Add(btnFolder);

            return p;
        }

        // 見出し・ボタンへ文言を入れ、言語の切替で入れ直せるよう控える。
        private T Texted<T>(T ctl, string key) where T : Control
        {
            ctl.Text = I18n.T(key);
            _texts.Add((ctl, key));
            return ctl;
        }

        // 言語の切替で文言を入れ直す（この欄は WorldTab が1度だけ作って使い回すため、作るときの文言のままになる）。
        // 拡大表示の窓の題名は登録時に決まるので、画像の枠は作り直して登録し直す。
        public void Localize()
        {
            foreach (var (ctl, key) in _texts) ctl.Text = I18n.T(key);
            _pbFace = RenewPb(_pbFace, I18n.T("npc.face"));
            for (int i = 0; i < StandCount; i++)
                _pbStand[i] = RenewPb(_pbStand[i], I18n.T(StandLabelKeys[i]));
        }

        // 同じ位置・大きさ・画像の枠を作って old と差し替え、拡大表示を title で登録し直す。
        private PictureBox RenewPb(PictureBox old, string title)
        {
            var pb = MakePb(old.Width, old.Height);
            pb.Location = old.Location;
            pb.Paint += PaintSkipNotice;
            pb.Image = old.Image;   // 画像は新しい枠へ渡す（PictureBox の破棄は Image を破棄しない）
            old.Image = null;
            ImageViewer.RegisterClickViewer(pb, title);
            if (old.Parent is Control parent)
            {
                int at = parent.Controls.GetChildIndex(old);
                parent.Controls.Add(pb);
                parent.Controls.SetChildIndex(pb, at);
            }
            old.Dispose();
            return pb;
        }

        // 画像フォルダを使えるか確かめ、使えなければ理由を出して false。
        // create なら、まだ無いフォルダを作る（取込み。ゲームも画像を作るときに同じ名前のフォルダを作る）。
        // 作れないとき・作らない操作（切り抜き・切替・フォルダを開く）でフォルダが無いときは知らせる。
        private bool EnsureCharDir(bool create)
        {
            if (string.IsNullOrEmpty(_charDir))
            {
                MessageBox.Show(FindForm(), I18n.T("npc.err.noCharDir"), I18n.T("title.error"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            if (Directory.Exists(_charDir)) return true;
            if (!create)
            {
                MessageBox.Show(FindForm(), I18n.T("npc.err.charDirMissing", _charDir), I18n.T("title.error"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            try { Directory.CreateDirectory(_charDir); return true; }
            catch (Exception ex)
            {
                MessageBox.Show(FindForm(), I18n.T("npc.err.charDirCreate", _charDir) + ex.Message, I18n.T("title.error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        // 画像が収められているキャラクターフォルダをエクスプローラーで開く。
        private void OpenCharDir()
        {
            if (!EnsureCharDir(create: false)) return;
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = _charDir,
                    UseShellExecute = true,
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, I18n.T("title.error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        // 立ち絵1列分（サムネイル＋「使用する」ボタン）。
        private Panel BuildStandColumn(int idx)
        {
            const int btnY = 22 + StandH + 4;
            var p = new Panel
            {
                Width = StandW + 4,
                Height = btnY + 30,
                Margin = new Padding(0, 0, ColGap, 0),
            };
            p.Controls.Add(Texted(new Label { AutoSize = true, Location = new Point(0, 2) }, StandLabelKeys[idx]));
            _pbStand[idx].Location = new Point(0, 22);
            int cap = idx;
            ImageViewer.RegisterClickViewer(_pbStand[idx], I18n.T(StandLabelKeys[idx]));
            p.Controls.Add(_pbStand[idx]);

            var btn = Texted(new Button { Width = StandW, Height = 26, Location = new Point(0, btnY) }, "npc.use");
            // 外部読み込み列は画像が取り込まれるまで押せない（既定で無効、UpdateButtonStyles が確定させる）。
            if (idx == ExternalIdx) btn.Enabled = false;
            btn.Click += (_, _) => SetActive(cap);
            _useBtns[idx] = btn;
            p.Controls.Add(btn);

            return p;
        }

        // アクティブな立ち絵を切り替え、ボタン外観で示す。
        // idx0(縮小色)は元の reduced_color_image.png へ復元、idx1以上はその画像を反映する。
        // 反映できたときだけ使用中の表示を移す（失敗したら前の表示のまま）。
        private void SetActive(int idx)
        {
            if (!EnsureCharDir(create: false)) return;
            if (!(idx == 0 ? RestoreReducedColor() : ApplyToReducedColor(idx))) return;
            _activeIdx = idx;
            UpdateButtonStyles();
        }

        // アクティブな立ち絵の「使用する」ボタンを強調表示し、外部枠の押下可否も更新する。
        // スキップ中はアクティブ判定を行っていないため「使用する」を全て無効化する。
        private void UpdateButtonStyles()
        {
            for (int i = 0; i < StandCount; i++)
            {
                if (_useBtns[i] == null) continue;
                _useBtns[i].BackColor = i == _activeIdx ? SystemColors.Highlight : SystemColors.Control;
                _useBtns[i].ForeColor = i == _activeIdx ? SystemColors.HighlightText : SystemColors.ControlText;
                _useBtns[i].FlatStyle = i == _activeIdx ? FlatStyle.Flat : FlatStyle.Standard;
                _useBtns[i].Enabled = !_skip;
            }
            // 外部読み込み枠はプレビューに画像が読めている時だけ「使用する」を押せる。
            if (_useBtns[ExternalIdx] != null)
                _useBtns[ExternalIdx].Enabled = !_skip && _pbStand[ExternalIdx].Image != null;
        }

        // 今の reduced_color_image.png が、退避した元絵とも各立ち絵とも違うか。
        // 違えば、切替の後にゲームや MOD が描き直した絵＝新しい元絵。退避した絵の方が古い。
        private bool IsRedrawn()
        {
            string reduced = Path.Combine(_charDir, StandFiles[0]);
            string backup  = Path.Combine(_charDir, BackupFile);
            if (!File.Exists(backup) || !File.Exists(reduced)) return false;
            byte[] cur = File.ReadAllBytes(reduced);
            if (ImageBackup.SameBytes(backup, cur)) return false;
            for (int i = 1; i < StandFiles.Length; i++)
                if (ImageBackup.SameBytes(Path.Combine(_charDir, StandFiles[i]), cur)) return false;
            return true;
        }

        // reduced_color_image.png を変える前に、元の縮小色を退避する。既に退避済みなら触らない
        //（原本→ピクセル化等の連続切替で元絵を失わないため）。描き直されていたら、
        // 古い退避を image_backup へ控えてから、今の絵で退避し直す。
        private void KeepReducedColor()
        {
            string reduced = Path.Combine(_charDir, StandFiles[0]);
            string backup  = Path.Combine(_charDir, BackupFile);
            if (!File.Exists(reduced)) return;
            if (File.Exists(backup))
            {
                if (!IsRedrawn()) return;
                ImageBackup.Keep(backup);
            }
            File.Copy(reduced, backup, overwrite: true);
        }

        // 指定立ち絵を reduced_color_image.png に反映する。反映できたら true。
        private bool ApplyToReducedColor(int idx)
        {
            string reduced = Path.Combine(_charDir, StandFiles[0]);
            string source  = Path.Combine(_charDir, StandFiles[idx]);
            if (!File.Exists(source)) { MessageBox.Show(I18n.T("msg.imageNotFound"), I18n.T("title.error"), MessageBoxButtons.OK, MessageBoxIcon.Warning); return false; }
            try
            {
                KeepReducedColor();
                File.Copy(source, reduced, overwrite: true);
                // 縮小色枠はバックアップ（元の縮小色）を表示する
                LoadPb(_pbStand[0], StandDisplayPath(0));
                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(I18n.T("msg.applyFailed") + ex.Message, I18n.T("title.error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        // 縮小色「使用する」: バックアップした元の reduced_color_image.png に復元する。
        // 描き直された後なら、今の絵がそのまま新しい元絵になる（退避し直すだけ）。
        private bool RestoreReducedColor()
        {
            string reduced = Path.Combine(_charDir, StandFiles[0]);
            string backup  = Path.Combine(_charDir, BackupFile);
            if (!File.Exists(backup)) return true; // 未変更なら何もしない
            try
            {
                KeepReducedColor();
                File.Copy(backup, reduced, overwrite: true);
                LoadPb(_pbStand[0], backup);
                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(I18n.T("msg.restoreFailed") + ex.Message, I18n.T("title.error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        // 立ち絵サムネの表示元パス。縮小色(idx0)はバックアップがあればそれを参照する
        //（描き直されていたら、今の絵が元絵なのでそちらを見せる）。
        private string StandDisplayPath(int idx)
        {
            if (string.IsNullOrEmpty(_charDir)) return null;
            if (idx == 0)
            {
                string backup = Path.Combine(_charDir, BackupFile);
                string reduced = Path.Combine(_charDir, StandFiles[0]);
                try { return File.Exists(backup) && !IsRedrawn() ? backup : reduced; }
                catch { return backup; }   // 読めないときは退避した絵を見せる
            }
            return Path.Combine(_charDir, StandFiles[idx]);
        }

        // NPC切替時: キャラクターフォルダから4枚の画像を読み込む。
        // 「使用する」の状態は即時反映済みの reduced_color_image.png から判定して復元する。
        // 設定でスキップ中は読み込まず、各枠に状態文言を表示する（設定変更は次の選択から反映）。
        // charDir はまだ無いフォルダでもよい（取込みのときに作る）。分からなければ null。
        public void LoadImages(string charDir)
        {
            _charDir = charDir;
            _skip = Settings.Current.SkipNpcImageLoading;
            LoadPb(_pbFace, !_skip && charDir != null ? Path.Combine(charDir, "face_image.png") : null);
            for (int i = 0; i < StandCount; i++)
                LoadPb(_pbStand[i], _skip ? null : StandDisplayPath(i));
            _activeIdx = _skip ? 0 : DetectActiveIndex();
            UpdateButtonStyles();
            _pbFace.Invalidate();
            foreach (var pb in _pbStand) pb.Invalidate();
        }

        // 現在 reduced_color_image.png に反映されている立ち絵のインデックスを判定する。
        // バックアップが無い（未変更）なら 0。実体を立ち絵ファイルとバイト比較して一致する枠を返す。
        private int DetectActiveIndex()
        {
            if (string.IsNullOrEmpty(_charDir)) return 0;
            string reduced = Path.Combine(_charDir, "reduced_color_image.png");
            string backup  = Path.Combine(_charDir, BackupFile);
            if (!File.Exists(backup) || !File.Exists(reduced)) return 0;
            try
            {
                byte[] cur = File.ReadAllBytes(reduced);
                for (int i = 1; i < StandFiles.Length; i++)   // idx0(縮小色)は比較不要
                {
                    string p = Path.Combine(_charDir, StandFiles[i]);
                    if (File.Exists(p) && cur.AsSpan().SequenceEqual(File.ReadAllBytes(p))) return i;
                }
            }
            catch { }
            return 0;
        }

        // ファイルをバイト列経由で読み込み、GDI+ のファイルロックを回避する。
        // ファイルを掴まずに画像を読む。Image.FromFile / new Bitmap(path) は Image を破棄するまで
        // ファイルをロックするため、同じファイルへの保存（取込元＝取込先、顔切抜きの上書き）が失敗する。
        private static Image LoadUnlocked(string path) => Image.FromStream(new MemoryStream(File.ReadAllBytes(path)));

        private static void LoadPb(PictureBox pb, string path)
        {
            pb.Image?.Dispose();
            pb.Image = null;
            if (path == null || !File.Exists(path)) return;
            try { pb.Image = Image.FromStream(new MemoryStream(File.ReadAllBytes(path))); }
            catch { }
        }

        // 顔画像「取込」: 指定画像を PNG 変換して face_image.png へ保存し、表示を更新する。
        private void ImportFace()
        {
            if (string.IsNullOrEmpty(_charDir)) { EnsureCharDir(create: false); return; }   // 理由を出すだけ
            using var dlg = new OpenFileDialog
            {
                Title = I18n.T("npc.selectFace"),
                Filter = I18n.T("filter.image"),
            };
            if (dlg.ShowDialog() != DialogResult.OK) return;
            if (!EnsureCharDir(create: true)) return;   // 選んでからフォルダを作る（取り消したら作らない）
            string dest = Path.Combine(_charDir, "face_image.png");
            try
            {
                // Image.FromFile はファイルを掴んだままになり、取込元と取込先が同じだと保存に失敗する。
                // 他の読み込み（LoadPb 等）と同じくバイト列経由にしてロックを避ける。
                using (var img = LoadUnlocked(dlg.FileName)) ImageBackup.Write(dest, ImageBackup.ToPng(img));
                if (!_skip) LoadPb(_pbFace, dest);
            }
            catch (Exception ex)
            {
                MessageBox.Show(I18n.T("msg.importFailed") + ex.Message, I18n.T("title.error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        // 外部読み込み「取込」: 指定画像を external_image.png として取り込み、外部枠に表示する。
        // ゲームへの反映は別途その列の「使用する」で行う（取込のみではゲーム使用ファイルに触れない）。
        // 外部枠を使用中のときだけは、使用中の表示とゲームに出る絵が食い違わないよう続けて反映する
        //（反映しない選択肢は置かない。残すと前の絵がどの枠とも合わず、描き直された縮小色と見なされて
        //  次の切替で元の縮小色の退避が image_backup へ押し出されるため）。
        // 取り込んだ後は使用中の判定をやり直し、表示をゲームに出る絵に合わせる。
        private void ImportExternal()
        {
            if (string.IsNullOrEmpty(_charDir)) { EnsureCharDir(create: false); return; }   // 理由を出すだけ
            using var dlg = new OpenFileDialog
            {
                Title = I18n.T("npc.selectStand"),
                Filter = I18n.T("filter.image"),
            };
            if (dlg.ShowDialog() != DialogResult.OK) return;
            if (!EnsureCharDir(create: true)) return;   // 選んでからフォルダを作る（取り消したら作らない）
            string dest = Path.Combine(_charDir, StandFiles[ExternalIdx]);
            try
            {
                string reduced = Path.Combine(_charDir, StandFiles[0]);
                // 取り込む前に、外部枠が使用中か（今のゲームの絵が external_image.png と同じか）を見る。
                bool inUse = File.Exists(Path.Combine(_charDir, BackupFile)) && File.Exists(dest)
                             && ImageBackup.SameBytes(reduced, File.ReadAllBytes(dest));
                byte[] png;
                using (var img = LoadUnlocked(dlg.FileName)) png = ImageBackup.ToPng(img);
                ImageBackup.Write(dest, png);
                if (inUse) ImageBackup.Write(reduced, png);
                if (!_skip) LoadPb(_pbStand[ExternalIdx], dest);
            }
            catch (Exception ex)
            {
                MessageBox.Show(I18n.T("msg.importFailed") + ex.Message, I18n.T("title.error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            Redetect();   // 取込済みになったので外部枠の「使用する」も押せるようになる（スキップ中は無効のまま）
        }

        // 使用中の判定をやり直す。縮小色の枠も読み直す（ゲームの絵がどの枠とも合わなければ、
        // 今の絵を元絵として縮小色の枠に見せ、そこを使用中にする。StandDisplayPath / DetectActiveIndex と同じ規則）。
        private void Redetect()
        {
            if (!_skip)
            {
                LoadPb(_pbStand[0], StandDisplayPath(0));
                _activeIdx = DetectActiveIndex();
            }
            UpdateButtonStyles();
        }

        // 「顔画像指定」: アクティブな立ち絵から矩形を選んで切り抜き、face_image.png として保存する。
        private void CropFace()
        {
            if (!EnsureCharDir(create: false)) return;
            string src  = Path.Combine(_charDir, StandFiles[_activeIdx]);
            if (!File.Exists(src)) { MessageBox.Show(I18n.T("msg.standNotFound"), I18n.T("title.error"), MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            string dest = Path.Combine(_charDir, "face_image.png");
            try
            {
                using var srcImg = LoadUnlocked(src);   // src をロックせずに読む（dest と同一のこともある）
                using var bmp = new Bitmap(srcImg);
                using var dlg = new FaceCropDialog(bmp);
                if (dlg.ShowDialog(FindForm()) == DialogResult.OK && !dlg.CropRect.IsEmpty)
                {
                    using var crop = bmp.Clone(dlg.CropRect, bmp.PixelFormat);
                    ImageBackup.Write(dest, ImageBackup.ToPng(crop));
                    if (!_skip) LoadPb(_pbFace, dest);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(I18n.T("msg.cropSaveFailed") + ex.Message, I18n.T("title.error"), MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    // 画像上でドラッグ矩形を選択し、選択領域を CropRect として返すダイアログ。
    // 画像を原寸（スケール1:1）で表示し、スクロールで全体を確認できる。
    internal sealed class FaceCropDialog : Form
    {
        public Rectangle CropRect { get; private set; } = Rectangle.Empty;

        private readonly Bitmap _src;
        private Rectangle _sel = Rectangle.Empty;
        private Point _dragStart;
        private bool _dragging;
        private readonly Panel _canvas;

        public FaceCropDialog(Bitmap src)
        {
            _src = src;
            Text = I18n.T("npc.cropTitle");
            MinimizeBox = false; MaximizeBox = false;
            StartPosition = FormStartPosition.CenterParent;

            var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1200, 800);
            Width  = Math.Min(src.Width  + 40, area.Width  - 40);
            Height = Math.Min(src.Height + 80, area.Height - 40);

            // キャンバスは原寸サイズ。スクロールで全体を確認できる。
            _canvas = new Panel { Width = src.Width, Height = src.Height, Cursor = Cursors.Cross };
            _canvas.Paint     += OnPaint;
            _canvas.MouseDown += (_, e) => { _dragging = true; _dragStart = e.Location; _sel = Rectangle.Empty; };
            _canvas.MouseMove += (_, e) => { if (_dragging) { _sel = NormRect(_dragStart, e.Location); _canvas.Invalidate(); } };
            _canvas.MouseUp   += (_, e) => { _dragging = false; _sel = NormRect(_dragStart, e.Location); _canvas.Invalidate(); };

            var scrollArea = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
            scrollArea.Controls.Add(_canvas);

            var btnOk     = new Button { Text = I18n.T("btn.ok"),     Width = 80,  Dock = DockStyle.Right, DialogResult = DialogResult.OK };
            var btnCancel = new Button { Text = I18n.T("btn.cancel"), Width = 90, Dock = DockStyle.Right, DialogResult = DialogResult.Cancel };
            btnOk.Click += (_, _) =>
            {
                if (_sel.Width > 0 && _sel.Height > 0)
                    CropRect = Rectangle.Intersect(_sel, new Rectangle(0, 0, _src.Width, _src.Height));
            };
            var bar = new Panel { Dock = DockStyle.Bottom, Height = 40 };
            bar.Controls.Add(btnOk); bar.Controls.Add(btnCancel);

            Controls.Add(scrollArea); Controls.Add(bar);
            AcceptButton = btnOk; CancelButton = btnCancel;
        }

        // 元画像を原寸で描き、選択中の切抜き範囲を赤枠＋半透明の塗りで重ねる。
        private void OnPaint(object sender, PaintEventArgs e)
        {
            e.Graphics.DrawImageUnscaled(_src, Point.Empty);
            if (_sel.Width > 0 && _sel.Height > 0)
            {
                using var pen = new Pen(Color.Red, 2);
                e.Graphics.DrawRectangle(pen, _sel);
                using var br = new SolidBrush(Color.FromArgb(40, 255, 0, 0));
                e.Graphics.FillRectangle(br, _sel);
            }
        }

        // ドラッグの始点・終点から、左上原点・正のサイズに正規化した矩形を作る。
        private static Rectangle NormRect(Point a, Point b)
            => new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y),
                   Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y));
    }
}
