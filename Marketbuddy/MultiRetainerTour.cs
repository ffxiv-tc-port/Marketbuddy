using System;
using System.Collections.Generic;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Marketbuddy.Common;
using static Marketbuddy.Common.Dalamud;

namespace Marketbuddy
{
    /// <summary>
    /// 全僱員巡迴：從僱員選單出發，逐一拜訪有掛單的僱員，開它的出售品視窗，
    /// 跑單僱員引擎（重掛或下架，見 <see cref="TourMode"/>），然後離開換下一個。
    /// 🔴 兩種模式**共用同一個佇列與同一份導航**，所以「重掛巡迴」與「下架巡迴」
    /// 在結構上不可能同時跑，<see cref="IsRunning"/> 同時就是兩者的互斥閘。
    /// </summary>
    internal sealed unsafe class MultiRetainerTour : IDisposable
    {
        private const int NavActionThrottleMs = 500; // min gap between fired UI actions
        private const int TalkThrottleMs = 250;      // min gap between Talk advances
        private const int NavStepWatchdogSeconds = 20;
        private const int BatchWatchdogSeconds = 600;

        /// <summary>
        /// 一名僱員。<c>internal</c> 是為了讓設定視窗的「跳過哪些僱員」清單能沿用
        /// <see cref="EnumerateRetainers"/> 這同一份來源，而不是另外寫一份枚舉。
        /// </summary>
        internal sealed class RetainerTarget
        {
            public required uint SortedIndex;
            public required ulong RetainerId;
            public required string Name;

            /// <summary>這名僱員的掛單數（遊戲自己的計數），用來回報「還剩幾件沒下架」。</summary>
            public required int Listed;
        }

        private sealed class RetainerContext
        {
            public bool SkipRemainingSteps;
            public bool BatchStarted;

            /// <summary>補上架：出售品視窗開了之後僱員物品欄視窗也就緒了。</summary>
            public bool RetainerBagReady;

            public DateTime SellListOpenedAt = DateTime.MinValue;
            public bool ReplenishStarted;

            /// <summary>整理一輪：玩家背包視窗就緒（賣給商店要從那裡右鍵）。</summary>
            public bool PlayerBagReady;

            public bool VendorStarted;
            public DateTime VendorWaitStartedAt = DateTime.MinValue;

            /// <summary>整理一輪：這名僱員不補上架，換到僱員物品欄那兩步也省掉。</summary>
            public bool SkipReplenish;

            public bool BagListStarted;
            public bool BagChecked;
        }

        /// <summary>背包上架巡迴：每名僱員一列（給收工的彙整表）。</summary>
        internal readonly record struct BagTourRetainerRow(string Name, int Listed, int ShopList, int Skipped, string Outcome);

        /// <summary>進出售品視窗之後要等哪一個物品欄視窗。</summary>
        private enum BagWait
        {
            None,
            Player,
            Retainer,
        }

        /// <summary>整理一輪：剛下架的東西回到背包之前最多等這麼久再開始賣（與賣給商店那一側的等待期同量級）。</summary>
        private const int VendorSettleWaitMs = 25000;

        private const int RetainerBagWaitMs = 5000;
        private const int ReplenishWatchdogSeconds = 900;

        private readonly MarketGuiEventHandler gui;
        private readonly BatchReprice repriceEngine;
        private readonly BatchDelist delistEngine;
        private readonly TickTaskQueue queue = new();

        private DateTime lastUiAction = DateTime.MinValue;
        private DateTime lastTalkClick = DateTime.MinValue;
        private bool suppressionHeld;
        private bool engineBatchAborted;

        /// <summary>這一輪重掛要不要跳過久未變動的格（0＝不跳）；只有多角色重掛那一角會設，每次開跑重設。</summary>
        private int skipStableRuns;
        private string engineAbortReason = string.Empty;
        private bool aborting;

        /// <summary>
        /// 這一趟巡迴是不是因為**目的地容器滿了**而停的。
        /// 🔑 收回玩家背包時這是常態不是意外（140 格 vs 最多 180 件），
        /// 所以結束語必須跟「出事了」分開講，否則使用者每次都會以為壞掉。
        /// </summary>
        private bool tourStoppedForSpace;

        /// <summary>
        /// 這一趟下架巡迴的目的地快照（true = 各僱員自己的物品欄）。
        /// 引擎自己也各自抄一份，這裡抄是為了讓**巡迴層**的結束語講對容器。
        /// ⚠️ 已知的取捨：目的地是僱員物品欄時，「某一名僱員的物品欄滿了」其實**不代表
        /// 下一名也滿**（每名僱員的物品欄各自獨立），照理可以跳過去繼續跑。但目前撞到
        /// 滿一律停整趟——這是收回玩家背包時的正確行為（共用同一個背包，去下一個也只會
        /// 立刻再滿一次），沿用到僱員目的地只是保守，不會做錯事，只是可能提早收工。
        /// </summary>
        private bool tourToRetainerInventory;

        /// <summary>
        /// 巡迴開跑當下玩家背包的空格數，用來在收工時算出總共佔掉幾格。
        /// 目的地是僱員物品欄時是 -1（＝不量、不報，見 <see cref="BagSlotsUsed"/>）。
        /// </summary>
        private int freeBagSlotsAtStart;

        // Aggregated stats for the final summary.
        private int totalRepriced, totalSkipped, totalDelisted, totalFailed, totalNeedsPricing, retainersDone;
        private int totalReplenished, totalReplenishKept, totalReplenishSkipped;
        private int totalVendorSold, totalVendorSkipped;
        private long totalVendorGil;

        // 背包上架巡迴：整趟的道具彙整、每名僱員的結果、依紀錄已滿沒去的僱員數、背包是否已經沒有可上的。
        private BagTourLedger bagLedger = new();
        private readonly List<BagTourRetainerRow> bagRetainerRows = new();
        private int bagSkippedFull, bagListed, bagShopList, bagSkipped;
        private bool bagEmptied;

        /// <summary>非 null＝這一趟背包上架只上這些道具（多角色巡迴的背包段）；null＝照勾選全上。</summary>
        private IReadOnlySet<VendorSellKey>? bagAllow;

        /// <summary>最近一趟背包上架巡迴上架了幾件（跑完或中止都算到停下那一刻）。</summary>
        public int BagTourListed => bagListed;

        /// <summary>最近一趟背包上架巡迴的道具彙整（跑的途中是空的）。</summary>
        public IReadOnlyList<BatchListSummaryRow> BagTourSummary { get; private set; } = Array.Empty<BatchListSummaryRow>();

        /// <summary>最近一趟背包上架巡迴每名僱員的結果（跑的途中是空的）。</summary>
        public IReadOnlyList<BagTourRetainerRow> BagTourRetainers { get; private set; } = Array.Empty<BagTourRetainerRow>();

        /// <summary>最近一趟背包上架巡迴的收工說明；空＝還沒跑過。</summary>
        public string BagTourEndText { get; private set; } = string.Empty;

        public bool IsRunning => queue.IsRunning;

        /// <summary>這一趟（或最近一次）會補上架嗎。</summary>
        private bool ReplenishLike => IsReplenishLike(Mode);

        private static bool IsReplenishLike(TourMode mode) => mode is TourMode.Replenish or TourMode.Tidy;

        /// <summary>
        /// 這一趟巡迴是被<b>外部驅動器</b>（<see cref="MultiCharacterTour"/> 的多角色輪）
        /// 帶起來的嗎。true 時本層的「巡迴跑完了」那一聲塔塔露<b>不響</b>——
        /// 多角色輪只在**全部角色都跑完**時響一聲。
        /// </summary>
        /// <remarks>
        /// 形狀刻意與 <see cref="BatchReprice.ExternalDriverActive"/> 相同：純通知閘門，
        /// 不改任何巡迴行為，null（沒有外部驅動器）時一切照舊。
        /// </remarks>
        internal Func<bool>? ExternalDriverActive;

        /// <summary>批次上架；建構後注入。全僱員補上架在每名僱員身上驅動它。</summary>
        internal BatchLister? BatchLister { get; set; }

