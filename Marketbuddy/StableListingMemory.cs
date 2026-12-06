using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Marketbuddy
{
    // 本檔只有純資料與純函式：不讀遊戲記憶體、不碰 Dalamud，離線測試直接編這一個檔。

    internal readonly record struct StableListingKey(ulong RetainerId, uint ItemId, bool Hq);

    /// <param name="Price">最後一次重掛查價後這一格的單價。</param>
    /// <param name="UnchangedRuns">連續幾次重掛查價都不用改價（改了價＝0）。</param>
    /// <param name="CheckedUtc">最後一次真的查價的時間（被跳過的那幾次不算）。</param>
    internal readonly record struct StableListingRecord(StableListingKey Key, uint Price, int UnchangedRuns, DateTime CheckedUtc);

    /// <summary>
    /// 多角色重掛「跳過久未變動的掛單」的記憶本。不是執行緒安全的，持有者自己上鎖。
    /// <para>久未變動＝同一位僱員的同一件道具（含品質）連續 N 次重掛查價都不用改價、現在架上還是那個價，
    /// 而且最後一次真的查價在 <see cref="RecheckAfter"/> 之內。被跳過不更新查價時間，所以每天跑一次時下一天一定重查。</para>
    /// </summary>
    internal sealed class StableListingBook
    {
        public const string CsvHeader = "retainerId,itemId,hq,price,unchangedRuns,checkedUtc";

        public const int DefaultRuns = 3;
        public const int MinRuns = 2;
        public const int MaxRuns = 20;

        public static readonly TimeSpan RecheckAfter = TimeSpan.FromHours(36);
        public static readonly TimeSpan Retention = TimeSpan.FromDays(14);

        private const string TimestampFormat = "yyyy-MM-dd HH:mm:ss";

        private readonly Dictionary<StableListingKey, StableListingRecord> records = new();

        public StableListingBook(int maxRecords) => MaxRecords = Math.Max(1, maxRecords);

        public int MaxRecords { get; }
        public int Count => records.Count;
        public IEnumerable<StableListingRecord> Records => records.Values;

        public bool TryGet(StableListingKey key, out StableListingRecord record) => records.TryGetValue(key, out record);

        /// <summary>
        /// 記一次真的查價的結果。<paramref name="changed"/>＝這次改了價（或架上價跟上次記的不同）就從 0 重數。
        /// </summary>
        public void NoteChecked(StableListingKey key, uint price, bool changed, DateTime nowUtc)
        {
            if (key.ItemId == 0 || price == 0)
                return;
            var runs = !changed && records.TryGetValue(key, out var old) && old.Price == price
                ? Math.Min(old.UnchangedRuns + 1, MaxRuns)
                : changed ? 0 : 1;
            records[key] = new StableListingRecord(key, price, runs, nowUtc);
        }

        public bool Forget(StableListingKey key) => records.Remove(key);

        public void Clear() => records.Clear();

        /// <summary>讀檔讀回來的一列併進來：已經有的（讀檔前這個工作階段記的）較新就留著。</summary>
        public void Merge(StableListingRecord incoming)
        {
            if (incoming.Key.ItemId == 0 || incoming.Price == 0 || incoming.UnchangedRuns < 0)
                return;
            if (records.TryGetValue(incoming.Key, out var old) && old.CheckedUtc >= incoming.CheckedUtc)
                return;
            records[incoming.Key] = incoming;
        }

        /// <summary>這一格這次不查價：連續不用改價夠多次、架上還是那個價、最後一次查價在時限內。時間在未來一律不跳過。</summary>
        public static bool ShouldSkip(StableListingRecord record, uint listedPrice, DateTime nowUtc, int runsNeeded)
        {
            if (record.Key.ItemId == 0 || listedPrice == 0 || record.Price != listedPrice)
                return false;
            if (record.UnchangedRuns < Math.Clamp(runsNeeded, MinRuns, MaxRuns))
                return false;
            var age = nowUtc - record.CheckedUtc;
            return age >= TimeSpan.FromMinutes(-5) && age < RecheckAfter;
        }

        /// <summary>丟掉超過 <see cref="Retention"/> 沒查過的；還超過上限就從最舊的開始丟。</summary>
        public int Prune(DateTime nowUtc)
        {
            var cutoff = nowUtc - Retention;
            var drop = new List<StableListingKey>();
            foreach (var r in records.Values)
            {
                if (r.CheckedUtc < cutoff)
                    drop.Add(r.Key);
            }

            foreach (var key in drop)
                records.Remove(key);
            var removed = drop.Count;
            if (records.Count <= MaxRecords)
                return removed;

            var ordered = new List<StableListingRecord>(records.Values);
            ordered.Sort((a, b) => a.CheckedUtc != b.CheckedUtc ? a.CheckedUtc.CompareTo(b.CheckedUtc) : CompareKey(a.Key, b.Key));
            for (var i = 0; i < ordered.Count - MaxRecords; i++)
            {
                records.Remove(ordered[i].Key);
                removed++;
            }

            return removed;
        }

        public string ToCsv()
        {
            var ordered = new List<StableListingRecord>(records.Values);
            ordered.Sort((a, b) => CompareKey(a.Key, b.Key));
            var sb = new StringBuilder();
            sb.Append(CsvHeader).Append("\r\n");
            foreach (var r in ordered)
            {
                sb.Append(r.Key.RetainerId.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(r.Key.ItemId.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(r.Key.Hq ? '1' : '0').Append(',')
                    .Append(r.Price.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(r.UnchangedRuns.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(r.CheckedUtc.ToString(TimestampFormat, CultureInfo.InvariantCulture)).Append("\r\n");
            }

            return sb.ToString();
        }

        /// <summary>解析一列；表頭、空行、欄位不對的列回 false（整份檔不會因為一列壞掉而作廢）。</summary>
        public static bool TryParseCsvLine(string line, out StableListingRecord record)
        {
            record = default;
            var f = line.Trim().Split(',');
            if (f.Length != 6 ||
                !ulong.TryParse(f[0], NumberStyles.None, CultureInfo.InvariantCulture, out var retainerId) ||
                !uint.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out var itemId) || itemId == 0 ||
                f[2] is not ("0" or "1") ||
                !uint.TryParse(f[3], NumberStyles.None, CultureInfo.InvariantCulture, out var price) || price == 0 ||
                !int.TryParse(f[4], NumberStyles.None, CultureInfo.InvariantCulture, out var runs) ||
                !DateTime.TryParseExact(f[5], TimestampFormat, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
                return false;
            record = new StableListingRecord(new StableListingKey(retainerId, itemId, f[2] == "1"), price,
                Math.Min(runs, MaxRuns), DateTime.SpecifyKind(at, DateTimeKind.Utc));
            return true;
        }

        private static int CompareKey(StableListingKey a, StableListingKey b)
            => a.RetainerId != b.RetainerId ? a.RetainerId.CompareTo(b.RetainerId)
                : a.ItemId != b.ItemId ? a.ItemId.CompareTo(b.ItemId)
                : a.Hq.CompareTo(b.Hq);
    }
}
