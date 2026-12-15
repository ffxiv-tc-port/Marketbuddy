using System;
using System.Collections.Generic;

namespace Marketbuddy
{
    // 本檔只有純資料與純函式：不讀遊戲記憶體、不碰 Dalamud，離線測試直接編這一個檔。

    /// <summary>「同一件道具」的判準：道具 id ＋是否優質（兩者不會疊在同一格）。</summary>
    internal readonly record struct VendorSellKey(uint ItemId, bool Hq);

    /// <summary>這一件是被哪一道自動下架拿下來的。</summary>
    internal enum VendorSellCause
    {
        BelowVendor,
        BelowMinPrice,
    }

    /// <summary>一次遊戲收下的「下架回玩家背包」。</summary>
    internal readonly record struct VendorSellDelist(
        VendorSellKey Key,
        int Quantity,
        VendorSellCause Cause,
        uint VendorUnitPrice,
        bool Unique,
        string Name,
        DateTime AtUtc);

    /// <summary>一格有東西的背包／兵裝庫格子。</summary>
    /// <param name="Detail">魔晶石、精煉度、耐久、製作者、染色、投影的指紋；堆疊類道具恆為同一個值。</param>
    /// <param name="NeedsConfirmation">賣給商店時遊戲會跳確認框（鑲有魔晶石、精煉度滿）。</param>
    /// <param name="MarketRefusal">遊戲會拒絕把這一格拿去市場出售的原因（見 <see cref="MarketRefusalRules"/>）。</param>
    internal readonly record struct VendorSellSlot(
        uint Container,
        short Slot,
        VendorSellKey Key,
        int Quantity,
        ulong Detail,
        bool Armory,
        bool NeedsConfirmation,
        MarketRefusal MarketRefusal = MarketRefusal.None);

    /// <summary>遊戲在「到市場出售」時不開上架視窗的原因；格子本身的三種由 <see cref="MarketRefusalRules.OfSlot"/> 判。</summary>
    [Flags]
    internal enum MarketRefusal : byte
    {
        None = 0,

        /// <summary>有投影（GlamourId≠0）；遊戲訊息「投影後的裝備無法到市場上出售」。</summary>
        Glamoured = 1,

        /// <summary>精煉度（收藏品是收藏價值）不是 0。</summary>
        Spiritbond = 2,

        /// <summary>耐久度不滿 100%。</summary>
        Damaged = 4,

        /// <summary>珍稀道具，而這名僱員的物品欄、裝備或出售列表已經有一件。只在上架前當場判。</summary>
        UniqueHeld = 8,
    }

    /// <summary>
    /// 契約：與遊戲「到市場出售」的檢查同一套條件（台服 7.3 執行檔離線讀出，玩家背包與僱員物品欄都適用）。
    /// 道具表層級的（不可交易、不能上市場、收藏品）不在這裡，由 <c>BatchListRules.IsListable</c> 判。
    /// </summary>
    internal static class MarketRefusalRules
    {
        /// <summary>耐久度滿值（100%）；沒有耐久度的道具也是這個值。</summary>
        internal const ushort FullCondition = 30000;

        internal static MarketRefusal OfSlot(ushort spiritbondOrCollectability, ushort condition, uint glamourId)
        {
            var r = MarketRefusal.None;
            if (glamourId != 0)
                r |= MarketRefusal.Glamoured;
            if (spiritbondOrCollectability != 0)
                r |= MarketRefusal.Spiritbond;
            if (condition < FullCondition)
                r |= MarketRefusal.Damaged;
            return r;
        }
    }

    /// <summary>某一刻的背包內容：只存有東西的格子，另記哪些容器當時讀得到。</summary>
    internal sealed class VendorSellSnapshot
    {
        private readonly HashSet<uint> loaded;
        private readonly Dictionary<(uint Container, short Slot), VendorSellSlot> slots = new();

        public VendorSellSnapshot(IEnumerable<uint> loadedContainers, IEnumerable<VendorSellSlot> occupied)
        {
            loaded = new HashSet<uint>(loadedContainers);
            foreach (var slot in occupied)
                slots[(slot.Container, slot.Slot)] = slot;
        }

        public VendorSellSnapshot()
            => loaded = new HashSet<uint>();

