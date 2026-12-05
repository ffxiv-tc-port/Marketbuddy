using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Marketbuddy.Common;
using static Marketbuddy.Common.Dalamud;

namespace Marketbuddy
{
    /// <summary>
    /// 持久化的「批次上架查價低於門檻」記憶，寫在設定目錄的 <see cref="FileName"/>；規則見 <see cref="BelowThresholdRule"/>。
    /// 形狀與 <see cref="LowPriceDelistLedger"/> 相同：寫入在 framework 執行緒；讀檔、寫檔在執行緒池；查詢任何執行緒皆可。
    /// 存檔整份重寫，每次變動踢一次、合併連發，失敗只記一次。
    /// </summary>
    internal static class BelowThresholdLedger
    {
        internal const string FileName = "batch_below_threshold.csv";

        private const int MaxRecords = 3000;

        /// <summary>🔴 只在持有 <see cref="Gate"/> 時碰它。</summary>
        private static readonly BelowThresholdBook Book = new(MaxRecords, BelowThresholdRule.MaxDays);

        /// <summary>🔴 鎖內不做 I/O。</summary>
        private static readonly object Gate = new();

        private static readonly CsvRevisionSaver<string> Saver =
            new(Gate, () => Book.ToCsv(), csv => CsvRewriteFile.Write(FilePath, csv), e => ReportFailure(e, "寫入"));

        private static int loadStarted;
        private static int failureLogged;
        private static int loadFailures;
        private static volatile bool loaded;

        private static string? cachedFilePath;

        private static string FilePath
            => cachedFilePath ??= Path.Combine(PluginInterface.ConfigDirectory.FullName, FileName);

        /// <summary>檔案讀完了沒；沒讀完之前一律不跳過（＝舊行為）。</summary>
        internal static bool Loaded => loaded;

        internal static int Count
        {
            get
            {
                lock (Gate)
                {
                    return Book.Count;
                }
            }
        }

        internal static void BeginLoad()
        {
            if (Interlocked.CompareExchange(ref loadStarted, 1, 0) != 0)
                return;
            Task.Run(LoadCore);
        }

        internal static void Note(VendorSellKey key, uint price, uint vendorUnitPrice)
        {
            if (key.ItemId == 0 || price == 0)
                return;
            var now = DateTime.UtcNow;
            lock (Gate)
            {
                Book.Note(key, now, price, vendorUnitPrice);
                Book.Prune(now);
                Saver.Revision++;
            }

            if (loaded)
                Saver.Kick();
        }

        /// <summary>回 true＝原本有、已拿掉。</summary>
        internal static bool Forget(VendorSellKey key)
        {
            bool removed;
            lock (Gate)
            {
                removed = Book.Forget(key);
                if (removed)
                    Saver.Revision++;
            }

            if (removed && loaded)
                Saver.Kick();
            return removed;
        }

        internal static void Clear()
        {
            lock (Gate)
            {
                Book.Clear();
                Saver.Revision++;
            }

            if (loaded)
                Saver.Kick();
        }

        internal static bool TryGet(VendorSellKey key, out BelowThresholdRecord record)
        {
            lock (Gate)
            {
                return Book.TryGet(key, out record);
            }
        }

        private static void LoadCore()
        {
            var fromFile = new List<BelowThresholdRecord>();
            try
            {
                var path = FilePath;
                if (File.Exists(path))
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    while (reader.ReadLine() is { } line)
                    {
                        if (BelowThresholdBook.TryParseCsvLine(line, out var record))
                            fromFile.Add(record);
                    }
                }
            }
            catch (Exception e)
            {
                // 讀不到＝不標成已載入（沒載入不存檔，原檔不會被空的蓋掉），稍後重讀。
                ReportFailure(e, "讀取");
                CsvLoadRetry.Schedule(Interlocked.Increment(ref loadFailures), LoadCore);
                return;
            }

            if (Volatile.Read(ref loadFailures) > 0)
                Log.Information($"[Marketbuddy] 低於門檻記憶（{FileName}）重讀成功：{fromFile.Count} 筆。");

            bool dirty;
            lock (Gate)
            {
                foreach (var record in fromFile)
                    Book.Merge(record);
                Book.Prune(DateTime.UtcNow);
                Saver.Revision++;
                // 讀檔前就記下的那幾筆要寫回去；純讀檔不必重寫。
                dirty = Saver.Revision - 1 != Saver.SavedRevision;
                if (!dirty)
                    Saver.SavedRevision = Saver.Revision;
                loaded = true;
            }

            if (dirty)
                Saver.Kick();
        }

        private static string ReadRetryNote(string what)
            => what == "讀取" ? "：讀到之前這份紀錄不使用、也不覆寫這個檔，會每隔一段時間重讀" : string.Empty;

        private static void ReportFailure(Exception e, string what)
        {
            if (Interlocked.Exchange(ref failureLogged, 1) != 0)
                return;
            try
            {
                Log.Warning(e, $"[Marketbuddy] 低於門檻記憶{what}失敗（{FileName}）{ReadRetryNote(what)}；本工作階段不再重複回報。");
            }
            catch
            {
                // 記錄失敗絕不能中斷任何流程。
            }
        }
    }
}