        /// <summary>賣給商店；建構後注入。只有整理一輪會驅動它。</summary>
        internal VendorSeller? VendorSeller { get; set; }

        /// <summary>巡迴正常跑完（<see cref="OnQueueCompleted"/> 的尾巴）。</summary>
        public event Action? TourCompleted;

        /// <summary>巡迴中止，附原因（<see cref="OnQueueAborted"/> 的尾巴）。</summary>
        public event Action<string>? TourAborted;

        /// <summary>這一趟總共重掛幾件（給多角色輪累加整輪總數用）。</summary>
        public int TotalRepriced => totalRepriced;

        /// <summary>目前（或最近一次）跑的是哪一種巡迴。UI 靠它決定要畫哪一種進度。</summary>
        public TourMode Mode { get; private set; } = TourMode.Reprice;

        public int TotalRetainers { get; private set; }
        public int CurrentRetainerNumber { get; private set; }
        public string CurrentRetainerName { get; private set; } = string.Empty;

        /// <summary>巡迴此刻正在驅動的單僱員引擎（依 <see cref="Mode"/>）。</summary>
        public IRetainerBatchEngine ActiveEngine => EngineFor(Mode);

        private IRetainerBatchEngine EngineFor(TourMode mode) =>
            mode == TourMode.Delist ? delistEngine : repriceEngine;

        public MultiRetainerTour(MarketGuiEventHandler gui, BatchReprice repriceEngine, BatchDelist delistEngine)
        {
            this.gui = gui;
            this.repriceEngine = repriceEngine;
            this.delistEngine = delistEngine;
            queue.Aborted += OnQueueAborted;
            queue.Completed += OnQueueCompleted;
            repriceEngine.BatchAborted += OnEngineBatchAborted;
            delistEngine.BatchAborted += OnEngineBatchAborted;
            // 純通知用的抑制閘：巡迴會逐個僱員各跑一次重掛引擎，不擋的話九個僱員就會叫
            // 九次「塔塔露誇獎」。整輪的那一聲由本類別的 OnQueueCompleted 負責。
            repriceEngine.ExternalDriverActive = () => IsRunning;
            Framework.Update += OnFrameworkUpdate;
        }

        public void Dispose()
        {
            Framework.Update -= OnFrameworkUpdate;
            repriceEngine.ExternalDriverActive = null;
            delistEngine.BatchAborted -= OnEngineBatchAborted;
            repriceEngine.BatchAborted -= OnEngineBatchAborted;
            queue.Aborted -= OnQueueAborted;
            queue.Completed -= OnQueueCompleted;
            if (queue.IsRunning)
                queue.Abort("plugin unloading");
            ReleaseSuppressionIfHeld();
        }

        public bool CanStart(TourMode mode, out string reason) => CanStart(mode, out reason, fromMultiCharLeg: false);

        /// <param name="fromMultiCharLeg">只有 <see cref="MultiCharacterTour"/> 這一角的背包段傳 true（見 <see cref="MultiCharTourRules.AllowedDuringHandover"/>）。</param>
        internal bool CanStart(TourMode mode, out string reason, bool fromMultiCharLeg)
        {
            reason = string.Empty;
            // 兩個引擎都要空著：出售品視窗那顆單僱員按鈕、快速上架的單件定價、
            // 以及另一種模式的巡迴，任何一個在跑都不能再開一輪。
            if (IsRunning || repriceEngine.IsRunning || delistEngine.IsRunning || BatchLister?.IsRunning == true)
                return false;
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

            if (mode == TourMode.Replenish)
            {
                if (!Configuration.GetOrLoad().ReplenishTourEnabled)
                {
                    reason = "the feature is turned off in /mbuddy".Loc();
                    return false;
                }

                // 多角色巡迴是 AutoRetainer 叫號驅動的接手鏈：補上架刻意不在那裡面跑。
                if (AutoRetainerBridge.ExternalDriveActive && !MultiCharTourRules.AllowedDuringHandover(mode, fromMultiCharLeg))
                {
                    reason = "not available while AutoRetainer hands over a character".Loc();
                    return false;
                }

                if (BatchLister?.IsAvailable != true)
                {
                    reason = "the right-click menu hook is not available".Loc();
                    return false;
                }
            }

            if (mode == TourMode.Tidy)
            {
                var conf = Configuration.GetOrLoad();
                if (!conf.TidyRoundEnabled)
                {
                    reason = "the feature is turned off in /mbuddy".Loc();
                    return false;
                }

                if (!conf.VendorSellAfterDelist)
                {
                    reason = "turn on \"Offer to have a retainer sell those delisted items to the shop\" first".Loc();
                    return false;
                }

                if (AutoRetainerBridge.ExternalDriveActive && !MultiCharTourRules.AllowedDuringHandover(mode, fromMultiCharLeg))
                {
                    reason = "not available while AutoRetainer hands over a character".Loc();
                    return false;
                }

                if (BatchLister?.IsAvailable != true || VendorSeller?.IsAvailable != true)
                {
                    reason = "the right-click menu hook is not available".Loc();
                    return false;
                }

                if (VendorSeller.IsRunning)
                    return false;
            }

            if (mode == TourMode.BagList)
            {
                if (!Configuration.GetOrLoad().BagListTourEnabled)
                {
                    reason = "the feature is turned off in /mbuddy".Loc();
                    return false;
                }

                if (AutoRetainerBridge.ExternalDriveActive && !MultiCharTourRules.AllowedDuringHandover(mode, fromMultiCharLeg))
                {
                    reason = "not available while AutoRetainer hands over a character".Loc();
                    return false;
                }

                if (BatchLister?.IsAvailable != true)
                {
                    reason = "the right-click menu hook is not available".Loc();
                    return false;
                }

                if (BatchLister.PlayerTickCount() == 0)
                {
                    reason = "tick what to list first: press \"Review ticks\" next to this button, or tick items in the batch listing panel".Loc();
                    return false;
                }
            }

            if (!gui.IsRetainerListOpen)
            {
                reason = "retainer list is not open".Loc();
                return false;
            }

            var retainerManager = RetainerManager.Instance();
            if (retainerManager == null || !retainerManager->IsReady)
            {
                reason = "retainer data not ready".Loc();
                return false;
            }

            if (mode == TourMode.BagList)
            {
                if (CountTargets(false, mode, bag: true) == 0)
                {
                    reason = "every retainer's market is full as far as Marketbuddy has seen".Loc();
                    return false;
                }

                return true;
            }

            var applySkipList = mode == TourMode.Delist;
            if (CountTargets(applySkipList, mode, bag: false) == 0)
            {
                // 🔑 「大家都沒東西掛」跟「有東西掛但全被你的跳過名單擋掉了」是**兩件事**，
                // 講成同一句會讓使用者去找一個根本不存在的問題。名單擋掉的時候要指名是名單。
                reason = IsReplenishLike(mode)
                    ? "no retainer has listings or items ticked to replenish".Loc()
                    : applySkipList && CountTargets(false, TourMode.Reprice, bag: false) > 0
                    ? "every retainer with listings is on your skip list".Loc()
                    : "no retainer has market listings".Loc();
                return false;
            }

            return true;
        }

        public void Start(TourMode mode) => Start(mode, fromMultiCharLeg: false, null);

        /// <summary>多角色重掛這一角的重掛段；<paramref name="skipStableRuns"/> &gt; 0＝跳過久未變動的掛單（見 <see cref="BatchReprice.Start(int)"/>）。</summary>
        internal void StartForMultiCharReprice(int skipStableRuns)
            => Start(TourMode.Reprice, fromMultiCharLeg: false, null, skipStableRuns);

        /// <summary>多角色巡迴這一角的背包段：只上 <paramref name="bagAllow"/> 裡的道具。</summary>
        internal void StartForMultiCharLeg(TourMode mode, IReadOnlySet<VendorSellKey> bagAllow)
            => Start(mode, fromMultiCharLeg: true, bagAllow);

