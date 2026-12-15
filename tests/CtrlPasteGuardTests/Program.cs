using System;
using System.Collections.Generic;
using Marketbuddy;
using V = Marketbuddy.CtrlPasteGuard.Verdict;

// 情境測試：按住 CTRL 貼上剪貼簿價格時的自動確認保護（市價比對、道具名反查）。
// 負對照＝改前規則（貼上就確認），剪貼簿是別件道具價格的情境改前要「確認」、改後要擋。
// 執行：dotnet run -c Release --project tests/CtrlPasteGuardTests/CtrlPasteGuardTests.csproj
// 回傳碼：0＝全部通過；1＝有情境失敗。

internal static class Program
{
    private static int failures;
    private static int passes;

    private static int Main()
    {
        WrongItemClipboardIsHeld();
        UnknownIsNeverConfirmed();
        BandIsInclusiveBothWays();
        RatioIsClamped();
        LowestKeepsQualitiesApart();
        NameIndexPrefersSingularAndRefusesDuplicates();

        Console.WriteLine($"CTRLPASTEGUARD_DONE pass={passes} fail={failures}");
        return failures == 0 ? 0 : 1;
    }

    private static V Legacy() => V.Confirm;

    // 剪貼簿留著上一件（12 萬）的價，這一件市價 990。
    private static void WrongItemClipboardIsHeld()
    {
        var got = CtrlPasteGuard.Judge(13717, 990, 120_000, CtrlPasteGuard.DefaultRatio);
        Check("別件道具的價：改後擋下（偏高）", got == V.TooHigh, got.ToString());
        Check("別件道具的價：改前照樣確認（負對照）", Legacy() == V.Confirm);
        var low = CtrlPasteGuard.Judge(13717, 120_000, 989, CtrlPasteGuard.DefaultRatio);
        Check("別件道具的價：改後擋下（偏低）", low == V.TooLow, low.ToString());
        var ok = CtrlPasteGuard.Judge(13717, 990, 989, CtrlPasteGuard.DefaultRatio);
        Check("同一件、比最低少 1：確認", ok == V.Confirm, ok.ToString());
    }

    private static void UnknownIsNeverConfirmed()
    {
        Check("認不出道具＝不確認", CtrlPasteGuard.Judge(0, 990, 989, 2f) == V.UnknownItem);
        Check("沒有市價＝不確認", CtrlPasteGuard.Judge(5, -1, 989, 2f) == V.NoMarketPrice);
        Check("市價 0＝當沒有", CtrlPasteGuard.Judge(5, 0, 989, 2f) == V.NoMarketPrice);
        Check("最大倍數也擋不住「沒有市價」", CtrlPasteGuard.Judge(5, -1, 989, CtrlPasteGuard.MaxRatio) == V.NoMarketPrice);
    }

    private static void BandIsInclusiveBothWays()
    {
        Check("剛好一半＝確認", CtrlPasteGuard.Judge(5, 1000, 500, 2f) == V.Confirm);
        Check("比一半少 1＝擋", CtrlPasteGuard.Judge(5, 1000, 499, 2f) == V.TooLow);
        Check("剛好兩倍＝確認", CtrlPasteGuard.Judge(5, 1000, 2000, 2f) == V.Confirm);
        Check("比兩倍多 1＝擋", CtrlPasteGuard.Judge(5, 1000, 2001, 2f) == V.TooHigh);
        Check("大數不溢位", CtrlPasteGuard.Judge(5, 999_999_999, 999_999_999, 100f) == V.Confirm);
    }

    private static void RatioIsClamped()
    {
        Check("NaN＝預設", CtrlPasteGuard.ClampRatio(float.NaN) == CtrlPasteGuard.DefaultRatio);
        Check("過小夾到下限", CtrlPasteGuard.ClampRatio(0.5f) == CtrlPasteGuard.MinRatio);
        Check("過大夾到上限", CtrlPasteGuard.ClampRatio(1e9f) == CtrlPasteGuard.MaxRatio);
        Check("倍數 0 不會變成全擋或全放（夾到 1.1）", CtrlPasteGuard.Judge(5, 1000, 1050, 0f) == V.Confirm
                                                && CtrlPasteGuard.Judge(5, 1000, 1200, 0f) == V.TooHigh);
    }

    private static void LowestKeepsQualitiesApart()
    {
        var listings = new List<(uint Price, bool IsHq, ulong RetainerId)>
        {
            (500, false, 1), (300, false, 2), (9000, true, 3), (0, true, 4), (7000, true, 5),
        };
        Check("一般品最低", CtrlPasteGuard.LowestForQuality(listings, false) == 300);
        Check("優質品最低（略過 0）", CtrlPasteGuard.LowestForQuality(listings, true) == 7000);
        Check("沒有這個品質＝-1", CtrlPasteGuard.LowestForQuality([(500, false, 1)], true) == -1);
    }

    private static void NameIndexPrefersSingularAndRefusesDuplicates()
    {
        var index = new CtrlPasteGuard.NameIndex();
        index.Add(100, "奶油", "鮮奶油");
        index.Add(200, "奶油", "奶油");
        index.Add(300, "金屬紅染劑", "金屬紅染劑");
        index.Add(400, "重名道具", "重名道具");
        index.Add(401, "重名道具", "重名道具");
        index.Add(500, "全形　名稱", string.Empty);
        index.Add(600, "某別名", "重名道具2");
        index.Add(601, "某別名2", "重名道具2");
        Check("Singular 命中", index.Resolve("鮮奶油") == 100);
        Check("Singular 先於 Name（奶油不是 100）", index.Resolve("奶油") == 200);
        Check("優質圖示與前後空白不影響", index.Resolve(" 金屬紅染劑\uE03C") == 300);
        Check("同名兩件＝認不出", index.Resolve("重名道具") == 0);
        Check("只有 Name、全形空白正規化", index.Resolve("全形 名稱") == 500);
        Check("Singular 重名不退到 Name", index.Resolve("重名道具2") == 0);
        Check("空字串＝認不出", index.Resolve(string.Empty) == 0);
        Check("沒有這個名字＝認不出", index.Resolve("不存在的道具") == 0);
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
