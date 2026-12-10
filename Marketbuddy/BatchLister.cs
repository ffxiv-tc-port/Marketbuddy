using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Game.Text;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Lumina.Excel.Sheets;
using Marketbuddy.Common;
using static Marketbuddy.Common.Dalamud;

namespace Marketbuddy
{
    internal enum BatchListSource
    {
        /// <summary>玩家的四個背包（出售品視窗以「出售（玩家所持物品）」開著）。</summary>
        PlayerBags,

        /// <summary>這名僱員的物品欄（以「出售（僱員所持物品）」開著）。</summary>
        RetainerBags,
    }

    /// <summary><see cref="BatchLister.PrepareLegBagTicks"/> 的結果。</summary>
    internal enum LegBagPrep
    {
        Ready,

        /// <summary>沒有可上的（或預先勾選沒開）：這一角不做背包段。</summary>
        Nothing,

        /// <summary>這一刻判不出來。</summary>
        NotReady,
    }

    /// <summary>一次批次上架怎麼結束的；巡迴靠它決定換下一名還是整趟停。</summary>
    internal enum BatchListEnd
    {
        None,
        Finished,
        MarketFull,

        /// <summary>這名僱員做不下去（僱員背包視窗沒開、選單沒有「到市場出售」），換下一名不危險。</summary>
        NextRetainer,

        /// <summary>使用者介入、狀態不確定或環境不對：整趟停。</summary>
        Stopped,
    }

    /// <summary>
    /// 批次上架：使用者勾一批道具、按下開始之後，一件一件「查價 → 右鍵到市場出售 → 照算好的價按確認 → 等它真的出現在市場格」。
    /// 🔴 市場紅線：只在使用者按下按鈕（或按下全僱員補上架）時開始；不被任何事件觸發；查價走引擎同一條單一佇列，不平行；
    /// 低於門檻的只加進賣給商店的清單，不開始賣。任何使用者介入、狀態不確定都整批停，在途那一件的視窗交還使用者。
    /// 🔴 framework 執行緒專用；不跨幀保存原生指標：存的是容器＋格號＋格子指紋，每一步當幀重讀、逐項比對。
    /// </summary>
    internal sealed unsafe class BatchLister : IDisposable
    {
        private const int ContextMenuHiddenFramesRequired = 20;
        private const int ForeignContextMenuFrames = 10;
        private const int ProbeStartTimeoutMs = 10000;
        private const int ProbeTimeoutMs = 150000;
        private const int OpenPhaseTimeoutMs = 30000;
        private const int DisabledEntryRetryMs = 2000;
        private const int ListingOutcomeTimeoutMs = QuickListAckTiming.BatchOutcomeTimeoutMs;
        private const int PriceVerifyMs = 3000;
        private const int SettleTimeoutMs = 5000;
        private const int CandidateRefreshMs = 1000;
        private const int ViewTimeoutMs = 3000;

        private static readonly InventoryType[] PlayerBagTypes =
        [
            InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4,
        ];

        internal static readonly InventoryType[] RetainerBagTypes =
        [
            InventoryType.RetainerPage1, InventoryType.RetainerPage2, InventoryType.RetainerPage3,
            InventoryType.RetainerPage4, InventoryType.RetainerPage5, InventoryType.RetainerPage6,
            InventoryType.RetainerPage7,
        ];

        /// <summary>勾選時讀到的那一格；上架前那一格要逐項一模一樣才動。</summary>
        internal readonly record struct Pick(VendorSellSlot Slot, string Name);

        /// <summary>面板上的一種道具（同一種的幾疊合成一列）。</summary>
        internal sealed class Candidate
        {
            public required VendorSellKey Key { get; init; }
            public required string Name { get; init; }
            public required List<VendorSellSlot> Slots { get; init; }
            public required int Quantity { get; init; }

            /// <summary>從市場快取估的價（只給人看）；-1＝不知道。</summary>
            public required long Estimate { get; init; }

            /// <summary>在 InventoryTools 的製作清單上。</summary>
            public required bool Protected { get; init; }

            /// <summary>近期查價低於門檻或低價下架過：按開始也不會查價上架（只給面板標示與預先勾選用）。</summary>
            public bool RecentlyBelow { get; init; }
        }

        /// <summary>遊戲不讓上架、所以不列進 <see cref="Candidates"/> 的一格。</summary>
        internal readonly record struct RefusedStack(VendorSellSlot Slot, string Name, string Reason);

        private enum Phase
        {
            Probe,
            WaitProbe,
            Open,
            WaitListing,
            VerifyPrice,
            Settle,
        }

        private sealed class Job
        {
            public required Pick Pick { get; init; }
            public Phase Phase = Phase.Probe;
            public DateTime PhaseStartedUtc;
            public long Token;
            public uint Price;
            public string PriceNote = string.Empty;
            public short MarketSlot = -1;
            public DateTime DisabledSinceUtc = DateTime.MinValue;
        }

        private static long nextToken;

        private readonly MarketGuiEventHandler gui;
        private readonly BatchReprice engine;
        private readonly BatchDelist delist;
        private readonly MultiRetainerTour tour;
        private readonly QuickLister? quickLister;
        private readonly VendorSeller? vendorSeller;

        private readonly List<Job> jobs = new();
        private int jobIndex;
        private int contextMenuHiddenFrames;
        private int contextMenuVisibleFrames;
        private int refusalStreak;
        private bool suppressionHeld;
        private ulong runContentId;
        private ulong runRetainerId;
        private bool drivenByTour;

        private readonly List<uint> readLoaded = new();
        private readonly List<VendorSellSlot> readSlots = new();
        private readonly PlayerTickBook playerTicks = new();
        private DateTime lastViewedUtc = DateTime.MinValue;
        private DateTime nextRefreshUtc = DateTime.MinValue;
        private DateTime bagViewedUtc = DateTime.MinValue;
        private DateTime nextBagRefreshUtc = DateTime.MinValue;
        private readonly CraftListReader craftLists = new();
        private bool craftListFailureLogged;
        private readonly RefusedSlotMemory refusedSlots = new();

        private Configuration conf => Configuration.GetOrLoad();

        /// <summary>巡迴驅動的上架由哪一個開關管：全僱員補上架、整理一輪或背包上架巡迴各自的開關。</summary>
        private bool TourMayReplenish
            => conf.ReplenishTourEnabled || (tour.Mode == TourMode.Tidy && conf.TidyRoundEnabled) ||
               (tour.Mode == TourMode.BagList && conf.BagListTourEnabled);

        public bool IsRunning { get; private set; }
        public BatchListSource Source { get; private set; }
        public int TotalJobs => jobs.Count;
        public int FinishedJobs => Math.Min(jobIndex, jobs.Count);
        public string CurrentItemName => IsRunning && jobIndex < jobs.Count ? jobs[jobIndex].Pick.Name : string.Empty;

        /// <summary>執行中卡在哪個前置條件上（給面板顯示）；空字串＝沒有卡住。</summary>
        public string WaitingFor { get; private set; } = string.Empty;

        public int ListedCount { get; private set; }
        public int VendorQueuedCount { get; private set; }
        public int SkippedCount => Skipped.Count;

        /// <summary>低於門檻、留在僱員物品欄沒上架的疊數（也算在 <see cref="SkippedCount"/> 裡）。</summary>
        public int BelowThresholdKept { get; private set; }

        /// <summary>這一次（或上一次）跳過的道具與原因。</summary>
        public List<(string Name, string Reason)> Skipped { get; } = new();

        /// <summary>這一次（或上一次）每一疊的結果；跑完由 <see cref="Summary"/> 合併成彙整表。</summary>
        private readonly List<BatchListResultEntry> results = new();

        /// <summary>上一次跑完（或停下）的彙整表；跑的途中是空的。</summary>
        public IReadOnlyList<BatchListSummaryRow> Summary { get; private set; } = Array.Empty<BatchListSummaryRow>();

        /// <summary>這一批開始時按住 Ctrl：不看「低於門檻」記憶，全部重查。</summary>
        public bool ForcedRequery { get; private set; }

        /// <summary>這一次靠「低於門檻」記憶、沒查價就當成低於門檻的疊數。</summary>
        public int MemorySkippedStacks { get; private set; }

        public BatchListEnd End { get; private set; } = BatchListEnd.None;
        public string EndReason { get; private set; } = string.Empty;

        /// <summary>每開始一批加一；面板據此判斷上一次結果的文字要不要重組。</summary>
        public int RunSerial { get; private set; }

        /// <summary>面板上目前列得出來的道具；沒人在看時不重算。</summary>
        public IReadOnlyList<Candidate> Candidates { get; private set; } = Array.Empty<Candidate>();

        /// <summary>僱員選單旁「檢視勾選」用的玩家背包道具；沒人在看時不重算。</summary>
        public IReadOnlyList<Candidate> BagCandidates { get; private set; } = Array.Empty<Candidate>();

        /// <summary>與 <see cref="Candidates"/> 同一次讀到、遊戲不讓上架的格子。</summary>
        public IReadOnlyList<RefusedStack> RefusedStacks { get; private set; } = Array.Empty<RefusedStack>();

        /// <summary>與 <see cref="BagCandidates"/> 同一次讀到、遊戲不讓上架的格子。</summary>
        public IReadOnlyList<RefusedStack> BagRefusedStacks { get; private set; } = Array.Empty<RefusedStack>();