        /// <summary>整份換成新的內容，結果等同用同樣的參數 new 一份；重複使用同一份就不必每次重配字典。</summary>
        public void Refill(List<uint> loadedContainers, List<VendorSellSlot> occupied)
        {
            loaded.Clear();
            foreach (var container in loadedContainers)
                loaded.Add(container);
            slots.Clear();
            foreach (var slot in occupied)
                slots[(slot.Container, slot.Slot)] = slot;
        }

        public IReadOnlyCollection<VendorSellSlot> Slots => slots.Values;

        public bool IsLoaded(uint container) => loaded.Contains(container);

        public VendorSellSlot? Get(uint container, short slot)
            => slots.TryGetValue((container, slot), out var s) ? s : null;
    }

    /// <summary>
    /// 一輪裡每種道具各自的「下架前」背包（只留那種道具的格子），在它這一輪第一次被記帳的下架送出之前讀。
    /// 🔴 已經有的永不覆蓋：之後再讀，背包裡可能已經有這一輪下架回來的同款，會被當成原有的。
    /// 下架沒被遊戲收下就不留（<see cref="Commit"/> 只收剛暫存、而且是同一種的那一份）。
    /// </summary>
    internal sealed class VendorSellBaselines
    {
        /// <summary>沒有基準的道具用這一份：一個容器都不算讀得到，背包裡出現的同款一律判成需要手動。</summary>
        private static readonly VendorSellSnapshot Missing = new();

        private readonly Dictionary<VendorSellKey, VendorSellSnapshot> byKey = new();
        private VendorSellKey stagedKey;
        private VendorSellSnapshot? staged;

        public bool Has(VendorSellKey key) => byKey.ContainsKey(key);

        public VendorSellSnapshot BeforeOf(VendorSellKey key)
            => byKey.TryGetValue(key, out var s) ? s : Missing;

        /// <summary>下架送出之前呼叫：從整份背包取出這種道具的格子暫存起來。已經有基準就什麼都不做。</summary>
        public void Stage(VendorSellKey key, IEnumerable<uint> loadedContainers, IEnumerable<VendorSellSlot> occupied)
        {
            staged = null;
            if (Has(key))
                return;
            var mine = new List<VendorSellSlot>();
            foreach (var slot in occupied)
            {
                if (slot.Key == key)
                    mine.Add(slot);
            }

            stagedKey = key;
            staged = new VendorSellSnapshot(loadedContainers, mine);
        }

        /// <summary>下架被遊戲收下之後呼叫。回 true＝這種道具有基準，這一次下架可以記帳。</summary>
        public bool Commit(VendorSellKey key)
        {
            var pending = staged;
            staged = null;
            if (Has(key))
                return true;
            if (pending == null || stagedKey != key)
                return false;
            byKey[key] = pending;
            return true;
        }
    }

    internal enum VendorSellState
    {
        /// <summary>這一輪下架的量已經全部賣掉了，不再列出。</summary>
        Done,
        Sellable,
        Waiting,
        Manual,
    }

    internal enum VendorSellManualReason
    {
        None,
        MergedIntoExistingStack,
        ExistingStackChanged,
        UnknownContainer,
        QuantityMismatch,
        NotArrived,
        NoVendorPrice,
        NeedsConfirmation,
        InArmory,
    }

    /// <summary>併進原有堆疊、而且允許整疊賣的那一格：<see cref="Existing"/>＝這一輪之前就在那一格的量（會一起賣掉）。</summary>
    internal readonly record struct VendorSellMergedStack(VendorSellSlot Slot, int Existing);

    internal sealed class VendorSellVerdict
    {
        public required VendorSellKey Key { get; init; }
        public required string Name { get; init; }
        public required VendorSellState State { get; init; }
        public VendorSellManualReason Reason { get; init; }

        /// <summary>
        /// 這一輪要賣的格子；只有 <see cref="VendorSellState.Sellable"/> 時才可以拿去賣。
        /// 允許整疊賣時也含 <see cref="MergedStacks"/> 那幾格（整格賣，連原有的量）。
        /// </summary>
        public required IReadOnlyList<VendorSellSlot> NewSlots { get; init; }

