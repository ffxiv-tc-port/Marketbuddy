using System;
using Marketbuddy;

// 情境測試：重新定價時板上最便宜的是自家另一筆掛單（含別的角色的僱員）。
// 改後＝RelistPricing.FromOwnLowest＋DecideOwnLowest，再套引擎 FinishPricing 的最低價門檻；
// 負對照＝改版前 BatchReprice.ApplySlot 的自家最低分支（L 當成沒有，只看成交價往下）。
// 執行：dotnet run -c Release --project tests/OwnLowestAlignTests/OwnLowestAlignTests.csproj
// 回傳碼：0＝全部通過；1＝有情境失敗。

internal static class Program
{
    private const int Max = Configuration.MAX_PRICE;
    private static readonly DateTime Now = new(2026, 12, 10, 13, 0, 0, DateTimeKind.Utc);
    private static readonly RelistPricing.AnomalyRule Guard = new(true, 100000, 5, false, 1000);
    private static readonly RelistPricing.AnomalyRule HistGuard = new(true, 100000, 5, true, 1000);

    private static int failures;
    private static int passes;

    private sealed record Case(string Name, long Listed, long OwnLowest, long Competitor, long Sale, bool Quick = false,
        int MinPrice = 0, long Median = -1, bool History = false, bool SaleIsOwn = false);

    private static int Main()
    {
        Row(new("自家最低 < 現價，沒有 S", 1500, 1000, 1200, -1), "改價 1000", "略過（已是自家最低）");
        Row(new("自家最低 < 現價 ≤ S", 1500, 1000, 1200, 2000), "改價 1000", "略過（已是自家最低）");
        Row(new("S < 自家最低 < 現價", 1500, 1000, 1200, 800), "改價 800", "改價 800");
        Row(new("S（別人成交）< 自家最低 < 現價", 1500, 1000, 1200, 800, SaleIsOwn: false), "改價 800", "改價 800");
        Row(new("S（自家回聲）< 自家最低 < 現價", 1500, 1000, 1200, 800, SaleIsOwn: true), "改價 1000＋不跟自家成交",
            "改價 800");
        Row(new("S（自家回聲）< 現價＝自家最低", 1000, 1000, 1200, 800, SaleIsOwn: true), "不改（已是最低價）＋不跟自家成交",
            "改價 800");
        Row(new("現價＝自家最低", 1000, 1000, 1200, 2000), "不改（已是最低價）", "略過（已是自家最低）");
        Row(new("現價＝自家最低，沒有 S", 1000, 1000, 1200, -1), "不改（已是最低價）", "略過（已是自家最低）");
        Row(new("現價 < 自家最低（快取過期）", 900, 1000, 1200, -1), "不改（已是最低價）", "略過（已是自家最低）");
        Row(new("現價不知道", -1, 1000, 1200, -1), "不改（已是最低價）", "略過（已是自家最低）");
        Row(new("自家最低被判異常（同業 200,000），沒有 S", 190000, 20000, 200000, -1), "擋下（異常價）", "略過（已是自家最低）");
        Row(new("自家最低被判異常，S 可用", 190000, 20000, 200000, 180000), "改價 180000", "改價 180000");
        Row(new("自家最低被判異常，但這一格就是那筆", 20000, 20000, 200000, -1), "不改（已是最低價）", "略過（已是自家最低）");
        Row(new("自家最低低於成交共識 5 倍、沒佐證（中位數判準）", 50000, 1500, -1, -1, Median: 10000, History: true),
            "擋下（異常價）", "略過（已是自家最低）");
        Row(new("快速上架：只有自家最低", Max, 1000, 1200, -1, Quick: true), "改價 1000", "改價 1000");
        Row(new("快速上架：S 比自家最低低", Max, 1000, 1200, 800, Quick: true), "改價 800", "改價 800");
        Row(new("快速上架：自家最低被判異常", Max, 20000, 200000, -1, Quick: true), "擋下（異常價）", "改價 20000");
        Row(new("對齊目標低於最低價 1000", 1500, 800, 1200, -1, MinPrice: 1000), "下架（低於最低價）", "略過（已是自家最低）");
        Row(new("S 低於最低價（舊路也下架）", 1500, 1000, 1200, 900, MinPrice: 1000), "下架（低於最低價）", "下架（低於最低價）");

        Console.WriteLine();
        Console.WriteLine("log 四例（自家最低價不在 log 裡，逐一代入假設值；ownSale 照 log）：");
        Row(new("煤玉黑染劑 own=189900", 189900, 189900, 200000, 189900, MinPrice: 1000, SaleIsOwn: true), "不改（已是最低價）", "略過（已是自家最低）");
        Row(new("煤玉黑染劑 own=180000", 189900, 180000, 200000, 189900, MinPrice: 1000, SaleIsOwn: true), "改價 180000", "略過（已是自家最低）");
        Row(new("煤玉黑染劑 own=30000（異常）", 189900, 30000, 200000, 189900, MinPrice: 1000, SaleIsOwn: true), "不改（已是最低價）", "略過（已是自家最低）");
        Row(new("金屬靛染劑 own=1400", 1400, 1400, 1400, 6800, MinPrice: 1000), "不改（已是最低價）", "略過（已是自家最低）");
        Row(new("金屬靛染劑 own=1200", 1400, 1200, 1400, 6800, MinPrice: 1000), "改價 1200", "略過（已是自家最低）");
        Row(new("金屬靛染劑 own=900", 1400, 900, 1400, 6800, MinPrice: 1000), "下架（低於最低價）", "略過（已是自家最低）");
        Row(new("3級畫框 own=1100", 1100, 1100, 1250, 1188, MinPrice: 1000), "不改（已是最低價）", "略過（已是自家最低）");
        Row(new("3級畫框 own=1050", 1100, 1050, 1250, 1188, MinPrice: 1000), "改價 1050", "略過（已是自家最低）");
        Row(new("精梳毛布地毯 own=40000", 40000, 40000, -1, 40000, MinPrice: 1000, SaleIsOwn: true), "不改（已是最低價）", "略過（已是自家最低）");
        Row(new("精梳毛布地毯 own=35000", 40000, 35000, -1, 40000, MinPrice: 1000, SaleIsOwn: true), "改價 35000", "略過（已是自家最低）");

        ProbeUsesSameRule();

        Console.WriteLine($"OWNALIGN_DONE pass={passes} fail={failures}");
        return failures == 0 ? 0 : 1;
    }

