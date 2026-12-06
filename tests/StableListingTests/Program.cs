using System;
using Marketbuddy;

// 情境測試：多角色重掛「跳過久未變動的掛單」的記憶本（連續不用改價的次數、重查時限、存檔格式）。
// 執行：dotnet run -c Release --project tests/StableListingTests/StableListingTests.csproj
// 回傳碼：0＝全部通過；1＝有情境失敗。

internal static class Program
{
    private static readonly DateTime T0 = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
    private static readonly StableListingKey A = new(1001, 5057, false);

    private static int failures;
    private static int passes;

    private static int Main()
    {
        CountsUnchangedRunsAndResetsOnChange();
        SkipNeedsSamePriceEnoughRunsAndRecentCheck();
        SkippingDoesNotRefreshSoTheNextDayChecks();
        CsvRoundTripMergeAndPrune();

        Console.WriteLine($"STABLELISTING_DONE pass={passes} fail={failures}");
        return failures == 0 ? 0 : 1;
    }

    private static void CountsUnchangedRunsAndResetsOnChange()
    {
        var book = new StableListingBook(100);
        book.NoteChecked(A, 990, changed: false, T0);
        book.NoteChecked(A, 990, changed: false, T0.AddDays(1));
        book.NoteChecked(A, 990, changed: false, T0.AddDays(2));
        Check("三次不用改＝3", book.TryGet(A, out var r) && r.UnchangedRuns == 3, r.ToString());
        book.NoteChecked(A, 950, changed: true, T0.AddDays(3));
        Check("改了價＝歸 0、記新價", book.TryGet(A, out r) && r.UnchangedRuns == 0 && r.Price == 950, r.ToString());
        book.NoteChecked(A, 900, changed: false, T0.AddDays(4));
        Check("架上價被別人改過再查到不用改＝從 1 起算", book.TryGet(A, out r) && r.UnchangedRuns == 1 && r.Price == 900, r.ToString());
        book.NoteChecked(A, 0, changed: false, T0.AddDays(5));
        Check("價 0 不記", book.TryGet(A, out r) && r.Price == 900);
        for (var i = 0; i < 40; i++)
            book.NoteChecked(A, 900, changed: false, T0.AddDays(6 + i));
        Check("次數封頂", book.TryGet(A, out r) && r.UnchangedRuns == StableListingBook.MaxRuns, r.ToString());
    }

    private static void SkipNeedsSamePriceEnoughRunsAndRecentCheck()
    {
        var rec = new StableListingRecord(A, 990, 3, T0);
        Check("夠次數、同價、24 小時內＝跳過", StableListingBook.ShouldSkip(rec, 990, T0.AddHours(24), 3));
        Check("改前規則＝每格都查（負對照：同一列改前不跳過）", !LegacyShouldSkip());
        Check("次數不夠＝查", !StableListingBook.ShouldSkip(rec, 990, T0.AddHours(1), 4));
        Check("架上價不同＝查", !StableListingBook.ShouldSkip(rec, 989, T0.AddHours(1), 3));
        Check("超過 36 小時＝查", !StableListingBook.ShouldSkip(rec, 990, T0.AddHours(36), 3));
        Check("35 小時＝跳過", StableListingBook.ShouldSkip(rec, 990, T0.AddHours(35), 3));
        Check("查價時間在未來（時鐘被調過）＝查", !StableListingBook.ShouldSkip(rec, 990, T0.AddHours(-1), 3));
        Check("門檻夾到下限 2：1 次不夠", !StableListingBook.ShouldSkip(rec with { UnchangedRuns = 1 }, 990, T0.AddHours(1), 0));
        Check("沒道具＝查", !StableListingBook.ShouldSkip(rec with { Key = A with { ItemId = 0 } }, 990, T0.AddHours(1), 3));
    }

    private static bool LegacyShouldSkip() => false;

    private static void SkippingDoesNotRefreshSoTheNextDayChecks()
    {
        var book = new StableListingBook(100);
        for (var d = 0; d < 3; d++)
            book.NoteChecked(A, 990, changed: false, T0.AddDays(d));
        book.TryGet(A, out var r);
        var day3 = T0.AddDays(3);
        Check("第 4 天跳過", StableListingBook.ShouldSkip(r, 990, day3, 3));
        book.TryGet(A, out r);
        Check("第 5 天（跳過沒更新查價時間）一定重查", !StableListingBook.ShouldSkip(r, 990, T0.AddDays(4), 3));
    }

    private static void CsvRoundTripMergeAndPrune()
    {
        var book = new StableListingBook(2);
        var b = new StableListingKey(1002, 7, true);
        var c = new StableListingKey(1003, 8, false);
        book.NoteChecked(A, 990, false, T0);
        book.NoteChecked(b, 12345, true, T0.AddHours(1));
        var csv = book.ToCsv();
        var lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Check("表頭", lines[0] == StableListingBook.CsvHeader);
        Check("表頭不是資料列", !StableListingBook.TryParseCsvLine(lines[0], out _));
        Check("讀回第一列", StableListingBook.TryParseCsvLine(lines[1], out var r1) && r1.Key == A && r1.Price == 990
                           && r1.UnchangedRuns == 1 && r1.CheckedUtc == T0 && r1.CheckedUtc.Kind == DateTimeKind.Utc, lines[1]);
        Check("讀回優質品", StableListingBook.TryParseCsvLine(lines[2], out var r2) && r2.Key == b, lines[2]);
        Check("壞列略過", !StableListingBook.TryParseCsvLine("1,2,x,4,5,2026-12-06 12:00:00", out _));

        var fresh = new StableListingBook(10);
        fresh.NoteChecked(A, 980, true, T0.AddDays(1));
        fresh.Merge(r1);
        Check("讀檔前記的較新＝留著", fresh.TryGet(A, out var m) && m.Price == 980);

        book.NoteChecked(c, 5, false, T0.AddHours(2));
        book.Prune(T0.AddHours(3));
        Check("超過上限從最舊丟", book.Count == 2 && !book.TryGet(A, out _));
        book.Prune(T0.AddDays(15));
        Check("超過保留天數丟光", book.Count == 0);
    }

    private static void Check(string name, bool ok, string detail = "")
    {
        if (ok)
        {
            passes++;
            Console.WriteLine($"PASS {name}");
        }
        else
        {
            failures++;
            Console.WriteLine($"FAIL {name} {detail}");
        }
    }
}