        public BatchListSource CandidateSource { get; private set; }

        /// <summary>候選來源的背包視窗有沒有開著（沒開就沒辦法右鍵）。</summary>
        public bool CandidateWindowOpen { get; private set; }

        public BatchLister(MarketGuiEventHandler gui, BatchReprice engine, BatchDelist delist, MultiRetainerTour tour,
            QuickLister? quickLister, VendorSeller? vendorSeller)
        {
            this.gui = gui;
            this.engine = engine;
            this.delist = delist;
            this.tour = tour;
            this.quickLister = quickLister;
            this.vendorSeller = vendorSeller;
            Framework.Update += OnFrameworkUpdate;
        }

        public void Dispose()
        {
            Framework.Update -= OnFrameworkUpdate;
            if (IsRunning)
                Stop("plugin unloading", BatchListEnd.Stopped);
            ReleaseSuppressionIfHeld();
        }

        /// <summary>右鍵選單的 hook 與 Addon 表第 99 列都在，才做得了。</summary>
        public bool IsAvailable => quickLister?.CanPutUpForSale == true;

        /// <summary>
        /// 這名僱員市場已佔格數（含已送出、還沒出現在市場格的）與上限，和開始後的「市場已滿」判斷同一份讀法。
        /// 讀不到回 false（不猜）。當幀讀、不留指標。
        /// </summary>
        internal bool TryReadThisRetainerMarket(out int used, out int capacity)
        {
            used = 0;
            capacity = 0;
            if (quickLister == null)
                return false;
            quickLister.TryReadFullMarket(out var occupied, out var inFlight, out capacity);
            used = occupied + inFlight;
            return capacity > 0;
        }

        // ------------------------------------------------------------------ 面板：候選與勾選

        public void MarkViewed() => lastViewedUtc = DateTime.UtcNow;

        /// <summary>畫面與開始按鈕看的勾選：被排除的道具一律當沒勾（記住的勾選本身保留，移出排除清單後恢復）。</summary>
        public bool IsTicked(Candidate c) => !BatchListExclusions.IsExcluded(c.Key.ItemId) &&
                                             (CandidateSource == BatchListSource.PlayerBags
                                                 ? playerTicks.Contains(c.Key)
                                                 : IsReplenishPick(BatchReprice.ActiveRetainerId(), c.Key));

        public void SetTicked(Candidate c, bool ticked)
        {
            if (IsRunning || (ticked && BatchListExclusions.IsExcluded(c.Key.ItemId)))
                return;
            if (CandidateSource == BatchListSource.PlayerBags)
            {
                SetPlayerTicked(c.Key, ticked);
                return;
            }

            var retainerId = BatchReprice.ActiveRetainerId();
            if (retainerId == 0)
                return;
            var picks = conf.ReplenishPicks;
            picks.RemoveAll(p => p.RetainerId == retainerId && p.ItemId == c.Key.ItemId && p.Hq == c.Key.Hq);
            if (ticked)
                picks.Add(new ReplenishPick { RetainerId = retainerId, ItemId = c.Key.ItemId, Hq = c.Key.Hq });
            conf.Save();
        }

        public void ClearTicks()
        {
            if (IsRunning)
                return;
            if (CandidateSource == BatchListSource.PlayerBags)
            {
                ClearPlayerTicks();
                return;
            }

            var retainerId = BatchReprice.ActiveRetainerId();
            if (retainerId != 0 && conf.ReplenishPicks.RemoveAll(p => p.RetainerId == retainerId) > 0)
                conf.Save();
        }

        /// <summary>勾選面板上每一種道具；在製作清單上的（<see cref="Candidate.Protected"/>）與不自動上架的不勾。</summary>
        public void TickAll()
        {
            if (IsRunning)
                return;
            if (CandidateSource == BatchListSource.PlayerBags)
            {
                TickAllPlayer(Candidates);
                return;
            }

            var retainerId = BatchReprice.ActiveRetainerId();
            if (retainerId == 0)
                return;
            var changed = false;
            foreach (var c in Candidates)
            {
                if (c.Protected || BatchListExclusions.IsExcluded(c.Key.ItemId) || IsReplenishPick(retainerId, c.Key))
                    continue;
                conf.ReplenishPicks.Add(new ReplenishPick { RetainerId = retainerId, ItemId = c.Key.ItemId, Hq = c.Key.Hq });
                changed = true;
            }

            if (changed)
                conf.Save();
        }

        internal static bool IsReplenishPick(ulong retainerId, VendorSellKey key)
        {
            if (retainerId == 0)
                return false;
            foreach (var p in Configuration.GetOrLoad().ReplenishPicks)
            {
                if (p.RetainerId == retainerId && p.ItemId == key.ItemId && p.Hq == key.Hq)
                    return true;
            }

            return false;
        }

        /// <summary>這名僱員有沒有沒被排除的補上架勾選；全被排除的僱員巡迴不去補。</summary>
        internal static bool HasReplenishPicks(ulong retainerId)
        {
            var conf = Configuration.GetOrLoad();
            return BatchListRules.HasEligiblePick(conf.ReplenishPicks, retainerId, conf.BatchListExcludedItems,
                static p => p.RetainerId, static p => p.ItemId);
        }

        // ------------------------------------------------------------------ 玩家背包的勾選（面板與僱員選單旁的檢視視窗共用）

        /// <summary>僱員選單旁的檢視視窗在畫：之後幾秒內每秒重讀一次玩家背包（<see cref="BagCandidates"/>）並視情況預先勾選。</summary>
        public void MarkBagViewed() => bagViewedUtc = DateTime.UtcNow;

        /// <summary>玩家背包這種道具有沒有勾（不自動上架的一律當沒勾）。</summary>
        public bool IsPlayerTicked(VendorSellKey key)
            => playerTicks.ContentId == PlayerState.ContentId && !BatchListExclusions.IsExcluded(key.ItemId) &&
               playerTicks.Contains(key);

        /// <summary>使用者能不能改勾選：上架進行中不准（與面板原本相同）。</summary>
        public bool PlayerTicksEditable => !IsRunning;

        public void SetPlayerTicked(VendorSellKey key, bool ticked)
        {
            if (!PlayerTicksEditable || (ticked && BatchListExclusions.IsExcluded(key.ItemId)))
                return;
            SyncPlayerCharacter();
            playerTicks.Set(key, ticked);
        }

        public void ClearPlayerTicks()
        {
            if (!PlayerTicksEditable)
                return;
            SyncPlayerCharacter();
            playerTicks.Clear();
        }

        /// <summary>勾選每一種；在製作清單上的（<see cref="Candidate.Protected"/>）與不自動上架的不勾。</summary>
        public void TickAllPlayer(IReadOnlyList<Candidate> candidates)
        {
            if (!PlayerTicksEditable)
                return;
            SyncPlayerCharacter();
            foreach (var c in candidates)
            {
                if (!c.Protected && !BatchListExclusions.IsExcluded(c.Key.ItemId))
                    playerTicks.Set(c.Key, true);
            }
        }

        /// <summary>換了角色：勾選清空（<see cref="PlayerTickBook"/>），製作清單重讀。</summary>
        private void SyncPlayerCharacter()
        {
            if (!playerTicks.SyncCharacter(PlayerState.ContentId))
                return;
            craftLists.Reset();
            craftListFailureLogged = false;
        }

        private const string InventoryToolsInternalName = "InventoryTools";

        /// <summary>InventoryTools 此刻有沒有載入（即時讀，不快取）。</summary>
        private static bool InventoryToolsLoaded()
        {
            foreach (var plugin in PluginInterface.InstalledPlugins)
            {
                if (plugin.InternalName == InventoryToolsInternalName)
                    return plugin.IsLoaded;
            }

            return false;
        }

        /// <summary>製作清單（每個角色讀到一次）；InventoryTools 載入了卻讀不到時回 <see cref="CraftListState.NotReady"/>，下次重試。</summary>
        private CraftListState RefreshCraftLists()
            => craftLists.Refresh(InventoryToolsLoaded(), () =>
            {
                var ids = BagSorter.ReadProtectedIds(out var ok, logFailure: false);
                if (!ok && !craftListFailureLogged)
                {
                    craftListFailureLogged = true;
                    Log.Information("[BatchList] InventoryTools 已載入但製作清單讀不到：先不預先勾選，每秒重試（這個角色只記這一次）");
                }

                return (ok, ids);
            });

