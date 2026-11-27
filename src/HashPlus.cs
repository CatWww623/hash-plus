using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

[assembly: AssemblyTitle("Hash Plus")]
[assembly: AssemblyDescription("六种文件摘要算法，后台并行计算")]
[assembly: AssemblyVersion("1.0.0.0")]

namespace HashPlus
{
    public sealed class HashResult
    {
        public string Path;
        public long Length;
        public DateTime LastWriteTime;
        public Dictionary<string, string> Digests = new Dictionary<string, string>();
    }

    public sealed class Crc32 : HashAlgorithm
    {
        private static readonly uint[] Table = CreateTable();
        private uint value;

        public Crc32()
        {
            HashSizeValue = 32;
            Initialize();
        }

        private static uint[] CreateTable()
        {
            uint[] table = new uint[256];
            for (uint i = 0; i < table.Length; i++)
            {
                uint item = i;
                for (int bit = 0; bit < 8; bit++)
                {
                    item = (item & 1) != 0 ? (item >> 1) ^ 0xedb88320U : item >> 1;
                }
                table[i] = item;
            }
            return table;
        }

        public override void Initialize()
        {
            value = 0xffffffffU;
        }

        protected override void HashCore(byte[] array, int start, int count)
        {
            uint current = value;
            int end = start + count;
            for (int i = start; i < end; i++)
            {
                current = Table[(current ^ array[i]) & 255] ^ (current >> 8);
            }
            value = current;
        }

        protected override byte[] HashFinal()
        {
            uint final = value ^ 0xffffffffU;
            return new byte[] { (byte)(final >> 24), (byte)(final >> 16), (byte)(final >> 8), (byte)final };
        }
    }

    public static class HashEngine
    {
        public static readonly string[] Names = { "MD5", "SHA1", "CRC32", "SHA256", "SHA384", "SHA512" };

        private sealed class Chunk
        {
            public byte[] Bytes;
            public int Count;
        }

        private static HashAlgorithm CreateAlgorithm(string name)
        {
            switch (name)
            {
                case "MD5": return MD5.Create();
                case "SHA1": return SHA1.Create();
                case "CRC32": return new Crc32();
                case "SHA256": return SHA256.Create();
                case "SHA384": return SHA384.Create();
                case "SHA512": return SHA512.Create();
                default: throw new ArgumentException("未知算法：" + name);
            }
        }