        private void Start(TourMode mode, bool fromMultiCharLeg, IReadOnlySet<VendorSellKey>? allow, int skipStable = 0)
        {
            if (!CanStart(mode, out var reason, fromMultiCharLeg))
            {
                AutoRetainerBridge.ReportStartRefused(reason);
                return;
            }

            skipStableRuns = mode == TourMode.Reprice ? skipStable : 0;

            // 出售（玩家所持物品）／補上架改選出售（僱員所持物品）：右鍵的來源是僱員物品欄。
            // 整理一輪先從玩家物品欄進（賣給商店要右鍵玩家背包），補上架前再換成僱員物品欄。
            var sellEntryText = GetAddonSheetText(mode == TourMode.Replenish ? 2381u : 2380u);
            var retainerBagEntryText = GetAddonSheetText(2381u);
            var quitEntryText = GetAddonSheetText(2383);  // 讓僱員返回
            if (sellEntryText.Length == 0 || quitEntryText.Length == 0 || retainerBagEntryText.Length == 0)
            {
                ChatGui.PrintError("[Marketbuddy] Cannot start: ??".Loc("Addon sheet text unavailable"));
                return;
            }

            var isDelist = mode == TourMode.Delist;
            var bagSkippedAtStart = 0;
            var targets = mode == TourMode.BagList ? CollectBagTargets(out bagSkippedAtStart) : CollectTargets(isDelist, mode);
            // 被使用者的跳過名單擋掉的僱員數（重掛巡迴一律 0，名單不作用在它身上）。
            var skippedRetainers = isDelist ? CollectTargets(false).Count - targets.Count : 0;
            Mode = mode;
            TotalRetainers = targets.Count;
            CurrentRetainerNumber = 0;
            CurrentRetainerName = string.Empty;
            totalRepriced = totalSkipped = totalDelisted = totalFailed = totalNeedsPricing = retainersDone = 0;
            totalReplenished = totalReplenishKept = totalReplenishSkipped = 0;
            totalVendorSold = totalVendorSkipped = 0;
            totalVendorGil = 0;
            aborting = false;
            tourStoppedForSpace = false;
            bagAllow = mode == TourMode.BagList ? allow : null;
            if (mode == TourMode.BagList)
            {
                bagLedger = new BagTourLedger();
                bagRetainerRows.Clear();
                bagSkippedFull = bagSkippedAtStart;
                bagListed = bagShopList = bagSkipped = 0;
                bagEmptied = false;
                BagTourSummary = Array.Empty<BatchListSummaryRow>();
                BagTourRetainers = Array.Empty<BagTourRetainerRow>();
                BagTourEndText = string.Empty;
            }

            // 目的地在開跑當下定案，跟每個引擎自己抄的那份是同一個來源、同一個時點。
            tourToRetainerInventory = mode == TourMode.Delist && Configuration.GetOrLoad().DelistToRetainerInventory;

            // ⚠️ 只有「收回玩家背包」才量得到有意義的總量：玩家背包整趟都是同一個容器，
            // 開跑數一次、收工數一次就是總佔用。目的地換成僱員物品欄時**量不到**——
            // 我們一次只看得到當下這名僱員的物品欄，把不同僱員的空格數相減毫無意義。
            // 所以那種情況直接不量（-1 = 收工時不報這個數字），**不編一個看起來像
            // 那麼回事的數**。
            var inventoryManager = InventoryManager.Instance();
            freeBagSlotsAtStart = inventoryManager == null || tourToRetainerInventory
                ? -1
                : (int)inventoryManager->GetEmptySlotsInBag();

            var number = 0;
            foreach (var target in targets)
            {
                var thisNumber = ++number;
                var ctx = new RetainerContext();
                queue.Enqueue($"select {target.Name}", TimeSpan.FromSeconds(NavStepWatchdogSeconds),
                    () => TickSelectRetainer(target, ctx, thisNumber));
                var firstWait = mode switch
                {
                    TourMode.Replenish => BagWait.Retainer,
                    TourMode.Tidy or TourMode.BagList => BagWait.Player,
                    _ => BagWait.None,
                };
                queue.Enqueue($"enter sell list {target.Name}", TimeSpan.FromSeconds(NavStepWatchdogSeconds),
                    () => TickEnterSellList(ctx, sellEntryText, firstWait));
                if (mode == TourMode.BagList)
                {
                    queue.Enqueue($"list from bags {target.Name}", TimeSpan.FromSeconds(ReplenishWatchdogSeconds),
                        () => TickBagList(target, ctx));
                    queue.Enqueue($"leave {target.Name}", TimeSpan.FromSeconds(NavStepWatchdogSeconds),
                        () => TickLeaveRetainer(ctx, quitEntryText));
                    continue;
                }

                queue.Enqueue($"batch {target.Name}", TimeSpan.FromSeconds(BatchWatchdogSeconds),
                    () => TickRunBatch(target, ctx));
                if (mode == TourMode.Tidy)
                {
                    queue.Enqueue($"sell to shop {target.Name}", TimeSpan.FromSeconds(BatchWatchdogSeconds),
                        () => TickVendorSell(target, ctx));
                    queue.Enqueue($"close sell list {target.Name}", TimeSpan.FromSeconds(NavStepWatchdogSeconds),
                        () => TickCloseSellListForReplenish(target, ctx));
                    queue.Enqueue($"enter retainer bag {target.Name}", TimeSpan.FromSeconds(NavStepWatchdogSeconds),
                        () => ctx.SkipReplenish ? TickTaskResult.Done : TickEnterSellList(ctx, retainerBagEntryText, BagWait.Retainer));
                }

                if (IsReplenishLike(mode))
                    queue.Enqueue($"replenish {target.Name}", TimeSpan.FromSeconds(ReplenishWatchdogSeconds),
                        () => TickReplenish(target, ctx));
                queue.Enqueue($"leave {target.Name}", TimeSpan.FromSeconds(NavStepWatchdogSeconds),
                    () => TickLeaveRetainer(ctx, quitEntryText));
            }

            // Hold AutoRetainer off for the whole tour; released on completion,
            // cancel, abort and dispose alike.
            AutoRetainerBridge.AcquireSuppression("multi-retainer tour");
            suppressionHeld = true;

            ChatGui.Print(mode switch
            {
                TourMode.Delist => "[Marketbuddy] Delisting all retainers: ?? to visit...".Loc(targets.Count),
                TourMode.Replenish => "[Marketbuddy] Relisting and replenishing all retainers: ?? to visit...".Loc(targets.Count),
                TourMode.Tidy => "[Marketbuddy] Tidying up this character: ?? retainer(s) to visit (relist, sell what was delisted to the shop, replenish)...".Loc(targets.Count),
                TourMode.BagList => "[Marketbuddy] Listing from your bags at retainers with free slots: up to ?? retainer(s) to visit...".Loc(targets.Count),
                _ => "[Marketbuddy] Relisting all retainers: ?? to visit...".Loc(targets.Count),
            });

            // ⚠️ 名單擋掉人的時候要當場說幾個，而且是在**開跑訊息旁邊**：
            // 「怎麼少跑了一個僱員」是這個功能最可能被誤認成 bug 的地方。
            // 名單空著（預設）時這一行不會出現。
            if (skippedRetainers > 0)
                ChatGui.Print("[Marketbuddy] ?? retainer(s) skipped: on your skip list.".Loc(skippedRetainers));
            if (mode == TourMode.BagList)
            {
                Log.Information($"[BatchList] 背包上架巡迴開始：要去 {targets.Count} 名僱員、依紀錄已滿不去 {bagSkippedAtStart} 名、勾選 {BatchLister?.PlayerTickCount() ?? 0} 種");
                if (bagSkippedAtStart > 0)
                    ChatGui.Print("[Marketbuddy] ?? retainer(s) skipped: their market was full when Marketbuddy last saw it.".Loc(bagSkippedAtStart));
            }
        }

        public void CancelByButton() => Abort("cancelled by user".Loc());

        /// <summary>全艦隊急停：同取消按鈕，只換原因。沒在跑就什麼都不做。</summary>
        internal void EmergencyStop(string reason) => Abort(reason);

