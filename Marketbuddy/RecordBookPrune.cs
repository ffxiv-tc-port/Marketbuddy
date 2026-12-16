using System;
using System.Collections.Generic;

namespace Marketbuddy
{
    // 本檔契約：純函式、不碰 Dalamud（離線測試直接編它）。

    /// <summary>有上限的紀錄本共用的修剪：BelowThresholdBook、LowPriceDelistBook、StableListingBook。</summary>
    internal static class RecordBookPrune
    {
        /// <summary>
        /// 丟掉 <paramref name="timeOf"/> 早於 <paramref name="cutoff"/> 的；還超過 <paramref name="maxRecords"/>
        /// 就從最舊的開始丟（同時間依 <paramref name="compareKey"/>）。回傳丟掉幾列。
        /// </summary>
        internal static int Prune<TKey, TRecord>(Dictionary<TKey, TRecord> records, DateTime cutoff, int maxRecords,
            Func<TRecord, DateTime> timeOf, Func<TRecord, TKey> keyOf, Comparison<TKey> compareKey)
            where TKey : notnull
        {
            var drop = new List<TKey>();
            foreach (var r in records.Values)
            {
                if (timeOf(r) < cutoff)
                    drop.Add(keyOf(r));
            }

            foreach (var key in drop)
                records.Remove(key);
            var removed = drop.Count;
            if (records.Count <= maxRecords)
                return removed;

            var ordered = new List<TRecord>(records.Values);
            ordered.Sort((a, b) => timeOf(a) != timeOf(b)
                ? timeOf(a).CompareTo(timeOf(b))
                : compareKey(keyOf(a), keyOf(b)));
            for (var i = 0; i < ordered.Count - maxRecords; i++)
            {
                records.Remove(keyOf(ordered[i]));
                removed++;
            }

            return removed;
        }
    }
}
