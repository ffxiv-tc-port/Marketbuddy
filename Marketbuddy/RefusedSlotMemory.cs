using System.Collections.Generic;

namespace Marketbuddy
{
    /// <summary>
    /// 選了「到市場出售」卻沒開出上架視窗的格子（角色＋道具＋格子指紋）。純邏輯、不碰 Dalamud，給離線測試用。
    /// 契約：只放記憶體（重開遊戲或重載插件就清空）；格號不算進指紋，換了格子仍認得；只在框架執行緒上用。
    /// </summary>
    internal sealed class RefusedSlotMemory
    {
        private readonly record struct Entry(ulong ContentId, VendorSellKey Key, ulong Detail);

        private readonly HashSet<Entry> refused = [];
        private readonly HashSet<Entry> announced = [];

        public int Count => refused.Count;

        /// <summary>回 true＝這一格是第一次記下。</summary>
        public bool Note(ulong contentId, in VendorSellSlot slot)
            => refused.Add(new Entry(contentId, slot.Key, slot.Detail));

        public bool Contains(ulong contentId, in VendorSellSlot slot)
            => refused.Contains(new Entry(contentId, slot.Key, slot.Detail));

        /// <summary>這一格的「不讓上架」提示還沒講過：記下並回 true（每格每次遊戲期間只講一次）。</summary>
        public bool TryAnnounce(ulong contentId, in VendorSellSlot slot)
            => announced.Add(new Entry(contentId, slot.Key, slot.Detail));
    }
}