        /// <summary>
        /// 這個角色目前所有可用的僱員（**不看有沒有掛單**）。
        /// ⚠️ 只在 <c>IsReady</c> 時回傳資料：設定視窗隨時可以開（包括還沒登入時），
        /// 沒有這個閘門就會去問一份還沒載入的僱員表。
        /// 🔴 回傳的是抄好的值，**不留任何原生指標**。
        /// </summary>
        internal static List<RetainerTarget> EnumerateRetainers()
        {
            var list = new List<RetainerTarget>();
            var retainerManager = RetainerManager.Instance();
            if (retainerManager == null || !retainerManager->IsReady)
                return list;

            var count = retainerManager->GetRetainerCount();
            for (var i = 0u; i < count; i++)
            {
                var retainer = retainerManager->GetRetainerBySortedIndex(i);
                if (retainer == null || retainer->RetainerId == 0 || !retainer->Available)
                    continue;
                list.Add(new RetainerTarget
                {
                    SortedIndex = i,
                    RetainerId = retainer->RetainerId,
                    Name = retainer->NameString,
                    Listed = retainer->MarketItemCount,
                });
            }

            return list;
        }

        /// <summary>
        /// 這名僱員在不在「下架巡迴要跳過」的名單裡。
        /// 名單是空的（預設）時 <c>Count &gt; 0</c> 直接短路，連查都不查。
        /// </summary>
        internal static bool IsSkippedByUser(ulong retainerId)
        {
            var skip = Configuration.GetOrLoad().DelistTourSkipRetainers;
            return skip.Count > 0 && skip.Contains(retainerId);
        }

        /// <summary>
        /// 這一趟要拜訪的僱員：有掛單的，扣掉使用者指名跳過的。
        /// </summary>
        /// <param name="applySkipList">
        /// 套不套使用者的「跳過名單」。
        /// 🔴 **只有下架巡迴傳 true。** 重掛巡迴一律傳 false——被保護的僱員手上正是
        /// 那些高價品，重掛也跳過的話它們就再也不會跟著市場調價，等於為了保護反而
        /// 讓它們永遠掛在過時的價格上。
        /// </param>
        /// <param name="mode">補上架時，沒掛東西但有勾可補上架道具、市場還有空位的僱員也要去。</param>
        private static List<RetainerTarget> CollectTargets(bool applySkipList, TourMode mode = TourMode.Reprice)
        {
            var targets = new List<RetainerTarget>();
            foreach (var retainer in EnumerateRetainers())
            {
                if (IsTourTarget(retainer.RetainerId, retainer.Listed, applySkipList, mode))
                    targets.Add(retainer);
            }

            return targets;
        }

        private static bool IsTourTarget(ulong retainerId, int listed, bool applySkipList, TourMode mode)
            => (listed != 0 || (IsReplenishLike(mode) && WantsReplenish(retainerId, 0))) &&
               !(applySkipList && IsSkippedByUser(retainerId));

        /// <summary>背包上架巡迴：依本插件看過的出售清單（含 <see cref="MarketFullMemory"/>）確知已滿的不去。</summary>
        private static bool IsBagTarget(ulong retainerId, int listed, bool useSnapshots)
            => !MarketSlots.KnownFull(RetainerSlotsReader.Of(retainerId, string.Empty, listed, useSnapshots).Listed,
                RetainerMarketPrice.SlotCount);

        /// <summary>
        /// 有幾名僱員要去；判準同 <see cref="CollectTargets"/>／<see cref="CollectBagTargets"/>。
        /// 按鈕每幀都靠 <see cref="CanStart"/> 問這個，所以只數、不建清單、不讀名字（零配置），當幀讀、不留指標。
        /// </summary>
        private static int CountTargets(bool applySkipList, TourMode mode, bool bag)
        {
            var retainerManager = RetainerManager.Instance();
            if (retainerManager == null || !retainerManager->IsReady)
                return 0;

            var useSnapshots = bag && RetainerSlotsReader.SnapshotsUsable;
            var n = 0;
            var count = retainerManager->GetRetainerCount();
            for (var i = 0u; i < count; i++)
            {
                var retainer = retainerManager->GetRetainerBySortedIndex(i);
                if (retainer == null || retainer->RetainerId == 0 || !retainer->Available)
                    continue;
                if (bag ? IsBagTarget(retainer->RetainerId, retainer->MarketItemCount, useSnapshots)
                        : IsTourTarget(retainer->RetainerId, retainer->MarketItemCount, applySkipList, mode))
                    n++;
            }

            return n;
        }

        /// <summary>背包上架巡迴要去的僱員：依本插件看過的出售清單確知已滿的不去，有空位與不知道的都去（不看遊戲計數）。</summary>
        private static List<RetainerTarget> CollectBagTargets(out int skippedFull)
        {
            var all = EnumerateRetainers();
            var useSnapshots = RetainerSlotsReader.SnapshotsUsable;
            var targets = new List<RetainerTarget>(all.Count);
            foreach (var r in all)
            {
                if (IsBagTarget(r.RetainerId, r.Listed, useSnapshots))
                    targets.Add(r);
            }

            skippedFull = all.Count - targets.Count;
            return targets;
        }

        /// <summary>
        /// 現在有幾名僱員身上有掛單（不套用任何跳過名單）。
        /// 🔑 給多角色輪判斷「這個角色是不是根本沒東西要重掛」用：那是<b>完成</b>不是失敗，
        /// 而 <see cref="CanStart"/> 只給得出一句已經在地化的原因字串，比對字串會很脆。
        /// </summary>
        internal static int CountRetainersWithListings() => CountTargets(false, TourMode.Reprice, bag: false);

        /// <summary>補上架要不要去這名僱員：市場還有空位，而且使用者替他勾過道具。</summary>
        private static bool WantsReplenish(ulong retainerId, int listed)
            => listed < RetainerMarketPrice.SlotCount && BatchLister.HasReplenishPicks(retainerId);

        /// <summary>
        /// 僱員資料讀得到了沒有。
        /// 🔴 <see cref="EnumerateRetainers"/> 在還沒 ready 的時候回**空清單**，跟「真的一件都沒掛」
        /// 完全同形。僱員選單剛開起來的那幾幀正是這種狀態，所以任何拿 0 當結論的呼叫端
        /// 都必須先過這一關，否則會把「還沒載入」講成「沒東西要做」。
        /// </summary>
        internal static bool IsRetainerDataReady()
        {
            var retainerManager = RetainerManager.Instance();
            return retainerManager != null && retainerManager->IsReady;
        }

        private static string GetAddonSheetText(uint rowId)
        {
            // ⚠️ 全名：Lumina 的 Addon 表與 System.Action 在這個檔裡跟 using 撞名。
            var sheet = DataManager.GetExcelSheet<Lumina.Excel.Sheets.Addon>();
            if (sheet.TryGetRow(rowId, out var row))
                return row.Text.ExtractText();
            return string.Empty;
        }

        private void OnFrameworkUpdate(IFramework framework)
        {
            if (!queue.IsRunning)
                return;

            // Tour-level guard rails. While the per-retainer batch runs, the
            // engine applies its own guards; an engine abort surfaces through
            // OnEngineBatchAborted and stops the tour.
            var engine = ActiveEngine;
            // 補上架那一步由批次上架自己守（ESC、IPC 鎖、AutoRetainer、不屬於它的上架視窗都會讓它停）。
            if (!engine.IsRunning && BatchLister?.IsRunning != true)
            {
                if (Keys[VirtualKey.ESCAPE])
                {
                    Abort("ESC pressed".Loc());
                    return;
                }

                if (IPCManager.IsLocked)
                {
                    Abort("locked via IPC by another plugin".Loc());
                    return;
                }

                // A price adjustment window we never open means the user (or
                // another plugin) started interacting mid-tour: stand down.
                if (Commons.GetUnitBase("RetainerSell") != null)
                {
                    Abort("manual price adjustment detected".Loc());
                    return;
                }

                // AutoRetainer mutual exclusion (cached at 1 Hz by the bridge);
                // while the engine runs, its own check covers this.
                if (AutoRetainerBridge.IsBusy)
                {
                    Abort("AutoRetainer became busy".Loc());
                    return;
                }
            }

            queue.Update();
        }