        /// <summary>只在允許整疊賣、判成可賣時有值。</summary>
        public IReadOnlyList<VendorSellMergedStack> MergedStacks { get; init; } = Array.Empty<VendorSellMergedStack>();

        public required int Delisted { get; init; }
        public required int Sold { get; init; }
        public required int Arrived { get; init; }

        /// <summary>這一輪開始前就在背包裡的同款數量，與現在那幾格的數量。</summary>
        public required int ExistingBefore { get; init; }
        public required int ExistingNow { get; init; }

        public required uint VendorUnitPrice { get; init; }
        public required IReadOnlyList<VendorSellCause> Causes { get; init; }
        public required DateTime LastDelistUtc { get; init; }

        public int Remaining => Delisted - Sold;

        /// <summary>整疊賣時一起賣掉的原有量。</summary>
        public int MergedExisting
        {
            get
            {
                // 每幀由面板加總：用索引走訪，不配置列舉器。
                var n = 0;
                for (var i = 0; i < MergedStacks.Count; i++)
                    n += MergedStacks[i].Existing;
                return n;
            }
        }

        public long EstimatedGil => (long)(Arrived + MergedExisting) * VendorUnitPrice;
    }

    /// <summary>一份計畫的摘要（診斷記錄用）；「種」＝<see cref="VendorSellKey"/>，<see cref="VendorSellState.Done"/> 不算。</summary>
    internal readonly record struct VendorSellPlanSummary(
        int Sellable,
        int Stacks,
        long Gil,
        int Manual,
        int Waiting,
        VendorSellManualReason TopReason,
        int TopReasonCount);

    internal static class VendorSellPlanner
    {
        private static readonly int ReasonCount = Enum.GetValues<VendorSellManualReason>().Length;

        /// <summary>同數量的原因取列舉值小的那個，同一份計畫永遠得到同一個摘要。</summary>
        public static VendorSellPlanSummary Summarize(IReadOnlyList<VendorSellVerdict> plan)
        {
            int sellable = 0, stacks = 0, manual = 0, waiting = 0;
            var gil = 0L;
            var reasons = new int[ReasonCount];
            foreach (var v in plan)
            {
                switch (v.State)
                {
                    case VendorSellState.Sellable:
                        sellable++;
                        stacks += v.NewSlots.Count;
                        gil += v.EstimatedGil;
                        break;
                    case VendorSellState.Manual:
                        manual++;
                        reasons[(int)v.Reason]++;
                        break;
                    case VendorSellState.Waiting:
                        waiting++;
                        break;
                }
            }

            var top = 0;
            for (var i = 1; i < reasons.Length; i++)
            {
                if (reasons[i] > reasons[top])
                    top = i;
            }

            return new VendorSellPlanSummary(sellable, stacks, gil, manual, waiting,
                (VendorSellManualReason)top, reasons[top]);
        }

        /// <summary>
        /// 逐件判定「這一輪下架回背包的東西」哪些可以整格賣掉。
        /// 🔴 可賣＝同款的舊堆疊一格都沒變、而且這一輪新出現的格子加起來剛好等於還沒賣掉的下架量；
        /// 其餘一律不賣（併進舊堆疊、數量不符、格子變動、還沒到齊）。
        /// </summary>
        /// <param name="sold">這一輪已經由本功能賣掉的量（賣掉之後那一格會消失，要從期望量裡扣掉）。</param>
        /// <param name="settleWindow">最後一次下架之後這麼久之內，數量不足算「還在路上」而不是「對不上」。</param>
        public static List<VendorSellVerdict> Evaluate(
            VendorSellSnapshot before,
            VendorSellSnapshot now,
            IReadOnlyList<VendorSellDelist> delists,
            IReadOnlyDictionary<VendorSellKey, int> sold,
            DateTime nowUtc,
            TimeSpan settleWindow)
            => Evaluate(_ => before, now, delists, sold, nowUtc, settleWindow);

        /// <param name="beforeOf">每種道具自己的「下架前」背包（見 <see cref="VendorSellBaselines"/>）。</param>
        public static List<VendorSellVerdict> Evaluate(
            Func<VendorSellKey, VendorSellSnapshot> beforeOf,
            VendorSellSnapshot now,
            IReadOnlyList<VendorSellDelist> delists,
            IReadOnlyDictionary<VendorSellKey, int> sold,
            DateTime nowUtc,
            TimeSpan settleWindow)
            => Evaluate(beforeOf, now, delists, sold, nowUtc, settleWindow, null, null);