        /// <summary>
        /// 預先勾選（設定 <see cref="Configuration.BatchListPreTick"/>）：合格、還沒勾、這次遊戲期間沒被取消勾選過的都勾（含新進背包的）。
        /// 🔴 市場紅線：只改勾選，絕不開始上架。低於門檻紀錄還沒讀完、或 InventoryTools 載入了卻讀不到製作清單時，這一輪不勾。
        /// </summary>
        private void MaybePreTick(IReadOnlyList<Candidate> bagCandidates, CraftListState craftState)
        {
            // 巡迴中不預先勾：巡迴每到一名僱員都重讀這份勾選，只能由使用者改。
            if (!conf.BatchListPreTick || IsRunning || tour.IsRunning || bagCandidates.Count == 0 ||
                craftState == CraftListState.NotReady)
                return;
            if ((conf.BatchListRememberBelowThreshold && !BelowThresholdLedger.Loaded) ||
                (conf.QuickListSkipLowPriceDelisted && !LowPriceDelistLedger.Loaded))
                return;

            var eligible = new List<(VendorSellKey, bool)>(bagCandidates.Count);
            int onCraftList = 0, excluded = 0, below = 0;
            foreach (var c in bagCandidates)
            {
                var isExcluded = BatchListExclusions.IsExcluded(c.Key.ItemId);
                if (c.Protected)
                    onCraftList++;
                else if (isExcluded)
                    excluded++;
                else if (c.RecentlyBelow)
                    below++;
                eligible.Add((c.Key, PlayerTickBook.PreTickEligible(c.Protected, isExcluded, c.RecentlyBelow)));
            }

            var n = playerTicks.TryPreTick(true, PlayerState.ContentId, eligible);
            if (n > 0)
                Log.Information($"[BatchList] 預先勾選玩家背包 {n} 種（共 {bagCandidates.Count} 種；沒勾：製作清單 {onCraftList}、" +
                                $"不自動上架 {excluded}、近期低於門檻或低價下架過 {below}）；只勾選，要按開始才上架");
        }

        /// <summary>近期查價低於門檻（記憶）或低價下架過：按開始時不查價、直接當成低於門檻的那些（不看 Ctrl 重查）。</summary>
        private bool RecentlyBelowThreshold(VendorSellKey key, DateTime nowUtc)
        {
            if (QuickListSkipList.ShouldSkip(conf, key.ItemId, key.Hq, out _))
                return true;
            return conf.BatchListRememberBelowThreshold && BelowThresholdLedger.Loaded &&
                   BelowThresholdLedger.TryGet(key, out var record) &&
                   BelowThresholdRule.ShouldSkip(record, nowUtc, conf.BatchListBelowThresholdDays, false,
                       engine.CurrentTaxPercent(), conf.BatchDelistBelowVendor, conf.BatchMinPrice);
        }

        private void RefreshBagCandidates(DateTime now)
        {
            nextBagRefreshUtc = now.AddMilliseconds(CandidateRefreshMs);
            SyncPlayerCharacter();
            var craftState = RefreshCraftLists();
            var refused = new List<RefusedStack>();
            BagCandidates = BuildCandidates(PlayerBagTypes, craftLists.Ids, withEstimate: true, refused);
            BagRefusedStacks = refused;
            MaybePreTick(BagCandidates, craftState);
        }

        /// <summary>這個角色在批次上架面板（玩家背包）勾了幾種道具；不自動上架的不算。換了角色、勾選還沒清掉時回 0。</summary>
        internal int PlayerTickCount()
        {
            if (playerTicks.ContentId != PlayerState.ContentId)
                return 0;
            var n = 0;
            foreach (var key in playerTicks.Keys)
            {
                if (!BatchListExclusions.IsExcluded(key.ItemId))
                    n++;
            }

            return n;
        }

        /// <summary>
        /// 背包上架巡迴用：玩家背包裡勾選過的道具的每一疊（與面板按開始時同一份勾選），扣掉 <paramref name="drop"/>。
        /// <paramref name="allow"/> 非 null 時只取裡面的道具（多角色巡迴的背包段）。
        /// 🔴 只在 framework 執行緒呼叫。
        /// </summary>
        internal List<Pick> BagTourPicks(IReadOnlySet<VendorSellKey> drop, IReadOnlySet<VendorSellKey>? allow = null)
        {
            var picks = new List<Pick>();
            if (playerTicks.ContentId != PlayerState.ContentId || playerTicks.Count == 0)
                return picks;
            foreach (var c in BuildCandidates(PlayerBagTypes, new HashSet<uint>(), withEstimate: false))
            {
                if (!playerTicks.Contains(c.Key) || drop.Contains(c.Key) || BatchListExclusions.IsExcluded(c.Key.ItemId) ||
                    (allow != null && !allow.Contains(c.Key)))
                    continue;
                foreach (var s in c.Slots)
                    picks.Add(new Pick(s, c.Name));
            }

            return picks;
        }

        /// <summary>
        /// 多角色巡迴接手一角時：照面板同一套規則（<see cref="MaybePreTick"/>）預先勾選一次，
        /// 回傳准上架的道具（<see cref="PlayerTickBook.LegMayList"/>）與「道具名×數量」清單。
        /// 🔴 市場紅線：只改勾選、不開始上架。只在 framework 執行緒、巡迴與批次上架都沒在跑時呼叫。
        /// </summary>
        /// <returns><see cref="LegBagPrep.NotReady"/>＝這一刻判不出來（製作清單或低於門檻紀錄還沒好），呼叫端可稍後重試。</returns>
        internal LegBagPrep PrepareLegBagTicks(out HashSet<VendorSellKey> allow, out string listText, out string why)
        {
            allow = new HashSet<VendorSellKey>();
            listText = string.Empty;
            why = string.Empty;
            if (IsRunning || tour.IsRunning)
            {
                why = "批次上架或巡迴正在跑";
                return LegBagPrep.NotReady;
            }

            if (!conf.BatchListPreTick)
            {
                why = "批次上架的預先勾選沒開";
                return LegBagPrep.Nothing;
            }

            SyncPlayerCharacter();
            var craftState = RefreshCraftLists();
            if (craftState == CraftListState.NotReady)
            {
                why = "InventoryTools 已載入但製作清單讀不到";
                return LegBagPrep.NotReady;
            }

            if ((conf.BatchListRememberBelowThreshold && !BelowThresholdLedger.Loaded) ||
                (conf.QuickListSkipLowPriceDelisted && !LowPriceDelistLedger.Loaded))
            {
                why = "低於門檻／低價下架紀錄還沒讀完";
                return LegBagPrep.NotReady;
            }

            var candidates = BuildCandidates(PlayerBagTypes, craftLists.Ids, withEstimate: true, new List<RefusedStack>());
            MaybePreTick(candidates, craftState);
            var optedOut = playerTicks.OptedOut(PlayerState.ContentId);
            var parts = new List<string>();
            foreach (var c in candidates)
            {
                var eligible = PlayerTickBook.PreTickEligible(c.Protected, BatchListExclusions.IsExcluded(c.Key.ItemId),
                    c.RecentlyBelow);
                if (!PlayerTickBook.LegMayList(playerTicks.Contains(c.Key), eligible, optedOut) || !allow.Add(c.Key))
                    continue;
                parts.Add($"{c.Name}×{c.Quantity}");
            }

            listText = string.Join("、", parts);
            if (allow.Count > 0)
                return LegBagPrep.Ready;
            why = optedOut ? "這個角色這次遊戲期間按過「全部取消」" : "背包裡沒有預先勾選命中的道具";
            return LegBagPrep.Nothing;
        }

        /// <summary>這一次按下開始會上架的格數（勾選的道具的每一疊）。</summary>
        public int TickedStacks()
        {
            // 每幀由面板呼叫：用索引走訪，不配置列舉器。
            var n = 0;
            var candidates = Candidates;
            for (var i = 0; i < candidates.Count; i++)
            {
                if (IsTicked(candidates[i]))
                    n += candidates[i].Slots.Count;
            }

            return n;
        }

        private void RefreshCandidates(DateTime now)
        {
            nextRefreshUtc = now.AddMilliseconds(CandidateRefreshMs);
            SyncPlayerCharacter();

            var retainerOwner = VendorSeller.GetRetainerInventoryAddonId();
            CandidateSource = retainerOwner != 0 ? BatchListSource.RetainerBags : BatchListSource.PlayerBags;
            CandidateWindowOpen = retainerOwner != 0 || VendorSeller.GetInventoryAddonId() != 0;

            var craftState = RefreshCraftLists();
            var refused = new List<RefusedStack>();
            Candidates = BuildCandidates(CandidateSource == BatchListSource.RetainerBags ? RetainerBagTypes : PlayerBagTypes,
                craftLists.Ids, withEstimate: true, refused);
            RefusedStacks = refused;
            if (CandidateSource == BatchListSource.PlayerBags)
                MaybePreTick(Candidates, craftState);
        }

        /// <param name="refusedOut">非 null 時收下遊戲不讓上架、因而不列進候選的格子。</param>
        private List<Candidate> BuildCandidates(InventoryType[] types, HashSet<uint> protectedItems, bool withEstimate,
            List<RefusedStack>? refusedOut = null)
        {
            readLoaded.Clear();
            readSlots.Clear();
            VendorSeller.CaptureContainers(types, readLoaded, readSlots);

            var contentId = PlayerState.ContentId;
            var playerBags = types == PlayerBagTypes;
            List<RefusedStack>? announce = null;
            var sheet = DataManager.GetExcelSheet<Item>();
            var byKey = new Dictionary<VendorSellKey, List<VendorSellSlot>>();
            var order = new List<VendorSellKey>();
            foreach (var s in readSlots)
            {
                if (!byKey.TryGetValue(s.Key, out var list))
                {
                    byKey[s.Key] = list = new List<VendorSellSlot>();
                    order.Add(s.Key);
                }

                list.Add(s);
            }

            HashSet<ulong>? own = null;
            var nowUtc = DateTime.UtcNow;
            var result = new List<Candidate>(order.Count);
            foreach (var key in order)
            {
                if (key.ItemId == uint.MaxValue || sheet == null || !sheet.TryGetRow(key.ItemId, out var row))
                    continue;
                if (!BatchListRules.IsListable(row.IsUntradable, row.ItemSearchCategory.RowId, row.IsCollectable, false))
                    continue;

                var name = row.Name.ExtractText();
                if (key.Hq)
                    name += $" {(char)SeIconChar.HighQuality}";
                var slots = byKey[key];
                if (HasRefused(slots, contentId))
                {
                    slots = SplitRefused(slots, contentId, name, playerBags, refusedOut, ref announce);
                    if (slots.Count == 0)
                        continue;
                }

                var qty = 0;
                foreach (var s in slots)
                    qty += s.Quantity;
                result.Add(new Candidate
                {
                    Key = key, Name = name, Slots = slots, Quantity = qty,
                    Estimate = withEstimate ? Estimate(key, own ??= OwnRetainers.Snapshot(conf)) : -1,
                    Protected = protectedItems.Contains(key.ItemId),
                    RecentlyBelow = withEstimate && RecentlyBelowThreshold(key, nowUtc),
                });
            }

            if (announce != null)
                AnnounceRefused(announce);
            return result;
        }