        private TickTaskResult TickSelectRetainer(RetainerTarget target, RetainerContext ctx, int number)
        {
            CurrentRetainerNumber = number;
            CurrentRetainerName = target.Name;

            if (Mode == TourMode.BagList && !BagTourShouldVisit(target, ctx))
                return TickTaskResult.Done;

            var retainerManager = RetainerManager.Instance();
            var retainer = retainerManager == null ? null : retainerManager->GetRetainerBySortedIndex(target.SortedIndex);
            if (retainer == null || retainer->RetainerId != target.RetainerId ||
                (retainer->MarketItemCount == 0 && Mode != TourMode.BagList &&
                 !(ReplenishLike && WantsReplenish(target.RetainerId, 0))))
            {
                // Retainer list changed since the tour started: skip this one.
                ctx.SkipRemainingSteps = true;
                ChatGui.Print("[Marketbuddy] ??: nothing to do anymore, skipped".Loc(target.Name));
                return TickTaskResult.Done;
            }

            var retainerList = AddonHelpers.GetReadyAddon("RetainerList");
            if (retainerList == null)
                return TickTaskResult.Continue; // watchdog aborts if it never appears

            if (!ThrottleUiAction())
                return TickTaskResult.Continue;

            // 守衛擋下 ＝「這一輪沒按到，下一輪再來」，不能當成已經選好了：
            // 回 Done 會直接跳到下一步，變成對著沒開的出售品視窗空等到看門狗。
            if (!AddonHelpers.FireRetainerListSelect(retainerList, target.SortedIndex))
                return TickTaskResult.Continue;

            return TickTaskResult.Done;
        }

        private TickTaskResult TickEnterSellList(RetainerContext ctx, string sellEntryText, BagWait wait)
        {
            if (ctx.SkipRemainingSteps)
                return TickTaskResult.Done;

            if (gui.IsRetainerSellListOpen)
            {
                if (wait == BagWait.None)
                    return TickTaskResult.Done;

                // A3：「出售（僱員所持物品）」會一起開出僱員物品欄視窗。等不到就這名僱員只重掛。
                var now = DateTime.UtcNow;
                if (ctx.SellListOpenedAt == DateTime.MinValue)
                    ctx.SellListOpenedAt = now;
                if (wait == BagWait.Retainer && global::Marketbuddy.VendorSeller.GetRetainerInventoryAddonId() != 0)
                {
                    ctx.RetainerBagReady = true;
                    return TickTaskResult.Done;
                }

                if (wait == BagWait.Player && global::Marketbuddy.VendorSeller.GetInventoryAddonId() != 0)
                {
                    ctx.PlayerBagReady = true;
                    return TickTaskResult.Done;
                }

                if ((now - ctx.SellListOpenedAt).TotalMilliseconds < RetainerBagWaitMs)
                    return TickTaskResult.Continue;
                Log.Information(wait == BagWait.Retainer
                    ? $"[BatchList] 全僱員補上架：出售品視窗開了 {RetainerBagWaitMs / 1000} 秒僱員物品欄視窗都沒就緒，這名僱員不補上架"
                    : Mode == TourMode.BagList
                    ? $"[BatchList] 背包上架巡迴：出售品視窗開了 {RetainerBagWaitMs / 1000} 秒玩家物品欄視窗都沒就緒，這名僱員不上架"
                    : $"[Marketbuddy] 整理一輪：出售品視窗開了 {RetainerBagWaitMs / 1000} 秒玩家物品欄視窗都沒就緒，這名僱員不賣給商店");
                return TickTaskResult.Done;
            }

            if (TryAdvanceTalk())
                return TickTaskResult.Continue;

            var selectString = AddonHelpers.GetReadyAddon("SelectString");
            if (selectString != null && ThrottleUiAction())
            {
                if (!AddonHelpers.TrySelectStringEntry(selectString, sellEntryText))
                    Log.Debug("MultiRetainerTour: sell entry not found in SelectString yet");
            }

            return TickTaskResult.Continue;
        }

        private TickTaskResult TickRunBatch(RetainerTarget target, RetainerContext ctx)
        {
            if (ctx.SkipRemainingSteps)
                return TickTaskResult.Done;

            var engine = ActiveEngine;
            if (!ctx.BatchStarted)
            {
                // 補上架：這名僱員一件都沒掛就沒有東西要重掛，直接去補。
                if (ReplenishLike && CurrentMarketItemCount() == 0)
                    return TickTaskResult.Done;

                engineBatchAborted = false;
                engineAbortReason = string.Empty;
                if (skipStableRuns > 0 && ReferenceEquals(engine, repriceEngine))
                {
                    repriceEngine.Start(skipStableRuns);
                    totalSkipped += repriceEngine.LastStartStableSkipped;
                }
                else
                {
                    engine.Start();
                }
                if (!engine.IsRunning && skipStableRuns > 0 && ReferenceEquals(engine, repriceEngine)
                    && repriceEngine.LastStartStableSkipped > 0)
                {
                    // 整位僱員都久未變動：引擎已在聊天欄說了，算這位看過、沒事做。
                    retainersDone++;
                    return TickTaskResult.Done;
                }

                if (!engine.IsRunning)
                {
                    // Could not start (e.g. nothing listed after all): count as
                    // visited with no work and move on to leaving.
                    ChatGui.Print("[Marketbuddy] ??: batch did not start, moving on".Loc(target.Name));
                    if (!ReplenishLike)
                        retainersDone++;
                    return TickTaskResult.Done;
                }

                ctx.BatchStarted = true;
                return TickTaskResult.Continue;
            }

            if (engine.IsRunning)
                return TickTaskResult.Continue;

            // 🔴 引擎停了就先把它已經做掉的事計進總數，**中止的情況也一樣**：
            // 否則「跑到第 3 個僱員撞到僱員背包滿而停手」的摘要會把前面真的處理掉的件數講成 0。
            // retainersDone 則刻意不加：這名僱員確實沒跑完。
            totalRepriced += engine.RepricedCount;
            totalSkipped += engine.SkippedCount;
            totalDelisted += engine.DelistedCount;
            totalFailed += engine.FailedCount;
            totalNeedsPricing += engine.NeedsPricingCount;

            if (engineBatchAborted)
            {
                // 引擎是「因為目的地滿了」停的還是「出錯」停的，決定整趟巡迴的結束語。
                // 兩種都停整趟：收回玩家背包時這是正確的（共用同一個背包，去下一個也
                // 只會立刻再滿一次）；收回僱員物品欄時則是保守做法，見
                // tourToRetainerInventory 的說明。
                tourStoppedForSpace = engine.StoppedForSpace;
                // The engine already reported the reason; stop the whole tour.
                Abort(engineAbortReason.Length > 0 ? engineAbortReason : "batch aborted".Loc());
                return TickTaskResult.Continue; // queue is already cleared by Abort
            }

            if (!ReplenishLike)
                retainersDone++;
            return TickTaskResult.Done;
        }

        /// <summary>
        /// 整理一輪：把這一趟下架回背包、賣給商店清單判成可賣的交給 <see cref="VendorSeller"/>（不含背包分揀的勾選）。
        /// 沒有可賣的就換下一步；賣到一半被擋下（ESC、是非框、格子變了⋯⋯）整趟停。
        /// </summary>
        private TickTaskResult TickVendorSell(RetainerTarget target, RetainerContext ctx)
        {
            if (ctx.SkipRemainingSteps)
                return TickTaskResult.Done;
            var seller = VendorSeller;
            if (!ctx.VendorStarted)
            {
                if (seller == null || !ctx.PlayerBagReady)
                    return TickTaskResult.Done;

                // 剛下架的東西要等遊戲把它放回背包，賣給商店那一側才判得出「可賣」。
                var now = DateTime.UtcNow;
                if (ctx.VendorWaitStartedAt == DateTime.MinValue)
                    ctx.VendorWaitStartedAt = now;
                if (seller.CountState(VendorSellState.Waiting) > 0 &&
                    (now - ctx.VendorWaitStartedAt).TotalMilliseconds < VendorSettleWaitMs)
                    return TickTaskResult.Continue;

                if (!seller.StartForTour(out var why))
                {
                    if (why.Length > 0)
                        Log.Information($"[Marketbuddy] 整理一輪：{target.Name} 沒有交給僱員賣給商店（{why}）");
                    return TickTaskResult.Done;
                }

                ctx.VendorStarted = true;
                return TickTaskResult.Continue;
            }

            if (seller == null || seller.IsRunning)
                return TickTaskResult.Continue;

            totalVendorSold += seller.SoldStacks;
            totalVendorSkipped += seller.SkippedStacks;
            totalVendorGil += seller.SoldGil;
            if (seller.LastRunStopped)
            {
                Abort(seller.LastStopReason.Length > 0 ? seller.LastStopReason : "batch aborted".Loc());
                return TickTaskResult.Continue;
            }

            return TickTaskResult.Done;
        }