        /// <param name="mergeAllowed">
        /// 併進原有堆疊時，這種道具可不可以整疊賣；null＝一律不可以（舊行為）。只在真的有併入時才會被呼叫。
        /// </param>
        /// <param name="soldExisting">這一輪已經整疊賣掉的原有格子：它們的「下架前」內容不再算數。</param>
        public static List<VendorSellVerdict> Evaluate(
            Func<VendorSellKey, VendorSellSnapshot> beforeOf,
            VendorSellSnapshot now,
            IReadOnlyList<VendorSellDelist> delists,
            IReadOnlyDictionary<VendorSellKey, int> sold,
            DateTime nowUtc,
            TimeSpan settleWindow,
            Func<VendorSellKey, bool>? mergeAllowed,
            IReadOnlySet<(uint Container, short Slot)>? soldExisting)
        {
            var order = new List<VendorSellKey>();
            var byKey = new Dictionary<VendorSellKey, List<VendorSellDelist>>();
            foreach (var d in delists)
            {
                if (!byKey.TryGetValue(d.Key, out var list))
                {
                    list = new List<VendorSellDelist>();
                    byKey[d.Key] = list;
                    order.Add(d.Key);
                }

                list.Add(d);
            }

            var result = new List<VendorSellVerdict>(order.Count);
            foreach (var key in order)
            {
                var soldQty = sold.TryGetValue(key, out var s) ? s : 0;
                result.Add(EvaluateKey(key, byKey[key], beforeOf(key), now, soldQty, nowUtc, settleWindow, mergeAllowed,
                    soldExisting));
            }

            return result;
        }

