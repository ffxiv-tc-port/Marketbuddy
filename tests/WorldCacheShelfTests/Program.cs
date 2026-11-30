using System;
using System.Collections.Generic;
using Marketbuddy;

// 情境測試：最近成交價快取依世界分開存（WorldCacheShelf）、排除清單快照重用（SnapshotBook）。
// 負對照是改版前的行為：換世界就整份丟掉，換回來一定要重問。
// 執行：dotnet run -c Release --project tests/WorldCacheShelfTests/WorldCacheShelfTests.csproj
// 回傳碼：0＝全部通過；1＝有情境失敗。

internal static class Program
{
    private const uint A = 4028, B = 4029, C = 4030, D = 4031;
    private static readonly DateTime T0 = new(2026, 11, 30, 8, 0, 0, DateTimeKind.Utc);

    private static int failures;
    private static int passes;

    private sealed record Entry(string State, DateTime StampUtc);

    // 與 LastSoldPriceSource.IsReusable 同一條規則：查詢中不留；有答案 30 分、失敗 2 分。
    private static Func<Entry, bool> KeepAt(DateTime now) => e =>
        e.State != "loading" && now - e.StampUtc < TimeSpan.FromMinutes(e.State == "failed" ? 2 : 30);

    private static int Main()
    {
        SameWorld();
        SwitchAndBack();
        LoadingAndExpiry();
        Cap();
        LateWrites();
        ClearAll();
        LegacyNegativeControl();
        Snapshots();

        Console.WriteLine($"passed {passes}, failed {failures}");
        return failures == 0 ? 0 : 1;
    }

    private static void SameWorld()
    {
        var s = new WorldCacheShelf<Entry>(7);
        Check("first switch from nothing", s.Switch(A, KeepAt(T0)), true);
        s.Current[1] = new Entry("ready", T0);
        Check("same world again is a no-op", s.Switch(A, KeepAt(T0.AddMinutes(1))), false);
        Check("same world hit", s.Current.ContainsKey(1), true);
        Check("For(current) is Current", ReferenceEquals(s.For(A), s.Current), true);
        Check("nothing retained while staying", s.RetainedCount, 0);
    }

    private static void SwitchAndBack()
    {
        var s = new WorldCacheShelf<Entry>(7);
        s.Switch(A, KeepAt(T0));
        var a = s.Current;
        a[1] = new Entry("ready", T0);
        a[2] = new Entry("nodata", T0);

        s.Switch(B, KeepAt(T0.AddMinutes(1)));
        Check("other world starts empty", s.Current.IsEmpty, true);
        Check("current world id follows", s.CurrentWorld, B);
        Check("left world is retained", s.For(A)?.ContainsKey(1) == true, true);
        s.Current[1] = new Entry("ready", T0.AddMinutes(1));

        s.Switch(A, KeepAt(T0.AddMinutes(2)));
        Check("back: same bucket instance", ReferenceEquals(s.Current, a), true);
        Check("back: ready hit", s.Current.TryGetValue(1, out var e1) && e1.StampUtc == T0, true);
        Check("back: no-data hit", s.Current.ContainsKey(2), true);
        Check("back: other world's answer not mixed in", s.Current.TryGetValue(1, out var mine) && mine.StampUtc == T0, true);
        Check("back: other world retained separately",
            s.For(B) is { } b && b.TryGetValue(1, out var theirs) && theirs.StampUtc == T0.AddMinutes(1), true);
    }

    private static void LoadingAndExpiry()
    {
        var s = new WorldCacheShelf<Entry>(7);
        s.Switch(A, KeepAt(T0));
        s.Current[1] = new Entry("ready", T0);
        s.Current[2] = new Entry("loading", T0.AddMinutes(20));
        s.Current[3] = new Entry("ready", T0.AddMinutes(20));
        s.Current[4] = new Entry("failed", T0.AddMinutes(20));

        s.Switch(B, KeepAt(T0.AddMinutes(21)));
        Check("leaving drops loading (its queue is gone)", s.For(A)?.ContainsKey(2), false);
        Check("leaving keeps fresh failure", s.For(A)?.ContainsKey(4), true);

        s.Switch(A, KeepAt(T0.AddMinutes(31)));
        Check("back after TTL: expired ready dropped", s.Current.ContainsKey(1), false);
        Check("back: fresh ready kept", s.Current.ContainsKey(3), true);
        Check("back: failure past its 2-minute TTL dropped", s.Current.ContainsKey(4), false);

        s.Switch(B, KeepAt(T0.AddMinutes(32)));
        s.Switch(C, KeepAt(T0.AddMinutes(60)));
        Check("bucket emptied by expiry is dropped", s.For(A), null);
    }