        private bool IsRefused(in VendorSellSlot s, ulong contentId)
            => s.MarketRefusal != MarketRefusal.None || refusedSlots.Contains(contentId, s);

        private bool HasRefused(List<VendorSellSlot> slots, ulong contentId)
        {
            foreach (var s in slots)
            {
                if (IsRefused(s, contentId))
                    return true;
            }

            return false;
        }

        /// <summary>回傳能上架的那幾格；不讓上架的收進 <paramref name="refusedOut"/>，本來會被挑去上架的再排進提示。</summary>
        private List<VendorSellSlot> SplitRefused(List<VendorSellSlot> slots, ulong contentId, string name, bool playerBags,
            List<RefusedStack>? refusedOut, ref List<RefusedStack>? announce)
        {
            var ok = new List<VendorSellSlot>(slots.Count);
            foreach (var s in slots)
            {
                if (!IsRefused(s, contentId))
                {
                    ok.Add(s);
                    continue;
                }

                var entry = new RefusedStack(s, name, RefusalText(s.MarketRefusal, refusedSlots.Contains(contentId, s)));
                refusedOut?.Add(entry);
                if (MightList(s.Key, playerBags) && refusedSlots.TryAnnounce(contentId, s))
                    (announce ??= new List<RefusedStack>()).Add(entry);
            }

            return ok;
        }

        /// <summary>這種道具會不會被挑去上架（勾著、預先勾選會勾到、或在這名僱員的補上架清單上）。</summary>
        private bool MightList(VendorSellKey key, bool playerBags)
        {
            if (BatchListExclusions.IsExcluded(key.ItemId))
                return false;
            if (!playerBags)
                return IsReplenishPick(BatchReprice.ActiveRetainerId(), key);
            return conf.BatchListPreTick || (playerTicks.ContentId == PlayerState.ContentId && playerTicks.Contains(key));
        }

        private const int MaxRefusedNamesInChat = 8;

        private static void AnnounceRefused(List<RefusedStack> list)
        {
            var names = new List<string>();
            foreach (var r in list)
            {
                if (names.Count < MaxRefusedNamesInChat)
                    names.Add("?? (??)".Loc(r.Name, r.Reason));
                Log.Information($"[BatchList] 遊戲不讓上架、不挑去上架：{(InventoryType)r.Slot.Container}#{r.Slot.Slot} {r.Name}(#{r.Slot.Key.ItemId}) " +
                                $"原因={r.Slot.MarketRefusal}（{r.Reason}）");
            }

            var text = string.Join("、", names);
            if (list.Count > names.Count)
                text += " " + "(+?? more)".Loc(list.Count - names.Count);
            ChatGui.Print("[Marketbuddy] The game won't let these go up for sale, so they are not ticked or listed: ??".Loc(text));
        }

        internal static string RefusalText(MarketRefusal refusal, bool refusedThisSession)
        {
            var parts = new List<string>(4);
            if ((refusal & MarketRefusal.Glamoured) != 0)
                parts.Add("it has a glamour".Loc());
            if ((refusal & MarketRefusal.Spiritbond) != 0)
                parts.Add("its spiritbond is not 0%".Loc());
            if ((refusal & MarketRefusal.Damaged) != 0)
                parts.Add("its durability is below 100%".Loc());
            if ((refusal & MarketRefusal.UniqueHeld) != 0)
                parts.Add("it is unique and this retainer already has one".Loc());
            if (parts.Count == 0 && refusedThisSession)
                parts.Add("the game did not open the sale window for it earlier this session".Loc());
            return string.Join("、", parts);
        }

        /// <summary>只讀被動收下的市場快取，不送查詢；查不到回 -1（面板畫 ?）。</summary>
        private long Estimate(VendorSellKey key, HashSet<ulong> own)
        {
            if (!MarketDataCache.TryGet(key.ItemId, conf.MarketDataCacheSeconds, out var listings, out _) ||
                listings.Count == 0)
                return -1;
            var lowest = RelistPricing.LowestCompetitor(listings, key.Hq, conf.BatchCompareHqOnly, own,
                out _, out var ownIsLowest, out var ownLowest);
            if (ownIsLowest && ownLowest > 0)
                return ownLowest;
            return lowest > 0 ? RelistPricing.ApplyUndercut(lowest, conf.UndercutRuleSnapshot()) : -1;
        }

        /// <summary>按下開始時要做的格：勾選道具的每一疊，照容器與格號排。</summary>
        public List<Pick> TickedPicks()
        {
            var picks = new List<Pick>();
            foreach (var c in Candidates)
            {
                if (!IsTicked(c))
                    continue;
                foreach (var s in c.Slots)
                    picks.Add(new Pick(s, c.Name));
            }

            return picks;
        }

        /// <summary>
        /// 全僱員補上架用：這名僱員物品欄裡在「可補上架清單」上的每一疊，扣掉 <paramref name="exclude"/>（剛下架回來的）。
        /// 🔴 只在 framework 執行緒、站在這名僱員面前時呼叫。
        /// </summary>
        internal List<Pick> ReplenishPicksFor(ulong retainerId, IReadOnlySet<VendorSellKey> exclude)
        {
            var picks = new List<Pick>();
            foreach (var c in BuildCandidates(RetainerBagTypes, new HashSet<uint>(), withEstimate: false))
            {
                if (exclude.Contains(c.Key) || BatchListExclusions.IsExcluded(c.Key.ItemId) ||
                    !IsReplenishPick(retainerId, c.Key))
                    continue;
                foreach (var s in c.Slots)
                    picks.Add(new Pick(s, c.Name));
            }

            return picks;
        }

        // ------------------------------------------------------------------ 開始／停止

        public bool CanStart(BatchListSource source, bool forTour, out string reason)
        {
            reason = string.Empty;
            if (IsRunning)
                return false;
            if (!IsAvailable)
            {
                reason = "the right-click menu hook is not available".Loc();
                return false;
            }

            if (!(forTour ? TourMayReplenish : conf.BatchListEnabled))
            {
                reason = "the feature is turned off in /mbuddy".Loc();
                return false;
            }

            if (!gui.IsRetainerSellListOpen)
            {
                reason = "retainer sell list is not open".Loc();
                return false;
            }

            if (IPCManager.IsLocked)
            {
                reason = "locked via IPC by another plugin".Loc();
                return false;
            }

            if (AutoRetainerBridge.IsBusy)
            {
                reason = "AutoRetainer is busy (or MultiMode is enabled), stop it first".Loc();
                return false;
            }

            if (OtherTaskRunning(forTour))
            {
                reason = "another Marketbuddy task is running".Loc();
                return false;
            }

            if (Commons.GetUnitBase("RetainerSell") != null)
            {
                reason = "close the price adjustment window first".Loc();
                return false;
            }

            if (AddonHelpers.GetReadyAddon("SelectYesno") != null)
            {
                reason = "answer the open yes/no box first".Loc();
                return false;
            }

            if (BatchReprice.ActiveRetainerId() == 0)
            {
                reason = "no active retainer".Loc();
                return false;
            }

            if (OwnerAddonId(source) == 0)
            {
                reason = source == BatchListSource.PlayerBags
                    ? "open your inventory window".Loc()
                    : "open the retainer's inventory window".Loc();
                return false;
            }

            return true;
        }

