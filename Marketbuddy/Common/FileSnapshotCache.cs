using System;
using System.IO;

namespace Marketbuddy.Common
{
    // 本檔契約：不引用 Dalamud（離線探針直接載入它）。

    /// <summary>
    /// 整份讀一個檔算出的結果：檔案的寫入時間與長度都沒變、而且還沒超過最長沿用時間，就沿用上一次的結果。
    /// 讀不到（<c>read</c> 回 null）不留快取，下一次照樣重讀，也絕不拿舊結果頂替。
    /// 🔴 同一個結果會交出去很多次，拿到的人只能讀、不能改。可在任何執行緒呼叫；同時呼叫最多是各讀一次。
    /// </summary>
    internal sealed class FileSnapshotCache<T> where T : class
    {
        private readonly Func<string?, T?> read;
        private readonly long maxAgeMs;
        private readonly Func<long> clockMs;
        private volatile Entry? entry;

        /// <param name="maxAge">最長沿用時間：萬一檔案換了內容、時間與長度卻都沒變，最晚這麼久之後也會重讀。</param>
        /// <param name="clockMs">單調遞增的毫秒時鐘；省略＝<see cref="Environment.TickCount64"/>。</param>
        internal FileSnapshotCache(Func<string?, T?> read, TimeSpan maxAge, Func<long>? clockMs = null)
        {
            this.read = read;
            maxAgeMs = (long)maxAge.TotalMilliseconds;
            this.clockMs = clockMs ?? (static () => Environment.TickCount64);
        }

        internal T? Get(string? path)
        {
            var now = clockMs();
            var before = StampOf(path);
            var cached = entry;
            if (before != null && cached != null && cached.Stamp == before && now - cached.ReadAtMs < maxAgeMs)
                return cached.Value;

            var value = read(path);
            // 讀的途中檔案被換掉：這次的結果照用，但不知道它對應哪一版，所以不留。
            entry = value != null && before != null && StampOf(path) == before
                ? new Entry(before, now, value)
                : null;
            return value;
        }

        /// <summary>只問檔案系統、不開檔（開著檔會擋到對方用改名取代的存檔）。檔案不在或問不到時回 null。</summary>
        private static Stamp? StampOf(string? path)
        {
            if (string.IsNullOrEmpty(path))
                return null;
            try
            {
                var info = new FileInfo(path);
                return info.Exists ? new Stamp(path, info.LastWriteTimeUtc, info.Length) : null;
            }
            catch
            {
                return null;
            }
        }

        private sealed record Stamp(string Path, DateTime WrittenUtc, long Length);

        private sealed record Entry(Stamp Stamp, long ReadAtMs, T Value);
    }
}
