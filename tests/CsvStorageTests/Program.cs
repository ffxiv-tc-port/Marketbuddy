using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Marketbuddy.Common;

// 逐位元組比對：CsvAppendLog／CsvRewriteFile 對上抽出前各紀錄檔自己的寫檔碼（下面 Legacy*，逐字保留）。
// 執行：dotnet run -c Release --project tests/CsvStorageTests/CsvStorageTests.csproj
// 回傳碼：0＝全部通過；1＝有情境失敗。

internal static class Program
{
    private const string Header = "timestampUtc,worldId,worldName,itemId";

    private static readonly string[] Rows =
    [
        "2026-11-17 01:02:03,4028,伊弗利特,5106",
        "2026-11-17 01:02:04,4029,\"逗號,在裡面\",5107",
        "2026-11-17 01:02:05,4030,\"引號\"\"在裡面\",5108",
        "2026-11-17 01:02:06,4031,\"換行\r\n在裡面\",5109",
        "",
    ];

    private static int failures;
    private static int passes;
    private static string root = string.Empty;

    private static int Main()
    {
        CsvAppendTiming.RetryDelay = TimeSpan.FromMilliseconds(100);
        root = Path.Combine(Path.GetTempPath(), "mb-csvstorage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            AppendToMissingFileInMissingDirectory();
            AppendToEmptyFile();
            AppendToExistingFile();
            AppendInManyBatches();
            AppendFailureReportedOnce();
            LockedFileRetriedEachRowOnce();
            FailureReportedAgainAfterWindow();
            RequeueCapDropsOldestAndSays();
            RewriteNewFile();
            RewriteShrinksExistingFile();
            RewriteEmptyText();
            SaverCoalescesBurst();
            SaverGivesUpFailedGeneration();
            SaverChangeDuringWrite();
            SaverKeepsFileUntilItWasRead();
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* 暫存目錄清不掉不影響結論 */ }
        }