        public static HashResult Calculate(string path, string[] names, CancellationToken token, Action<long, long> progress)
        {
            if (names == null || names.Length == 0 || names.Distinct().Count() != names.Length || names.Any(name => !Names.Contains(name)))
            {
                throw new ArgumentException("请选择有效且不重复的算法。");
            }
            token.ThrowIfCancellationRequested();
            HashResult result = new HashResult();
            result.Path = System.IO.Path.GetFullPath(path);
            using (FileStream stream = new FileStream(result.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan))
            using (CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                result.Length = stream.Length;
                result.LastWriteTime = File.GetLastWriteTime(result.Path);
                BlockingCollection<Chunk>[] queues = names.Select(name => new BlockingCollection<Chunk>(2)).ToArray();
                Task<string>[] workers = new Task<string>[names.Length];
                Exception readError = null;
                try
                {
                    // 每种算法一个后台工作线程；共享只读数据块，队列有界以限制内存占用。
                    for (int i = 0; i < names.Length; i++)
                    {
                        int index = i;
                        workers[i] = Task.Factory.StartNew(() =>
                        {
                            try
                            {
                                using (HashAlgorithm algorithm = CreateAlgorithm(names[index]))
                                {
                                    foreach (Chunk chunk in queues[index].GetConsumingEnumerable(linked.Token))
                                    {
                                        linked.Token.ThrowIfCancellationRequested();
                                        algorithm.TransformBlock(chunk.Bytes, 0, chunk.Count, null, 0);
                                    }
                                    linked.Token.ThrowIfCancellationRequested();
                                    algorithm.TransformFinalBlock(new byte[0], 0, 0);
                                    return BitConverter.ToString(algorithm.Hash).Replace("-", "").ToLowerInvariant();
                                }
                            }
                            catch
                            {
                                linked.Cancel();
                                throw;
                            }
                        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    }
                    try
                    {
                        long done = 0;
                        while (true)
                        {
                            linked.Token.ThrowIfCancellationRequested();
                            byte[] buffer = new byte[1024 * 1024];
                            int count = stream.Read(buffer, 0, buffer.Length);
                            if (count == 0)
                            {
                                break;
                            }
                            Chunk chunk = new Chunk { Bytes = buffer, Count = count };
                            foreach (BlockingCollection<Chunk> queue in queues)
                            {
                                queue.Add(chunk, linked.Token);
                            }
                            done += count;
                            if (progress != null)
                            {
                                progress(done, result.Length);
                            }
                        }
                    }
                    catch (Exception error)
                    {
                        readError = error;
                        linked.Cancel();
                    }
                    finally
                    {
                        foreach (BlockingCollection<Chunk> queue in queues)
                        {
                            queue.CompleteAdding();
                        }
                    }
                    try
                    {
                        Task.WaitAll(workers);
                    }
                    catch (AggregateException error)
                    {
                        token.ThrowIfCancellationRequested();
                        Exception cause = error.Flatten().InnerExceptions.FirstOrDefault(item => !(item is OperationCanceledException));
                        if (cause != null)
                        {
                            throw new IOException("摘要计算失败：" + cause.Message, cause);
                        }
                        if (readError == null)
                        {
                            throw;
                        }
                    }
                    token.ThrowIfCancellationRequested();
                    if (readError != null)
                    {
                        throw new IOException("读取文件失败：" + readError.Message, readError);
                    }
                    if (stream.Length != result.Length || File.GetLastWriteTime(result.Path) != result.LastWriteTime)
                    {
                        throw new IOException("计算期间文件发生变化，请重新计算。");
                    }
                    for (int i = 0; i < names.Length; i++)
                    {
                        result.Digests.Add(names[i], workers[i].Result);
                    }
                    return result;
                }
                finally
                {
                    foreach (BlockingCollection<Chunk> queue in queues)
                    {
                        queue.Dispose();
                    }
                }
            }
        }
    }

    public sealed class MainForm : Form
    {
        private readonly TextBox output = new TextBox();
        private readonly Button browse = new Button();
        private readonly Button clear = new Button();
        private readonly Button copy = new Button();
        private readonly Button save = new Button();
        private readonly Button stop = new Button();
        private readonly Button topmost = new Button();
        private readonly ToolTip tips = new ToolTip();
        private readonly ProgressBar fileProgress = new ProgressBar();
        private readonly ProgressBar batchProgress = new ProgressBar();
        private readonly Label status = new Label();
        private readonly CheckBox time = new CheckBox();
        private readonly CheckBox version = new CheckBox();
        private readonly List<CheckBox> algorithms = new List<CheckBox>();
        private CancellationTokenSource cancellation;
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        private long bytesRead;
        private long fileLength;
        private string activeFile;
        private bool closeWhenStopped;

        public MainForm()
        {
            Text = "Hash Plus — 文件哈希计算";
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            ClientSize = new Size(920, 620);
            MinimumSize = new Size(700, 480);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Microsoft YaHei UI", 9F);
            AutoScaleMode = AutoScaleMode.Dpi;
            AllowDrop = true;

            TableLayoutPanel layout = new TableLayoutPanel();
            layout.Dock = DockStyle.Fill;
            layout.Padding = new Padding(12);
            layout.ColumnCount = 1;
            layout.RowCount = 6;
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            Controls.Add(layout);

            output.Multiline = true;
            output.ReadOnly = true;
            output.WordWrap = false;
            output.ScrollBars = ScrollBars.Both;
            output.Dock = DockStyle.Fill;
            output.Font = new Font("Consolas", 10F);
            output.BackColor = SystemColors.Window;
            output.MaxLength = int.MaxValue;
            output.AccessibleName = "哈希计算结果";
            layout.Controls.Add(output, 0, 0);

            FlowLayoutPanel buttons = new FlowLayoutPanel();
            buttons.Dock = DockStyle.Fill;
            Button[] allButtons = { browse, clear, copy, save, stop };
            string[] labels = { "浏览(&B)…", "清除(&L)", "复制(&C)", "保存(&S)…", "停止(&T)" };
            for (int i = 0; i < allButtons.Length; i++)
            {
                allButtons[i].Text = labels[i];
                allButtons[i].Size = new Size(105, 32);
                allButtons[i].Margin = new Padding(0, 5, 8, 0);
                buttons.Controls.Add(allButtons[i]);
            }
            stop.Enabled = false;
            topmost.Text = "窗口置顶";
            topmost.Size = new Size(85, 32);
            topmost.Margin = new Padding(0, 5, 0, 0);
            tips.SetToolTip(topmost, "当前未置顶，点击后保持在普通窗口上方。");
            buttons.Controls.Add(topmost);
            layout.Controls.Add(buttons, 0, 1);

            FlowLayoutPanel options = new FlowLayoutPanel();
            options.Dock = DockStyle.Fill;
            foreach (string name in HashEngine.Names)
            {
                CheckBox check = new CheckBox();
                check.Text = name;
                check.AutoSize = true;
                check.Checked = true;
                check.Margin = new Padding(0, 5, 12, 0);
                algorithms.Add(check);
                options.Controls.Add(check);
            }
            time.Text = "时间";
            time.AutoSize = true;
            version.Text = "版本";
            version.AutoSize = true;
            options.Controls.Add(time);
            options.Controls.Add(version);
            layout.Controls.Add(options, 0, 2);
            layout.Controls.Add(CreateProgressRow("文件进度：", fileProgress), 0, 3);
            layout.Controls.Add(CreateProgressRow("批次完成：", batchProgress), 0, 4);
            status.Text = "就绪：浏览或拖入文件，默认并行计算六种算法。";
            status.Dock = DockStyle.Fill;
            status.AutoEllipsis = true;
            status.TextAlign = ContentAlignment.MiddleLeft;
            layout.Controls.Add(status, 0, 5);

            browse.Click += delegate { BrowseFiles(); };
            clear.Click += delegate { output.Clear(); fileProgress.Value = 0; batchProgress.Value = 0; status.Text = "已清除结果。"; };
            copy.Click += delegate { CopyResults(); };
            save.Click += delegate { SaveResults(); };
            stop.Click += delegate { RequestStop(); };
            topmost.Click += delegate { ToggleTopMost(); };
            DragEnter += delegate(object sender, DragEventArgs e) { e.Effect = cancellation == null && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; };
            DragDrop += async delegate(object sender, DragEventArgs e) { await RunFiles((string[])e.Data.GetData(DataFormats.FileDrop)); };
            timer.Interval = 150;
            timer.Tick += delegate { RefreshProgress(); };
            FormClosing += delegate(object sender, FormClosingEventArgs e)
            {
                if (cancellation != null)
                {
                    e.Cancel = true;
                    closeWhenStopped = true;
                    RequestStop();
                }
            };
            FormClosed += delegate
            {
                timer.Dispose();
                tips.Dispose();
                if (Icon != null)
                {
                    Icon.Dispose();
                }
            };
            Shown += async delegate
            {
                string[] args = Environment.GetCommandLineArgs().Skip(1).ToArray();
                if (args.Length != 0)
                {
                    await RunFiles(args);
                }
            };
        }

        private void ToggleTopMost()
        {
            TopMost = !TopMost;
            topmost.Text = TopMost ? "取消置顶" : "窗口置顶";
            tips.SetToolTip(topmost, TopMost ? "当前已置顶，点击后取消窗口置顶。" : "当前未置顶，点击后保持在普通窗口上方。");
        }

        private static Control CreateProgressRow(string text, ProgressBar progress)
        {
            TableLayoutPanel row = new TableLayoutPanel();
            row.Dock = DockStyle.Fill;
            row.ColumnCount = 2;
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            Label label = new Label();
            label.Text = text;
            label.Dock = DockStyle.Fill;
            label.TextAlign = ContentAlignment.MiddleLeft;
            progress.Dock = DockStyle.Fill;
            progress.AccessibleName = text;
            row.Controls.Add(label, 0, 0);
            row.Controls.Add(progress, 1, 0);
            return row;
        }

        private async void BrowseFiles()
        {
            using (OpenFileDialog dialog = new OpenFileDialog())
            {
                dialog.Title = "选择需要计算哈希的文件";
                dialog.Filter = "所有文件 (*.*)|*.*";
                dialog.Multiselect = true;
                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    await RunFiles(dialog.FileNames);
                }
            }
        }

        private void SetBusy(bool busy)
        {
            browse.Enabled = !busy;
            clear.Enabled = !busy;
            stop.Enabled = busy;
            foreach (CheckBox algorithm in algorithms)
            {
                algorithm.Enabled = !busy;
            }
            time.Enabled = !busy;
            version.Enabled = !busy;
        }

        private void RequestStop()
        {
            if (cancellation != null)
            {
                cancellation.Cancel();
                stop.Enabled = false;
                status.Text = "正在停止，请稍候…";
            }
        }

        private void RefreshProgress()
        {
            long done = Interlocked.Read(ref bytesRead);
            long total = Interlocked.Read(ref fileLength);
            fileProgress.Value = total > 0 ? (int)Math.Min(99, done * 100.0 / total) : 0;
            status.Text = string.Format("正在计算：{0}　{1:N1} / {2:N1} MiB", activeFile, done / 1048576.0, total / 1048576.0);
        }

        private async Task RunFiles(string[] paths)
        {
            if (cancellation != null || paths == null || paths.Length == 0)
            {
                return;
            }
            string[] names = algorithms.Where(check => check.Checked).Select(check => check.Text).ToArray();
            if (names.Length == 0)
            {
                MessageBox.Show(this, "请至少选择一种算法。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            cancellation = new CancellationTokenSource();
            CancellationToken token = cancellation.Token;
            SetBusy(true);
            batchProgress.Value = 0;
            Stopwatch elapsed = Stopwatch.StartNew();
            int completed = 0;
            int failed = 0;
            bool cancelled = false;
            try
            {
                for (int i = 0; i < paths.Length; i++)
                {
                    token.ThrowIfCancellationRequested();
                    activeFile = Path.GetFileName(paths[i]);
                    Interlocked.Exchange(ref bytesRead, 0);
                    Interlocked.Exchange(ref fileLength, 0);
                    fileProgress.Value = 0;
                    timer.Start();
                    try
                    {
                        HashResult result = await Task.Run(() => HashEngine.Calculate(paths[i], names, token, (done, total) =>
                        {
                            Interlocked.Exchange(ref bytesRead, done);
                            Interlocked.Exchange(ref fileLength, total);
                        }));
                        token.ThrowIfCancellationRequested();
                        AppendResult(result);
                        fileProgress.Value = 100;
                        completed++;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception error)
                    {
                        failed++;
                        output.AppendText(paths[i] + "\r\n错误：" + error.Message + "\r\n\r\n");
                    }
                    finally
                    {
                        timer.Stop();
                    }
                    batchProgress.Value = (int)((i + 1) * 100L / paths.Length);
                }
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            finally
            {
                timer.Stop();
                elapsed.Stop();
                cancellation.Dispose();
                cancellation = null;
                SetBusy(false);
                status.Text = string.Format("{0}：成功 {1} 个，失败 {2} 个，共 {3} 个；耗时 {4:N2} 秒。", cancelled ? "已停止" : "完成", completed, failed, paths.Length, elapsed.Elapsed.TotalSeconds);
                if (closeWhenStopped)
                {
                    Close();
                }
            }
        }

        private void AppendResult(HashResult result)
        {
            StringBuilder text = new StringBuilder();
            text.AppendLine(result.Path);
            text.AppendLine("大小: " + result.Length.ToString("N0") + " 字节");
            if (time.Checked)
            {
                text.AppendLine("修改时间: " + result.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"));
            }
            if (version.Checked)
            {
                try
                {
                    string fileVersion = FileVersionInfo.GetVersionInfo(result.Path).FileVersion;
                    text.AppendLine("文件版本: " + (string.IsNullOrEmpty(fileVersion) ? "无版本信息" : fileVersion));
                }
                catch (Exception error)
                {
                    text.AppendLine("文件版本: 无法读取（" + error.Message + "）");
                }
            }
            foreach (KeyValuePair<string, string> item in result.Digests)
            {
                text.AppendLine(item.Key + ": " + item.Value);
            }
            text.AppendLine();
            output.AppendText(text.ToString());
        }

        private void CopyResults()
        {
            if (output.TextLength == 0)
            {
                return;
            }
            try
            {
                Clipboard.SetText(output.SelectionLength > 0 ? output.SelectedText : output.Text);
            }
            catch (Exception error)
            {
                MessageBox.Show(this, "复制失败：" + error.Message, "提示");
            }
        }

        private void SaveResults()
        {
            if (output.TextLength == 0)
            {
                return;
            }
            using (SaveFileDialog dialog = new SaveFileDialog())
            {
                dialog.Filter = "文本文件 (*.txt)|*.txt|所有文件 (*.*)|*.*";
                dialog.FileName = "哈希计算结果.txt";
                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    try
                    {
                        File.WriteAllText(dialog.FileName, output.Text.Replace("\r\n", "\n").Replace("\n", "\r\n"), new UTF8Encoding(false));
                    }
                    catch (Exception error)
                    {
                        MessageBox.Show(this, "保存失败：" + error.Message, "提示");
                    }
                }
            }
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }
}