    private static PriceCandidate Sale(Case c, RelistPricing.AnomalyRule rule)
        => RelistPricing.FromSale(c.Sale, Now.AddHours(-3), -1, c.Quick ? -1 : c.Listed, Now, 7, rule, -1,
            c.Competitor, -1);

    private static string After(Case c)
    {
        var rule = c.History ? HistGuard : Guard;
        var ownBasis = c.Quick ? -1 : c.Listed;
        var own = RelistPricing.FromOwnLowest(c.OwnLowest, c.Competitor, ownBasis, Now, rule, c.Median, -1, -1);
        var newListing = c.Quick || c.Listed >= Max;
        var d = RelistPricing.DecideOwnLowest(own, Sale(c, rule), c.SaleIsOwn, c.Listed, newListing);
        var text = d.Outcome switch
        {
            RelistOutcome.Price => Finish(d.Price, c),
            RelistOutcome.Keep => "不改（已是最低價）",
            RelistOutcome.Hold => "擋下（異常價）",
            _ => "略過（沒人在賣）",
        };
        return d.OwnSaleSkipped ? text + "＋不跟自家成交" : text;
    }

    // 改版前 BatchReprice.ApplySlot：L 當成沒有；只有成交價、而且只往下；快速上架那格與自家最低齊平（不過保護）。
    private static string Before(Case c)
    {
        var rule = c.History ? HistGuard : Guard;
        var d = RelistPricing.Decide(PriceCandidate.None, Sale(c, rule), c.SaleIsOwn);
        if (d.Outcome == RelistOutcome.Hold)
            return "擋下（異常價）";
        if (d.Outcome == RelistOutcome.NoData)
            return c.Quick ? (c.OwnLowest > 0 ? Finish(c.OwnLowest, c) : "上限價（沒資料）") : "略過（已是自家最低）";
        if (c.Quick)
            return Finish(c.OwnLowest > 0 && c.OwnLowest < d.Price ? c.OwnLowest : d.Price, c);
        return c.Listed < 0 || c.Listed <= d.Price ? "略過（已是自家最低）" : Finish(d.Price, c);
    }

    // FinishPricing 的最低價門檻（NPC 收購價門檻同一個位置，本測試不設收購價）。
    private static string Finish(long price, Case c)
    {
        if (c.MinPrice > 0 && price < c.MinPrice)
            return "下架（低於最低價）";
        return price == c.Listed ? $"已是 {price}" : $"改價 {price}";
    }

    private static void Row(Case c, string wantAfter, string wantBefore)
    {
        var after = After(c);
        var before = Before(c);
        Console.WriteLine($"  {c.Name,-40} 改前：{before,-14} 改後：{after}");
        Check(c.Name + "（改後）", after == wantAfter, $"want={wantAfter} got={after}");
        Check(c.Name + "（改前）", before == wantBefore, $"want={wantBefore} got={before}");
    }

    // 批次上架查價（ApplyProbe）：新上架一律照目標價；自家最低被判異常時不得再由 Classify 補回自家最低價。
    private static void ProbeUsesSameRule()
    {
        var own = RelistPricing.FromOwnLowest(20000, 200000, -1, Now, Guard, -1, -1, -1);
        var sale = RelistPricing.FromSale(180000, Now.AddHours(-3), -1, -1, Now, 7, Guard, -1, 200000, -1);
        var d = RelistPricing.DecideOwnLowest(own, sale, false, -1, newListing: true);
        var o = BatchListRules.Classify(d.Outcome == RelistOutcome.Price ? d.Price : -1, d.Outcome == RelistOutcome.Hold,
            false, -1, 0, 5, false, 1000, Max, out var price);
        Check("查價：自家最低異常、S 可用 ⇒ 照 S 上架", o == PriceProbeOutcome.List && price == 180000, $"o={o} price={price}");
        BatchListRules.Classify(d.Price, false, true, 20000, 0, 5, false, 1000, Max, out var leaked);
        Check("查價：把自家最低再交給 Classify 會繞過保護（負對照）", leaked == 20000, $"price={leaked}");

        var ok = RelistPricing.DecideOwnLowest(RelistPricing.FromOwnLowest(800, 1200, -1, Now, Guard, -1, -1, -1),
            PriceCandidate.None, false, -1, newListing: true);
        var below = BatchListRules.Classify(ok.Price, false, false, -1, 0, 5, false, 1000, Max, out _);
        Check("查價：對齊目標低於最低價 ⇒ 改賣商店", below == PriceProbeOutcome.BelowMin, $"o={below}");
    }

    private static void Check(string name, bool ok, string detail)
    {
        if (ok)
        {
            passes++;
            return;
        }

        failures++;
        Console.WriteLine($"FAIL {name} {detail}");
    }
}