        /// <summary>開始一批。回 false＝沒開始（原因已印在聊天視窗，巡迴驅動時不印）。</summary>
        /// <param name="forceRequery">不看「低於門檻」記憶，每一件都查價（使用者按住 Ctrl 按開始）。</param>
        public bool Start(IReadOnlyList<Pick> picks, BatchListSource source, bool forTour, bool forceRequery = false)
        {
            if (!CanStart(source, forTour, out var reason))
            {
                if (!forTour && reason.Length > 0)
                    ChatGui.PrintError("[Marketbuddy] Cannot start: ??".Loc(reason));
                Log.Information($"[BatchList] 沒有開始（{(forTour ? "全僱員補上架" : "使用者按鈕")}）：{(reason.Length > 0 ? reason : "已在跑")}");
                return false;
            }

            // 每個入口都會過這裡：不自動上架的道具在這裡再擋一次，不管之前怎麼勾到的。
            var filtered = new List<Pick>(picks);
            var removed = BatchListRules.RemoveExcluded(filtered, conf.BatchListExcludedItems, static p => p.Slot.Key.ItemId);
            if (removed > 0)
                Log.Information($"[BatchList] 不自動上架清單擋下 {removed} 疊（{(forTour ? "全僱員補上架" : "使用者按鈕")}）");
            var contentId = PlayerState.ContentId;
            var refused = filtered.RemoveAll(p => IsRefused(p.Slot, contentId));
            if (refused > 0)
                Log.Information($"[BatchList] 遊戲不讓上架的擋下 {refused} 疊（{(forTour ? "全僱員補上架" : "使用者按鈕")}）");

            if (filtered.Count == 0)
            {
                if (!forTour)
                    ChatGui.PrintError("[Marketbuddy] Cannot start: ??".Loc("nothing is ticked to list".Loc()));
                return false;
            }

            jobs.Clear();
            foreach (var pick in filtered)
                jobs.Add(new Job { Pick = pick });
            RunSerial++;
            jobIndex = 0;
            jobs[0].PhaseStartedUtc = DateTime.UtcNow;
            ListedCount = 0;
            VendorQueuedCount = 0;
            BelowThresholdKept = 0;
            Skipped.Clear();
            results.Clear();
            Summary = Array.Empty<BatchListSummaryRow>();
            ForcedRequery = forceRequery;
            MemorySkippedStacks = 0;
            End = BatchListEnd.None;
            EndReason = string.Empty;
            WaitingFor = string.Empty;
            refusalStreak = 0;
            userStopReason = null;
            contextMenuHiddenFrames = 0;
            contextMenuVisibleFrames = 0;
            Source = source;
            drivenByTour = forTour;
            runContentId = PlayerState.ContentId;
            runRetainerId = BatchReprice.ActiveRetainerId();
            IsRunning = true;
            AutoRetainerBridge.AcquireSuppression("batch listing");
            suppressionHeld = true;
            PrefetchLastSoldPrices(DateTime.UtcNow);

            Log.Information(
                $"[BatchList] 開始：{jobs.Count} 疊，來源={(source == BatchListSource.PlayerBags ? "玩家背包" : "僱員物品欄")}，" +
                $"{(forTour ? "全僱員補上架" : "使用者按鈕")}，僱員={BatchReprice.RetainerNameOf(runRetainerId)}" +
                (forceRequery ? "，按住 Ctrl：不看低於門檻記憶、全部重查" : string.Empty));
            if (!forTour)
                ChatGui.Print("[Marketbuddy] Batch listing ?? stack(s)...".Loc(jobs.Count));
            return true;
        }

        /// <summary>
        /// 這一批會查價的道具一開始就照處理順序一次排進 Universalis 查詢（每批最多 20 件，先上架的先查），
        /// 不要每件輪到時才各自排一次、各等一次。會被跳過不查價的那幾件不排。
        /// 🔴 只從 framework 執行緒呼叫；只在使用者（或他開的巡迴）按了開始之後才會走到這裡。
        /// </summary>
        private void PrefetchLastSoldPrices(DateTime now)
        {
            if (!conf.RelistUseLastSoldPrice)
                return;
            var itemIds = new List<uint>(jobs.Count);
            foreach (var job in jobs)
            {
                var key = job.Pick.Slot.Key;
                if (!QuickListSkipList.ShouldSkip(conf, key.ItemId, key.Hq, out _) &&
                    !TryRememberedBelow(key, now, out _))
                    itemIds.Add(key.ItemId);
            }

            if (itemIds.Count > 0)
                BatchReprice.RequestLastSoldPrices(itemIds);
        }

        public void CancelByButton() => Stop("cancelled by user".Loc(), BatchListEnd.Stopped);

        /// <summary>全艦隊急停：同取消按鈕，只換原因（在途那一件交給使用者）。沒在跑就什麼都不做。</summary>
        internal void EmergencyStop(string reason) => Stop(reason, BatchListEnd.Stopped);

        /// <summary>
        /// 使用者（或別的插件）介入。只記下來，下一個 Framework.Update 才真的停：
        /// 呼叫端是右鍵選單 hook 與上架視窗的事件處理，停的時候要撤待處理項、取消引擎查價，不在那個堆疊上做。
        /// </summary>
        public void StopByUser(string reason, string detail)
        {
            if (!IsRunning || userStopReason != null)
                return;
            userStopReason = reason;
            Log.Information($"[BatchList] 使用者介入：{reason}（{detail}）");
        }

        private string? userStopReason;

        // ------------------------------------------------------------------ 每幀

        private void OnFrameworkUpdate(IFramework framework)
        {
            if (IsRunning)
            {
                TrackContextMenu();
                var blocked = userStopReason ?? RunBlockedReason();
                if (blocked != null)
                {
                    Stop(blocked, BatchListEnd.Stopped);
                    return;
                }

                Tick(DateTime.UtcNow);
                return;
            }

            var now = DateTime.UtcNow;
            if (conf.BatchListEnabled && gui.IsRetainerSellListOpen && now >= nextRefreshUtc &&
                (now - lastViewedUtc).TotalMilliseconds < ViewTimeoutMs)
                RefreshCandidates(now);
            if (conf.BagListTourEnabled && now >= nextBagRefreshUtc && (now - bagViewedUtc).TotalMilliseconds < ViewTimeoutMs)
                RefreshBagCandidates(now);
        }

        private void TrackContextMenu()
        {
            var menu = Commons.GetUnitBase("ContextMenu");
            if (menu != null && menu->IsVisible)
            {
                contextMenuHiddenFrames = 0;
                if (contextMenuVisibleFrames < int.MaxValue)
                    contextMenuVisibleFrames++;
            }
            else
            {
                contextMenuVisibleFrames = 0;
                if (contextMenuHiddenFrames < int.MaxValue)
                    contextMenuHiddenFrames++;
            }
        }

        private string? RunBlockedReason()
        {
            if (!(drivenByTour ? TourMayReplenish : conf.BatchListEnabled))
                return "the feature was turned off".Loc();
            if (!gui.IsRetainerSellListOpen)
                return "the retainer sell list was closed".Loc();
            if (Keys[VirtualKey.ESCAPE])
                return "ESC pressed".Loc();
            if (IPCManager.IsLocked)
                return "locked via IPC by another plugin".Loc();
            if (AutoRetainerBridge.IsBusy)
                return "AutoRetainer became busy".Loc();
            if (PlayerState.ContentId != runContentId)
                return "you switched characters".Loc();
            if (BatchReprice.ActiveRetainerId() != runRetainerId)
                return "you moved to another retainer".Loc();
            if (OtherTaskRunning(drivenByTour))
                return "another Marketbuddy task started".Loc();
            if (AddonHelpers.GetReadyAddon("SelectYesno") != null)
                return "a yes/no box is open - answer it yourself".Loc();

            // 上架視窗只准是我們自己這一件的（排著待處理、按了確認、延後中或交出去的）。
            var sell = Commons.GetUnitBase("RetainerSell");
            if (sell != null && quickLister is { } ql && !ql.IsQuickListPending && !ql.OwnsSellWindow((nint)sell))
                return "manual price adjustment detected".Loc();

            if (QuickLister.HeldConfirmInput(out _, out _))
                return "a confirm key or controller button was pressed".Loc();

            // 我們自己的選單在開的那一次呼叫裡就收掉了；連續看得到好幾幀＝別人開的。
            if (contextMenuVisibleFrames >= ForeignContextMenuFrames)
                return "another right-click menu is open".Loc();
            return null;
        }

        private bool OtherTaskRunning(bool forTour)
            => delist.IsRunning || gui.Survey?.IsRunning == true || vendorSeller?.IsRunning == true ||
               (tour.IsRunning && !forTour) || (engine.IsRunning && !engine.IsProbeRunning) ||
               (!IsRunning && engine.IsRunning) || (!IsRunning && (quickLister?.PendingCount ?? 0) > 0);

        private void Tick(DateTime now)
        {
            var job = jobs[jobIndex];
            switch (job.Phase)
            {
                case Phase.Probe:
                    TickProbe(job, now);
                    break;
                case Phase.WaitProbe:
                    TickWaitProbe(job, now);
                    break;
                case Phase.Open:
                    TickOpen(job, now);
                    break;
                case Phase.WaitListing:
                    TickWaitListing(job, now);
                    break;
                case Phase.VerifyPrice:
                    TickVerifyPrice(job, now);
                    break;
                case Phase.Settle:
                    TickSettle(job, now);
                    break;
            }
        }

        private void SetPhase(Job job, Phase phase, DateTime now)
        {
            job.Phase = phase;
            job.PhaseStartedUtc = now;
            WaitingFor = string.Empty;
        }

