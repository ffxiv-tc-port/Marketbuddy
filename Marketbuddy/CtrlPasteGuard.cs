using System;
using System.Collections.Generic;

namespace Marketbuddy
{
    // 本檔只有純函式：不讀遊戲記憶體、不碰 Dalamud，離線測試直接編這一個檔（加 ItemNameMatch.cs）。

    /// <summary>
    /// 按住 CTRL 貼上剪貼簿價格時的自動確認保護：貼上的價跟這件道具目前市價差太多、或不知道市價，就只填價不按確認。
    /// <para>🔴 只會讓流程「少做一步」（停在上架視窗），不會讓任何東西多自動一步。</para>
    /// </summary>
    internal static class CtrlPasteGuard
    {
        internal const float DefaultRatio = 2f;
        internal const float MinRatio = 1.1f;
        internal const float MaxRatio = 100f;

        /// <summary>
        /// 市價參考的時限：掛單快取最多採用這麼舊的。貼上通常緊跟在同一件道具的比價之後；
        /// 只拿來判「差幾倍」，不拿來定價，所以比重掛用的快取時限寬。
        /// </summary>
        internal const int ReferenceMaxAgeSeconds = 1800;

        internal enum Verdict
        {
            Confirm = 0,
            UnknownItem = 1,
            NoMarketPrice = 2,
            TooLow = 3,
            TooHigh = 4,
        }

        /// <summary>同品質掛單裡最低的單價（含自家僱員的）；沒有這個品質的掛單回 -1。</summary>
        internal static long LowestForQuality(IEnumerable<(uint Price, bool IsHq, ulong RetainerId)> listings, bool hq)
        {
            long lowest = -1;
            foreach (var l in listings)
            {
                if (l.IsHq != hq || l.Price == 0)
                    continue;
                if (lowest < 0 || l.Price < lowest)
                    lowest = l.Price;
            }

            return lowest;
        }

        /// <summary>
        /// <paramref name="itemId"/> 0＝認不出是哪件；<paramref name="reference"/> ≤0＝沒有市價。
        /// 落在 [市價 ÷ 倍數, 市價 × 倍數] 之內（含邊界）才回 <see cref="Verdict.Confirm"/>。倍數會先夾到合理範圍。
        /// </summary>
        internal static Verdict Judge(uint itemId, long reference, long pasted, float ratio)
        {
            if (itemId == 0)
                return Verdict.UnknownItem;
            if (reference <= 0)
                return Verdict.NoMarketPrice;
            var r = (double)ClampRatio(ratio);
            if (pasted * r < reference)
                return Verdict.TooLow;
            if (pasted > reference * r)
                return Verdict.TooHigh;
            return Verdict.Confirm;
        }

        internal static float ClampRatio(float ratio)
            => float.IsNaN(ratio) ? DefaultRatio : Math.Clamp(ratio, MinRatio, MaxRatio);

        /// <summary>
        /// 上架視窗只顯示道具名、沒有道具 id：用「可在市場買賣的道具」的名字反查，<b>名字對到不只一件就當認不出</b>。
        /// 顯示名是 Singular（見 <see cref="ItemNameMatch.Candidates"/>），所以先比 Singular、比不到才比 Name。
        /// </summary>
        internal sealed class NameIndex
        {
            /// <summary>值 0＝同名不只一件（認不出）。</summary>
            private readonly Dictionary<string, uint> bySingular = new(StringComparer.Ordinal);
            private readonly Dictionary<string, uint> byName = new(StringComparer.Ordinal);

            internal int Count => bySingular.Count + byName.Count;

            internal void Add(uint itemId, string? name, string? singular)
            {
                Put(bySingular, ItemNameMatch.Normalize(singular), itemId);
                Put(byName, ItemNameMatch.Normalize(name), itemId);
            }

            private static void Put(Dictionary<string, uint> map, string key, uint itemId)
            {
                if (key.Length == 0)
                    return;
                if (map.TryGetValue(key, out var existing))
                {
                    if (existing != itemId)
                        map[key] = 0;
                    return;
                }

                map[key] = itemId;
            }

            /// <summary>認得回道具 id；認不出（沒有、或同名不只一件）回 0。</summary>
            internal uint Resolve(string? shownName)
            {
                var key = ItemNameMatch.Normalize(shownName);
                if (key.Length == 0)
                    return 0;
                if (bySingular.TryGetValue(key, out var id))
                    return id;
                return byName.TryGetValue(key, out id) ? id : 0;
            }
        }
    }
}