        /// <summary>整理一輪：要補上架的僱員先關掉出售品視窗，回到僱員選單，下一步再從「出售（僱員所持物品）」進去。</summary>
        private TickTaskResult TickCloseSellListForReplenish(RetainerTarget target, RetainerContext ctx)
        {
            if (ctx.SkipRemainingSteps)
                return TickTaskResult.Done;
            if (!WantsReplenish(target.RetainerId, CurrentMarketItemCount() < 0 ? 0 : CurrentMarketItemCount()))
            {
                ctx.SkipReplenish = true;
                return TickTaskResult.Done;
            }

            if (TryAdvanceTalk())
                return TickTaskResult.Continue;

            if (gui.IsRetainerSellListOpen)
            {
                var sellList = AddonHelpers.GetReadyAddon("RetainerSellList");
                if (sellList != null && ThrottleUiAction())
                    AddonHelpers.FireIntCallback(sellList, "RetainerSellList", -1);
                return TickTaskResult.Continue;
            }

            if (AddonHelpers.GetReadyAddon("SelectString") == null)
                return TickTaskResult.Continue;
            ctx.SellListOpenedAt = DateTime.MinValue;
            return TickTaskResult.Done;
        }

        // 閉包刻意不放在 TickReplenish：補上架期間它每幀被呼叫，捕獲參數的閉包會在方法入口就配置。
        private static void DropRecentlyDelisted(List<BatchLister.Pick> picks, ulong retainerId)
            => picks.RemoveAll(p => RetainerDelistLedger.HasRecent(retainerId, p.Slot.Key.ItemId, p.Slot.Key.Hq));

        /// <summary>
        /// 補上架這名僱員：只補使用者替他勾過、現在在他物品欄裡的道具，扣掉這一趟重掛剛下架回來的。
        /// 市場滿了、沒有候選、物品欄視窗沒開、選單沒有「到市場出售」＝換下一名；其餘停下的原因整趟停。
        /// </summary>
        private TickTaskResult TickReplenish(RetainerTarget target, RetainerContext ctx)
        {
            if (ctx.SkipRemainingSteps)
                return TickTaskResult.Done;
            var lister = BatchLister;
            if (!ctx.ReplenishStarted)
            {
                ctx.ReplenishStarted = true;
                if (lister == null || !ctx.RetainerBagReady)
                {
                    retainersDone++;
                    return TickTaskResult.Done;
                }

                var exclude = new HashSet<VendorSellKey>(repriceEngine.DelistedThisBatch);
                var picks = lister.ReplenishPicksFor(target.RetainerId, exclude);
                DropRecentlyDelisted(picks, target.RetainerId);
                if (picks.Count == 0 || !lister.Start(picks, BatchListSource.RetainerBags, forTour: true))
                {
                    Log.Information($"[BatchList] 全僱員補上架：{target.Name} 沒有可補的道具（或沒有開始），換下一名");
                    retainersDone++;
                    return TickTaskResult.Done;
                }

                return TickTaskResult.Continue;
            }

            if (lister == null || lister.IsRunning)
                return TickTaskResult.Continue;

            totalReplenished += lister.ListedCount;
            totalReplenishKept += lister.BelowThresholdKept;
            totalReplenishSkipped += lister.SkippedCount - lister.BelowThresholdKept;
            if (lister.End == BatchListEnd.Stopped)
            {
                Abort(lister.EndReason.Length > 0 ? lister.EndReason : "batch aborted".Loc());
                return TickTaskResult.Continue;
            }

            if (lister.End == BatchListEnd.NextRetainer)
                ChatGui.Print("[Marketbuddy] ??: could not replenish (??), moving on".Loc(target.Name, lister.EndReason));
            retainersDone++;
            return TickTaskResult.Done;
        }

        /// <summary>
        /// 背包上架巡迴：選這名僱員之前判一次（每名只判一次）。背包沒有可上的＝之後都不去；依紀錄確知已滿＝這名不去。
        /// 回 false 時已經標好 <see cref="RetainerContext.SkipRemainingSteps"/>。
        /// </summary>
        private bool BagTourShouldVisit(RetainerTarget target, RetainerContext ctx)
        {
            if (ctx.BagChecked)
                return !ctx.SkipRemainingSteps;
            ctx.BagChecked = true;
            var remaining = bagEmptied || BatchLister == null ? 0 : BatchLister.BagTourPicks(bagLedger.Dropped, bagAllow).Count;
            var slots = RetainerSlotsReader.Of(target.RetainerId, target.Name, target.Listed, RetainerSlotsReader.SnapshotsUsable);
            var step = BagListTourRules.Decide(remaining, slots.Listed, RetainerMarketPrice.SlotCount);
            if (step == BagTourStep.Visit)
                return true;

            ctx.SkipRemainingSteps = true;
            if (step == BagTourStep.BagEmpty)
            {
                if (!bagEmptied)
                    Log.Information($"[BatchList] 背包上架巡迴：背包裡已經沒有勾選、可上架的道具，{target.Name} 起不再拜訪");
                bagEmptied = true;
                return false;
            }

            bagSkippedFull++;
            Log.Information($"[BatchList] 背包上架巡迴：{target.Name} 依紀錄市場已滿（{slots.Listed}/{RetainerMarketPrice.SlotCount}，" +
                            $"來源={(slots.FromFullMemory ? "批次上架當場數到已滿" : "出售清單快照")}），不拜訪");
            return false;
        }

        /// <summary>
        /// 背包上架巡迴：在這名僱員面前從玩家背包批次上架勾選的道具（定價與門檻規則同批次上架按鈕）。
        /// 市場滿了、沒開始、玩家物品欄視窗沒開＝換下一名；其餘停下的原因整趟停。
        /// </summary>
        private TickTaskResult TickBagList(RetainerTarget target, RetainerContext ctx)
        {
            if (ctx.SkipRemainingSteps)
                return TickTaskResult.Done;
            var lister = BatchLister;
            if (!ctx.BagListStarted)
            {
                ctx.BagListStarted = true;
                if (lister == null || !ctx.PlayerBagReady)
                {
                    NoteBagRetainer(target.Name, 0, 0, 0, "your inventory window did not open".Loc());
                    return TickTaskResult.Done;
                }

                var picks = lister.BagTourPicks(bagLedger.Dropped, bagAllow);
                if (picks.Count == 0)
                {
                    bagEmptied = true;
                    return TickTaskResult.Done;
                }

                if (!lister.Start(picks, BatchListSource.PlayerBags, forTour: true))
                {
                    Log.Information($"[BatchList] 背包上架巡迴：{target.Name} 沒有開始，換下一名");
                    NoteBagRetainer(target.Name, 0, 0, 0, "did not start".Loc());
                    return TickTaskResult.Done;
                }

                return TickTaskResult.Continue;
            }

            if (lister == null || lister.IsRunning)
                return TickTaskResult.Continue;

            bagLedger.AddRun(lister.Summary);
            var skipped = lister.SkippedCount;
            var outcome = lister.End switch
            {
                BatchListEnd.Finished => "done".Loc(),
                BatchListEnd.MarketFull => "market full".Loc(),
                BatchListEnd.NextRetainer => "could not list here (??)".Loc(lister.EndReason),
                _ => "stopped: ??".Loc(lister.EndReason),
            };
            NoteBagRetainer(target.Name, lister.ListedCount, lister.VendorQueuedCount, skipped, outcome);
            bagListed += lister.ListedCount;
            bagShopList += lister.VendorQueuedCount;
            bagSkipped += skipped;
            if (lister.End == BatchListEnd.Stopped)
            {
                Abort(lister.EndReason.Length > 0 ? lister.EndReason : "batch aborted".Loc());
                return TickTaskResult.Continue;
            }

            retainersDone++;
            return TickTaskResult.Done;
        }

