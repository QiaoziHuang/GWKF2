using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace MesDatas.Services
{
    /// <summary>
    /// 单条已成功打印条码的历史记录。
    /// </summary>
    public sealed class PrintBarcodeHistoryEntry
    {
        public string Barcode { get; set; }

        public DateTime PrintedAt { get; set; }

        public string PlanNo { get; set; }

        public bool ManualOverride { get; set; }
    }

    /// <summary>
    /// 打印前防重检查结果。
    /// </summary>
    public sealed class PrePrintCheckResult
    {
        public PrePrintCheckResult()
        {
            TimeWindow = PrintBarcodeHistoryStore.DefaultDuplicateWindow;
            RecentCountLimit = PrintBarcodeHistoryStore.DefaultRecentCount;
        }

        public string Barcode { get; set; }

        public bool HitWithinTimeWindow { get; set; }

        public bool HitWithinRecentCount { get; set; }

        public bool IsDuplicate
        {
            get { return HitWithinTimeWindow || HitWithinRecentCount; }
        }

        public DateTime? LastPrintedAt { get; set; }

        public int? RecentPositionFromLatest { get; set; }

        public TimeSpan? ElapsedSinceLastPrint { get; set; }

        public TimeSpan TimeWindow { get; set; }

        public int RecentCountLimit { get; set; }

        /// <summary>
        /// 构造【勾选启用（严格阻断模式）】单“确定”按钮弹窗提示文案。
        /// </summary>
        public string BuildStrictBlockPromptMessage()
        {
            var sb = BuildDuplicateSummaryHeader();
            sb.AppendLine();
            sb.Append("点击【确定】通知PLC（随后将在首页运行状态框以红字提示报警，请点击“报警清除”后排除该产品并复位）。");
            return sb.ToString();
        }

        /// <summary>
        /// 构造【未勾选启用（人工可选模式）】“是/否”双按钮弹窗提示文案。
        /// </summary>
        public string BuildOptionalConfirmPromptMessage()
        {
            var sb = BuildDuplicateSummaryHeader();
            sb.AppendLine();
            sb.AppendLine("点击【是(Yes)】：强制打出条码");
            sb.Append("点击【否(No)】：通知PLC把产品排出");
            return sb.ToString();
        }

        /// <summary>
        /// 构造首页运行状态框与报警提示区的红字报警文案。
        /// </summary>
        public string BuildHomeAlarmMessage()
        {
            string reason = BuildHitReasonShortText();
            string timePart = LastPrintedAt.HasValue
                ? string.Format("（上次打印:{0:HH:mm:ss}）", LastPrintedAt.Value)
                : string.Empty;
            return string.Format("【打印防重报警】条码[{0}]{1}出现重复{2}，请点击“报警清除”通知PLC排除！", Barcode, reason, timePart);
        }

        /// <summary>
        /// 兼容入口：默认返回人工可选模式弹窗文案。
        /// </summary>
        public string BuildPromptMessage()
        {
            return BuildOptionalConfirmPromptMessage();
        }

        private string BuildHitReasonShortText()
        {
            if (HitWithinTimeWindow && HitWithinRecentCount)
                return string.Format("在一小时内且在前{0}个", RecentCountLimit);

            if (HitWithinTimeWindow)
                return "在一小时内";

            return string.Format("在前{0}个", RecentCountLimit);
        }

        private StringBuilder BuildDuplicateSummaryHeader()
        {
            string headline;
            if (HitWithinTimeWindow && HitWithinRecentCount)
            {
                headline = string.Format("条码 [{0}] 在一小时内且在前 {1} 个出现重复！", Barcode, RecentCountLimit);
            }
            else if (HitWithinTimeWindow)
            {
                headline = string.Format("条码 [{0}] 在一小时内出现重复！", Barcode);
            }
            else
            {
                headline = string.Format("条码 [{0}] 在前 {1} 个出现重复！", Barcode, RecentCountLimit);
            }

            var details = new List<string>();
            if (LastPrintedAt.HasValue)
            {
                details.Add(string.Format("上次打印时间：{0:yyyy-MM-dd HH:mm:ss}", LastPrintedAt.Value));
            }

            if (ElapsedSinceLastPrint.HasValue)
            {
                details.Add(string.Format("距今：{0}", FormatElapsed(ElapsedSinceLastPrint.Value)));
            }

            if (RecentPositionFromLatest.HasValue)
            {
                details.Add(string.Format("最近顺序：倒数第 {0} 个", RecentPositionFromLatest.Value));
            }

            var sb = new StringBuilder();
            sb.AppendLine(headline);
            if (details.Count > 0)
            {
                sb.AppendLine();
                foreach (string detail in details)
                {
                    sb.AppendLine(detail);
                }
            }

            return sb;
        }

        private static string FormatElapsed(TimeSpan elapsed)
        {
            if (elapsed < TimeSpan.Zero)
                elapsed = TimeSpan.Zero;

            int totalHours = (int)elapsed.TotalHours;
            if (totalHours > 0)
                return string.Format("{0}小时{1}分{2}秒", totalHours, elapsed.Minutes, elapsed.Seconds);

            if (elapsed.Minutes > 0)
                return string.Format("{0}分{1}秒", elapsed.Minutes, elapsed.Seconds);

            return string.Format("{0}秒", elapsed.Seconds);
        }
    }

    /// <summary>
    /// 条码打印历史缓存与防重检查器。
    /// <para>同时维护“近1小时”与“最近20个不重复条码”两个窗口，并落盘持久化以兼容软件重启。</para>
    /// </summary>
    public sealed class PrintBarcodeHistoryStore
    {
        public const string DefaultCacheRootPath = @"D:\KaiFaLogs\打印条码历史缓存";
        public static readonly TimeSpan DefaultDuplicateWindow = TimeSpan.FromHours(1);
        public const int DefaultRecentCount = 20;

        private readonly object _syncRoot = new object();
        private readonly string _storageFilePath;
        private readonly TimeSpan _duplicateWindow;
        private readonly int _recentCount;
        private readonly List<PrintBarcodeHistoryEntry> _entries = new List<PrintBarcodeHistoryEntry>();
        private bool _isLoaded;

        public PrintBarcodeHistoryStore(
            string storageFilePath = null,
            TimeSpan? duplicateWindow = null,
            int recentCount = DefaultRecentCount)
        {
            _storageFilePath = string.IsNullOrWhiteSpace(storageFilePath)
                ? BuildDefaultStoragePath("Default")
                : storageFilePath;
            _duplicateWindow = duplicateWindow.HasValue && duplicateWindow.Value > TimeSpan.Zero
                ? duplicateWindow.Value
                : DefaultDuplicateWindow;
            _recentCount = Math.Max(recentCount, 1);
        }

        public string StorageFilePath
        {
            get { return _storageFilePath; }
        }

        public TimeSpan DuplicateWindow
        {
            get { return _duplicateWindow; }
        }

        public int RecentCount
        {
            get { return _recentCount; }
        }

        public int Count
        {
            get
            {
                lock (_syncRoot)
                {
                    EnsureLoadedLocked();
                    return _entries.Count;
                }
            }
        }

        public static string BuildDefaultStoragePath(string scopeName)
        {
            string safeScope = CreateSafeFileName(string.IsNullOrWhiteSpace(scopeName) ? "Default" : scopeName.Trim());
            return Path.Combine(DefaultCacheRootPath, safeScope + ".json");
        }

        /// <summary>
        /// 从本地缓存文件加载历史打印记录。
        /// </summary>
        public void Load()
        {
            lock (_syncRoot)
            {
                LoadFromDiskLocked();
                _isLoaded = true;
            }
        }

        /// <summary>
        /// 在调用 GETPRINTDATA 之前执行双规则防重检查（近1小时 + 最近20个条码）。
        /// </summary>
        public PrePrintCheckResult Check(string barcode, DateTime? now = null)
        {
            string normalized = NormalizeBarcode(barcode);
            var result = new PrePrintCheckResult
            {
                Barcode = normalized,
                TimeWindow = _duplicateWindow,
                RecentCountLimit = _recentCount
            };

            if (string.IsNullOrEmpty(normalized))
                return result;

            DateTime checkTime = now ?? DateTime.Now;

            lock (_syncRoot)
            {
                EnsureLoadedLocked();

                int foundIndex = FindLastIndexLocked(normalized);
                if (foundIndex < 0)
                    return result;

                PrintBarcodeHistoryEntry matched = _entries[foundIndex];
                TimeSpan elapsed = checkTime - matched.PrintedAt;
                int positionFromLatest = _entries.Count - foundIndex;

                result.LastPrintedAt = matched.PrintedAt;
                result.ElapsedSinceLastPrint = elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed;
                result.HitWithinTimeWindow = elapsed <= _duplicateWindow;
                result.HitWithinRecentCount = positionFromLatest <= _recentCount;
                if (result.HitWithinRecentCount)
                {
                    result.RecentPositionFromLatest = positionFromLatest;
                }

                return result;
            }
        }

        /// <summary>
        /// 记录一次成功打印的条码，并同步裁剪与落盘持久化。
        /// </summary>
        public void RecordPrinted(
            string barcode,
            DateTime? printedAt = null,
            string planNo = null,
            bool manualOverride = false,
            Action<Exception> onPersistError = null)
        {
            string normalized = NormalizeBarcode(barcode);
            if (string.IsNullOrEmpty(normalized))
                return;

            DateTime recordTime = printedAt ?? DateTime.Now;
            List<PrintBarcodeHistoryEntry> snapshot;

            lock (_syncRoot)
            {
                EnsureLoadedLocked();

                // 同一条码重打时更新到最新位置，避免重复占用最近20个不重复条码名额。
                _entries.RemoveAll(item =>
                    string.Equals(item.Barcode, normalized, StringComparison.OrdinalIgnoreCase));

                _entries.Add(new PrintBarcodeHistoryEntry
                {
                    Barcode = normalized,
                    PrintedAt = recordTime,
                    PlanNo = (planNo ?? string.Empty).Trim(),
                    ManualOverride = manualOverride
                });

                PruneLocked(recordTime);
                snapshot = _entries.Select(CloneEntry).ToList();
            }

            try
            {
                PersistSnapshot(snapshot);
            }
            catch (Exception ex)
            {
                if (onPersistError != null)
                {
                    onPersistError(ex);
                }
            }
        }

        private void EnsureLoadedLocked()
        {
            if (_isLoaded)
                return;

            LoadFromDiskLocked();
            _isLoaded = true;
        }

        private void LoadFromDiskLocked()
        {
            _entries.Clear();
            if (!File.Exists(_storageFilePath))
                return;

            try
            {
                string json = File.ReadAllText(_storageFilePath, Encoding.UTF8);
                List<PrintBarcodeHistoryEntry> loaded = JsonConvert.DeserializeObject<List<PrintBarcodeHistoryEntry>>(json);
                if (loaded == null || loaded.Count == 0)
                    return;

                var deduped = new Dictionary<string, PrintBarcodeHistoryEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (PrintBarcodeHistoryEntry item in loaded)
                {
                    if (item == null) continue;
                    string normalized = NormalizeBarcode(item.Barcode);
                    if (string.IsNullOrEmpty(normalized)) continue;

                    PrintBarcodeHistoryEntry existing;
                    if (!deduped.TryGetValue(normalized, out existing) || item.PrintedAt >= existing.PrintedAt)
                    {
                        deduped[normalized] = new PrintBarcodeHistoryEntry
                        {
                            Barcode = normalized,
                            PrintedAt = item.PrintedAt,
                            PlanNo = (item.PlanNo ?? string.Empty).Trim(),
                            ManualOverride = item.ManualOverride
                        };
                    }
                }

                _entries.AddRange(deduped.Values.OrderBy(item => item.PrintedAt));
            }
            catch
            {
                // 缓存文件损坏时不阻断打印流程，从空历史重新累计。
                _entries.Clear();
            }
        }

        private int FindLastIndexLocked(string normalizedBarcode)
        {
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_entries[i].Barcode, normalizedBarcode, StringComparison.OrdinalIgnoreCase))
                    return i;
            }

            return -1;
        }

        /// <summary>
        /// 仅清理同时超出“近1小时”且超出“最近20个”的旧记录，保证两个窗口互不影响。
        /// </summary>
        private void PruneLocked(DateTime referenceTime)
        {
            if (_entries.Count <= _recentCount)
                return;

            int protectedStartIndex = _entries.Count - _recentCount;
            var kept = new List<PrintBarcodeHistoryEntry>(_entries.Count);

            for (int i = 0; i < _entries.Count; i++)
            {
                PrintBarcodeHistoryEntry entry = _entries[i];
                bool inRecentWindow = i >= protectedStartIndex;
                bool inTimeWindow = (referenceTime - entry.PrintedAt) <= _duplicateWindow;
                if (inRecentWindow || inTimeWindow)
                {
                    kept.Add(entry);
                }
            }

            _entries.Clear();
            _entries.AddRange(kept);
        }

        private void PersistSnapshot(List<PrintBarcodeHistoryEntry> snapshot)
        {
            string directory = Path.GetDirectoryName(_storageFilePath);
            if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string json = JsonConvert.SerializeObject(snapshot, Formatting.Indented);
            string tempPath = _storageFilePath + ".tmp";
            File.WriteAllText(tempPath, json, Encoding.UTF8);

            if (File.Exists(_storageFilePath))
            {
                File.Delete(_storageFilePath);
            }

            File.Move(tempPath, _storageFilePath);
        }

        private static PrintBarcodeHistoryEntry CloneEntry(PrintBarcodeHistoryEntry entry)
        {
            return new PrintBarcodeHistoryEntry
            {
                Barcode = entry.Barcode,
                PrintedAt = entry.PrintedAt,
                PlanNo = entry.PlanNo,
                ManualOverride = entry.ManualOverride
            };
        }

        private static string NormalizeBarcode(string barcode)
        {
            return (barcode ?? string.Empty).Trim();
        }

        private static string CreateSafeFileName(string name)
        {
            string safe = string.Concat((name ?? string.Empty).Split(Path.GetInvalidFileNameChars()));
            return string.IsNullOrWhiteSpace(safe) ? "Default" : safe;
        }
    }
}