        private static VendorSellVerdict EvaluateKey(
            VendorSellKey key,
            List<VendorSellDelist> delists,
            VendorSellSnapshot before,
            VendorSellSnapshot now,
            int soldQty,
            DateTime nowUtc,
            TimeSpan settleWindow,
            Func<VendorSellKey, bool>? mergeAllowed,
            IReadOnlySet<(uint Container, short Slot)>? soldExisting)
        {
            var delisted = 0;
            var last = DateTime.MinValue;
            var vendorUnit = 0u;
            var unique = false;
            var name = string.Empty;
            var causes = new List<VendorSellCause>();
            foreach (var d in delists)
            {
                delisted += Math.Max(0, d.Quantity);
                if (d.AtUtc > last)
                    last = d.AtUtc;
                vendorUnit = Math.Max(vendorUnit, d.VendorUnitPrice);
                unique |= d.Unique;
                if (name.Length == 0)
                    name = d.Name;
                if (!causes.Contains(d.Cause))
                    causes.Add(d.Cause);
            }

            var existingBefore = 0;
            var existingNow = 0;
            var merged = false;
            var mergedClean = true;
            var mergedStacks = new List<VendorSellMergedStack>();
            var growth = 0;
            var changed = false;
            foreach (var b in before.Slots)
            {
                if (b.Key != key || IsSoldExisting(soldExisting, b))
                    continue;
                existingBefore += b.Quantity;
                if (now.Get(b.Container, b.Slot) is not { } cur || cur.Key != key)
                {
                    changed = true;
                    continue;
                }

                existingNow += cur.Quantity;
                if (cur.Quantity > b.Quantity)
                {
                    merged = true;
                    mergedClean &= cur.Detail == b.Detail;
                    mergedStacks.Add(new VendorSellMergedStack(cur, b.Quantity));
                    growth += cur.Quantity - b.Quantity;
                }
                else if (cur.Quantity < b.Quantity || cur.Detail != b.Detail)
                    changed = true;
            }

            // 🔴 整疊賣不可逆：只有呼叫端點頭、而且原有那幾格除了數量變多之外一模一樣，才把併入當成可賣。
            var sellMerged = merged && mergedClean && mergeAllowed?.Invoke(key) == true;
            if (!sellMerged)
            {
                mergedStacks.Clear();
                growth = 0;
            }

            // 開頭時裝著別的東西、後來空出來又被下架品填進去的格子，一樣算新格子：
            // 舊堆疊已經逐格核對過，數量又要剛好對上，多出來的東西會在總量上現形。
            var newSlots = new List<VendorSellSlot>();
            var unknown = false;
            var arrived = 0;
            var totalNow = 0;
            foreach (var n in now.Slots)
            {
                if (n.Key != key)
                    continue;
                totalNow += n.Quantity;
                if (!before.IsLoaded(n.Container))
                {
                    unknown = true;
                    continue;
                }

                if (before.Get(n.Container, n.Slot) is { } prev && prev.Key == key && !IsSoldExisting(soldExisting, prev))
                    continue;
                newSlots.Add(n);
                arrived += n.Quantity;
            }

            var roundArrived = arrived + growth;
            foreach (var m in mergedStacks)
                newSlots.Add(m.Slot);
            newSlots.Sort((a, b) => a.Container != b.Container
                ? a.Container.CompareTo(b.Container)
                : a.Slot.CompareTo(b.Slot));

            var remaining = delisted - soldQty;
            var state = VendorSellState.Sellable;
            var reason = VendorSellManualReason.None;
            if (remaining <= 0)
                state = VendorSellState.Done;
            else if (totalNow == 0) // 背包裡一件都沒有：還在路上，或使用者已經自己處理掉了。
                state = nowUtc - last < settleWindow ? VendorSellState.Waiting : VendorSellState.Done;
            else if (merged && !sellMerged)
                (state, reason) = (VendorSellState.Manual, VendorSellManualReason.MergedIntoExistingStack);
            else if (changed)
                (state, reason) = (VendorSellState.Manual, VendorSellManualReason.ExistingStackChanged);
            else if (unknown)
                (state, reason) = (VendorSellState.Manual, VendorSellManualReason.UnknownContainer);
            else if (roundArrived > remaining)
                (state, reason) = (VendorSellState.Manual, VendorSellManualReason.QuantityMismatch);
            else if (roundArrived < remaining)
            {
                if (nowUtc - last < settleWindow)
                    state = VendorSellState.Waiting;
                else
                    (state, reason) = (VendorSellState.Manual, roundArrived == 0
                        ? VendorSellManualReason.NotArrived
                        : VendorSellManualReason.QuantityMismatch);
            }
            else if (vendorUnit == 0)
                (state, reason) = (VendorSellState.Manual, VendorSellManualReason.NoVendorPrice);
            else if (unique || newSlots.Exists(x => x.NeedsConfirmation))
                (state, reason) = (VendorSellState.Manual, VendorSellManualReason.NeedsConfirmation);
            else if (newSlots.Exists(x => x.Armory))
                (state, reason) = (VendorSellState.Manual, VendorSellManualReason.InArmory);

            if (state != VendorSellState.Sellable)
            {
                // 只有可賣時才把併入的格子交出去；其餘狀態維持舊的輸出（新格子、只算新格子的量）。
                foreach (var m in mergedStacks)
                    newSlots.Remove(m.Slot);
                mergedStacks.Clear();
                roundArrived = arrived;
            }

            return new VendorSellVerdict
            {
                Key = key,
                Name = name,
                State = state,
                Reason = reason,
                NewSlots = newSlots,
                MergedStacks = mergedStacks,
                Delisted = delisted,
                Sold = soldQty,
                Arrived = roundArrived,
                ExistingBefore = existingBefore,
                ExistingNow = existingNow,
                VendorUnitPrice = vendorUnit,
                Causes = causes,
                LastDelistUtc = last,
            };
        }

        private static bool IsSoldExisting(IReadOnlySet<(uint Container, short Slot)>? soldExisting, VendorSellSlot slot)
            => soldExisting != null && soldExisting.Contains((slot.Container, slot.Slot));

        /// <summary>把一個值混進格子指紋（FNV-1a 形狀，只要求「不同內容大概率不同值」）。</summary>
        public static ulong MixDetail(ulong hash, ulong value)
        {
            for (var i = 0; i < 8; i++)
            {
                hash ^= (value >> (i * 8)) & 0xFF;
                hash *= 1099511628211UL;
            }

            return hash;
        }