        private void NoteBagRetainer(string name, int listed, int shopList, int skipped, string outcome)
        {
            bagRetainerRows.Add(new BagTourRetainerRow(name, listed, shopList, skipped, outcome));
            Log.Information($"[BatchList] 背包上架巡迴：{name} 上架 {listed}、改賣商店 {shopList}、跳過 {skipped}（{outcome}）");
        }

        /// <summary>背包上架巡迴收工（跑完或中止都走這裡）：彙整表交給面板，聊天視窗與 log 各一份摘要。</summary>
        private void FinishBagTour(string? abortReason)
        {
            BagTourSummary = bagLedger.Rows();
            BagTourRetainers = bagRetainerRows.ToArray();
            var left = 0;
            foreach (var row in BagTourSummary)
            {
                if (row.Kind == BatchListResultKind.NotProcessed)
                    left += row.Stacks;
            }

            var why = abortReason != null
                ? "stopped: ??".Loc(abortReason)
                : bagEmptied || left == 0
                    ? "everything ticked in your bags has been dealt with".Loc()
                    : "every retainer with free slots has been visited".Loc();
            BagTourEndText = why;
            Log.Information(
                $"[BatchList] 背包上架巡迴收工（{why}）：拜訪 {bagRetainerRows.Count} 名、依紀錄已滿沒去 {bagSkippedFull} 名，" +
                $"上架 {bagListed}、改賣商店 {bagShopList}、跳過 {bagSkipped}、剩 {left} 疊沒輪到");
            var line = "[Marketbuddy] Listing from your bags: ?? listed, ?? added to the shop list, ?? skipped at ?? retainer(s); ?? stack(s) not reached - ??"
                .Loc(bagListed, bagShopList, bagSkipped, bagRetainerRows.Count, left, why);
            if (abortReason != null)
                ChatGui.PrintError(line);
            else
                ChatGui.Print(line);
        }

        private static int CurrentMarketItemCount()
        {
            var retainerManager = RetainerManager.Instance();
            var active = retainerManager == null ? null : retainerManager->GetActiveRetainer();
            return active == null ? -1 : active->MarketItemCount;
        }

        private TickTaskResult TickLeaveRetainer(RetainerContext ctx, string quitEntryText)
        {
            // Runs even for skipped retainers if navigation already began; for
            // fully skipped ones every check below just falls through to Done.
            if (TryAdvanceTalk())
                return TickTaskResult.Continue;

            if (gui.IsRetainerSellListOpen)
            {
                var sellList = AddonHelpers.GetReadyAddon("RetainerSellList");
                if (sellList != null && ThrottleUiAction())
                    AddonHelpers.FireIntCallback(sellList, "RetainerSellList", -1);
                return TickTaskResult.Continue;
            }

            var selectString = AddonHelpers.GetReadyAddon("SelectString");
            if (selectString != null)
            {
                if (ThrottleUiAction() && !AddonHelpers.TrySelectStringEntry(selectString, quitEntryText))
                    AddonHelpers.FireIntCallback(selectString, "SelectString", -1);
                return TickTaskResult.Continue;
            }

            if (gui.IsRetainerListOpen && AddonHelpers.GetReadyAddon("RetainerList") != null)
                return TickTaskResult.Done;

            return TickTaskResult.Continue;
        }

        private bool TryAdvanceTalk()
        {
            var talk = AddonHelpers.GetReadyAddon("Talk");
            if (talk == null)
                return false;

            if ((DateTime.UtcNow - lastTalkClick).TotalMilliseconds >= TalkThrottleMs)
            {
                // 守衛擋下時**不要**推進牆鐘：那會白白多等一個節流週期。
                // 這兩層是「取較嚴的那個」，不會讓按下的次數比原本多。
                if (AddonHelpers.ClickTalk(talk))
                    lastTalkClick = DateTime.UtcNow;
            }

            return true;
        }

        private bool ThrottleUiAction()
        {
            if ((DateTime.UtcNow - lastUiAction).TotalMilliseconds < NavActionThrottleMs)
                return false;
            lastUiAction = DateTime.UtcNow;
            return true;
        }

        private void Abort(string reason)
        {
            if (aborting)
                return;
            aborting = true;
            try
            {
                queue.Abort(reason);
            }
            finally
            {
                aborting = false;
            }
        }

        private void OnEngineBatchAborted(string reason)
        {
            if (!queue.IsRunning)
                return;
            engineBatchAborted = true;
            engineAbortReason = reason;
        }

        private void ReleaseSuppressionIfHeld()
        {
            if (!suppressionHeld)
                return;
            suppressionHeld = false;
            AutoRetainerBridge.ReleaseSuppression();
        }

        /// <summary>
        /// 現在還有幾名僱員、共幾件掛單沒下架（每次重新數，不留狀態）。
        /// ⚠️ 其他僱員只能用 <c>MarketItemCount</c>（僱員結構上的計數器）——巡迴本來就是
        /// 靠它挑目標的，所以這裡沿用同一個來源不會多出新的不一致。但**我們剛剛動過的
        /// 那名僱員**風險最高（那個計數器已知會落後於容器實況），而她正好是我們此刻
        /// 站著的人，市場容器就在手邊，所以那一名改用實際容器內容數。
        /// </summary>
        /// <param name="applySkipList">
        /// 跟巡迴本身用同一套規則。這個數字後面接的是「再按一次就接著跑」，所以
        /// 被跳過名單擋掉的僱員必須一起排除——否則那句話承諾的是一個永遠達不到的 0。
        /// ⚠️ 單價門檻只在**我們此刻站著的那一名**僱員身上算得出來（其他人的價格看不到），
        /// 所以其餘僱員仍然只能用 <c>MarketItemCount</c>，那是既有的已知取捨。
        /// </param>
        private static (int Retainers, int Items) CountRemaining(bool applySkipList)
        {
            var targets = CollectTargets(applySkipList);
            var activeId = ActiveRetainerId();
            var aboveUnitPrice = Configuration.GetOrLoad().DelistAboveUnitPrice;
            var items = 0;
            foreach (var t in targets)
                items += t.RetainerId == activeId && activeId != 0
                    ? BatchDelist.CountRemainingListed(aboveUnitPrice)
                    : t.Listed;
            return (targets.Count, items);
        }

        private static ulong ActiveRetainerId()
        {
            var retainerManager = RetainerManager.Instance();
            var active = retainerManager == null ? null : retainerManager->GetActiveRetainer();
            return active == null ? 0 : active->RetainerId;
        }

        /// <summary>
        /// 整趟巡迴佔掉玩家背包幾格；量不到就回 null，**不編數字**。
        /// 目的地是僱員物品欄時 <see cref="freeBagSlotsAtStart"/> 已經是 -1，所以這裡
        /// 自然回 null——那個數字在那種情況下量不到（理由見 Start 裡的說明）。
        /// </summary>
        private int? BagSlotsUsed()
        {
            var inventoryManager = InventoryManager.Instance();
            if (inventoryManager == null || freeBagSlotsAtStart < 0)
                return null;
            var used = freeBagSlotsAtStart - (int)inventoryManager->GetEmptySlotsInBag();
            return used < 0 ? null : used;
        }

