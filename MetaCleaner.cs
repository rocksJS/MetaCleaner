using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace MetaCleaner
{
    public static class Cleaner
    {
        // Возвращает количество удалённых байт (0 — метаданных не найдено).
        public static long Clean(string path, bool makeBackup)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext != ".mp3" && ext != ".wav")
                throw new NotSupportedException("поддерживаются только .mp3 и .wav");

            byte[] data = File.ReadAllBytes(path);
            byte[] cleaned = ext == ".wav" ? CleanWav(data) : CleanMp3(data);
            if (cleaned == null) return 0;

            ReplaceFileBytes(path, cleaned, makeBackup);
            return (long)data.Length - cleaned.Length;
        }

        // Вшивает обложку (JPG/PNG) в MP3: тег ID3v2.3 с кадром APIC.
        // Возвращает изменение размера файла в байтах.
        public static long SetCover(string path, byte[] imageBytes, string mimeType, bool makeBackup)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext != ".mp3")
                throw new NotSupportedException("обложка поддерживается только для .mp3");
            if (imageBytes == null || imageBytes.Length == 0)
                throw new ArgumentException("пустое изображение");
            if (string.IsNullOrEmpty(mimeType)) mimeType = "image/jpeg";

            byte[] tag = BuildId3CoverTag(imageBytes, mimeType);
            byte[] data = File.ReadAllBytes(path);
            byte[] result = SetMp3Cover(data, tag);
            ReplaceFileBytes(path, result, makeBackup);
            return (long)result.Length - data.Length;
        }

        private static void ReplaceFileBytes(string path, byte[] newBytes, bool makeBackup)
        {
            if (makeBackup)
            {
                string bak = path + ".bak";
                if (!File.Exists(bak)) File.Copy(path, bak);
            }

            FileAttributes attrs = File.GetAttributes(path);
            bool wasReadOnly = (attrs & FileAttributes.ReadOnly) != 0;
            if (wasReadOnly) File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);

            string tmp = path + ".metaclean.tmp";
            try
            {
                File.WriteAllBytes(tmp, newBytes);
                try
                {
                    File.Replace(tmp, path, null);
                }
                catch
                {
                    if (!File.Exists(tmp)) throw;
                    File.Delete(path);
                    File.Move(tmp, path);
                }
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
            finally
            {
                if (wasReadOnly)
                {
                    try { File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly); }
                    catch { }
                }
            }
        }

        // ---------- Обложка (ID3v2.3 APIC) ----------

        private static byte[] BuildId3CoverTag(byte[] image, string mime)
        {
            byte[] mimeBytes = Encoding.ASCII.GetBytes(mime);
            int bodyLen = 1 + mimeBytes.Length + 1 + 1 + 1 + image.Length;
            int frameLen = 10 + bodyLen;
            if (frameLen > 0x0FFFFFFF)
                throw new InvalidDataException("слишком большое изображение для ID3-тега");

            byte[] tag = new byte[10 + frameLen];
            // Заголовок ID3v2.3
            tag[0] = (byte)'I';
            tag[1] = (byte)'D';
            tag[2] = (byte)'3';
            tag[3] = 3;
            tag[4] = 0;
            tag[5] = 0;
            tag[6] = (byte)((frameLen >> 21) & 0x7F);
            tag[7] = (byte)((frameLen >> 14) & 0x7F);
            tag[8] = (byte)((frameLen >> 7) & 0x7F);
            tag[9] = (byte)(frameLen & 0x7F);

            int p = 10;
            // Заголовок кадра APIC
            tag[p] = (byte)'A';
            tag[p + 1] = (byte)'P';
            tag[p + 2] = (byte)'I';
            tag[p + 3] = (byte)'C';
            tag[p + 4] = (byte)((bodyLen >> 24) & 0xFF);
            tag[p + 5] = (byte)((bodyLen >> 16) & 0xFF);
            tag[p + 6] = (byte)((bodyLen >> 8) & 0xFF);
            tag[p + 7] = (byte)(bodyLen & 0xFF);
            // flags = 0, 0
            p += 10;

            tag[p++] = 0; // кодировка ISO-8859-1
            Buffer.BlockCopy(mimeBytes, 0, tag, p, mimeBytes.Length);
            p += mimeBytes.Length;
            tag[p++] = 0; // конец MIME
            tag[p++] = 3; // тип картинки: front cover
            tag[p++] = 0; // пустое описание
            Buffer.BlockCopy(image, 0, tag, p, image.Length);
            return tag;
        }

        private static byte[] SetMp3Cover(byte[] d, byte[] tag)
        {
            int n = d.Length;
            int start = 0;
            // Пропускаем существующие ID3v2-теги в начале.
            while (start + 10 <= n &&
                   d[start] == (byte)'I' && d[start + 1] == (byte)'D' && d[start + 2] == (byte)'3')
            {
                byte flags = d[start + 5];
                int sz = ((d[start + 6] & 0x7F) << 21) |
                         ((d[start + 7] & 0x7F) << 14) |
                         ((d[start + 8] & 0x7F) << 7) |
                         (d[start + 9] & 0x7F);
                int total = 10 + sz;
                if ((flags & 0x10) != 0) total += 10;
                if (total <= 0 || start + total > n) total = n - start;
                start += total;
            }
            int firstFrame = FindFirstFrame(d, start);
            if (firstFrame > start) start = firstFrame;
            if (start >= n) throw new InvalidDataException("аудиоданные не найдены");

            byte[] outBytes = new byte[tag.Length + (n - start)];
            Buffer.BlockCopy(tag, 0, outBytes, 0, tag.Length);
            Buffer.BlockCopy(d, start, outBytes, tag.Length, n - start);
            return outBytes;
        }

        // ---------- WAV ----------

        private static bool IsWavKeepChunk(string id)
        {
            switch (id)
            {
                case "fmt ":
                case "data":
                case "fact":
                case "ds64":
                case "cue ":
                case "smpl":
                case "inst":
                case "acid":
                    return true;
            }
            return false;
        }

        private static byte[] CleanWav(byte[] d)
        {
            if (d.Length < 12 ||
                d[0] != (byte)'R' || d[1] != (byte)'I' || d[2] != (byte)'F' || d[3] != (byte)'F' ||
                d[8] != (byte)'W' || d[9] != (byte)'A' || d[10] != (byte)'V' || d[11] != (byte)'E')
                throw new InvalidDataException("некорректный WAV-файл");

            List<byte[]> chunks = new List<byte[]>();
            long total = 12;
            int pos = 12;
            bool removed = false;
            bool hasFmt = false, hasData = false;

            while (pos + 8 <= d.Length)
            {
                string id = Encoding.ASCII.GetString(d, pos, 4);
                long size = (long)BitConverter.ToUInt32(d, pos + 4);
                long dataStart = pos + 8;
                long avail = d.Length - dataStart;
                bool truncated = false;
                if (size > avail)
                {
                    size = avail;
                    truncated = true;
                }
                long padded = size + (size & 1);
                if (dataStart + padded > d.Length) padded = d.Length - dataStart;

                byte[] buf = new byte[8 + padded];
                Buffer.BlockCopy(d, pos, buf, 0, 8);
                if (truncated)
                {
                    byte[] sz = BitConverter.GetBytes((uint)size);
                    Buffer.BlockCopy(sz, 0, buf, 4, 4);
                }
                Buffer.BlockCopy(d, (int)dataStart, buf, 8, (int)padded);

                if (IsWavKeepChunk(id))
                {
                    chunks.Add(buf);
                    total += buf.Length;
                    if (id == "fmt ") hasFmt = true;
                    if (id == "data") hasData = true;
                }
                else
                {
                    removed = true;
                }
                pos = (int)(dataStart + padded);
            }
            if (pos < d.Length) removed = true; // хвостовой мусор

            if (!hasFmt || !hasData)
                throw new InvalidDataException("в WAV не найдены звуковые данные");
            if (!removed) return null;

            byte[] outBytes = new byte[total];
            outBytes[0] = (byte)'R';
            outBytes[1] = (byte)'I';
            outBytes[2] = (byte)'F';
            outBytes[3] = (byte)'F';
            Buffer.BlockCopy(BitConverter.GetBytes((uint)(total - 8)), 0, outBytes, 4, 4);
            outBytes[8] = (byte)'W';
            outBytes[9] = (byte)'A';
            outBytes[10] = (byte)'V';
            outBytes[11] = (byte)'E';
            int o = 12;
            foreach (byte[] c in chunks)
            {
                Buffer.BlockCopy(c, 0, outBytes, o, c.Length);
                o += c.Length;
            }
            return outBytes;
        }

        // ---------- MP3 ----------

        private static byte[] CleanMp3(byte[] d)
        {
            int n = d.Length;
            int start = 0;

            // Срезаем ID3v2 (возможно несколько подряд).
            while (start + 10 <= n &&
                   d[start] == (byte)'I' && d[start + 1] == (byte)'D' && d[start + 2] == (byte)'3')
            {
                byte flags = d[start + 5];
                int sz = ((d[start + 6] & 0x7F) << 21) |
                         ((d[start + 7] & 0x7F) << 14) |
                         ((d[start + 8] & 0x7F) << 7) |
                         (d[start + 9] & 0x7F);
                int total = 10 + sz;
                if ((flags & 0x10) != 0) total += 10; // футер
                if (total <= 0 || start + total > n) total = n - start;
                start += total;
            }

            // Пропускаем мусор до первого валидного кадра.
            int firstFrame = FindFirstFrame(d, start);
            if (firstFrame > start) start = firstFrame;

            // Срезаем теги в конце: ID3v1, APEv2, Lyrics3v2.
            int end = n;
            while (true)
            {
                bool cut = false;

                // ID3v1
                if (end - start >= 128 &&
                    d[end - 128] == (byte)'T' && d[end - 127] == (byte)'A' && d[end - 126] == (byte)'G')
                {
                    end -= 128;
                    cut = true;
                }

                // APEv2
                if (end - start >= 32 && MatchesAscii(d, end - 32, "APETAGEX"))
                {
                    long tagSize = (long)BitConverter.ToUInt32(d, end - 32 + 12);
                    uint flags = BitConverter.ToUInt32(d, end - 32 + 20);
                    bool hasHeaderFlag = (flags & 0x80000000u) != 0;
                    long total = tagSize;
                    if (hasHeaderFlag && end - start >= tagSize + 32 &&
                        MatchesAscii(d, (int)(end - tagSize - 32), "APETAGEX"))
                        total = tagSize + 32;
                    else if (tagSize >= 32 && MatchesAscii(d, (int)(end - tagSize), "APETAGEX"))
                        total = tagSize; // на случай, если размер уже включает заголовок
                    if (total > 0 && total <= end - start)
                    {
                        end -= (int)total;
                        cut = true;
                    }
                }

                // Lyrics3v2
                if (end - start >= 15 && MatchesAscii(d, end - 9, "LYRICS200"))
                {
                    string sizeStr = Encoding.ASCII.GetString(d, end - 15, 6);
                    int lsz;
                    if (int.TryParse(sizeStr, out lsz) && lsz > 0 && lsz + 15 <= end - start)
                    {
                        end -= (lsz + 15);
                        cut = true;
                    }
                }

                if (!cut) break;
            }

            if (end <= start)
                throw new InvalidDataException("аудиоданные не найдены");
            if (start == 0 && end == n) return null;

            byte[] outBytes = new byte[end - start];
            Buffer.BlockCopy(d, start, outBytes, 0, outBytes.Length);
            return outBytes;
        }

        private static bool MatchesAscii(byte[] d, int offset, string s)
        {
            if (offset < 0 || offset + s.Length > d.Length) return false;
            for (int i = 0; i < s.Length; i++)
                if (d[offset + i] != (byte)s[i]) return false;
            return true;
        }

        private static int FindFirstFrame(byte[] d, int start)
        {
            int limit = Math.Min(d.Length - 4, start + 131072);
            int firstValid = -1;
            for (int i = start; i <= limit; i++)
            {
                if (d[i] != 0xFF || (d[i + 1] & 0xE0) != 0xE0) continue;
                int len = Mp3FrameLength(d, i);
                if (len <= 0) continue;
                if (firstValid < 0) firstValid = i;
                int next = i + len;
                if (next + 4 <= d.Length)
                {
                    if (d[next] == 0xFF && (d[next + 1] & 0xE0) == 0xE0 && Mp3FrameLength(d, next) > 0)
                        return i;
                }
                else
                {
                    return i;
                }
            }
            return firstValid >= 0 ? firstValid : start;
        }

        private static int Mp3FrameLength(byte[] d, int i)
        {
            if (i + 4 > d.Length) return -1;
            byte b1 = d[i], b2 = d[i + 1], b3 = d[i + 2];
            if (b1 != 0xFF || (b2 & 0xE0) != 0xE0) return -1;
            int version = (b2 >> 3) & 3; // 0=2.5, 1=reserved, 2=MPEG2, 3=MPEG1
            int layer = (b2 >> 1) & 3;   // 0=reserved, 1=III, 2=II, 3=I
            if (version == 1 || layer == 0) return -1;
            int brIndex = (b3 >> 4) & 0xF;
            int srIndex = (b3 >> 2) & 3;
            if (brIndex == 0 || brIndex == 15 || srIndex == 3) return -1;

            int bitrate;
            if (version == 3)
            {
                int[] t = layer == 3
                    ? new int[] { 0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448 }
                    : layer == 2
                        ? new int[] { 0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384 }
                        : new int[] { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320 };
                bitrate = t[brIndex];
            }
            else
            {
                int[] t = layer == 3
                    ? new int[] { 0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256 }
                    : layer == 2
                        ? new int[] { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160 }
                        : new int[] { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160 };
                bitrate = t[brIndex];
            }

            int[] srBase = { 44100, 48000, 32000 };
            int sr = srBase[srIndex];
            if (version == 2) sr /= 2;
            else if (version == 0) sr /= 4;
            int padding = (b3 >> 1) & 1;

            int len;
            if (layer == 3) // Layer I
                len = (12 * bitrate * 1000 / sr + padding) * 4;
            else if (layer == 2 || version == 3) // Layer II или MPEG1 Layer III
                len = 144 * bitrate * 1000 / sr + padding;
            else // MPEG2/2.5 Layer III
                len = 72 * bitrate * 1000 / sr + padding;

            if (len < 24 || len > 3000) return -1;
            return len;
        }
    }

    public class MainForm : Form
    {
        private ListView list;
        private Button btnAdd, btnRemove, btnClear, btnClean, btnCover;
        private CheckBox chkBackup;
        private Label lblTitle, lblSubtitle, lblStatus;
        private ToolTip tips;
        private HashSet<string> added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static readonly Color BgColor = Color.FromArgb(245, 247, 250);
        private static readonly Color Accent = Color.FromArgb(37, 99, 235);
        private static readonly Color AccentHover = Color.FromArgb(29, 78, 216);
        private static readonly Color TextDark = Color.FromArgb(31, 41, 55);
        private static readonly Color TextMuted = Color.FromArgb(107, 114, 128);
        private static readonly Color BorderColor = Color.FromArgb(209, 213, 219);
        private static readonly Color OkColor = Color.FromArgb(22, 163, 74);
        private static readonly Color ErrorColor = Color.FromArgb(185, 28, 28);

        public MainForm()
        {
            Text = "MetaCleaner — очистка метаданных MP3 / WAV";
            ClientSize = new Size(840, 560);
            MinimumSize = new Size(856, 540);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9F);
            BackColor = BgColor;
            AllowDrop = true;

            tips = new ToolTip();
            tips.AutoPopDelay = 8000;
            tips.InitialDelay = 400;

            lblTitle = new Label();
            lblTitle.Text = "MetaCleaner";
            lblTitle.Font = new Font("Segoe UI", 16F, FontStyle.Bold);
            lblTitle.ForeColor = TextDark;
            lblTitle.AutoSize = true;
            lblTitle.Location = new Point(20, 14);

            lblSubtitle = new Label();
            lblSubtitle.Text = "Очистка метаданных MP3 и WAV  ·  обложка для MP3";
            lblSubtitle.Font = new Font("Segoe UI", 9F);
            lblSubtitle.ForeColor = TextMuted;
            lblSubtitle.AutoSize = true;
            lblSubtitle.Location = new Point(22, 47);

            btnAdd = MakeButton("Добавить файлы…", new Point(20, 78), new Size(164, 34), true);
            btnAdd.Click += delegate { OpenFiles(); };
            tips.SetToolTip(btnAdd, "Выбрать файлы MP3 / WAV (можно несколько)");

            btnRemove = MakeButton("Убрать выбранные", new Point(192, 78), new Size(160, 34), false);
            btnRemove.Click += delegate { RemoveSelected(); };
            tips.SetToolTip(btnRemove, "Удалить выделенные строки из списка (файлы на диске не трогаются)");

            btnClear = MakeButton("Очистить список", new Point(360, 78), new Size(150, 34), false);
            btnClear.Click += delegate
            {
                list.Items.Clear();
                added.Clear();
                UpdateStatus();
            };
            tips.SetToolTip(btnClear, "Убрать все файлы из списка");

            chkBackup = new CheckBox();
            chkBackup.Text = "Резервная копия (.bak)";
            chkBackup.Font = new Font("Segoe UI", 9F);
            chkBackup.ForeColor = TextDark;
            chkBackup.BackColor = BgColor;
            chkBackup.AutoSize = false;
            chkBackup.Size = new Size(190, 26);
            chkBackup.Location = new Point(ClientSize.Width - 20 - 190, 82);
            chkBackup.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            chkBackup.TextAlign = ContentAlignment.MiddleLeft;
            tips.SetToolTip(chkBackup, "Перед изменением сохранять оригинал рядом с расширением .bak");

            list = new ListView();
            list.Location = new Point(20, 128);
            list.Size = new Size(800, 336);
            list.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            list.View = View.Details;
            list.FullRowSelect = true;
            list.MultiSelect = true;
            list.HideSelection = false;
            list.AllowDrop = true;
            list.BorderStyle = BorderStyle.FixedSingle;
            list.BackColor = Color.White;
            list.ForeColor = TextDark;
            list.Columns.Add("Файл", 440);
            list.Columns.Add("Размер", 100);
            list.Columns.Add("Результат", 240);
            list.SelectedIndexChanged += delegate { UpdateStatus(); };
            list.Resize += delegate
            {
                int w = list.ClientSize.Width - 100 - 240 - 4;
                if (w > 180) list.Columns[0].Width = w;
            };
            tips.SetToolTip(list, "Перетащите сюда файлы .mp3 / .wav или папки");

            lblStatus = new Label();
            lblStatus.Text = "Файлов: 0";
            lblStatus.Font = new Font("Segoe UI", 9F);
            lblStatus.ForeColor = TextMuted;
            lblStatus.BackColor = BgColor;
            lblStatus.Location = new Point(20, 480);
            lblStatus.Size = new Size(392, 40);
            lblStatus.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            lblStatus.AutoEllipsis = true;
            lblStatus.TextAlign = ContentAlignment.MiddleLeft;

            btnCover = MakeButton("Обложка (MP3)…", new Point(420, 480), new Size(178, 40), false);
            btnCover.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            btnCover.Click += delegate { SetCoverAll(); };
            tips.SetToolTip(btnCover, "Вшить обложку JPG/PNG в выбранные MP3-файлы (если ничего не выбрано — во все MP3 из списка). WAV пропускаются.");

            btnClean = MakeButton("Очистить метаданные", new Point(606, 480), new Size(214, 40), true);
            btnClean.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            btnClean.Click += delegate { CleanAll(); };
            tips.SetToolTip(btnClean, "Удалить метаданные из всех файлов в списке");

            Controls.Add(lblTitle);
            Controls.Add(lblSubtitle);
            Controls.Add(btnAdd);
            Controls.Add(btnRemove);
            Controls.Add(btnClear);
            Controls.Add(chkBackup);
            Controls.Add(list);
            Controls.Add(lblStatus);
            Controls.Add(btnCover);
            Controls.Add(btnClean);

            DragEnter += OnDragEnter;
            DragDrop += OnDragDrop;
            list.DragEnter += OnDragEnter;
            list.DragDrop += OnDragDrop;
        }

        private Button MakeButton(string text, Point location, Size size, bool primary)
        {
            Button b = new Button();
            b.Text = text;
            b.Location = location;
            b.Size = size;
            b.FlatStyle = FlatStyle.Flat;
            b.Font = new Font("Segoe UI", 9F, primary ? FontStyle.Bold : FontStyle.Regular);
            b.Cursor = Cursors.Hand;
            b.UseVisualStyleBackColor = false;
            if (primary)
            {
                b.BackColor = Accent;
                b.ForeColor = Color.White;
                b.FlatAppearance.BorderSize = 0;
                b.FlatAppearance.MouseOverBackColor = AccentHover;
                b.FlatAppearance.MouseDownBackColor = Color.FromArgb(30, 64, 175);
            }
            else
            {
                b.BackColor = Color.White;
                b.ForeColor = TextDark;
                b.FlatAppearance.BorderSize = 1;
                b.FlatAppearance.BorderColor = BorderColor;
                b.FlatAppearance.MouseOverBackColor = Color.FromArgb(239, 246, 255);
                b.FlatAppearance.MouseDownBackColor = Color.FromArgb(219, 234, 254);
            }
            return b;
        }

        private void OnDragEnter(object sender, DragEventArgs e)
        {
            e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        }

        private void OnDragDrop(object sender, DragEventArgs e)
        {
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files != null) AddPaths(files);
        }

        private void OpenFiles()
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Title = "Выберите файлы MP3 / WAV";
                dlg.Filter = "Аудиофайлы (*.mp3;*.wav)|*.mp3;*.wav|MP3 (*.mp3)|*.mp3|WAV (*.wav)|*.wav";
                dlg.Multiselect = true;
                if (dlg.ShowDialog(this) == DialogResult.OK) AddPaths(dlg.FileNames);
            }
        }

        private void AddPaths(string[] paths)
        {
            foreach (string p in paths)
            {
                if (Directory.Exists(p))
                {
                    try
                    {
                        foreach (string f in Directory.GetFiles(p, "*.*", SearchOption.AllDirectories))
                            AddFile(f);
                    }
                    catch { }
                }
                else
                {
                    AddFile(p);
                }
            }
            UpdateStatus();
        }

        private void AddFile(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext != ".mp3" && ext != ".wav") return;
            string full;
            try { full = Path.GetFullPath(path); }
            catch { return; }
            if (!added.Add(full)) return;

            ListViewItem it = new ListViewItem(Path.GetFileName(full));
            it.Tag = full;
            long size = 0;
            try { size = new FileInfo(full).Length; } catch { }
            it.SubItems.Add(FormatSize(size));
            it.SubItems.Add("");
            it.ToolTipText = full;
            it.UseItemStyleForSubItems = false;
            it.SubItems[2].ForeColor = Color.DimGray;
            list.Items.Add(it);
        }

        private void RemoveSelected()
        {
            foreach (ListViewItem it in list.SelectedItems)
            {
                added.Remove((string)it.Tag);
                list.Items.Remove(it);
            }
            UpdateStatus();
        }

        private void UpdateStatus()
        {
            lblStatus.Text = "Файлов: " + list.Items.Count +
                             (list.SelectedItems.Count > 0 ? "  ·  выбрано: " + list.SelectedItems.Count : "");
        }

        private static string FormatSize(long bytes)
        {
            if (bytes < 1024) return bytes + " Б";
            double kb = bytes / 1024.0;
            if (kb < 1024) return kb.ToString("0.0") + " КБ";
            return (kb / 1024.0).ToString("0.00") + " МБ";
        }

        private static string DetectImageMime(byte[] b)
        {
            if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return "image/jpeg";
            if (b.Length >= 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return "image/png";
            throw new InvalidDataException("поддерживаются только JPG и PNG");
        }

        private void SetCoverAll()
        {
            if (list.Items.Count == 0)
            {
                MessageBox.Show(this, "Сначала добавьте файлы .mp3 или .wav.", "MetaCleaner",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            List<ListViewItem> candidates = new List<ListViewItem>();
            foreach (ListViewItem it in list.SelectedItems) candidates.Add(it);
            bool selectedOnly = candidates.Count > 0;
            if (!selectedOnly)
                foreach (ListViewItem it in list.Items) candidates.Add(it);

            List<ListViewItem> targets = new List<ListViewItem>();
            int skippedWav = 0;
            foreach (ListViewItem it in candidates)
            {
                string p = (string)it.Tag;
                if (Path.GetExtension(p).Equals(".mp3", StringComparison.OrdinalIgnoreCase))
                    targets.Add(it);
                else
                    skippedWav++;
            }
            if (targets.Count == 0)
            {
                MessageBox.Show(this, "Среди выбранных файлов нет MP3.\nОбложка устанавливается только в MP3-файлы.",
                    "MetaCleaner", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            byte[] imageBytes;
            string mime;
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Title = "Выберите изображение обложки (JPG / PNG)";
                dlg.Filter = "Изображения (*.jpg;*.jpeg;*.png)|*.jpg;*.jpeg;*.png|JPEG (*.jpg;*.jpeg)|*.jpg;*.jpeg|PNG (*.png)|*.png";
                dlg.Multiselect = false;
                if (dlg.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    imageBytes = File.ReadAllBytes(dlg.FileName);
                    mime = DetectImageMime(imageBytes);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "Не удалось прочитать изображение:\n" + ex.Message, "MetaCleaner",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }
            }

            string targetText = selectedOnly
                ? "в выбранные MP3-файлы (" + targets.Count + " шт.)"
                : "во все MP3-файлы в списке (" + targets.Count + " шт.)";
            string skipNote = skippedWav > 0 ? "\nWAV-файлы будут пропущены: " + skippedWav + " шт." : "";
            DialogResult ans = MessageBox.Show(this,
                "Установить обложку " + targetText + "?" + skipNote +
                "\nСуществующие теги/обложка в MP3 будут заменены.",
                "MetaCleaner", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (ans != DialogResult.Yes) return;

            int ok = 0, errors = 0;
            bool backup = chkBackup.Checked;
            UseWaitCursor = true;
            btnClean.Enabled = false;
            btnCover.Enabled = false;

            foreach (ListViewItem it in targets)
            {
                string path = (string)it.Tag;
                try
                {
                    Cleaner.SetCover(path, imageBytes, mime, backup);
                    ok++;
                    try { it.SubItems[1].Text = FormatSize(new FileInfo(path).Length); } catch { }
                    it.SubItems[2].Text = "Обложка установлена";
                    it.SubItems[2].ForeColor = OkColor;
                }
                catch (Exception ex)
                {
                    errors++;
                    it.SubItems[2].Text = "Ошибка: " + ex.Message;
                    it.SubItems[2].ForeColor = ErrorColor;
                }
                lblStatus.Text = "Обложка: обработано " + (ok + errors) + " из " + targets.Count + "…";
                Application.DoEvents();
            }

            UseWaitCursor = false;
            btnClean.Enabled = true;
            btnCover.Enabled = true;
            lblStatus.Text = "Готово: обложка установлена (" + ok + "), ошибок " + errors +
                             (skippedWav > 0 ? ", пропущено WAV " + skippedWav : "") + ".";
            MessageBox.Show(this,
                "Готово!\n\nОбложка установлена: " + ok +
                "\nОшибок: " + errors +
                (skippedWav > 0 ? "\nПропущено WAV: " + skippedWav : ""),
                "MetaCleaner", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void CleanAll()
        {
            if (list.Items.Count == 0)
            {
                MessageBox.Show(this, "Сначала добавьте файлы .mp3 или .wav.", "MetaCleaner",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            DialogResult ans = MessageBox.Show(this,
                "Очистить метаданные в файлах (" + list.Items.Count + " шт.)?\nФайлы будут изменены на месте.",
                "MetaCleaner", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (ans != DialogResult.Yes) return;

            int cleanedCount = 0, alreadyClean = 0, errors = 0;
            long savedBytes = 0;
            bool backup = chkBackup.Checked;
            UseWaitCursor = true;
            btnClean.Enabled = false;
            btnCover.Enabled = false;

            foreach (ListViewItem it in list.Items)
            {
                string path = (string)it.Tag;
                try
                {
                    long removed = Cleaner.Clean(path, backup);
                    if (removed > 0)
                    {
                        cleanedCount++;
                        savedBytes += removed;
                        it.SubItems[2].Text = "Очищено (−" + FormatSize(removed) + ")";
                        it.SubItems[2].ForeColor = OkColor;
                    }
                    else
                    {
                        alreadyClean++;
                        it.SubItems[2].Text = "Метаданных нет";
                        it.SubItems[2].ForeColor = TextMuted;
                    }
                    try { it.SubItems[1].Text = FormatSize(new FileInfo(path).Length); } catch { }
                }
                catch (Exception ex)
                {
                    errors++;
                    it.SubItems[2].Text = "Ошибка: " + ex.Message;
                    it.SubItems[2].ForeColor = ErrorColor;
                }
                lblStatus.Text = "Обработано " + (cleanedCount + alreadyClean + errors) + " из " + list.Items.Count + "…";
                Application.DoEvents();
            }

            UseWaitCursor = false;
            btnClean.Enabled = true;
            btnCover.Enabled = true;
            lblStatus.Text = "Готово: очищено " + cleanedCount + ", без метаданных " + alreadyClean +
                             ", ошибок " + errors + ". Освобождено " + FormatSize(savedBytes) + ".";
            MessageBox.Show(this,
                "Готово!\n\nОчищено файлов: " + cleanedCount +
                "\nБез метаданных: " + alreadyClean +
                "\nОшибок: " + errors +
                "\nОсвобождено: " + FormatSize(savedBytes),
                "MetaCleaner", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    static class Program
    {
        [STAThread]
        static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }
}
