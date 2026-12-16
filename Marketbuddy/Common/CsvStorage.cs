using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Marketbuddy.Common
{
    // 本檔契約：不引用 Dalamud（離線測試直接編它）。落地格式＝UTF-8 BOM＋CRLF 列尾，
    // 與抽出前各紀錄檔自己寫的逐位元組相同；欄位內容與逸出仍由各檔自己的 Format 決定。

    /// <summary>整份重寫式的 CSV 檔：先寫暫存檔再覆蓋過去，寫到一半崩潰不會留下半份檔案。</summary>
    internal static class CsvRewriteFile
    {
        internal static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

        private static readonly UTF8Encoding Utf8NoBom = new(false);

        /// <summary>把 <paramref name="path"/> 換成「BOM＋<paramref name="text"/>」。只從執行緒池呼叫；失敗照常擲出。</summary>
        internal static void Write(string path, string text)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var bytes = Utf8NoBom.GetBytes(text);
            var temp = path + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(Utf8Bom, 0, Utf8Bom.Length);
                stream.Write(bytes, 0, bytes.Length);
            }

            File.Move(temp, path, true);
        }

        /// <summary>逐行讀回來；檔案不存在＝沒有任何一行，讀不動照常擲出。</summary>
        internal static IEnumerable<string> ReadLines(string path)
        {
            if (!File.Exists(path))
                yield break;

            // FileShare.Delete 救不了存檔：目標檔被任何代碼開著時，File.Move 覆蓋一律失敗（給了 Delete 也一樣）。
            // 讀檔與存檔撞上時那一代存檔放棄、檔案留舊版，下一次改動才整份重寫（見 CsvRevisionSaver）。
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            while (reader.ReadLine() is { } line)
                yield return line;
        }
    }

    /// <summary>追加式 CSV 紀錄檔的讀回（與 <see cref="CsvAppendLog{T}"/> 配對）。</summary>
    internal static class CsvAppendFile
    {
        internal delegate bool TryParseLine<T>(string line, out T row);

        /// <summary>
        /// 逐行解析，成功的列依檔案順序加進 <paramref name="into"/>（空行不交給 <paramref name="parse"/>）。
        /// 檔案不存在＝什麼都不加；讀不動照常擲出，已加進去的列留著。
        /// </summary>
        internal static void ReadInto<T>(string path, TryParseLine<T> parse, List<T> into)
        {
            if (!File.Exists(path))
                return;

            // FileShare.ReadWrite：我們自己的 flush 工作可能正開著它在追加。
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            while (reader.ReadLine() is { } line)
            {
                if (line.Length > 0 && parse(line, out var row))
                    into.Add(row);
            }
        }
    }

    /// <summary>
    /// 會整份重寫的紀錄檔「讀不到」時的重讀節奏（測試可以改小）。
    /// 🔴 讀到之前不標成已載入、不整份重寫：把讀失敗當成空紀錄再存檔，就是拿空的蓋掉原檔。
    /// </summary>
    internal static class CsvLoadRetry
    {
        internal static TimeSpan FirstDelay = TimeSpan.FromSeconds(10);
        internal static TimeSpan MaxDelay = TimeSpan.FromSeconds(60);

        private static readonly CancellationTokenSource Stop = new();

        /// <summary>第 <paramref name="failures"/> 次失敗之後隔多久再讀（每次加倍、封頂）。</summary>
        internal static TimeSpan DelayAfter(int failures)
        {
            var ms = FirstDelay.TotalMilliseconds * Math.Pow(2, Math.Clamp(failures - 1, 0, 16));
            return TimeSpan.FromMilliseconds(Math.Min(ms, MaxDelay.TotalMilliseconds));
        }

        /// <summary>隔一段時間在執行緒池上再呼叫 <paramref name="reload"/>；插件卸載後（<see cref="CancelAll"/>）不再呼叫。</summary>
        internal static void Schedule(int failures, Action reload)
        {
            var token = Stop.Token;
            Task.Delay(DelayAfter(failures), token).ContinueWith(t =>
            {
                if (!t.IsCanceled)
                    reload();
            }, TaskScheduler.Default);
        }

        /// <summary>插件卸載時呼叫：排著的重讀全部作廢。</summary>
        internal static void CancelAll()
        {
            try
            {
                Stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 已收。
            }
        }
    }

    /// <summary>追加寫檔失敗後的重試與回報節奏（測試可以改小）。</summary>
    internal static class CsvAppendTiming
    {
        internal static TimeSpan RetryDelay = TimeSpan.FromSeconds(5);
        internal static TimeSpan ReportEvery = TimeSpan.FromMinutes(10);

        /// <summary>開檔失敗時待寫清單最多留幾列；超過就丟最舊的，免得檔案一直鎖著時記憶體無限長。</summary>
        internal static int MaxPendingRows = 20000;
    }

    /// <summary>
    /// 追加式 CSV 紀錄檔：任何執行緒都可以排列，寫檔一律在執行緒池上、同時只有一個 flush。
    /// 檔案不存在或長度 0 時先寫 BOM 與標題列。
    /// 開檔失敗（例如 Excel 鎖著檔）＝那一批原樣放回待寫清單前端，隔 <see cref="CsvAppendTiming.RetryDelay"/> 再試；
    /// 失敗最多每 <see cref="CsvAppendTiming.ReportEvery"/> 回報一次。開了檔之後才失敗的那一批不重寫（可能已寫進一半）。
    /// 🔴 <see cref="Gate"/> 內只碰待寫清單：不做 I/O、不寫 log、不呼叫別的插件。
    /// </summary>
    internal sealed class CsvAppendLog<T>
    {
        private static readonly UTF8Encoding Utf8NoBom = new(false);

        private static readonly string LineEnd = new([(char)13, (char)10]);

        private readonly List<T> pending = [];
        private readonly Func<string> resolvePath;
        private readonly string header;
        private readonly Func<T, string> format;
        private readonly Action<Exception> reportFailure;
        private string? cachedPath;
        private Func<IReadOnlyList<T>>? rewrite;
        private int flushing;
        private int retryPending;
        private readonly object reportGate = new();
        private bool everReported;
        private long lastReportTicks;
        private int droppedSinceReport;

        /// <param name="gate">待寫清單的鎖；擁有者可以拿同一把鎖保護自己的狀態。</param>
        /// <param name="resolvePath">第一次需要時才呼叫一次，結果快取。</param>
        /// <param name="reportFailure">最多每 <see cref="CsvAppendTiming.ReportEvery"/> 呼叫一次；它擲出的例外會被吞掉。</param>
        internal CsvAppendLog(object gate, Func<string> resolvePath, string header, Func<T, string> format,
            Action<Exception> reportFailure)
        {
            Gate = gate;
            this.resolvePath = resolvePath;
            this.header = header;
            this.format = format;
            this.reportFailure = reportFailure;
        }

        internal object Gate { get; }

        internal string FilePath => cachedPath ??= resolvePath();

        /// <summary>還沒落地的列數。</summary>
        internal int PendingCount
        {
            get
            {
                lock (Gate)
                {
                    return pending.Count;
                }
            }
        }

        /// <summary>沒有待寫、沒有待重寫、也沒有 flush 在跑（測試等「真的落地了」用）。</summary>
        internal bool IsIdle
        {
            get
            {
                lock (Gate)
                {
                    return pending.Count == 0 && rewrite == null && Volatile.Read(ref flushing) == 0;
                }
            }
        }

        /// <summary>排一列但不啟動寫檔；之後要呼叫 <see cref="Kick"/>。</summary>
        internal void Enqueue(T row)
        {
            lock (Gate)
            {
                pending.Add(row);
            }
        }

        /// <summary>同 <see cref="Enqueue"/>，但呼叫端已經持有 <see cref="Gate"/>。</summary>
        internal void EnqueueLocked(T row) => pending.Add(row);

        /// <summary>
        /// 下一次 flush 改成整份重寫（暫存檔＋取代）。呼叫端持有 <see cref="Gate"/>；之後要呼叫 <see cref="Kick"/>。
        /// 🔴 <paramref name="snapshotLocked"/> 在 <see cref="Gate"/> 內被呼叫，回傳的列必須涵蓋到那一刻為止排過的每一列
        /// （寫成功後那些待寫列就丟掉）；寫失敗時待寫列照常追加到原檔，原檔不會被動到。
        /// </summary>
        internal void RequestRewriteLocked(Func<IReadOnlyList<T>> snapshotLocked) => rewrite = snapshotLocked;

        /// <summary>
        /// 沒有 flush 在跑就開一個；在跑的那個離開前會再看一次待寫清單。
        /// 開檔失敗後的等待期間不開（到時間會自己再試），免得每排一列就去撞一次鎖著的檔。
        /// </summary>
        internal void Kick()
        {
            if (Volatile.Read(ref retryPending) != 0)
                return;
            if (Interlocked.CompareExchange(ref flushing, 1, 0) != 0)
                return;
            Task.Run(Flush);
        }

        private void Flush()
        {
            var retryLater = false;
            try
            {
                while (true)
                {
                    List<T> batch;
                    IReadOnlyList<T>? all = null;
                    var covered = 0;
                    lock (Gate)
                    {
                        if (rewrite is { } snapshot)
                        {
                            rewrite = null;
                            all = snapshot();
                            covered = pending.Count;
                            batch = [];
                        }
                        else
                        {
                            if (pending.Count == 0)
                                break;
                            batch = new List<T>(pending);
                            pending.Clear();
                        }
                    }

                    if (all != null)
                    {
                        RewriteAll(all);
                        lock (Gate)
                        {
                            pending.RemoveRange(0, covered);
                        }

                        continue;
                    }

                    if (TryWriteBatch(batch) is { } openError)
                    {
                        int dropped;
                        lock (Gate)
                        {
                            dropped = RequeueFrontLocked(batch);
                        }

                        ReportFailure(openError, dropped);
                        retryLater = true;
                        break;
                    }
                }
            }
            catch (Exception e)
            {
                ReportFailure(e, 0);
            }
            finally
            {
                if (retryLater)
                {
                    Volatile.Write(ref retryPending, 1);
                    Volatile.Write(ref flushing, 0);
                    Task.Delay(CsvAppendTiming.RetryDelay).ContinueWith(_ =>
                    {
                        Volatile.Write(ref retryPending, 0);
                        Kick();
                    }, TaskScheduler.Default);
                }
                else
                {
                    Volatile.Write(ref flushing, 0);

                    bool again;
                    lock (Gate)
                    {
                        again = pending.Count > 0 || rewrite != null;
                    }

                    if (again)
                        Kick();
                }
            }
        }

        /// <summary>把開檔失敗的那一批放回待寫清單前端（順序不變）；超過上限丟最舊的。回丟掉幾列。</summary>
        private int RequeueFrontLocked(List<T> batch)
        {
            var room = Math.Max(0, CsvAppendTiming.MaxPendingRows - pending.Count);
            var dropped = Math.Max(0, batch.Count - room);
            if (dropped > 0)
                batch.RemoveRange(0, dropped);
            pending.InsertRange(0, batch);
            return dropped;
        }

        /// <returns>null＝寫完；否則是開檔前後（一個 byte 都還沒寫）的例外，那一批可以原樣重排。</returns>
        private Exception? TryWriteBatch(List<T> batch)
        {
            var rows = new StringBuilder();
            foreach (var row in batch)
                rows.Append(format(row)).Append("\r\n");

            FileStream stream;
            bool needHeader;
            try
            {
                var path = FilePath;
                var directory = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                needHeader = !File.Exists(path) || new FileInfo(path).Length == 0;
                stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            }
            catch (Exception e)
            {
                return e;
            }

            using (stream)
            {
                var text = needHeader ? header + "\r\n" + rows : rows.ToString();
                if (needHeader)
                    stream.Write(CsvRewriteFile.Utf8Bom, 0, CsvRewriteFile.Utf8Bom.Length);
                var bytes = Utf8NoBom.GetBytes(text);
                stream.Write(bytes, 0, bytes.Length);
            }

            return null;
        }

        private void RewriteAll(IReadOnlyList<T> rows)
        {
            var path = FilePath;
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var temp = path + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(CsvRewriteFile.Utf8Bom, 0, CsvRewriteFile.Utf8Bom.Length);
                using var writer = new StreamWriter(stream, Utf8NoBom, 1 << 16);
                writer.Write(header);
                writer.Write(LineEnd);
                foreach (var row in rows)
                {
                    writer.Write(format(row));
                    writer.Write(LineEnd);
                }
            }

            File.Move(temp, path, true);
        }

        private void ReportFailure(Exception e, int dropped)
        {
            int droppedTotal;
            lock (reportGate)
            {
                droppedSinceReport += dropped;
                var now = Environment.TickCount64;
                if (everReported && now - lastReportTicks < (long)CsvAppendTiming.ReportEvery.TotalMilliseconds)
                    return;
                everReported = true;
                lastReportTicks = now;
                droppedTotal = droppedSinceReport;
                droppedSinceReport = 0;
            }

            try
            {
                reportFailure(droppedTotal == 0
                    ? e
                    : new IOException(
                        $"待寫列超過上限 {CsvAppendTiming.MaxPendingRows}，已丟棄最舊的 {droppedTotal} 列", e));
            }
            catch
            {
                // 記錄失敗絕不能中斷寫檔流程。
            }
        }
    }
}