    private static void Cap()
    {
        var s = new WorldCacheShelf<Entry>(2);
        foreach (var w in new[] { A, B, C, D })
        {
            s.Switch(w, KeepAt(T0));
            s.Current[w] = new Entry("ready", T0);
        }

        Check("cap: retained count", s.RetainedCount, 2);
        Check("cap: oldest left world evicted", s.For(A), null);
        Check("cap: newer kept (B)", s.For(B) != null, true);
        Check("cap: newer kept (C)", s.For(C) != null, true);

        s.Switch(B, KeepAt(T0));
        Check("cap: restored B hit", s.Current.ContainsKey(B), true);
        s.Switch(A, KeepAt(T0));
        Check("cap: evicted A starts empty", s.Current.IsEmpty, true);
        Check("cap: least recently left (C) evicted next", s.For(C), null);
        Check("cap: D kept", s.For(D) != null, true);
        Check("cap: B kept", s.For(B) != null, true);

        var none = new WorldCacheShelf<Entry>(0);
        none.Switch(A, KeepAt(T0));
        none.Current[1] = new Entry("ready", T0);
        none.Switch(B, KeepAt(T0));
        none.Switch(A, KeepAt(T0));
        Check("cap 0 behaves like the old full discard", none.Current.IsEmpty, true);
    }

    private static void LateWrites()
    {
        var s = new WorldCacheShelf<Entry>(1);
        s.Switch(A, KeepAt(T0));
        s.Current[1] = new Entry("loading", T0);
        s.Current[9] = new Entry("ready", T0);
        s.Switch(B, KeepAt(T0.AddSeconds(5)));

        var bucket = s.For(A);
        Check("late answer for the left world has a home", bucket != null, true);
        bucket![1] = new Entry("ready", T0.AddSeconds(6));
        Check("late answer not written into the current world", s.Current.ContainsKey(1), false);
        s.Switch(A, KeepAt(T0.AddSeconds(10)));
        Check("late answer visible after coming back", s.Current.TryGetValue(1, out var e) && e.State == "ready", true);

        s.Switch(B, KeepAt(T0.AddSeconds(11)));
        s.Current[5] = new Entry("ready", T0.AddSeconds(11));
        s.Switch(C, KeepAt(T0.AddSeconds(12)));
        Check("evicted world: late answer has nowhere to go", s.For(A), null);
    }

    private static void ClearAll()
    {
        var s = new WorldCacheShelf<Entry>(7);
        s.Switch(A, KeepAt(T0));
        s.Current[1] = new Entry("ready", T0);
        s.Switch(B, KeepAt(T0));
        var b = s.Current;
        b[1] = new Entry("ready", T0);
        s.Clear();
        Check("clear: current emptied in place", ReferenceEquals(s.Current, b) && b.IsEmpty, true);
        Check("clear: retained dropped", s.For(A), null);
        Check("clear: current world unchanged", s.CurrentWorld, B);
    }

    private static void LegacyNegativeControl()
    {
        // 改版前：只有一份，換世界就 Clear。
        var cache = new Dictionary<uint, Entry>();
        var cacheWorld = 0u;
        void Visit(uint w)
        {
            if (w != cacheWorld)
            {
                cache.Clear();
                cacheWorld = w;
            }
        }

        Visit(A);
        cache[1] = new Entry("ready", T0);
        Visit(B);
        Visit(A);
        Check("legacy: back to A misses (negative control)", cache.ContainsKey(1), false);
    }

    private static void Snapshots()
    {
        var book = new SnapshotBook<string>();
        var conf = new object();
        Check("book: empty", book.TryGet(conf, 0, A, out _), false);
        var sA = "snapA";
        book.Add(conf, 0, A, sA);
        var sB = "snapB";
        book.Add(conf, 0, B, sB);
        Check("book: same selling world returns the same instance",
            book.TryGet(conf, 0, A, out var got) && ReferenceEquals(got, sA), true);
        Check("book: other selling world kept too", book.TryGet(conf, 0, B, out var gotB) && ReferenceEquals(gotB, sB), true);
        Check("book: unknown selling world", book.TryGet(conf, 0, C, out _), false);
        Check("book: newer revision does not match", book.TryGet(conf, 1, A, out _), false);
        Check("book: other config instance does not match", book.TryGet(new object(), 0, A, out _), false);
        book.Add(conf, 1, A, "snapA1");
        Check("book: revision bump drops the old ones", book.TryGet(conf, 1, B, out _), false);
        Check("book: old revision gone", book.TryGet(conf, 0, A, out _), false);
    }

    private static void Check<T>(string name, T actual, T expected)
    {
        if (EqualityComparer<T>.Default.Equals(actual, expected))
        {
            passes++;
            return;
        }

        failures++;
        Console.WriteLine($"FAIL {name}: expected {expected}, got {actual}");
    }
}
