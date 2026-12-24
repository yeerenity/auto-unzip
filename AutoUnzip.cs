using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace AutoUnzip
{
    internal sealed class ArchiveGroup
    {
        public string GroupKey { get; set; }
        public string EntryFile { get; set; }
        public List<string> SourceVolumes { get; set; }
        public bool IsSplit { get; set; }
        public string ErrorMessage { get; set; }
    }

    internal sealed class MainForm : Form
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        private static readonly string[] DefaultPasswords = new string[0];

        private static readonly HashSet<string> SingleArchiveExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".bz2", ".xz"
        };

        private static readonly HashSet<string> DisguisedProbeExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "", ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp",
            ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".dat", ".bin"
        };

        private static readonly Regex RxRarPart = new Regex(@"^(?<base>.+)\.part(?<num>\d+)\.rar$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RxRarOld = new Regex(@"^(?<base>.+)\.r(?<num>\d{2,})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RxZipSplit = new Regex(@"^(?<base>.+)\.z(?<num>\d{2,})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RxNumSplit = new Regex(@"^(?<base>.+?)(?<subext>\.(?:7z|zip|rar|tar))?\.(?<num>\d{3,})$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly TextBox txtLog;
        private readonly ComboBox cmbPassword;
        private readonly Button btnSavePwd;
        private readonly Button btnDelPwd;
        private readonly CheckBox chkDeleteSource;
        private readonly CheckBox chkScanSubdirs;
        private readonly CheckBox chkAutoClose;
        private readonly Label lblStatus;
        private readonly Button btnAddFiles;
        private readonly Button btnAddFolder;
        private readonly Button btnClearLog;

        private readonly object stateLock = new object();
        private readonly object pwdFileLock = new object();
        private readonly BlockingCollection<ArchiveGroup> taskQueue = new BlockingCollection<ArchiveGroup>();
        private readonly HashSet<string> activeGroupKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> initialArgPaths = new List<string>();
        private readonly List<string> savedPasswords = new List<string>();

        private volatile bool optDeleteSource = true;
        private volatile bool optScanSubdirs = false;
        private volatile bool optAutoClose = false;
        private volatile string optExtraPassword = "";

        private int activeTasks = 0;
        private int successCount = 0;
        private int failCount = 0;
        private string sevenZipPath;
        private string logFilePath;
        private readonly object logFileLock = new object();

        [STAThread]
        public static void Main(string[] args)
        {
            try
            {
                SetProcessDPIAware();
            }
            catch
            {
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm(args));
        }

        public MainForm(string[] args)
        {
            Text = "auto_unzip v2.1 - 智能套娃/分卷自动解压";
            Size = new Size(940, 620);
            MinimumSize = new Size(760, 480);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Regular, GraphicsUnit.Point);
            AllowDrop = true;

            Panel topPanel = new Panel
            {
                Dock = DockStyle.Top,
                Height = 84,
                Padding = new Padding(10, 8, 10, 6),
                BackColor = Color.FromArgb(245, 247, 250)
            };

            FlowLayoutPanel row1 = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 36,
                WrapContents = false,
                AutoScroll = false
            };

            btnAddFiles = new Button { Text = "添加文件 / 分卷...", Width = 145, Height = 30, Margin = new Padding(0, 0, 8, 0) };
            btnAddFolder = new Button { Text = "添加文件夹...", Width = 125, Height = 30, Margin = new Padding(0, 0, 12, 0) };
            chkDeleteSource = new CheckBox { Text = "解压后删除源文件", Checked = true, AutoSize = true, Margin = new Padding(0, 6, 14, 0) };
            chkScanSubdirs = new CheckBox { Text = "扫描子文件夹", Checked = false, AutoSize = true, Margin = new Padding(0, 6, 14, 0) };
            chkAutoClose = new CheckBox { Text = "完成后自动关闭", Checked = false, AutoSize = true, Margin = new Padding(0, 6, 14, 0) };
            btnClearLog = new Button { Text = "清空日志", Width = 90, Height = 30, Margin = new Padding(6, 0, 0, 0) };

            row1.Controls.Add(btnAddFiles);
            row1.Controls.Add(btnAddFolder);
            row1.Controls.Add(chkDeleteSource);
            row1.Controls.Add(chkScanSubdirs);
            row1.Controls.Add(chkAutoClose);
            row1.Controls.Add(btnClearLog);

            FlowLayoutPanel row2 = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                Height = 34,
                WrapContents = false
            };

            Label lblPwd = new Label { Text = "常用密码:", AutoSize = true, Margin = new Padding(0, 6, 6, 0) };
            cmbPassword = new ComboBox
            {
                Width = 210,
                DropDownStyle = ComboBoxStyle.DropDown,
                Margin = new Padding(0, 3, 6, 0)
            };
            btnSavePwd = new Button { Text = "保存密码", Width = 84, Height = 27, Margin = new Padding(0, 2, 6, 0) };
            btnDelPwd = new Button { Text = "删除", Width = 58, Height = 27, Margin = new Padding(0, 2, 12, 0) };
            Label lblHint = new Label
            {
                Text = "留空=自动轮询所有已保存密码；可选下拉或输入新密码后点“保存密码”",
                AutoSize = true,
                ForeColor = Color.DimGray,
                Margin = new Padding(0, 6, 0, 0)
            };

            row2.Controls.Add(lblPwd);
            row2.Controls.Add(cmbPassword);
            row2.Controls.Add(btnSavePwd);
            row2.Controls.Add(btnDelPwd);
            row2.Controls.Add(lblHint);

            topPanel.Controls.Add(row2);
            topPanel.Controls.Add(row1);

            txtLog = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                BackColor = Color.FromArgb(24, 26, 31),
                ForeColor = Color.FromArgb(228, 232, 240),
                Font = new Font("Consolas", 10F, FontStyle.Regular, GraphicsUnit.Point),
                AllowDrop = true
            };

            Panel bottomPanel = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 32,
                Padding = new Padding(10, 6, 10, 4),
                BackColor = Color.FromArgb(240, 242, 246)
            };

            lblStatus = new Label
            {
                Dock = DockStyle.Fill,
                Text = "就绪 | 等待拖入文件或文件夹",
                TextAlign = ContentAlignment.MiddleLeft
            };
            bottomPanel.Controls.Add(lblStatus);

            Controls.Add(txtLog);
            Controls.Add(topPanel);
            Controls.Add(bottomPanel);

            chkDeleteSource.CheckedChanged += delegate { optDeleteSource = chkDeleteSource.Checked; };
            chkScanSubdirs.CheckedChanged += delegate { optScanSubdirs = chkScanSubdirs.Checked; };
            chkAutoClose.CheckedChanged += delegate { optAutoClose = chkAutoClose.Checked; };
            cmbPassword.TextChanged += delegate { optExtraPassword = cmbPassword.Text.Trim(); };
            cmbPassword.SelectedIndexChanged += delegate
            {
                if (cmbPassword.SelectedItem != null)
                {
                    optExtraPassword = cmbPassword.SelectedItem.ToString().Trim();
                }
            };
            btnSavePwd.Click += OnSavePasswordClick;
            btnDelPwd.Click += OnDeletePasswordClick;

            btnAddFiles.Click += OnAddFilesClick;
            btnAddFolder.Click += OnAddFolderClick;
            btnClearLog.Click += delegate { txtLog.Clear(); };

            LoadSavedPasswords();

            DragEnter += OnDragEnterHandler;
            DragDrop += OnDragDropHandler;
            txtLog.DragEnter += OnDragEnterHandler;
            txtLog.DragDrop += OnDragDropHandler;

            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    string a = args[i];
                    if (string.Equals(a, "--auto-close", StringComparison.OrdinalIgnoreCase))
                    {
                        chkAutoClose.Checked = true;
                        optAutoClose = true;
                    }
                    else if (string.Equals(a, "--keep-source", StringComparison.OrdinalIgnoreCase))
                    {
                        chkDeleteSource.Checked = false;
                        optDeleteSource = false;
                    }
                    else if (string.Equals(a, "--recursive", StringComparison.OrdinalIgnoreCase))
                    {
                        chkScanSubdirs.Checked = true;
                        optScanSubdirs = true;
                    }
                    else if (string.Equals(a, "--log", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    {
                        logFilePath = args[++i];
                    }
                    else if (!string.IsNullOrEmpty(a))
                    {
                        initialArgPaths.Add(a);
                    }
                }
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);

            sevenZipPath = Find7zExecutable();
            Log("auto_unzip v2.1 已启动（支持拖入压缩包/分卷/文件夹，支持保存常用密码）");
            if (string.IsNullOrEmpty(sevenZipPath))
            {
                Log("[错误] 未找到 7z.exe，请安装 7-Zip 并加入 PATH 或安装到默认目录。");
                return;
            }

            Log("7-Zip 路径: " + sevenZipPath);
            Log("已加载常用密码数: " + savedPasswords.Count + "（密码框留空时会自动依次尝试）");
            StartWorkers(2);

            if (initialArgPaths.Count > 0)
            {
                EnqueueInputs(initialArgPaths);
            }
        }

        private void OnDragEnterHandler(object sender, DragEventArgs e)
        {
            if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effect = DragDropEffects.Copy;
            }
        }

        private void OnDragDropHandler(object sender, DragEventArgs e)
        {
            if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                string[] dropped = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (dropped != null && dropped.Length > 0)
                {
                    EnqueueInputs(dropped);
                }
            }
        }

        private void OnAddFilesClick(object sender, EventArgs e)
        {
            using (OpenFileDialog dlg = new OpenFileDialog())
            {
                dlg.Multiselect = true;
                dlg.Title = "选择要解压的压缩包或分卷文件";
                dlg.Filter = "压缩包与分卷|*.zip;*.rar;*.7z;*.tar;*.gz;*.tgz;*.bz2;*.xz;*.r00;*.r01;*.z01;*.001|所有文件|*.*";
                if (dlg.ShowDialog(this) == DialogResult.OK && dlg.FileNames.Length > 0)
                {
                    EnqueueInputs(dlg.FileNames);
                }
            }
        }

        private void OnAddFolderClick(object sender, EventArgs e)
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = "选择包含压缩包或分卷文件的文件夹";
                if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(dlg.SelectedPath))
                {
                    EnqueueInputs(new string[] { dlg.SelectedPath });
                }
            }
        }

        private void StartWorkers(int workerCount)
        {
            for (int i = 0; i < workerCount; i++)
            {
                Thread t = new Thread(WorkerLoop);
                t.IsBackground = true;
                t.Start();
            }
        }

        private void WorkerLoop()
        {
            foreach (ArchiveGroup initialGroup in taskQueue.GetConsumingEnumerable())
            {
                try
                {
                    ProcessTaskGroup(initialGroup);
                }
                catch (Exception ex)
                {
                    Log("[异常] 任务处理出错: " + ex.Message);
                    Interlocked.Increment(ref failCount);
                }
                finally
                {
                    lock (stateLock)
                    {
                        activeGroupKeys.Remove(initialGroup.GroupKey);
                    }
                    int remaining = Interlocked.Decrement(ref activeTasks);
                    UpdateStatus();
                    if (remaining == 0)
                    {
                        CheckAutoClose();
                    }
                }
            }
        }

        private void CheckAutoClose()
        {
            if (IsDisposed || !IsHandleCreated) return;
            try
            {
                BeginInvoke(new Action(delegate
                {
                    if (optAutoClose && activeTasks == 0 && taskQueue.Count == 0)
                    {
                        System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
                        timer.Interval = 600;
                        timer.Tick += delegate
                        {
                            timer.Stop();
                            timer.Dispose();
                            if (optAutoClose && activeTasks == 0 && taskQueue.Count == 0)
                            {
                                Close();
                            }
                        };
                        timer.Start();
                    }
                }));
            }
            catch
            {
            }
        }

        private void EnqueueInputs(IEnumerable<string> paths)
        {
            if (string.IsNullOrEmpty(sevenZipPath))
            {
                Log("[错误] 未找到 7z.exe，无法执行解压。");
                return;
            }

            List<string> candidateFiles = new List<string>();
            bool scanSubdirs = optScanSubdirs;

            foreach (string rawPath in paths)
            {
                string fullPath;
                try
                {
                    fullPath = Path.GetFullPath(rawPath);
                }
                catch
                {
                    Log("[跳过] 无效路径: " + rawPath);
                    continue;
                }

                if (Directory.Exists(fullPath))
                {
                    Log("扫描目录: " + fullPath + (scanSubdirs ? " (含子目录)" : " (仅当前层)"));
                    SearchOption opt = scanSubdirs ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
                    try
                    {
                        string[] files = Directory.GetFiles(fullPath, "*", opt);
                        if (files.Length == 0)
                        {
                            Log("目录中没有文件: " + fullPath);
                        }
                        candidateFiles.AddRange(files);
                    }
                    catch (Exception ex)
                    {
                        Log("[错误] 无法扫描目录 " + fullPath + ": " + ex.Message);
                    }
                }
                else if (File.Exists(fullPath))
                {
                    candidateFiles.Add(fullPath);
                }
                else
                {
                    Log("[跳过] 路径不存在: " + fullPath);
                }
            }

            List<ArchiveGroup> toEnqueue = new List<ArchiveGroup>();
            foreach (string filePath in candidateFiles)
            {
                ArchiveGroup group = ResolveArchiveGroup(filePath, true);
                if (group == null)
                {
                    continue;
                }

                lock (stateLock)
                {
                    if (activeGroupKeys.Contains(group.GroupKey))
                    {
                        continue;
                    }
                    activeGroupKeys.Add(group.GroupKey);
                }

                if (!string.IsNullOrEmpty(group.ErrorMessage))
                {
                    Log("[错误] " + group.ErrorMessage);
                    lock (stateLock)
                    {
                        activeGroupKeys.Remove(group.GroupKey);
                    }
                    Interlocked.Increment(ref failCount);
                    UpdateStatus();
                    continue;
                }

                toEnqueue.Add(group);
            }

            if (toEnqueue.Count == 0)
            {
                if (candidateFiles.Count > 0)
                {
                    Log("未发现新的可解压文件或分卷组（或已在处理队列中）。");
                }
                CheckAutoClose();
                return;
            }

            // Increment activeTasks for the whole batch BEFORE adding to taskQueue
            // so a fast worker cannot prematurely drop activeTasks to 0 mid-batch.
            Interlocked.Add(ref activeTasks, toEnqueue.Count);
            UpdateStatus();

            foreach (ArchiveGroup g in toEnqueue)
            {
                if (g.IsSplit)
                {
                    Log(string.Format("识别分卷组 ({0} 卷): {1}", g.SourceVolumes.Count, Path.GetFileName(g.EntryFile)));
                }
                else
                {
                    Log("添加压缩任务: " + Path.GetFileName(g.EntryFile));
                }
                taskQueue.Add(g);
            }
        }

        private ArchiveGroup ResolveArchiveGroup(string filePath, bool allowDisguisedProbe)
        {
            if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return null;
            string dir = Path.GetDirectoryName(filePath);
            string name = Path.GetFileName(filePath);
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name)) return null;

            // 1. *.part1.rar / *.part01.rar
            Match m = RxRarPart.Match(name);
            if (m.Success)
            {
                string baseName = m.Groups["base"].Value;
                return BuildNumberedSplitGroup(dir, baseName, "rar_part",
                    new Regex("^" + Regex.Escape(baseName) + @"\.part(?<num>\d+)\.rar$", RegexOptions.IgnoreCase),
                    1,
                    "分卷组 " + baseName + ".part*.rar");
            }

            // 2. Old RAR split: *.r00, *.r01 or *.rar with sibling *.r00
            Match mOld = RxRarOld.Match(name);
            if (mOld.Success)
            {
                string baseName = mOld.Groups["base"].Value;
                return BuildCompanionSplitGroup(dir, baseName, ".rar", "rar_old",
                    new Regex("^" + Regex.Escape(baseName) + @"\.r\d{2,}$", RegexOptions.IgnoreCase));
            }
            if (name.EndsWith(".rar", StringComparison.OrdinalIgnoreCase))
            {
                string baseName = name.Substring(0, name.Length - 4);
                Regex rxCompanion = new Regex("^" + Regex.Escape(baseName) + @"\.r\d{2,}$", RegexOptions.IgnoreCase);
                if (HasMatchingSibling(dir, rxCompanion))
                {
                    return BuildCompanionSplitGroup(dir, baseName, ".rar", "rar_old", rxCompanion);
                }
            }

            // 3. WinZip split: *.z01, *.z02 or *.zip with sibling *.z01
            Match mZipSplit = RxZipSplit.Match(name);
            if (mZipSplit.Success)
            {
                string baseName = mZipSplit.Groups["base"].Value;
                return BuildCompanionSplitGroup(dir, baseName, ".zip", "zip_split",
                    new Regex("^" + Regex.Escape(baseName) + @"\.z\d{2,}$", RegexOptions.IgnoreCase));
            }
            if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                string baseName = name.Substring(0, name.Length - 4);
                Regex rxCompanion = new Regex("^" + Regex.Escape(baseName) + @"\.z\d{2,}$", RegexOptions.IgnoreCase);
                if (HasMatchingSibling(dir, rxCompanion))
                {
                    return BuildCompanionSplitGroup(dir, baseName, ".zip", "zip_split", rxCompanion);
                }
            }

            // 4. *.7z.001 / *.zip.001 / *.rar.001 / *.001
            Match mNum = RxNumSplit.Match(name);
            if (mNum.Success)
            {
                string prefix = mNum.Groups["base"].Value + mNum.Groups["subext"].Value;
                return BuildNumberedSplitGroup(dir, prefix, "num_split",
                    new Regex("^" + Regex.Escape(prefix) + @"\.(?<num>\d{3,})$", RegexOptions.IgnoreCase),
                    1,
                    "分卷组 " + prefix + ".*");
            }

            // 5. Standard single archive
            string ext = Path.GetExtension(name);
            if (SingleArchiveExts.Contains(ext))
            {
                return new ArchiveGroup
                {
                    GroupKey = "single|" + filePath.ToLowerInvariant(),
                    EntryFile = filePath,
                    SourceVolumes = new List<string> { filePath },
                    IsSplit = false
                };
            }

            // 6. Disguised archive (only safe probe extensions like .jpg / .mp4 / extensionless)
            if (allowDisguisedProbe && DisguisedProbeExts.Contains(ext) && LooksLikeDisguisedArchive(filePath))
            {
                return new ArchiveGroup
                {
                    GroupKey = "single|" + filePath.ToLowerInvariant(),
                    EntryFile = filePath,
                    SourceVolumes = new List<string> { filePath },
                    IsSplit = false
                };
            }

            return null;
        }

        private bool HasMatchingSibling(string dir, Regex pattern)
        {
            try
            {
                foreach (string f in Directory.GetFiles(dir))
                {
                    if (pattern.IsMatch(Path.GetFileName(f)))
                    {
                        return true;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        private ArchiveGroup BuildNumberedSplitGroup(string dir, string basePrefix, string kind, Regex fileRx, int expectedStartNum, string label)
        {
            string groupKey = kind + "|" + Path.Combine(dir, basePrefix).ToLowerInvariant();
            List<KeyValuePair<int, string>> parts = new List<KeyValuePair<int, string>>();
            foreach (string f in Directory.GetFiles(dir))
            {
                string fn = Path.GetFileName(f);
                Match m = fileRx.Match(fn);
                if (m.Success)
                {
                    int num;
                    if (int.TryParse(m.Groups["num"].Value, out num))
                    {
                        parts.Add(new KeyValuePair<int, string>(num, f));
                    }
                }
            }

            parts.Sort(delegate (KeyValuePair<int, string> a, KeyValuePair<int, string> b)
            {
                return a.Key.CompareTo(b.Key);
            });

            if (parts.Count == 0)
            {
                return new ArchiveGroup { GroupKey = groupKey, ErrorMessage = label + " 未找到有效分卷。" };
            }

            if (parts[0].Key != expectedStartNum)
            {
                return new ArchiveGroup
                {
                    GroupKey = groupKey,
                    ErrorMessage = label + " 缺少首卷 (期望序号 " + expectedStartNum + "，当前最小为 " + parts[0].Key + ")。"
                };
            }

            HashSet<int> nums = new HashSet<int>();
            int maxNum = 0;
            foreach (KeyValuePair<int, string> p in parts)
            {
                nums.Add(p.Key);
                if (p.Key > maxNum) maxNum = p.Key;
            }
            List<int> missing = new List<int>();
            for (int n = expectedStartNum; n <= maxNum; n++)
            {
                if (!nums.Contains(n)) missing.Add(n);
            }
            if (missing.Count > 0)
            {
                return new ArchiveGroup
                {
                    GroupKey = groupKey,
                    ErrorMessage = label + " 分卷不完整，缺少编号: " + string.Join(", ", missing.Select(delegate (int x) { return x.ToString(); }).ToArray())
                };
            }

            List<string> volumes = parts.Select(delegate (KeyValuePair<int, string> p) { return p.Value; }).ToList();
            return new ArchiveGroup
            {
                GroupKey = groupKey,
                EntryFile = volumes[0],
                SourceVolumes = volumes,
                IsSplit = volumes.Count > 1
            };
        }

        private ArchiveGroup BuildCompanionSplitGroup(string dir, string baseName, string mainExt, string kind, Regex companionRx)
        {
            string groupKey = kind + "|" + Path.Combine(dir, baseName).ToLowerInvariant();
            string mainFile = Path.Combine(dir, baseName + mainExt);
            if (!File.Exists(mainFile))
            {
                return new ArchiveGroup
                {
                    GroupKey = groupKey,
                    ErrorMessage = "分卷组缺少主卷文件: " + Path.GetFileName(mainFile)
                };
            }

            List<string> volumes = new List<string>();
            volumes.Add(mainFile);
            List<string> companions = new List<string>();
            foreach (string f in Directory.GetFiles(dir))
            {
                if (companionRx.IsMatch(Path.GetFileName(f)))
                {
                    companions.Add(f);
                }
            }
            companions.Sort(StringComparer.OrdinalIgnoreCase);
            volumes.AddRange(companions);

            return new ArchiveGroup
            {
                GroupKey = groupKey,
                EntryFile = mainFile,
                SourceVolumes = volumes,
                IsSplit = volumes.Count > 1
            };
        }

        private bool LooksLikeDisguisedArchive(string filePath)
        {
            try
            {
                FileInfo fi = new FileInfo(filePath);
                if (!fi.Exists || fi.Length < 65536) return false;

                int headSize = (int)Math.Min(1048576, fi.Length);
                byte[] buf = new byte[headSize];
                using (FileStream fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    int read = fs.Read(buf, 0, headSize);
                    if (ContainsSignature(buf, read, new byte[] { 0x52, 0x61, 0x72, 0x21, 0x1A, 0x07 }) || // Rar!\x1a\x07
                        ContainsSignature(buf, read, new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C }) || // 7z\xbc\xaf'\x1c
                        ContainsSignature(buf, read, new byte[] { 0x50, 0x4B, 0x03, 0x04 }))              // PK\x03\x04
                    {
                        return true;
                    }

                    if (fi.Length > 22)
                    {
                        int tailSize = (int)Math.Min(65536, fi.Length);
                        fs.Seek(fi.Length - tailSize, SeekOrigin.Begin);
                        byte[] tail = new byte[tailSize];
                        int tread = fs.Read(tail, 0, tailSize);
                        if (ContainsSignature(tail, tread, new byte[] { 0x50, 0x4B, 0x05, 0x06 }))
                        {
                            return true;
                        }
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        private bool ContainsSignature(byte[] haystack, int length, byte[] needle)
        {
            int limit = length - needle.Length;
            for (int i = 0; i <= limit; i++)
            {
                bool match = true;
                for (int j = 0; j < needle.Length; j++)
                {
                    if (haystack[i + j] != needle[j])
                    {
                        match = false;
                        break;
                    }
                }
                if (match) return true;
            }
            return false;
        }

        private void ProcessTaskGroup(ArchiveGroup initialGroup)
        {
            Queue<ArchiveGroup> localQueue = new Queue<ArchiveGroup>();
            localQueue.Enqueue(initialGroup);

            int maxDepth = 10;
            int depth = 0;

            while (localQueue.Count > 0 && depth < maxDepth)
            {
                ArchiveGroup current = localQueue.Dequeue();
                if (!File.Exists(current.EntryFile))
                {
                    Log("[跳过] 文件已不存在: " + current.EntryFile);
                    continue;
                }

                Log(string.Format("[第 {0} 层] 开始解压: {1}", depth + 1, Path.GetFileName(current.EntryFile)));

                List<string> extractedPaths;
                bool unwrappedDir;
                string failReason;
                bool ok = ExtractOneGroup(current, out extractedPaths, out unwrappedDir, out failReason);

                if (!ok)
                {
                    Log("[失败] " + Path.GetFileName(current.EntryFile) + " -> " + failReason);
                    Interlocked.Increment(ref failCount);
                    UpdateStatus();
                    return;
                }

                depth++;
                Interlocked.Increment(ref successCount);
                UpdateStatus();

                if (optDeleteSource)
                {
                    HashSet<string> protectedTargets = new HashSet<string>(extractedPaths, StringComparer.OrdinalIgnoreCase);
                    foreach (string vol in current.SourceVolumes)
                    {
                        if (protectedTargets.Contains(vol))
                        {
                            Log("[保护] 跳过删除新解压产物: " + Path.GetFileName(vol));
                            continue;
                        }
                        try
                        {
                            if (File.Exists(vol))
                            {
                                File.Delete(vol);
                                Log("  已删除源文件: " + Path.GetFileName(vol));
                            }
                        }
                        catch (Exception ex)
                        {
                            Log("  [警告] 删除源文件失败 " + Path.GetFileName(vol) + ": " + ex.Message);
                        }
                    }
                }

                bool hasDirectory = unwrappedDir;
                foreach (string p in extractedPaths)
                {
                    if (Directory.Exists(p))
                    {
                        hasDirectory = true;
                        Log("  已解压出目录: " + p);
                    }
                }

                if (hasDirectory)
                {
                    Log("[完成] 目录已就绪，停止继续套娃: " + Path.GetFileName(current.EntryFile));
                    break;
                }

                List<string> nextFiles = new List<string>();
                foreach (string p in extractedPaths)
                {
                    if (File.Exists(p)) nextFiles.Add(p);
                }

                HashSet<string> localSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string nf in nextFiles)
                {
                    ArchiveGroup nextGroup = ResolveArchiveGroup(nf, true);
                    if (nextGroup != null && string.IsNullOrEmpty(nextGroup.ErrorMessage))
                    {
                        if (localSeen.Add(nextGroup.GroupKey))
                        {
                            Log("  检测到内层压缩包，加入下一层解压: " + Path.GetFileName(nextGroup.EntryFile));
                            localQueue.Enqueue(nextGroup);
                        }
                    }
                    else if (nextGroup != null && !string.IsNullOrEmpty(nextGroup.ErrorMessage))
                    {
                        Log("  [错误] 内层分卷不完整: " + nextGroup.ErrorMessage);
                        Interlocked.Increment(ref failCount);
                        UpdateStatus();
                    }
                }
            }

            if (depth >= maxDepth)
            {
                Log("[警告] 达到最大套娃层数 (" + maxDepth + ")，已停止: " + Path.GetFileName(initialGroup.EntryFile));
            }
        }

        private bool ExtractOneGroup(ArchiveGroup group, out List<string> movedOutputs, out bool unwrappedDir, out string failReason)
        {
            movedOutputs = new List<string>();
            unwrappedDir = false;
            failReason = "";

            string targetDir = Path.GetDirectoryName(group.EntryFile);
            string tempDir = Path.Combine(targetDir, ".auto_unzip_tmp_" + Guid.NewGuid().ToString("N").Substring(0, 8));

            try
            {
                Directory.CreateDirectory(tempDir);

                List<string> passwords = BuildPasswordList();
                bool extracted = false;
                string lastErr = "";

                foreach (string pwd in passwords)
                {
                    CleanDirectoryContents(tempDir);

                    if (!string.IsNullOrEmpty(pwd))
                    {
                        Log("  尝试密码: " + pwd);
                    }

                    string stdOut;
                    string stdErr;
                    int code = Run7zExtract(group.EntryFile, tempDir, pwd, out stdOut, out stdErr);

                    if (code == 0 && Directory.GetFileSystemEntries(tempDir).Length > 0)
                    {
                        extracted = true;
                        break;
                    }

                    lastErr = !string.IsNullOrWhiteSpace(stdErr) ? stdErr.Trim() : stdOut.Trim();
                    if (lastErr.Length > 300) lastErr = lastErr.Substring(lastErr.Length - 300);
                }

                if (!extracted)
                {
                    failReason = string.IsNullOrEmpty(lastErr) ? "密码不匹配或压缩包损坏" : lastErr.Replace("\r\n", " | ").Replace("\n", " | ");
                    return false;
                }

                string moveFromDir = tempDir;
                string[] initialTopDirs = Directory.GetDirectories(tempDir);
                string[] initialTopFiles = Directory.GetFiles(tempDir);
                string targetFolderName = Path.GetFileName(targetDir);

                // If archive has a single top-level wrapper folder matching targetDir's name (e.g. C:\Downloads\Demo\Demo\...),
                // unwrap one level so it extracts cleanly as C:\Downloads\Demo\<contents>.
                if (initialTopDirs.Length == 1 && initialTopFiles.Length == 0 &&
                    !string.IsNullOrEmpty(targetFolderName) &&
                    string.Equals(Path.GetFileName(initialTopDirs[0]), targetFolderName, StringComparison.OrdinalIgnoreCase) &&
                    Directory.GetFileSystemEntries(initialTopDirs[0]).Length > 0)
                {
                    moveFromDir = initialTopDirs[0];
                    unwrappedDir = true;
                    Log("  自动去重外层同名目录: " + targetFolderName);
                }

                string[] topDirs = Directory.GetDirectories(moveFromDir);
                foreach (string srcDir in topDirs)
                {
                    string dirName = Path.GetFileName(srcDir);
                    string destDir = GetUniqueDirectoryPath(targetDir, dirName);
                    Directory.Move(srcDir, destDir);
                    movedOutputs.Add(destDir);
                }

                string[] topFiles = Directory.GetFiles(moveFromDir);
                foreach (string srcFile in topFiles)
                {
                    string fileName = Path.GetFileName(srcFile);
                    string destFile = GetUniqueFilePath(targetDir, fileName);
                    File.Move(srcFile, destFile);
                    movedOutputs.Add(destFile);
                }

                // If unwrapped single wrapper only held a single archive file, allow continuing nested extraction
                if (unwrappedDir && topDirs.Length == 0 && topFiles.Length == 1 &&
                    ResolveArchiveGroup(movedOutputs[0], true) != null)
                {
                    unwrappedDir = false;
                }

                if (movedOutputs.Count == 0)
                {
                    failReason = "压缩包内容为空";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                failReason = ex.Message;
                return false;
            }
            finally
            {
                try
                {
                    if (Directory.Exists(tempDir))
                    {
                        Directory.Delete(tempDir, true);
                    }
                }
                catch
                {
                }
            }
        }

        private string GetPasswordFilePath()
        {
            string exeDir = Path.GetDirectoryName(Application.ExecutablePath);
            return Path.Combine(exeDir, "auto_unzip_passwords.txt");
        }

        private void LoadSavedPasswords()
        {
            lock (pwdFileLock)
            {
                savedPasswords.Clear();
                HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
                string pwdFile = GetPasswordFilePath();
                bool fileLoaded = false;

                try
                {
                    if (File.Exists(pwdFile))
                    {
                        fileLoaded = true;
                        foreach (string line in File.ReadAllLines(pwdFile, Encoding.UTF8))
                        {
                            string trimmed = line.Trim();
                            if (!string.IsNullOrEmpty(trimmed) && !trimmed.StartsWith("#") && seen.Add(trimmed))
                            {
                                savedPasswords.Add(trimmed);
                            }
                        }
                    }
                }
                catch
                {
                }

                if (!fileLoaded)
                {
                    foreach (string dp in DefaultPasswords)
                    {
                        if (seen.Add(dp)) savedPasswords.Add(dp);
                    }
                }
            }

            RefreshPasswordDropdown("");
        }

        private void SavePasswordListToFile()
        {
            lock (pwdFileLock)
            {
                string pwdFile = GetPasswordFilePath();
                List<string> lines = new List<string>();
                lines.Add("# auto_unzip 常用密码列表（每行一个密码，UTF-8 编码）");
                foreach (string p in savedPasswords)
                {
                    lines.Add(p);
                }
                File.WriteAllLines(pwdFile, lines.ToArray(), new UTF8Encoding(false));
            }
        }

        private void RefreshPasswordDropdown(string keepText)
        {
            cmbPassword.BeginUpdate();
            try
            {
                cmbPassword.Items.Clear();
                lock (pwdFileLock)
                {
                    foreach (string p in savedPasswords)
                    {
                        cmbPassword.Items.Add(p);
                    }
                }
                cmbPassword.Text = keepText ?? "";
                optExtraPassword = cmbPassword.Text.Trim();
            }
            finally
            {
                cmbPassword.EndUpdate();
            }
        }

        private void OnSavePasswordClick(object sender, EventArgs e)
        {
            string pwd = cmbPassword.Text.Trim();
            if (string.IsNullOrEmpty(pwd))
            {
                Log("[提示] 请先在密码框中输入要保存的密码。");
                return;
            }

            bool existed = false;
            lock (pwdFileLock)
            {
                int idx = savedPasswords.IndexOf(pwd);
                if (idx >= 0)
                {
                    existed = true;
                    savedPasswords.RemoveAt(idx);
                }
                savedPasswords.Insert(0, pwd);
                try
                {
                    SavePasswordListToFile();
                }
                catch (Exception ex)
                {
                    Log("[错误] 保存密码文件失败: " + ex.Message);
                    return;
                }
            }

            RefreshPasswordDropdown(pwd);
            Log(existed ? ("已将常用密码置顶保存: " + pwd) : ("已保存常用密码: " + pwd));
        }

        private void OnDeletePasswordClick(object sender, EventArgs e)
        {
            string pwd = cmbPassword.Text.Trim();
            if (string.IsNullOrEmpty(pwd))
            {
                Log("[提示] 请先选择或输入要从列表移除的密码。");
                return;
            }

            bool removed = false;
            lock (pwdFileLock)
            {
                int idx = savedPasswords.IndexOf(pwd);
                if (idx >= 0)
                {
                    savedPasswords.RemoveAt(idx);
                    removed = true;
                    try
                    {
                        SavePasswordListToFile();
                    }
                    catch (Exception ex)
                    {
                        Log("[错误] 更新密码文件失败: " + ex.Message);
                        return;
                    }
                }
            }

            if (removed)
            {
                RefreshPasswordDropdown("");
                Log("已删除常用密码: " + pwd);
            }
            else
            {
                Log("[提示] 该密码不在已保存列表中: " + pwd);
            }
        }

        private List<string> BuildPasswordList()
        {
            List<string> list = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);

            list.Add("");
            seen.Add("");

            string uiPwd = optExtraPassword;
            if (!string.IsNullOrEmpty(uiPwd) && seen.Add(uiPwd))
            {
                list.Add(uiPwd);
            }

            lock (pwdFileLock)
            {
                foreach (string p in savedPasswords)
                {
                    if (!string.IsNullOrEmpty(p) && seen.Add(p))
                    {
                        list.Add(p);
                    }
                }
            }

            foreach (string dp in DefaultPasswords)
            {
                if (seen.Add(dp)) list.Add(dp);
            }

            return list;
        }

        private int Run7zExtract(string archivePath, string outputDir, string password, out string stdOut, out string stdErr)
        {
            string pwdArg = string.IsNullOrEmpty(password) ? "-p" : QuoteArg("-p" + password);
            string outArg = QuoteArg("-o" + outputDir);
            string fileArg = QuoteArg(archivePath);

            ProcessStartInfo psi = new ProcessStartInfo
            {
                FileName = sevenZipPath,
                Arguments = string.Format("x -y -sccUTF-8 -aoa {0} {1} {2}", pwdArg, outArg, fileArg),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            using (Process proc = Process.Start(psi))
            {
                try
                {
                    proc.StandardInput.Close();
                }
                catch
                {
                }

                Task<string> outTask = proc.StandardOutput.ReadToEndAsync();
                Task<string> errTask = proc.StandardError.ReadToEndAsync();
                proc.WaitForExit();
                Task.WaitAll(outTask, errTask);
                stdOut = outTask.Result;
                stdErr = errTask.Result;
                return proc.ExitCode;
            }
        }

        private static string QuoteArg(string arg)
        {
            if (string.IsNullOrEmpty(arg)) return "\"\"";
            StringBuilder sb = new StringBuilder();
            sb.Append('"');
            int backslashes = 0;
            for (int i = 0; i < arg.Length; i++)
            {
                char c = arg[i];
                if (c == '\\')
                {
                    backslashes++;
                }
                else if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                }
                else
                {
                    if (backslashes > 0)
                    {
                        sb.Append('\\', backslashes);
                        backslashes = 0;
                    }
                    sb.Append(c);
                }
            }
            if (backslashes > 0)
            {
                sb.Append('\\', backslashes * 2);
            }
            sb.Append('"');
            return sb.ToString();
        }

        private static void CleanDirectoryContents(string dir)
        {
            foreach (string f in Directory.GetFiles(dir))
            {
                File.Delete(f);
            }
            foreach (string d in Directory.GetDirectories(dir))
            {
                Directory.Delete(d, true);
            }
        }

        private static string GetUniqueFilePath(string targetDir, string fileName)
        {
            string dest = Path.Combine(targetDir, fileName);
            if (!File.Exists(dest) && !Directory.Exists(dest)) return dest;

            string baseName = Path.GetFileNameWithoutExtension(fileName);
            string ext = Path.GetExtension(fileName);
            int counter = 1;
            while (true)
            {
                string candidate = Path.Combine(targetDir, string.Format("{0}_{1}{2}", baseName, counter, ext));
                if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
                counter++;
            }
        }

        private static string GetUniqueDirectoryPath(string targetDir, string dirName)
        {
            string dest = Path.Combine(targetDir, dirName);
            if (!Directory.Exists(dest) && !File.Exists(dest)) return dest;

            int counter = 1;
            while (true)
            {
                string candidate = Path.Combine(targetDir, string.Format("{0}_{1}", dirName, counter));
                if (!Directory.Exists(candidate) && !File.Exists(candidate)) return candidate;
                counter++;
            }
        }

        private static string Find7zExecutable()
        {
            string[] candidates = new string[]
            {
                @"C:\Program Files\7-Zip\7z.exe",
                @"C:\Program Files (x86)\7-Zip\7z.exe",
                @"D:\Program Files\7-Zip\7z.exe"
            };

            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in pathEnv.Split(';'))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try
                {
                    string p = Path.Combine(dir.Trim(), "7z.exe");
                    if (File.Exists(p)) return p;
                }
                catch
                {
                }
            }

            foreach (string c in candidates)
            {
                if (File.Exists(c)) return c;
            }
            return null;
        }

        private void Log(string message)
        {
            string line = string.Format("[{0:HH:mm:ss}] {1}", DateTime.Now, message);
            if (!string.IsNullOrEmpty(logFilePath))
            {
                lock (logFileLock)
                {
                    try
                    {
                        File.AppendAllText(logFilePath, line + Environment.NewLine, Encoding.UTF8);
                    }
                    catch
                    {
                    }
                }
            }
            if (IsDisposed || !IsHandleCreated) return;
            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke(new Action(delegate
                    {
                        if (!IsDisposed)
                        {
                            txtLog.AppendText(line + Environment.NewLine);
                        }
                    }));
                }
                catch
                {
                }
            }
            else
            {
                txtLog.AppendText(line + Environment.NewLine);
            }
        }

        private void UpdateStatus()
        {
            if (IsDisposed || !IsHandleCreated) return;
            Action act = delegate
            {
                if (IsDisposed) return;
                string state = activeTasks > 0 ? ("处理中 (剩余任务: " + activeTasks + ")") : "空闲";
                lblStatus.Text = string.Format("已完成: {0} 次 | 失败: {1} 次 | 状态: {2}", successCount, failCount, state);
            };
            if (InvokeRequired)
            {
                try { BeginInvoke(act); } catch { }
            }
            else
            {
                act();
            }
        }
    }
}