        Console.WriteLine($"passed {passes}, failed {failures}");
        return failures == 0 ? 0 : 1;
    }

    private static void Check(string name, bool ok, string detail = "")
    {
        if (ok)
        {
            passes++;
            return;
        }

        failures++;
        Console.WriteLine($"FAIL {name} {detail}");
    }

    private static string Fresh(string name, string? subdir = null)
    {
        var dir = subdir == null ? root : Path.Combine(root, subdir);
        return Path.Combine(dir, name);
    }

    // ---- 抽出前的寫檔碼（PriceSurveyLog／ShoppingSurveyLog／RetainerSalesLog.WriteBatch 三份相同） ----
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    private static void LegacyWriteBatch(string path, List<string> batch)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var needHeader = !File.Exists(path) || new FileInfo(path).Length == 0;

        var text = new StringBuilder();
        if (needHeader)
            text.Append(Header).Append("\r\n");
        foreach (var row in batch)
            text.Append(row).Append("\r\n");

        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        if (needHeader)
            stream.Write(Utf8Bom, 0, Utf8Bom.Length);
        var bytes = new UTF8Encoding(false).GetBytes(text.ToString());
        stream.Write(bytes, 0, bytes.Length);
    }

    // ---- 抽出前的整份重寫尾段（PendingActions／PriceSurveyWorldLog／RetainerMarketWatcher／LowPriceDelistLedger／RetainerListingAge 五份相同） ----
    private static void LegacyWriteAll(string path, string text)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var bytes = new UTF8Encoding(false).GetBytes(text);
        var temp = path + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(Utf8Bom, 0, Utf8Bom.Length);
            stream.Write(bytes, 0, bytes.Length);
        }

        File.Move(temp, path, true);
    }

    private static CsvAppendLog<string> NewLog(string path, Action<Exception>? onFailure = null)
        => new(new object(), () => path, Header, row => row, onFailure ?? (e => throw new Exception("unexpected", e)));

    /// <summary>等 flush 把檔案寫成預期內容；逾時就回當下的內容讓比對失敗。</summary>
    private static byte[] WaitFor(string path, byte[] expected, CsvAppendLog<string> log)
    {
        var sw = Stopwatch.StartNew();
        byte[] actual = [];
        while (sw.ElapsedMilliseconds < 5000)
        {
            if (log.PendingCount == 0 && File.Exists(path))
            {
                try
                {
                    actual = File.ReadAllBytes(path);
                }
                catch (IOException)
                {
                    Thread.Sleep(10);
                    continue;
                }

                if (actual.AsSpan().SequenceEqual(expected))
                    return actual;
            }

            Thread.Sleep(10);
        }

        return actual;
    }

    private static void CompareAppend(string name, string? seed, List<List<string>> batches)
    {
        var legacyPath = Fresh(name + ".legacy.csv", name + "-legacy");
        var newPath = Fresh(name + ".new.csv", name + "-new");
        if (seed != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(legacyPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(newPath)!);
            File.WriteAllBytes(legacyPath, Encoding.UTF8.GetBytes(seed));
            File.WriteAllBytes(newPath, Encoding.UTF8.GetBytes(seed));
        }

        foreach (var batch in batches)
            LegacyWriteBatch(legacyPath, batch);
        var expected = File.ReadAllBytes(legacyPath);

        var log = NewLog(newPath);
        foreach (var batch in batches)
        {
            foreach (var row in batch)
                log.Enqueue(row);
            log.Kick();
        }

        var actual = WaitFor(newPath, expected, log);
        Check(name, actual.AsSpan().SequenceEqual(expected),
            $"expected {expected.Length} bytes, got {actual.Length}");
        Check(name + ".path", log.FilePath == newPath);
    }

    private static void AppendToMissingFileInMissingDirectory()
        => CompareAppend("append-missing", null, [Rows.ToList()]);

    private static void AppendToEmptyFile()
        => CompareAppend("append-empty", string.Empty, [Rows.ToList()]);

    private static void AppendToExistingFile()
        => CompareAppend("append-existing", (char)0xFEFF + Header + "\r\nold,1,舊,2\r\n", [Rows.ToList()]);

    private static void AppendInManyBatches()
        => CompareAppend("append-batches", null,
            Enumerable.Range(0, 40).Select(i => new List<string> { $"row{i},{i},名{i},{i * 7}" }).ToList());

    private static void AppendFailureReportedOnce()
    {
        // 路徑本身是目錄 ⇒ FileStream 一定開不了。
        var path = Fresh("is-a-directory");
        Directory.CreateDirectory(path);
        var reports = 0;
        var log = NewLog(path, _ =>
        {
            Interlocked.Increment(ref reports);
            throw new InvalidOperationException("reporter throws; must be swallowed");
        });

        // 開檔失敗會隔 RetryDelay 重試；回報窗（預設 10 分鐘）內不論重試幾次都只報一次。
        for (var i = 0; i < 3; i++)
        {
            log.Enqueue("x");
            log.Kick();
            Thread.Sleep(350);
        }

        Check("append-failure-once", Volatile.Read(ref reports) == 1, $"reports={reports}");
        Check("append-failure-rows-kept", log.PendingCount == 3, $"pending={log.PendingCount}");
    }

    /// <summary>檔案被獨佔鎖住（像 Excel 開著）：那一批不丟，解鎖後每列恰好寫進一次、順序不變。</summary>
    private static void LockedFileRetriedEachRowOnce()
    {
        var path = Fresh("locked.csv", "locked");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var reports = 0;
        var log = NewLog(path, _ => Interlocked.Increment(ref reports));
        var expectedRows = new List<string>();
        using (new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            for (var i = 0; i < 5; i++)
            {
                var row = $"locked{i},{i}";
                expectedRows.Add(row);
                log.Enqueue(row);
                log.Kick();
                Thread.Sleep(30);
            }

            var sw = Stopwatch.StartNew();
            while (Volatile.Read(ref reports) == 0 && sw.ElapsedMilliseconds < 2000)
                Thread.Sleep(10);
            Check("locked.reported", Volatile.Read(ref reports) >= 1, $"reports={reports}");
            Check("locked.rows-kept", log.PendingCount == 5, $"pending={log.PendingCount}");
        }

        var tail = "after-unlock,9";
        expectedRows.Add(tail);
        log.Enqueue(tail);
        log.Kick();

        var expected = new List<byte>(CsvRewriteFile.Utf8Bom);
        expected.AddRange(Encoding.UTF8.GetBytes(Header + "\r\n" + string.Concat(expectedRows.Select(r => r + "\r\n"))));
        var actual = WaitFor(path, expected.ToArray(), log);
        var text = actual.Length > 3 ? Encoding.UTF8.GetString(actual, 3, actual.Length - 3) : string.Empty;
        Check("locked.each-row-once", actual.AsSpan().SequenceEqual(expected.ToArray()), $"got: {text.Replace("\r\n", " | ")}");
        Check("locked.reports-once", Volatile.Read(ref reports) == 1, $"reports={reports}");
    }

    /// <summary>過了回報窗還在失敗就再報一次（以前整個工作階段只報一次）。</summary>
    private static void FailureReportedAgainAfterWindow()
    {
        var path = Fresh("is-a-directory-2");
        Directory.CreateDirectory(path);
        var reports = 0;
        var log = NewLog(path, _ => Interlocked.Increment(ref reports));
        var old = CsvAppendTiming.ReportEvery;
        CsvAppendTiming.ReportEvery = TimeSpan.FromMilliseconds(250);
        try
        {
            log.Enqueue("x");
            log.Kick();
            Thread.Sleep(900);
        }
        finally
        {
            CsvAppendTiming.ReportEvery = old;
        }

        var r = Volatile.Read(ref reports);
        Check("report-again-after-window", r >= 2 && r <= 5, $"reports={r}");
    }

    /// <summary>一直寫不進去時待寫清單有上限：丟最舊的、留最新的，回報裡說丟了幾列。</summary>
    private static void RequeueCapDropsOldestAndSays()
    {
        var path = Fresh("is-a-directory-3");
        Directory.CreateDirectory(path);
        string? message = null;
        var log = NewLog(path, e => Volatile.Write(ref message, e.Message));
        var old = CsvAppendTiming.MaxPendingRows;
        CsvAppendTiming.MaxPendingRows = 4;
        try
        {
            for (var i = 0; i < 6; i++)
                log.Enqueue($"cap{i}");
            log.Kick();
            var sw = Stopwatch.StartNew();
            while (Volatile.Read(ref message) == null && sw.ElapsedMilliseconds < 2000)
                Thread.Sleep(10);
        }
        finally
        {
            CsvAppendTiming.MaxPendingRows = old;
        }

        Check("cap.pending", log.PendingCount == 4, $"pending={log.PendingCount}");
        Check("cap.says-dropped", Volatile.Read(ref message)?.Contains("2 列") == true, $"message={message}");
    }

    private static void CompareRewrite(string name, string? seed, string text)
    {
        var legacyPath = Fresh(name + ".legacy.csv", name + "-legacy");
        var newPath = Fresh(name + ".new.csv", name + "-new");
        if (seed != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(legacyPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(newPath)!);
            File.WriteAllText(legacyPath, seed);
            File.WriteAllText(newPath, seed);
        }

        LegacyWriteAll(legacyPath, text);
        CsvRewriteFile.Write(newPath, text);

        var expected = File.ReadAllBytes(legacyPath);
        var actual = File.ReadAllBytes(newPath);
        Check(name, actual.AsSpan().SequenceEqual(expected), $"expected {expected.Length} bytes, got {actual.Length}");
        Check(name + ".no-temp", !File.Exists(newPath + ".tmp"));
    }

    private static string RewriteText()
    {
        var text = new StringBuilder();
        text.Append(Header).Append("\r\n");
        foreach (var row in Rows)
            text.Append(row).Append("\r\n");
        return text.ToString();
    }

    private static void RewriteNewFile() => CompareRewrite("rewrite-new", null, RewriteText());

    private static void RewriteShrinksExistingFile()
        => CompareRewrite("rewrite-shrink", new string('x', 10000), RewriteText());

    private static void RewriteEmptyText() => CompareRewrite("rewrite-empty", "old", string.Empty);

    // ---- CsvRevisionSaver：一陣連發只要求最後落地的是最新那一份；寫失敗放棄那一代、不自己重試。
    private sealed class SaverRig
    {
        internal readonly object Gate = new();
        internal int State;
        internal int Attempts;
        internal int Failures;
        internal volatile int Written = -1;
        internal volatile bool FailWrites;
        internal Action? DuringWrite;
        internal readonly CsvRevisionSaver<int> Saver;

        internal SaverRig(bool load = true)
        {
            Saver = new CsvRevisionSaver<int>(Gate, () => State, Write, "測試", "test.csv", "",
                (_, _) => Interlocked.Increment(ref Failures), _ => { });
            if (load)
                Saver.BeginLoad(() => () => { }).Wait();
        }

        private void Write(int snapshot)
        {
            Interlocked.Increment(ref Attempts);
            var fail = FailWrites;
            Interlocked.Exchange(ref DuringWrite, null)?.Invoke();
            if (fail)
                throw new IOException("simulated");
            Thread.Sleep(1);
            Written = snapshot;
        }

        internal void Change(int value)
        {
            lock (Gate)
            {
                State = value;
                Saver.Revision++;
            }

            Saver.Kick();
        }

        internal bool Settled()
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 5000)
            {
                lock (Gate)
                {
                    if (Saver.Revision == Saver.SavedRevision)
                        break;
                }

                Thread.Sleep(5);
            }

            Thread.Sleep(100);
            lock (Gate)
            {
                return Saver.Revision == Saver.SavedRevision;
            }
        }
    }

    private static void SaverCoalescesBurst()
    {
        var rig = new SaverRig();
        for (var i = 1; i <= 200; i++)
            rig.Change(i);
        var settled = rig.Settled();
        Check("saver-burst-settles", settled);
        Check("saver-burst-last-wins", rig.Written == 200, $"written={rig.Written}");
        Check("saver-burst-coalesced", rig.Attempts is > 0 and < 200, $"attempts={rig.Attempts}");
    }

    private static void SaverGivesUpFailedGeneration()
    {
        var rig = new SaverRig { FailWrites = true };
        rig.Change(1);
        var settled = rig.Settled();
        Check("saver-fail-generation-given-up", settled, "SavedRevision never caught up");
        Check("saver-fail-no-retry", rig.Attempts == 1 && rig.Failures == 1,
            $"attempts={rig.Attempts} failures={rig.Failures}");

        rig.FailWrites = false;
        rig.Change(2);
        Check("saver-fail-next-change-writes", rig.Settled() && rig.Written == 2 && rig.Attempts == 2,
            $"written={rig.Written} attempts={rig.Attempts}");

        // 寫失敗的那段時間又有新改動：不必等再下一次改動，自己補寫。
        rig = new SaverRig { FailWrites = true };
        rig.DuringWrite = () =>
        {
            rig.FailWrites = false;
            rig.Change(2);
        };
        rig.Change(1);
        Check("saver-change-during-failed-write-lands", rig.Settled() && rig.Written == 2 && rig.Attempts == 2,
            $"written={rig.Written} attempts={rig.Attempts}");
    }

    private static void SaverChangeDuringWrite()
    {
        var rig = new SaverRig();
        rig.DuringWrite = () => rig.Change(2);
        rig.Change(1);
        Check("saver-change-during-write-lands", rig.Settled() && rig.Written == 2,
            $"written={rig.Written} attempts={rig.Attempts}");
    }

    // ---- 讀不到檔時不存檔（不拿空的蓋掉原檔）；重讀成功之後，讀檔前記下的那一筆才落地。
    private static void SaverKeepsFileUntilItWasRead()
    {
        CsvLoadRetry.FirstDelay = TimeSpan.FromMilliseconds(100);
        var rig = new SaverRig(load: false);
        var reads = 0;
        rig.Saver.BeginLoad(() => Interlocked.Increment(ref reads) < 3 ? throw new IOException("simulated") : () => rig.State += 100).Wait();
        rig.Change(5);
        Thread.Sleep(50);
        Check("saver-unread-does-not-write", !rig.Saver.Loaded && rig.Attempts == 0, $"attempts={rig.Attempts}");
        Check("saver-unread-says-failing", rig.Saver.ReadFailing);
        var sw = Stopwatch.StartNew();
        while (!rig.Saver.Loaded && sw.ElapsedMilliseconds < 5000)
            Thread.Sleep(5);
        Check("saver-reread-merges-and-writes", rig.Settled() && reads == 3 && rig.Written == 105, $"reads={reads} written={rig.Written}");
        Check("saver-read-failure-said-once", rig.Failures == 1, $"failures={rig.Failures}");
        Check("saver-reread-clears-failing", !rig.Saver.ReadFailing);

        var clean = new SaverRig();
        clean.Saver.Kick();
        Check("saver-plain-load-does-not-write", clean.Settled() && clean.Attempts == 0, $"attempts={clean.Attempts}");
        Check("saver-plain-load-not-failing", !clean.Saver.ReadFailing);
    }
}