        private void TickProbe(Job job, DateTime now)
        {
            if (!SourceStillMatches(job, out var why))
            {
                Skip(job, why);
                return;
            }

            // 遊戲會拒絕的不送：不查價、不算進「連續被拒就停」。
            var refusal = job.Pick.Slot.MarketRefusal;
            if (Source == BatchListSource.PlayerBags && RetainerHoldsUnique(job.Pick.Slot.Key.ItemId))
                refusal |= MarketRefusal.UniqueHeld;
            if (refusal != MarketRefusal.None || refusedSlots.Contains(runContentId, job.Pick.Slot))
            {
                var text = RefusalText(refusal, refusedSlots.Contains(runContentId, job.Pick.Slot));
                Log.Information($"[BatchList] 遊戲不讓上架、不送：{Describe(job)} 原因={refusal}（{text}）");
                Skip(job, "the game won't let it go up for sale (??)".Loc(text));
                return;
            }

            if (CheckMarketFull(now, job))
                return;

            var key = job.Pick.Slot.Key;
            if (QuickListSkipList.ShouldSkip(conf, key.ItemId, key.Hq, out var skipRecord))
            {
                Log.Information(
                    $"[BatchList] 低價下架過跳過：{Describe(job)} HQ={key.Hq} 低價下架紀錄 {skipRecord.Count} 次、" +
                    $"最後 {RelistPricing.FormatAt(skipRecord.LastDelistUtc)}" +
                    $"（當時算出 {(skipRecord.LastTargetPrice > 0 ? skipRecord.LastTargetPrice.ToString() : "?")}）、" +
                    $"跳過天數={conf.QuickListSkipDays}，不查價，當成低於門檻");
                // 不查價，當成這一次也查到低於門檻：玩家背包的照樣進賣給商店的清單。
                HandleBelowThreshold(job, new PriceProbeResult(0, PriceProbeOutcome.BelowMin, skipRecord.LastTargetPrice,
                    "delisted ?? time(s) for a low price, last ??".Loc(skipRecord.Count,
                        RelistPricing.FormatAt(skipRecord.LastDelistUtc))));
                return;
            }

            if (TryRememberedBelow(key, now, out var remembered))
            {
                // 不查價、不逐件寫 log：跑完由 LogMemorySkips 合成一行。
                MemorySkippedStacks++;
                var outcome = conf.BatchMinPrice > 0 && remembered.Price < conf.BatchMinPrice
                    ? PriceProbeOutcome.BelowMin
                    : PriceProbeOutcome.BelowVendor;
                HandleBelowThreshold(job, new PriceProbeResult(0, outcome, remembered.Price,
                    "?? gil when checked ??, still below your threshold".Loc(remembered.Price.ToString("N0"),
                        RelistPricing.FormatAt(remembered.LastAtUtc))), fromMemory: true);
                return;
            }

            job.Token = ++nextToken;
            if (engine.StartPriceProbe(job.Token, key.ItemId, key.Hq, job.Pick.Name))
            {
                SetPhase(job, Phase.WaitProbe, now);
                return;
            }

            WaitingFor = "waiting for the price engine: ??".Loc(engine.LastStartRefusalReason);
            if ((now - job.PhaseStartedUtc).TotalMilliseconds > ProbeStartTimeoutMs)
                Stop("the price check could not start (??)".Loc(engine.LastStartRefusalReason), BatchListEnd.Stopped);
        }

        private void TickWaitProbe(Job job, DateTime now)
        {
            if (!engine.TryTakeProbeResult(job.Token, out var result))
            {
                if ((now - job.PhaseStartedUtc).TotalMilliseconds > ProbeTimeoutMs)
                    Stop("the price check did not finish in time".Loc(), BatchListEnd.Stopped);
                return;
            }

            Log.Information(
                $"[BatchList] 查價：{Describe(job)} 結論={result.Outcome} 價={result.Price} 說明={result.Note}");
            NoteMemory(job, result);
            switch (result.Outcome)
            {
                case PriceProbeOutcome.List:
                    job.Price = result.Price;
                    job.PriceNote = result.Note;
                    SetPhase(job, Phase.Open, now);
                    return;
                case PriceProbeOutcome.BelowVendor:
                case PriceProbeOutcome.BelowMin:
                    HandleBelowThreshold(job, result);
                    return;
                case PriceProbeOutcome.Aborted:
                    Stop(result.Note.Length > 0 ? result.Note : "the price check was cancelled".Loc(), BatchListEnd.Stopped);
                    return;
                default:
                    Skip(job, result.Note);
                    return;
            }
        }

        /// <summary>「低於門檻」記憶：查到能上架就拿掉，查到低於門檻就記下（記憶關著時只拿不記）。</summary>
        private void NoteMemory(Job job, PriceProbeResult result)
        {
            var key = job.Pick.Slot.Key;
            switch (result.Outcome)
            {
                case PriceProbeOutcome.List:
                    if (BelowThresholdLedger.Forget(key))
                        Log.Information($"[BatchList] 低於門檻記憶：{Describe(job)} 這次查到 {result.Price} 可以上架，從記憶拿掉");
                    return;
                case PriceProbeOutcome.BelowVendor:
                case PriceProbeOutcome.BelowMin:
                    if (conf.BatchListRememberBelowThreshold)
                        BelowThresholdLedger.Note(key, result.Price, VendorUnitOf(key));
                    return;
            }
        }

        private bool TryRememberedBelow(VendorSellKey key, DateTime nowUtc, out BelowThresholdRecord record)
        {
            record = default;
            return conf.BatchListRememberBelowThreshold && !ForcedRequery && BelowThresholdLedger.Loaded &&
                   BelowThresholdLedger.TryGet(key, out record) &&
                   BelowThresholdRule.ShouldSkip(record, nowUtc, conf.BatchListBelowThresholdDays, ForcedRequery,
                       engine.CurrentTaxPercent(), conf.BatchDelistBelowVendor, conf.BatchMinPrice);
        }

        private static uint VendorUnitOf(VendorSellKey key)
        {
            var sheet = DataManager.GetExcelSheet<Item>();
            var priceLow = sheet != null && sheet.TryGetRow(key.ItemId, out var row) ? row.PriceLow : 0u;
            return priceLow == 0 ? 0u : key.Hq ? priceLow + 1 : priceLow;
        }

        /// <summary>低於門檻：不上架。玩家背包的交給賣給商店的清單（只加進清單，不開始賣）；僱員物品欄的留著、只記摘要。</summary>
        private void HandleBelowThreshold(Job job, PriceProbeResult result, bool fromMemory = false)
        {
            var p = job.Pick.Slot;
            var vendorUnit = VendorUnitOf(p.Key);
            if (Source == BatchListSource.PlayerBags && vendorSeller != null)
            {
                if (vendorSeller.AddSortPicks([new VendorSeller.SortPick(p, job.Pick.Name, vendorUnit)]) > 0)
                {
                    VendorQueuedCount++;
                    if (!fromMemory)
                        Log.Information($"[BatchList] {Describe(job)} 低於門檻（{result.Note}），加進賣給商店的清單");
                    AddResult(job, BatchListResultKind.ShopList, result.Price, vendorUnit, fromMemory, result.Note);
                    Advance();
                    return;
                }
            }

            BelowThresholdKept++;
            AddResult(job, BatchListResultKind.KeptBelow, result.Price, vendorUnit, fromMemory, result.Note);
            var why = "below your threshold (??), left where it is".Loc(result.Note);
            if (fromMemory)
            {
                Skipped.Add((job.Pick.Name, why));
                Advance();
                return;
            }

            Skip(job, why, record: false);
        }

        private void AddResult(Job job, BatchListResultKind kind, uint price, uint vendorUnit, bool fromMemory, string note)
            => results.Add(new BatchListResultEntry(job.Pick.Slot.Key, job.Pick.Name, job.Pick.Slot.Quantity, kind, price,
                conf.BatchMinPrice, vendorUnit, fromMemory, note));

        private void TickOpen(Job job, DateTime now)
        {
            if ((now - job.PhaseStartedUtc).TotalMilliseconds > OpenPhaseTimeoutMs)
            {
                Stop("could not open the right-click menu in time (??)".Loc(WaitingFor), BatchListEnd.Stopped);
                return;
            }

            if (KeysHeld(out var heldText))
            {
                WaitingFor = heldText;
                return;
            }

            var menu = Commons.GetUnitBase("ContextMenu");
            if (contextMenuHiddenFrames < ContextMenuHiddenFramesRequired ||
                (menu != null && !AddonPressGuard.CanPress("ContextMenu", (nint)menu, PressKind.Terminal)))
            {
                WaitingFor = "waiting for the right-click menu to close".Loc();
                return;
            }

            if (Commons.GetUnitBase("RetainerSell") != null)
            {
                WaitingFor = "waiting for the sale window to close".Loc();
                return;
            }

            WaitingFor = string.Empty;
            if (!SourceStillMatches(job, out var why))
            {
                Skip(job, why);
                return;
            }

            if (CheckMarketFull(now, job))
                return;

            var ownerAddonId = OwnerAddonId(Source);
            if (ownerAddonId == 0)
            {
                if (Source == BatchListSource.RetainerBags)
                    Stop("the retainer's inventory window is not open".Loc(), BatchListEnd.NextRetainer);
                else
                    Stop("open your inventory window".Loc(), BatchListEnd.Stopped);
                return;
            }

            var p = job.Pick.Slot;
            job.Token = ++nextToken;
            var result = quickLister!.OpenAndSelectPutUpForSale((InventoryType)p.Container, p.Slot, ownerAddonId,
                p.Key, p.Quantity, job.Price, job.Token, out var menuDump);
            // 選單在這一次呼叫裡開了又關，每幀的觀察看不到它：從這裡重新數隱藏幀。
            contextMenuHiddenFrames = 0;
            switch (result)
            {
                case VendorSellMenuResult.Fired:
                    Log.Information($"[BatchList] 已選「到市場出售」：{Describe(job)} 價={job.Price}（{job.PriceNote}）");
                    SetPhase(job, Phase.WaitListing, now);
                    return;
                case VendorSellMenuResult.SlotMismatch:
                    Skip(job, "the slot no longer matches what was planned".Loc());
                    return;
                case VendorSellMenuResult.EntryDisabled:
                    if (job.DisabledSinceUtc == DateTime.MinValue)
                        job.DisabledSinceUtc = now;
                    if ((now - job.DisabledSinceUtc).TotalMilliseconds <= DisabledEntryRetryMs)
                    {
                        WaitingFor = "\"Put Up for Sale\" is greyed out, trying again".Loc();
                        return;
                    }

                    Log.Information($"[BatchList] 右鍵選單內容：{menuDump}");
                    Stop("\"Put Up for Sale\" stayed greyed out in the right-click menu".Loc(), BatchListEnd.Stopped);
                    return;
                case VendorSellMenuResult.EntryMissing:
                    Log.Information($"[BatchList] 右鍵選單內容：{menuDump}");
                    Stop("the right-click menu has no \"Put Up for Sale\"".Loc(),
                        drivenByTour ? BatchListEnd.NextRetainer : BatchListEnd.Stopped);
                    return;
                default:
                    if (menuDump.Length > 0)
                        Log.Information($"[BatchList] 右鍵選單內容：{menuDump}");
                    Log.Information($"[BatchList] 選單結果={result}：{Describe(job)}");
                    Stop("the right-click menu opened but nothing was selected - close it and check".Loc(),
                        BatchListEnd.Stopped);
                    return;
            }
        }

