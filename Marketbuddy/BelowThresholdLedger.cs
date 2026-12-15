using System;
using System.Collections.Generic;
using System.IO;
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
            new(Gate, () => Book.ToCsv(), csv => CsvRewriteFile.Write(FilePath, csv), "低於門檻記憶", FileName, "",
                static (e, m) => Log.Warning(e, m), static m => Log.Information(m));

        private static string? cachedFilePath;

        private static string FilePath
            => cachedFilePath ??= Path.Combine(PluginInterface.ConfigDirectory.FullName, FileName);

        /// <summary>檔案讀完了沒；沒讀完之前一律不跳過（＝舊行為）。</summary>
        internal static bool Loaded => Saver.Loaded;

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

        internal static void BeginLoad() => Saver.BeginLoad(static () =>
        {
            var fromFile = new List<BelowThresholdRecord>();
            foreach (var line in CsvRewriteFile.ReadLines(FilePath))
            {
                if (BelowThresholdBook.TryParseCsvLine(line, out var record))
                    fromFile.Add(record);
            }

            return () =>
            {
                foreach (var record in fromFile)
                    Book.Merge(record);
                Book.Prune(DateTime.UtcNow);
            };
        });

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

            if (removed)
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

            Saver.Kick();
        }

        internal static bool TryGet(VendorSellKey key, out BelowThresholdRecord record)
        {
            lock (Gate)
            {
                return Book.TryGet(key, out record);
            }
        }
    }
}