        public const ulong DetailSeed = 14695981039346656037UL;

        /// <summary>賣前核對對不上時，那一格現在和清單的差別。只給診斷用，不影響賣不賣。</summary>
        public static VendorSellSlotDiff DiffSlot(VendorSellSlot planned, bool readable, VendorSellSlot? current)
        {
            if (!readable)
                return VendorSellSlotDiff.Unreadable;
            if (current is not { } c)
                return VendorSellSlotDiff.Empty;
            if (c.Key.ItemId != planned.Key.ItemId)
                return VendorSellSlotDiff.OtherItem;
            if (c.Key.Hq != planned.Key.Hq)
                return VendorSellSlotDiff.Quality;
            if (c.Quantity != planned.Quantity)
                return VendorSellSlotDiff.Quantity;
            return c == planned ? VendorSellSlotDiff.Identical : VendorSellSlotDiff.DetailOnly;
        }

        /// <summary>
        /// 清單那一格以外，同道具、同 HQ、同數量的格子有幾格；<paramref name="sameDetail"/> 是其中細節指紋也相同的。
        /// <paramref name="first"/> 收最先找到的最多 <paramref name="firstCap"/> 格（給記錄用）。
        /// </summary>
        public static int CountLookalikes(VendorSellSlot planned, IReadOnlyList<VendorSellSlot> slots,
            out int sameDetail, List<VendorSellSlot>? first = null, int firstCap = 3)
        {
            var count = 0;
            sameDetail = 0;
            foreach (var s in slots)
            {
                if ((s.Container == planned.Container && s.Slot == planned.Slot) ||
                    s.Key != planned.Key || s.Quantity != planned.Quantity)
                    continue;
                count++;
                if (s.Detail == planned.Detail)
                    sameDetail++;
                if (first != null && first.Count < firstCap)
                    first.Add(s);
            }

            return count;
        }

        /// <summary>
        /// 背包分揀那一格對不上時：這一次已由「這一輪下架」那邊賣出同道具、同 HQ、同數量的一疊＝同一疊被列了兩次。
        /// 命中就從 <paramref name="soldThisRun"/> 取走那一筆（一筆只抵一格）。只給分類用，不影響賣不賣。
        /// </summary>
        public static bool TakeSoldTwin(List<VendorSellSlot> soldThisRun, VendorSellSlot planned)
        {
            for (var i = 0; i < soldThisRun.Count; i++)
            {
                var s = soldThisRun[i];
                if (s.Key != planned.Key || s.Quantity != planned.Quantity)
                    continue;
                soldThisRun.RemoveAt(i);
                return true;
            }

            return false;
        }

        /// <summary>
        /// 背包分揀／批次上架交來的一格收不收進賣商店清單：商店不收（單價 0）、賣時會跳確認框、兵裝庫、
        /// 連結格與珍稀品都不收（珍稀品與背包分揀、這一輪的判斷一致，留給使用者自己處理）。
        /// </summary>
        public static bool AcceptsSortPick(VendorSellSlot slot, uint vendorUnitPrice, bool unique)
            => vendorUnitPrice != 0 && !slot.NeedsConfirmation && !slot.Armory && !unique &&
               slot.Key.ItemId != 0 && slot.Key.ItemId != uint.MaxValue;

        /// <summary>快速上架從這一格上架了這件道具：清單上同一格、同道具的那一項已經不在背包。</summary>
        public static bool ListedFromPickSlot(VendorSellSlot pick, int container, int slot, uint itemId)
            => pick.Container == (uint)container && pick.Slot == slot && pick.Key.ItemId == itemId;
    }

    /// <summary>見 <see cref="VendorSellPlanner.DiffSlot"/>；判斷順序就是列舉順序。</summary>
    internal enum VendorSellSlotDiff
    {
        Unreadable,
        Empty,
        OtherItem,
        Quality,
        Quantity,

        /// <summary>道具、HQ、數量都一樣，只有細節指紋、兵裝庫或需確認旗標不同。</summary>
        DetailOnly,

        /// <summary>和清單完全一樣（重算後不再列為可賣，或右鍵選單那一刻才對不上）。</summary>
        Identical,
    }
}
