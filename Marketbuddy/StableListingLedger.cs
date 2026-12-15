using System;
using System.Collections.Generic;
using System.IO;
using Marketbuddy.Common;
using static Marketbuddy.Common.Dalamud;

namespace Marketbuddy
{
    /// <summary>
    /// 持久化的「重掛查價後要不要改價」紀錄，寫在設定目錄的 <see cref="FileName"/>；規則見 <see cref="StableListingBook"/>。
    /// 形狀與 <see cref="BelowThresholdLedger"/> 相同：寫入在 framework 執行緒；讀檔、寫檔在執行緒池；查詢任何執行緒皆可。
    /// 🔴 只決定「這一格這次要不要查價」，不改任何價格；沒讀完之前一律不跳過（＝舊行為）。
    /// </summary>
    internal static class StableListingLedger
    {
        internal const string FileName = "relist_stable_listings.csv";

        private const int MaxRecords = 5000;

        /// <summary>🔴 只在持有 <see cref="Gate"/> 時碰它。</summary>
        private static readonly StableListingBook Book = new(MaxRecords);

        /// <summary>🔴 鎖內不做 I/O。</summary>
        private static readonly object Gate = new();

        private static readonly CsvRevisionSaver<string> Saver =
            new(Gate, () => Book.ToCsv(), csv => CsvRewriteFile.Write(FilePath, csv), "久未變動掛單紀錄", FileName, "",
                static (e, m) => Log.Warning(e, m), static m => Log.Information(m));

        private static string? cachedFilePath;

        private static string FilePath
            => cachedFilePath ??= Path.Combine(PluginInterface.ConfigDirectory.FullName, FileName);

        internal static bool Loaded => Saver.Loaded;

        internal static void BeginLoad() => Saver.BeginLoad(static () =>
        {
            var fromFile = new List<StableListingRecord>();
            foreach (var line in CsvRewriteFile.ReadLines(FilePath))
            {
                if (StableListingBook.TryParseCsvLine(line, out var record))
                    fromFile.Add(record);
            }

            return () =>
            {
                foreach (var record in fromFile)
                    Book.Merge(record);
                Book.Prune(DateTime.UtcNow);
            };
        });

        internal static void NoteChecked(StableListingKey key, uint price, bool changed)
        {
            if (key.ItemId == 0 || price == 0)
                return;
            var now = DateTime.UtcNow;
            lock (Gate)
            {
                Book.NoteChecked(key, price, changed, now);
                Book.Prune(now);
                Saver.Revision++;
            }

            Saver.Kick();
        }

        internal static void Forget(StableListingKey key)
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
        }

        /// <summary>這一格這次可以不查價（見 <see cref="StableListingBook.ShouldSkip"/>）；還沒讀完檔一律 false。</summary>
        internal static bool ShouldSkip(StableListingKey key, uint listedPrice, int runsNeeded)
        {
            if (!Saver.Loaded)
                return false;
            lock (Gate)
            {
                return Book.TryGet(key, out var record)
                       && StableListingBook.ShouldSkip(record, listedPrice, DateTime.UtcNow, runsNeeded);
            }
        }
    }
}