        private void OnQueueAborted(string reason)
        {
            ReleaseSuppressionIfHeld();
            var retainerName = CurrentRetainerName;
            CurrentRetainerName = string.Empty;

            if (Mode == TourMode.BagList)
            {
                // 巡迴帶起來的那一批跟著停，不留在背景繼續上架；它做到哪裡也算進彙整。
                if (BatchLister is { IsRunning: true } bagLister)
                {
                    bagLister.EmergencyStop(reason);
                    bagLedger.AddRun(bagLister.Summary);
                    NoteBagRetainer(retainerName, bagLister.ListedCount, bagLister.VendorQueuedCount, bagLister.SkippedCount,
                        "stopped: ??".Loc(reason));
                    bagListed += bagLister.ListedCount;
                    bagShopList += bagLister.VendorQueuedCount;
                    bagSkipped += bagLister.SkippedCount;
                }

                FinishBagTour(reason);
                if (AutoRetainerBridge.IsBusy)
                {
                    AutoRetainerBridge.ArmAvailabilityNotice();
                    ChatGui.Print("[Marketbuddy] Wait for AutoRetainer to finish, then press the button again.".Loc());
                }

                TourAborted?.Invoke(reason);
                return;
            }

            // 巡迴自己帶起來的那一段跟著停，不留在背景繼續賣或上架（整理一輪：賣商店＋上架；全僱員補上架：上架）。
            if (Mode == TourMode.Tidy && VendorSeller is { IsRunning: true } seller)
                seller.EmergencyStop(reason);
            if (ReplenishLike && BatchLister is { IsRunning: true } lister)
                lister.EmergencyStop(reason);

            // 🔑 「目的地滿了」是這個功能**預期中**的結束方式，不是故障。
            // 用一般訊息（不是紅字）、講清楚已完成多少與還剩多少、並明說再按一次就接著跑。
            // ⚠️ 刻意**不做**「還可以下架幾件」的預估：道具會併堆疊，空格數換算件數
            // 一定不準，給一個會騙人的數字比不給還糟。
            // ⚠️ 要講對是哪個容器滿了——使用者要去清的地方不一樣。
            if (tourStoppedForSpace)
            {
                var (retainersLeft, itemsLeft) = CountRemaining(Mode == TourMode.Delist);
                ChatGui.Print((tourToRetainerInventory
                        ? "[Marketbuddy] A retainer's inventory is full - stopped here, this is not an error. ?? item(s) delisted so far; ?? item(s) across ?? retainer(s) still listed. Make room in that retainer's inventory and press the button again to carry on where it left off."
                        : "[Marketbuddy] Bags are full - stopped here, this is not an error. ?? item(s) delisted so far; ?? item(s) across ?? retainer(s) still listed. Clear space and press the button again to carry on where it left off.")
                    .Loc(totalDelisted, itemsLeft, retainersLeft));
                TourAborted?.Invoke(reason);
                return;
            }

            // 🔴 停手原因照實帶出來，而且**永遠**跟著已完成的件數一起講，
            // 不可以把「撞到限制」印成正常結束。
            ChatGui.PrintError(Mode == TourMode.Delist
                ? "[Marketbuddy] Delist tour stopped: ?? (?? retainer(s) done: ?? delisted, ?? failed)"
                    .Loc(reason, retainersDone, totalDelisted, totalFailed)
                : "[Marketbuddy] Tour cancelled: ?? (?? retainer(s) done: ?? repriced, ?? skipped, ?? delisted, ?? failed)"
                    .Loc(reason, retainersDone, totalRepriced, totalSkipped, totalDelisted, totalFailed));
            if (Mode == TourMode.Tidy)
                PrintVendorSummary();
            if (ReplenishLike)
                PrintReplenishSummary();
            if (AutoRetainerBridge.IsBusy)
            {
                AutoRetainerBridge.ArmAvailabilityNotice();
                ChatGui.Print("[Marketbuddy] Wait for AutoRetainer to finish, then press the button again.".Loc());
            }

            TourAborted?.Invoke(reason);
        }

        private void PrintVendorSummary()
        {
            Log.Information(
                $"[Marketbuddy] 整理一輪：賣給商店 {totalVendorSold} 格（約 {totalVendorGil:N0} gil）、跳過 {totalVendorSkipped} 格");
            ChatGui.Print("[Marketbuddy] Sold to the shop during the round: ?? stack(s) (about ?? gil), ?? skipped"
                .Loc(totalVendorSold, totalVendorGil.ToString("N0"), totalVendorSkipped));
        }

        private void PrintReplenishSummary()
        {
            Log.Information(
                $"[BatchList] 全僱員補上架：上架 {totalReplenished}、低於門檻留在僱員物品欄 {totalReplenishKept}、跳過 {totalReplenishSkipped}");
            ChatGui.Print("[Marketbuddy] Replenished from retainer inventories: ?? listed, ?? kept (below your thresholds), ?? skipped"
                .Loc(totalReplenished, totalReplenishKept, totalReplenishSkipped));
        }

        private void OnQueueCompleted()
        {
            ReleaseSuppressionIfHeld();
            CurrentRetainerName = string.Empty;
            if (Mode == TourMode.BagList)
            {
                FinishBagTour(null);
                TourCompleted?.Invoke();
                return;
            }
            if (Mode != TourMode.Delist)
            {
                ChatGui.Print("[Marketbuddy] All retainers done: ?? visited, ?? repriced, ?? skipped, ?? delisted, ?? failed"
                    .Loc(retainersDone, totalRepriced, totalSkipped, totalDelisted, totalFailed));

                // 整趟裡查不到比價資料、刻意留在上限價的件數。不是失敗，但要人工介入，
                // 所以跟「失敗」分開講；是 0 的時候整行不出現。
                if (totalNeedsPricing > 0)
                    ChatGui.PrintError(
                        "[Marketbuddy] ?? item(s) have no market data and are still listed at the price cap - price them by hand."
                            .Loc(totalNeedsPricing));
                if (Mode == TourMode.Tidy)
                    PrintVendorSummary();
                if (ReplenishLike)
                    PrintReplenishSummary();

                // 純通知，零行為：整輪重掛跑完才響這一聲（途中每個僱員各自的批次收尾被
                // BatchReprice.ExternalDriverActive 擋掉了）。下架巡迴不響——那不是「重掛跑完」。
                // ⚠️ 再上面還有一層：多角色輪在驅動時這一聲也不響，改由它在**全部角色跑完**
                //    的時候響一次。
                // 🔴 這裡在 Framework.Update → queue.Update() 的鏈上（OnFrameworkUpdate），是主執行緒。
                if (ExternalDriverActive?.Invoke() != true)
                    TataruPraiseIPC.TryPraise("全僱員重掛巡迴完成");
                TourCompleted?.Invoke();
                return;
            }

            // 🔑 「佔掉幾格」是這個功能的**產出**不只是副作用：使用者要的就是把散在各個
            // 僱員身上的同款道具併成堆疊，而「下架 N 件只佔掉 M 格」正是合併的證據（實際量到的，量不到就不講）。
            // ⚠️ 上面那段只在收回**玩家背包**時成立。目的地是各僱員自己的物品欄時，
            // 跨僱員合併根本不會發生，而且我們也量不到跨僱員的總量——那種情況
            // BagSlotsUsed() 回 null，於是自動走下面那句不帶數字的版本。
            var used = BagSlotsUsed();
            ChatGui.Print(used is null
                ? "[Marketbuddy] All retainers delisted: ?? visited, ?? delisted, ?? failed"
                    .Loc(retainersDone, totalDelisted, totalFailed)
                : "[Marketbuddy] All retainers delisted: ?? visited, ?? delisted, ?? failed (?? bag slot(s) used)"
                    .Loc(retainersDone, totalDelisted, totalFailed, used.Value));

            // ⚠️ 單價門檻在整趟裡總共留下幾件。totalSkipped 一路是各僱員 BatchDelist
            // 累加上來的（門檻停用時每一名都是 0），所以門檻沒開時這一行不會出現。
            if (totalSkipped > 0)
                ChatGui.Print("[Marketbuddy] ?? listing(s) kept across the tour: unit price not above ?? gil."
                    .Loc(totalSkipped, Configuration.GetOrLoad().DelistAboveUnitPrice.ToString("N0")));

            TourCompleted?.Invoke();
        }
    }
}