        private void TickWaitListing(Job job, DateTime now)
        {
            if (!quickLister!.TryTakeBatchOutcome(job.Token, out var outcome))
            {
                if ((now - job.PhaseStartedUtc).TotalMilliseconds > ListingOutcomeTimeoutMs)
                    Stop("could not tell whether ?? went up for sale - check the sell list".Loc(job.Pick.Name),
                        BatchListEnd.Stopped);
                return;
            }

            Log.Information($"[BatchList] 上架結果：{Describe(job)} {outcome.State} 市場格={outcome.MarketSlot}");
            switch (outcome.State)
            {
                case BatchListingState.Listed:
                    BatchListRules.NoteWindowOutcome(ref refusalStreak, windowOpened: true);
                    job.MarketSlot = outcome.MarketSlot;
                    SetPhase(job, Phase.VerifyPrice, now);
                    return;
                case BatchListingState.WindowNotOpened:
                    LogRefusedSlotDetail(job);
                    if (!refusedSlots.Note(runContentId, job.Pick.Slot))
                    {
                        Skip(job, "the game did not open the sale window for it".Loc());
                        return;
                    }

                    refusedSlots.TryAnnounce(runContentId, job.Pick.Slot);
                    ChatGui.Print("[Marketbuddy] ??: the game did not open the sale window, so it won't be ticked or listed again until you restart the game"
                        .Loc(job.Pick.Name));
                    if (BatchListRules.NoteWindowOutcome(ref refusalStreak, windowOpened: false))
                    {
                        Stop("the game refused ?? items in a row".Loc(BatchListRules.MaxConsecutiveRefusals),
                            BatchListEnd.Stopped);
                        return;
                    }

                    Skip(job, "the game did not open the sale window for it".Loc());
                    return;
                case BatchListingState.FillFailed:
                    Stop("could not fill in the price - the sale window is left to you".Loc(), BatchListEnd.Stopped);
                    return;
                case BatchListingState.LeftRetainer:
                    Stop("you moved to another retainer".Loc(), BatchListEnd.Stopped);
                    return;
                case BatchListingState.HandedToUser:
                    Stop("the sale window was handed to you".Loc(), BatchListEnd.Stopped);
                    return;
                default:
                    Stop("could not tell whether ?? went up for sale - check the sell list".Loc(job.Pick.Name),
                        BatchListEnd.Stopped);
                    return;
            }
        }

        /// <summary>市場格出現之後當幀讀價核對；價格欄可能比道具晚一點才更新，給一小段時間。</summary>
        private void TickVerifyPrice(Job job, DateTime now)
        {
            var inventoryManager = InventoryManager.Instance();
            var slot = RetainerMarketPrice.IsValidSlot(job.MarketSlot)
                ? QuickLister.ReadSlotChecked(InventoryType.RetainerMarket, job.MarketSlot)
                : null;
            var holdsItem = slot != null && slot->ItemId == job.Pick.Slot.Key.ItemId;
            if (holdsItem && RetainerMarketPrice.TryGet(inventoryManager, job.MarketSlot, out var price) &&
                price == job.Price)
            {
                ListedCount++;
                AddResult(job, BatchListResultKind.Listed, job.Price, VendorUnitOf(job.Pick.Slot.Key), false, string.Empty);
                SetPhase(job, Phase.Settle, now);
                return;
            }

            if ((now - job.PhaseStartedUtc).TotalMilliseconds <= PriceVerifyMs)
                return;

            var seen = holdsItem && RetainerMarketPrice.TryGet(inventoryManager, job.MarketSlot, out var p) ? p.ToString("N0") : "?";
            Log.Information($"[BatchList] 價格核對不符：{Describe(job)} 市場格={job.MarketSlot} 預期={job.Price} 讀到={seen} 格子還是這件={holdsItem}");
            Stop("?? went up but its price reads ?? instead of ?? gil - check it".Loc(job.Pick.Name, seen, job.Price.ToString("N0")),
                BatchListEnd.Stopped);
        }

        private void TickSettle(Job job, DateTime now)
        {
            if (Commons.GetUnitBase("RetainerSell") == null && contextMenuHiddenFrames >= ContextMenuHiddenFramesRequired)
            {
                Advance();
                return;
            }

            WaitingFor = "waiting for the sale window to close".Loc();
            if ((now - job.PhaseStartedUtc).TotalMilliseconds > SettleTimeoutMs)
                Stop("the sale window did not close".Loc(), BatchListEnd.Stopped);
        }

        /// <summary>市場已滿＝這一批正常收工。讀不到容器就等（不猜）。回 true＝已處理（收工或在等）。</summary>
        private bool CheckMarketFull(DateTime now, Job job)
        {
            var full = quickLister!.TryReadFullMarket(out var occupied, out var inFlight, out var capacity);
            if (capacity == 0)
            {
                WaitingFor = "waiting for the retainer's market data".Loc();
                if ((now - job.PhaseStartedUtc).TotalMilliseconds > OpenPhaseTimeoutMs)
                    Stop("the retainer's market could not be read".Loc(), BatchListEnd.Stopped);
                return true;
            }

            if (!full)
                return false;
            Log.Information($"[BatchList] 市場已滿：已佔 {occupied}＋在途 {inFlight}／{capacity}");
            // 只有容器本身數到滿才記：在途那幾件可能被遊戲拒絕，不算確定滿。
            if (occupied >= capacity && runRetainerId != 0)
            {
                MarketFullMemory.Note(runRetainerId, occupied, DateTime.UtcNow);
                Log.Information($"[BatchList] 記下「{BatchReprice.RetainerNameOf(runRetainerId)}」市場已滿（{occupied}/{capacity}，只放記憶體）：" +
                                "背包上架巡迴依紀錄不再拜訪，直到再次看到這名僱員的出售清單");
            }

            Stop("this retainer's market is full".Loc(), BatchListEnd.MarketFull);
            return true;
        }

        private static readonly InventoryType[] UniqueCheckTypes =
        [
            InventoryType.RetainerPage1, InventoryType.RetainerPage2, InventoryType.RetainerPage3,
            InventoryType.RetainerPage4, InventoryType.RetainerPage5, InventoryType.RetainerPage6,
            InventoryType.RetainerPage7, InventoryType.RetainerEquippedItems, InventoryType.RetainerMarket,
        ];

        /// <summary>
        /// 珍稀道具且這名僱員的物品欄、裝備或出售列表已有一件（遊戲對玩家背包來的會拒絕）。
        /// 讀不到的容器略過（不猜成有）。當幀讀、不留指標。
        /// </summary>
        private static bool RetainerHoldsUnique(uint itemId)
        {
            var sheet = DataManager.GetExcelSheet<Item>();
            if (sheet == null || !sheet.TryGetRow(itemId, out var row) || !row.IsUnique)
                return false;
            var inventoryManager = InventoryManager.Instance();
            if (inventoryManager == null)
                return false;
            foreach (var type in UniqueCheckTypes)
            {
                var container = inventoryManager->GetInventoryContainer(type);
                if (container == null || !container->IsLoaded || container->Items == null)
                    continue;
                for (var i = 0; i < container->Size; i++)
                {
                    var item = container->GetInventorySlot(i);
                    if (item != null && !item->IsSymbolic && item->ItemId == itemId)
                        return true;
                }
            }

            return false;
        }

        /// <summary>遊戲沒開上架視窗的那一格現在的樣子（要使用者回報的診斷，只在失敗當下寫一次）。</summary>
        private void LogRefusedSlotDetail(Job job)
        {
            var p = job.Pick.Slot;
            var inventoryManager = InventoryManager.Instance();
            var container = inventoryManager == null ? null : inventoryManager->GetInventoryContainer((InventoryType)p.Container);
            if (container == null || !container->IsLoaded || container->Items == null || p.Slot < 0 || p.Slot >= container->Size)
            {
                Log.Information($"[BatchList] 遊戲沒開上架視窗：{Describe(job)}，那一格讀不到");
                return;
            }

            var item = container->GetInventorySlot(p.Slot);
            if (item == null || item->IsSymbolic || item->ItemId != p.Key.ItemId)
            {
                Log.Information($"[BatchList] 遊戲沒開上架視窗：{Describe(job)}，那一格已經不是這件");
                return;
            }

            var materia = 0;
            for (var m = 0; m < item->Materia.Length; m++)
            {
                if (item->Materia[m] != 0)
                    materia++;
            }

            var sheet = DataManager.GetExcelSheet<Item>();
            var unique = sheet != null && sheet.TryGetRow(p.Key.ItemId, out var row) && row.IsUnique;
            Log.Information(
                $"[BatchList] 遊戲沒開上架視窗：{Describe(job)} 旗標=0x{(byte)item->Flags:X2} 精煉度={item->SpiritbondOrCollectability} " +
                $"耐久={item->Condition} 魔晶石={materia} 投影ID={item->GlamourId} 染色={item->Stains[0]}/{item->Stains[1]} " +
                $"珍稀={unique} 套裝登錄={GearsetUse(p.Key.ItemId)} 插件判定={p.MarketRefusal}");
        }

        /// <summary>這件道具登錄在幾個套裝裡；讀不到回「?」。</summary>
        private static string GearsetUse(uint itemId)
        {
            RaptureGearsetModule* module;
            try
            {
                module = RaptureGearsetModule.Instance();
            }
            catch (Exception e)
            {
                return $"?（{e.GetType().Name}）";
            }

            if (module == null)
                return "?";
            var sets = 0;
            foreach (ref var entry in module->Entries)
            {
                if ((entry.Flags & RaptureGearsetModule.GearsetFlag.Exists) == 0)
                    continue;
                foreach (ref var gearsetItem in entry.Items)
                {
                    // 套裝裡的道具 id 帶優質的 +1,000,000。
                    if (gearsetItem.ItemId % 1_000_000 == itemId)
                    {
                        sets++;
                        break;
                    }
                }
            }

            return sets.ToString();
        }

        private bool SourceStillMatches(Job job, out string why)
        {
            why = string.Empty;
            var p = job.Pick.Slot;
            if (VendorSeller.TryReadSlot((InventoryType)p.Container, p.Slot, out var current) && current is { } c && c == p)
                return true;
            why = "the slot no longer matches what was planned".Loc();
            return false;
        }

        /// <summary>
        /// 別的插件（AutoRetainer 的快捷出售、TCToolbox 的轉移）也掛在同一支開選單的函式上，按住它們的鍵時會在同一個選單上選別的項目；
        /// 它們的鍵可以設成任何鍵（含滑鼠側鍵）⇒ 除了 Dalamud 看得到的修飾鍵，還要確認沒有任何實體按鍵按著。按著就等。
        /// </summary>
        private bool KeysHeld(out string what)
        {
            what = string.Empty;
            var code = conf.QuickListKeyCode;
            if (Keys[VirtualKey.SHIFT] || Keys[VirtualKey.CONTROL] || Keys[VirtualKey.MENU] ||
                (code != 0 && Keys.IsVirtualKeyValid(code) && Keys[code]))
            {
                what = "release Shift / Ctrl / Alt to carry on".Loc();
                return true;
            }

            var held = FirstHeldPhysicalKey();
            if (held == 0)
                return false;
            what = "release every key and mouse button to carry on (??)".Loc((VirtualKey)held);
            return true;
        }

        /// <summary>第一個實體上按著的虛擬鍵碼（含滑鼠鍵）；都沒按回 0。只看最高位元（現在按著），不看切換狀態。</summary>
        private static int FirstHeldPhysicalKey()
        {
            for (var vk = 0x01; vk <= 0xFE; vk++)
            {
                if ((GetAsyncKeyState(vk) & 0x8000) != 0)
                    return vk;
            }

            return 0;
        }

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        private static uint OwnerAddonId(BatchListSource source) => source == BatchListSource.PlayerBags
            ? VendorSeller.GetInventoryAddonId()
            : VendorSeller.GetRetainerInventoryAddonId();

        /// <param name="record">false＝呼叫端已經記了彙整表的那一筆。</param>
        private void Skip(Job job, string why, bool record = true)
        {
            if (record)
                AddResult(job, BatchListResultKind.Skipped, job.Price, VendorUnitOf(job.Pick.Slot.Key), false, why);
            Skipped.Add((job.Pick.Name, why));
            Log.Information($"[BatchList] 跳過 {Describe(job)}：{why}");
            Advance();
        }

        private void Advance()
        {
            jobIndex++;
            WaitingFor = string.Empty;
            if (jobIndex >= jobs.Count)
            {
                Finish();
                return;
            }

            jobs[jobIndex].PhaseStartedUtc = DateTime.UtcNow;
        }

        private void Finish()
        {
            IsRunning = false;
            End = BatchListEnd.Finished;
            EndReason = string.Empty;
            ReleaseSuppressionIfHeld();
            Log.Information($"[BatchList] 完成：上架 {ListedCount}、改賣商店 {VendorQueuedCount}、跳過 {SkippedCount}");
            Summarize();
            if (!drivenByTour)
                ChatGui.Print("[Marketbuddy] Batch listing finished: ?? listed, ?? added to the shop list, ?? skipped"
                    .Loc(ListedCount, VendorQueuedCount, SkippedCount));
        }

        private void Stop(string reason, BatchListEnd end)
        {
            if (!IsRunning)
                return;
            IsRunning = false;
            End = end;
            EndReason = reason;
            WaitingFor = string.Empty;
            // 在途那一件：還沒按的不再替使用者按，窗還在就交給他；查價中就一起停。
            if (jobIndex < jobs.Count && jobs[jobIndex].Token != 0)
                quickLister?.ReleaseBatch(jobs[jobIndex].Token);
            engine.CancelProbe();
            ReleaseSuppressionIfHeld();
            var left = Math.Max(0, jobs.Count - jobIndex);
            Log.Information(
                $"[BatchList] 停止（{reason}，{end}）：上架 {ListedCount}、改賣商店 {VendorQueuedCount}、跳過 {SkippedCount}、剩 {left} 疊沒處理");
            for (var i = jobIndex; i < jobs.Count; i++)
            {
                var job = jobs[i];
                if (i == jobIndex && job.Phase == Phase.Settle)
                    continue; // 已經核對過價格、記成上架了。
                // 停在半路的那一件可能其實已經上架了，彙整表照實說「不確定」。
                var note = i == jobIndex && job.Phase >= Phase.WaitListing
                    ? "stopped while it was being listed - check the sell list".Loc()
                    : "not reached before it stopped".Loc();
                AddResult(job, BatchListResultKind.NotProcessed, job.Price, VendorUnitOf(job.Pick.Slot.Key), false, note);
            }

            Summarize();
            if (end == BatchListEnd.MarketFull)
            {
                if (!drivenByTour)
                    ChatGui.Print("[Marketbuddy] Batch listing stopped: this retainer's market is full (?? listed, ?? added to the shop list, ?? skipped)"
                        .Loc(ListedCount, VendorQueuedCount, SkippedCount));
                return;
            }

            ChatGui.PrintError("[Marketbuddy] Batch listing stopped: ?? (?? listed, ?? added to the shop list, ?? skipped)"
                .Loc(reason, ListedCount, VendorQueuedCount, SkippedCount));
        }

        /// <summary>每一批收尾一次：合成彙整表，記憶跳過的合成一行 log（不逐件寫）。</summary>
        private void Summarize()
        {
            var rows = BatchListSummary.Summarize(results);
            Summary = rows;
            int handled = 0, pending = 0;
            foreach (var row in rows)
            {
                if (row.Handled)
                    handled++;
                else
                    pending++;
            }

            Log.Information($"[BatchList] 彙整：已處理 {handled} 種、還要處理 {pending} 種（記憶跳過 {MemorySkippedStacks} 疊）");
            LogMemorySkips(rows);
        }

        private const int MaxMemorySkipNamesLogged = 20;

        private void LogMemorySkips(List<BatchListSummaryRow> rows)
        {
            if (MemorySkippedStacks == 0)
                return;
            var names = new List<string>();
            var kinds = 0;
            foreach (var row in rows)
            {
                if (!row.FromMemory)
                    continue;
                kinds++;
                if (names.Count < MaxMemorySkipNamesLogged)
                    names.Add($"{row.Name}(#{row.Key.ItemId})x{row.Quantity}@{row.Price}");
            }

            var more = kinds > names.Count ? $" 等 {kinds} 種" : string.Empty;
            Log.Information(
                $"[BatchList] 低於門檻記憶跳過 {MemorySkippedStacks} 疊、{kinds} 種（記憶 {conf.BatchListBelowThresholdDays} 天，" +
                $"最低價={conf.BatchMinPrice}，NPC 門檻={(conf.BatchDelistBelowVendor ? "開" : "關")}）：{string.Join("、", names)}{more}");
        }

        private void ReleaseSuppressionIfHeld()
        {
            if (!suppressionHeld)
                return;
            suppressionHeld = false;
            AutoRetainerBridge.ReleaseSuppression();
        }

        private static string Describe(Job job)
            => $"{(InventoryType)job.Pick.Slot.Container}#{job.Pick.Slot.Slot} {job.Pick.Name}(#{job.Pick.Slot.Key.ItemId}) x{job.Pick.Slot.Quantity}";
    }
}
