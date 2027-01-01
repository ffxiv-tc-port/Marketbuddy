using System;
using System.Collections.Generic;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Game.Text;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Component.Exd;
using Lumina.Excel.Sheets;
using Marketbuddy.Common;
using static Marketbuddy.Common.Dalamud;

namespace Marketbuddy
{
    /// <summary>
    /// 巡迴（<see cref="MultiRetainerTour"/>）每個僱員身上跑的那一段工作。
    /// <see cref="BatchReprice"/>（重掛）與 <see cref="BatchDelist"/>（下架）都實作它，
    /// 所以巡迴的導航（選僱員 → 進出售品 → 做事 → 離開）只有一份。
    /// </summary>
    internal interface IRetainerBatchEngine
    {
        bool IsRunning { get; }
        bool CanStart(out string reason);
        void Start();

        /// <summary>整批被取消／中止，附原因。巡迴收到就整個停下來。</summary>
        event Action<string>? BatchAborted;

        int TotalSlots { get; }
        int ProcessedSlots { get; }
        int RepricedCount { get; }
        int SkippedCount { get; }
        int DelistedCount { get; }
        int FailedCount { get; }

        /// <summary>
        /// 查不到比價資料、刻意留在上限價等人工定價的格數。
        /// 這不是失敗（見 <see cref="BatchReprice.NeedsPricingCount"/>），下架引擎永遠是 0。
        /// </summary>
        int NeedsPricingCount { get; }

        string CurrentItemName { get; }

        /// <summary>
        /// 這一輪是不是因為**目的地容器滿了**而停的（而不是出錯）。
        /// 巡迴用它決定結束語要講「正常收工但沒跑完」還是「出事了」。
        /// </summary>
        bool StoppedForSpace { get; }
    }

    /// <summary>
    /// 「把這名僱員上架中的道具全部下架」批次引擎。
    /// 🔑 **目的地由設定 <see cref="Configuration.DelistToRetainerInventory"/> 決定，預設是玩家背包：**
    /// 同款道具散在不同僱員身上時，只有全部回到**同一個**容器才會併成一個堆疊（各僱員的物品欄各自獨立）。
    /// ⚠️ 刻意不用 <c>MoveItemSlot</c>（對僱員容器只改本機、不送出）；每一件都等到那一格真的空掉才算數。
    /// ⚠️ 查不到價時該格**留著不動**——不確定的時候少做比多做安全。
    /// 🔴 嚴格手動：只有使用者按下按鈕（且通過二次確認）才會跑。
    /// </summary>
    internal sealed unsafe class BatchDelist : IRetainerBatchEngine, IDisposable
    {
        /// <summary>僱員市場容器的格數上限；每個索引兩端都會檢查。</summary>
        private const int MaxMarketSlots = 20;

        /// <summary>
        /// 送出取回請求之後，等那一格真的空掉的上限。
        /// ⚠️ 20 秒是保險絲：僱員容器的伺服器來回實測落在 3.9～10.6 秒，設寬一點的代價只有「真的壞掉時多等一下」。
        /// ⚠️ 那組數字是在別的僱員容器操作上量的，**這一支沒有實機量過**。
        /// </summary>
        private const int MoveAckTimeoutMs = 20000;

        /// <summary>連續兩次取回之間的最小間隔，避免一口氣把 20 筆交易全丟給伺服器。</summary>
        private const int MoveThrottleMs = 250;

        /// <summary>每一格的看門狗（佇列層的最後保險，必須寬於 MoveAckTimeoutMs）。</summary>
        private const int SlotWatchdogSeconds = 30;

        // ------------------------------------------------------------------
        // 兩支取回函式的回傳值（→玩家背包／→僱員物品欄）。數值兩支相同，所以這組常數兩支共用；
        // 🔑 但 0x19／0x1C 的**主詞不同**，錯誤字串必須跟著目的地走，不能共用同一句（見 DescribeMoveError）。
        // 🔑 0x19 那顆檢查**會算堆疊**（含併進既有堆疊），比我們自己數空格準；我們數的空格數只是**會低估**的下界，不能拿來當閘門。
        // ------------------------------------------------------------------
        internal const int MoveOk = 0;
        private const int MoveErrNoSourceSlot = 4;

        /// <summary>
        /// 檢查子函式的 <c>ExdModule.GetItemRowById</c> 回 null（那一刻 Excel 快取沒有這件道具的分頁）。
        /// 這個分支在送出之前就返回：什麼都沒送，道具原價留在市場上 ⇒ 算略過，不算失敗。
        /// </summary>
        internal const int MoveErrItemDataNotLoaded = 6;

        private const int MoveErrNotAllowedNow = 10;
        private const int MoveErrNoSpace = 0x19;
        private const int MoveErrUniqueAlreadyHeld = 0x1C;

        /// <summary>這個回傳碼代表「這件沒有動、仍在市場上」：照略過處理，不算失敗。</summary>
        internal static bool IsLeftListedResult(int result) => result == MoveErrItemDataNotLoaded;

        /// <summary>取回當場被擋（非 0、非 6）時這一輪怎麼走；零值是保守的「只跳過同款」。</summary>
        internal enum MoveRefusal
        {
            SkipThisItem = 0,
            StopForSpace,
            StopForState,
        }

        /// <summary>
        /// 0x19：目的地滿了，之後每件都會撞 ⇒ 整批停。0xA：<c>Conditions.HasPermission(0x88)</c> 不過，
        /// 只看角色狀態、與道具無關 ⇒ 之後每件都會撞，整批停。其餘（0x1C 等）只關這一件 ⇒ 排除同款繼續。
        /// </summary>
        internal static MoveRefusal ClassifyMoveRefusal(int result) => result switch
        {
            MoveErrNoSpace => MoveRefusal.StopForSpace,
            MoveErrNotAllowedNow => MoveRefusal.StopForState,
            _ => MoveRefusal.SkipThisItem,
        };

        /// <summary>取回函式查資料列前做的同一種 id 還原：HQ（+1,000,000）與收藏品（+500,000）的位移拿掉。</summary>
        internal static uint ToBaseItemId(uint itemId) => itemId switch
        {
            > 1_000_000 and < 2_000_000 => itemId - 1_000_000,
            > 500_000 and < 1_000_000 => itemId - 500_000,
            _ => itemId,
        };

        /// <summary>
        /// 取回之前的閘門：與兩支取回函式內部同一個查詢，查不到＝這一刻送了也必回 6。
        /// 只在 framework 執行緒、緊接著取回的同一幀呼叫；回傳的列指標只判 null、絕不解參。
        /// 解不出位址就不擋（取回函式自己回 6 也不會送出）。
        /// </summary>
        internal static bool IsItemDataLoaded(uint itemId)
            => ExdModule.MemberFunctionPointers.GetItemRowById == null
               || ExdModule.GetItemRowById(ToBaseItemId(itemId)) != null;

        /// <summary>本插件看到的最近一次換區；只給 DELIST-DATA-NOT-LOADED 診斷用，沒看過是 MinValue。</summary>
        private static DateTime lastTerritoryChangeAt = DateTime.MinValue;

        private static void OnTerritoryChanged(ushort _) => lastTerritoryChangeAt = DateTime.UtcNow;

        internal static double MsSinceTerritoryChange => lastTerritoryChangeAt == DateTime.MinValue
            ? -1
            : (DateTime.UtcNow - lastTerritoryChangeAt).TotalMilliseconds;

        private enum DelistPhase
        {
            Fire,
            WaitAck
        }

        /// <summary>
        /// ⚠️ 刻意**不**在開始時就把「第 N 格」抄下來當作要處理的目標。
        /// 一件道具被取回之後，市場容器裡剩下的格子有沒有被壓縮，我們無法離線證明；
        /// 所以每一件都是在**執行的當下**去找「目前第一個有東西的格子」，
        /// 這對壓縮與不壓縮兩種行為都正確。這裡只記錄名稱等顯示用資訊。
        /// </summary>
        private sealed class DelistJob
        {
            public DelistPhase Phase = DelistPhase.Fire;
            public short Slot = -1;
            public uint ItemId;

            /// <summary>送出當下那一格是不是優質品；記進「我方下架」的帳時要用。</summary>
            public bool Hq;

            /// <summary>送出的件數；同上。</summary>
            public int Quantity;

            public string Name = string.Empty;
            public DateTime FiredAt;
        }

        private readonly MarketGuiEventHandler gui;
        private readonly TickTaskQueue queue = new();

        private Configuration conf => Configuration.GetOrLoad();

        private DateTime lastMove = DateTime.MinValue;
        private DateTime startedAt = DateTime.MinValue;
        private bool suppressionHeld;

        /// <summary>
        /// 這一輪已經被擋過一次的道具（資料未載入、或取回被擋）；之後找格子時跳過它們。
        /// 🔑 沒有這份的話，「每次都找第一個有東西的格子」會讓後面每個 job 都撞同一件＝變相自動重試。
        /// </summary>
        private readonly HashSet<uint> skipItemsThisRun = new();

        /// <summary>這一輪因道具資料未載入而略過的件數；不併進 <see cref="SkippedCount"/>（那個專指單價門檻）。</summary>
        internal int DataNotLoadedCount { get; private set; }

        /// <summary>
        /// 這一輪的目的地：true = 僱員自己的物品欄，false = 玩家背包。
        /// 🔑 這是 <see cref="Start"/> 當下取的**快照**，不是每次用的時候現讀：整輪的開跑訊息、空間量測、呼叫哪支函式與結束語都要講同一個容器。
        /// </summary>
        private bool toRetainerInventory;

        /// <summary>
        /// 這一輪的單價門檻快照：只下架**單價 &gt; 這個值**的掛單；0 = 全部都下架。
        /// ⚠️ 0 是**停用**不是「門檻等於 0」：掛售價最低就是 1 gil，門檻 0 若照
        /// 「&gt; 0」解讀其實也等於全部通過，兩種解讀在這裡剛好一致；但仍然刻意在
        /// <see cref="PassesPriceFilter"/> 一開頭就短路掉，這樣停用時**連查價都不查**。
        /// </summary>
        private int aboveUnitPrice;

        /// <summary>
        /// 開跑當下**目的地容器**的空格數，用來在收工時算出「這一輪佔掉幾格」。
        /// 目的地是背包就數背包、是僱員就數僱員的物品欄頁。
        /// </summary>
        private int freeDestinationSlotsAtStart;

        public bool IsRunning => queue.IsRunning;
        public int TotalSlots { get; private set; }
        public int ProcessedSlots { get; private set; }

        /// <summary>
        /// 這一輪是不是因為**目的地容器滿了**而停的（背包或僱員物品欄，看設定）。
        /// 🔑 這不是錯誤旗標，是「正常收工但沒跑完」——巡迴靠它決定要講哪一種結束語。
        /// </summary>
        public bool StoppedForSpace { get; private set; }

        /// <summary>下架不會改價，永遠是 0；只為了滿足巡迴共用的統計介面。</summary>
        public int RepricedCount => 0;

        public int SkippedCount { get; private set; }
        public int DelistedCount { get; private set; }
        public int FailedCount { get; private set; }

        /// <summary>下架不會定價，永遠是 0；只為了滿足巡迴共用的統計介面。</summary>
        public int NeedsPricingCount => 0;

        public string CurrentItemName { get; private set; } = string.Empty;

        public event Action<string>? BatchAborted;

        public BatchDelist(MarketGuiEventHandler gui)
        {
            this.gui = gui;
            queue.Aborted += OnQueueAborted;
            queue.Completed += OnQueueCompleted;
            Framework.Update += OnFrameworkUpdate;
            ClientState.TerritoryChanged += OnTerritoryChanged;
        }

        public void Dispose()
        {
            Framework.Update -= OnFrameworkUpdate;
            ClientState.TerritoryChanged -= OnTerritoryChanged;
            // 先拆掉處理器，卸載時的中止才會是安靜的。
            queue.Aborted -= OnQueueAborted;
            queue.Completed -= OnQueueCompleted;
            if (queue.IsRunning)
                queue.Abort("plugin unloading");
            ReleaseSuppressionIfHeld();
        }

        public bool CanStart(out string reason)
        {
            reason = string.Empty;
            if (IsRunning)
                return false;
            if (IPCManager.IsLocked)
            {
                reason = "locked via IPC by another plugin".Loc();
                return false;
            }

            // 跨世界價格巡檢與下架共用同一份市場請求節奏，兩者不能同時跑。
            if (gui.Survey?.IsRunning == true)
            {
                reason = "A cross-world price survey is running".Loc();
                return false;
            }

            if (gui.VendorSeller?.IsRunning == true)
            {
                reason = "selling to the shop is in progress".Loc();
                return false;
            }

            if (gui.BatchLister?.IsRunning == true)
            {
                reason = "batch listing is running".Loc();
                return false;
            }

            if (AutoRetainerBridge.IsBusy)
            {
                reason = "AutoRetainer is busy (or MultiMode is enabled), stop it first".Loc();
                return false;
            }

            if (!gui.IsRetainerSellListOpen)
            {
                reason = "retainer sell list is not open".Loc();
                return false;
            }

            // 下架流程自己完全不開任何原生視窗，所以一個開著的改價視窗只可能是
            // 使用者（或別的外掛）正在手動操作 —— 站開。
            if (Commons.GetUnitBase("RetainerSell") != null)
            {
                reason = "close the price adjustment window first".Loc();
                return false;
            }

            var retainerManager = RetainerManager.Instance();
            var active = retainerManager == null ? null : retainerManager->GetActiveRetainer();
            if (active == null)
            {
                reason = "no active retainer".Loc();
                return false;
            }

            if (active->MarketItemCount == 0)
            {
                reason = "this retainer has nothing listed".Loc();
                return false;
            }

            return true;
        }

        public void Start()
        {
            if (!CanStart(out var reason))
            {
                AutoRetainerBridge.ReportStartRefused(reason);
                return;
            }

            var inventoryManager = InventoryManager.Instance();
            var retainerManager = RetainerManager.Instance();
            if (inventoryManager == null || retainerManager == null)
                return;

            var listed = CountListedSlots(inventoryManager, 0);
            var onMannequin = CountMannequinSlots(inventoryManager);
            if (onMannequin > 0)
                ChatGui.Print("[Marketbuddy] ?? item(s) on a mannequin left alone.".Loc(onMannequin));
            if (listed == 0)
            {
                if (onMannequin > 0)
                    return;
                ChatGui.PrintError("[Marketbuddy] Cannot start: ??".Loc("this retainer has nothing listed".Loc()));
                return;
            }

            // 🔑 門檻在這裡定案，整輪不再改（理由見 aboveUnitPrice 的說明）。
            // 門檻 0（預設）時 eligible 直接沿用 listed，**連第二次掃描都不做**。
            aboveUnitPrice = conf.DelistAboveUnitPrice;
            var eligible = aboveUnitPrice <= 0 ? listed : CountListedSlots(inventoryManager, aboveUnitPrice);
            if (eligible == 0)
            {
                // 🔑 有掛單、但沒有一件超過門檻。這**不是錯誤**，是門檻正常運作，
                // 所以用一般訊息不用紅字——巡迴會照樣往下一名僱員走，紅字會讓
                // 「設了門檻」這件正常的事每經過一名僱員就叫一次。
                ChatGui.Print(
                    "[Marketbuddy] Nothing above ?? gil per unit here - ?? listing(s) left alone."
                        .Loc(aboveUnitPrice.ToString("N0"), listed));
                return;
            }

            TotalSlots = eligible;
            ProcessedSlots = 0;
            // 因門檻而保留的件數。門檻 0 時 eligible == listed，所以這裡是 0。
            SkippedCount = listed - eligible;
            DelistedCount = 0;
            FailedCount = 0;
            StoppedForSpace = false;
            CurrentItemName = string.Empty;
            lastMove = DateTime.MinValue;
            startedAt = DateTime.UtcNow;
            skipItemsThisRun.Clear();
            DataNotLoadedCount = 0;

            // 🔑 目的地在這裡定案，整輪不再改（理由見 toRetainerInventory 的說明）。
            toRetainerInventory = conf.DelistToRetainerInventory;

            // 🔑 開始前的空間資訊刻意是**告知而不是攔阻**，而且刻意**不做預估**：權威永遠是回傳碼，不是我們數的這個數字。
            // ⚠️ 而且收回玩家背包時「空間不足」是常態不是邊緣情況（140 格 vs 最多 180 件），
            // 所以這裡**不能**印警告——每次都跳的警告就是狼來了。改成把實際數字併進
            // 開跑訊息裡，讓它變成有用的資訊。
            // ⚠️ 數哪個容器要跟著目的地走：數錯容器的「剩 N 格」比不講還糟。
            freeDestinationSlotsAtStart = CountFreeDestinationSlots(inventoryManager);

            AutoRetainerBridge.AcquireSuppression("batch delist");
            suppressionHeld = true;

            for (var i = 0; i < eligible; i++)
            {
                var job = new DelistJob();
                queue.Enqueue($"delist #{i + 1}", TimeSpan.FromSeconds(SlotWatchdogSeconds), () => TickJob(job));
            }

            var active = retainerManager->GetActiveRetainer();
            var retainerName = active == null ? string.Empty : active->NameString;
            ChatGui.Print((toRetainerInventory
                    ? "[Marketbuddy] Delisting ?? item(s) into the retainer's own inventory (retainer: ??, ?? retainer slot(s) free)..."
                    : "[Marketbuddy] Delisting ?? item(s) into your bags (retainer: ??, ?? bag slot(s) free)...")
                .Loc(eligible, retainerName, freeDestinationSlotsAtStart));

            // ⚠️ 門檻擋下東西時**一定要當場說**，而且要說單價門檻是多少。
            // 少了這一句，使用者按了「全部下架」卻發現東西還在，只會以為外掛壞了。
            // 門檻停用時 SkippedCount 是 0，這一行不會出現。
            if (SkippedCount > 0)
                ChatGui.Print("[Marketbuddy] ?? listing(s) kept: unit price not above ?? gil."
                    .Loc(SkippedCount, aboveUnitPrice.ToString("N0")));
        }

        public void CancelByButton() => queue.Abort("cancelled by user".Loc());

        /// <summary>全艦隊急停：同取消按鈕，只換原因。沒在跑就什麼都不做。</summary>
        internal void EmergencyStop(string reason) => queue.Abort(reason);

        private void ReleaseSuppressionIfHeld()
        {
            if (!suppressionHeld)
                return;
            suppressionHeld = false;
            AutoRetainerBridge.ReleaseSuppression();
        }

        private void OnFrameworkUpdate(IFramework framework)
        {
            if (!queue.IsRunning)
                return;

            // 與 BatchReprice 同一組護欄，每個 tick 都評估。
            if (!gui.IsRetainerSellListOpen)
            {
                queue.Abort("the retainer sell list was closed".Loc());
                return;
            }

            if (Keys[VirtualKey.ESCAPE])
            {
                queue.Abort("ESC pressed".Loc());
                return;
            }

            if (IPCManager.IsLocked)
            {
                queue.Abort("locked via IPC by another plugin".Loc());
                return;
            }

            if (Commons.GetUnitBase("RetainerSell") != null)
            {
                queue.Abort("manual price adjustment detected".Loc());
                return;
            }

            if (AutoRetainerBridge.IsBusy)
            {
                queue.Abort("AutoRetainer became busy".Loc());
                return;
            }

            queue.Update();
        }

        private TickTaskResult TickJob(DelistJob job)
        {
            var now = DateTime.UtcNow;

            switch (job.Phase)
            {
                case DelistPhase.Fire:
                {
                    var inventoryManager = InventoryManager.Instance();
                    if (inventoryManager == null)
                        return TickTaskResult.Continue; // 看門狗兜底

                    var slot = FindFirstListedSlot(inventoryManager, aboveUnitPrice, skipItemsThisRun, out var slotIndex);
                    if (slot == null)
                    {
                        // 已經沒有**該下架**的掛單了：比開始時預期的少（別人買走、或本來就估多了；
                        // 有門檻時也可能是剩下的都在門檻以下）。這不是失敗，直接收工。
                        return TickTaskResult.Done;
                    }

                    if ((now - lastMove).TotalMilliseconds < MoveThrottleMs)
                        return TickTaskResult.Continue;

                    job.Slot = slotIndex;
                    job.ItemId = slot->ItemId;
                    job.Name = DescribeItem(slot);
                    CurrentItemName = job.Name;

                    var quantity = (uint)Math.Max(1, slot->Quantity);
                    job.Hq = (slot->Flags & InventoryItem.ItemFlags.HighQuality) != 0;
                    job.Quantity = (int)quantity;

                    if (!IsItemDataLoaded(job.ItemId))
                    {
                        LeaveForDataNotLoaded(job, "gate");
                        return TickTaskResult.Done;
                    }

                    // ⚠️ 兩支函式**不能**互相退回：目的地是使用者的設定，撞牆時如實
                    // 停手／回報，絕不靜默改送到另一個容器（那會把東西放到使用者沒
                    // 預期的地方，而且事後很難查）。
                    var result = toRetainerInventory
                        ? inventoryManager->MoveFromRetainerMarketToRetainerInventory(
                            InventoryType.RetainerMarket, (ushort)slotIndex, quantity)
                        : inventoryManager->MoveFromRetainerMarketToPlayerInventory(
                            InventoryType.RetainerMarket, (ushort)slotIndex, quantity);
                    lastMove = now;
                    Log.Information(
                        $"[Marketbuddy] BatchDelist: slot {slotIndex} ({job.Name}) qty {quantity} -> " +
                        $"{(toRetainerInventory ? "retainer inventory" : "player inventory")}, move returned {result}");

                    if (IsLeftListedResult(result))
                    {
                        LeaveForDataNotLoaded(job, "rc");
                        return TickTaskResult.Done;
                    }

                    if (result != MoveOk)
                    {
                        switch (ClassifyMoveRefusal(result))
                        {
                            case MoveRefusal.StopForSpace:
                                // 🔑 目的地滿了**不是失敗**，是這個功能預期中的正常結束
                                // （收回背包時尤其如此：140 格裝不下最多 180 件，跑不完是常態）。
                                // 刻意**不**走 Fail()：那一件根本沒被動到，還好好掛在市場上，
                                // 把它算成「失敗」會讓使用者以為東西出事了。
                                // 整輪停在這裡，剩下的掛單原封不動留著等下一次。
                                StoppedForSpace = true;
                                queue.Abort(DestinationFullReason(toRetainerInventory));
                                return TickTaskResult.Continue; // Abort 已經清空佇列

                            case MoveRefusal.StopForState:
                                // 刻意不自動等狀態解除再續跑（市場自動化紅線）：停下、講清楚，由使用者再按一次。
                                Fail(job, DescribeMoveError(result, toRetainerInventory));
                                queue.Abort("your character's current state does not allow this right now (the game usually shows why) - every remaining item would be refused the same way, so the batch stopped here; they are still listed".Loc());
                                return TickTaskResult.Continue;

                            default:
                                // 🔴 有明確原因的失敗，只影響這件：記成失敗、這一輪跳過同款，繼續下一件。
                                // ⚠️ 目的地要傳進去：0x19／0x1C 兩支的主詞不同（見常數區）。
                                skipItemsThisRun.Add(job.ItemId);
                                Fail(job, DescribeMoveError(result, toRetainerInventory));
                                return TickTaskResult.Done;
                        }
                    }

                    job.FiredAt = now;
                    job.Phase = DelistPhase.WaitAck;
                    return TickTaskResult.Continue;
                }

                case DelistPhase.WaitAck:
                {
                    var inventoryManager = InventoryManager.Instance();
                    if (inventoryManager == null)
                        return TickTaskResult.Continue;

                    var slot = inventoryManager->GetInventorySlot(InventoryType.RetainerMarket, job.Slot);
                    if (slot == null || slot->ItemId != job.ItemId)
                    {
                        // 那一格已經不是原本那件道具了 = 伺服器收下並執行了。
                        // 記進「我方下架」的短期帳：僱員銷售紀錄靠它把這一格的消失跟真正的
                        // 賣出分開（見 RetainerDelistLedger）。
                        RetainerDelistLedger.Note(BatchReprice.ActiveRetainerId(), job.ItemId,
                            job.Hq, job.Quantity);
                        ProcessedSlots++;
                        DelistedCount++;
                        ChatGui.Print((toRetainerInventory
                                ? "[Marketbuddy] ??: delisted into the retainer's inventory"
                                : "[Marketbuddy] ??: delisted into your bags")
                            .Loc(job.Name));
                        return TickTaskResult.Done;
                    }

                    if ((now - job.FiredAt).TotalMilliseconds <= MoveAckTimeoutMs)
                        return TickTaskResult.Continue;

                    // 🔴 送出去了但那一格沒動。原因可能是伺服器拒絕、封包掉了、或連線異常；
                    // 我們分不出來，就照實說分不出來，並且停手——同樣的事很可能會一直發生，
                    // 繼續往下丟只會讓使用者更難分辨到底成功了幾件。
                    var reason = "the server did not confirm the delist in time".Loc();
                    Fail(job, reason);
                    queue.Abort(reason);
                    return TickTaskResult.Continue;
                }

                default:
                    return TickTaskResult.AbortQueue;
            }
        }

        private void Fail(DelistJob job, string reason)
        {
            ProcessedSlots++;
            FailedCount++;
            Log.Warning($"BatchDelist: slot {job.Slot} ({job.Name}) failed: {reason}");
            ChatGui.PrintError("[Marketbuddy] ??: failed - ??".Loc(job.Name, reason));
        }

        /// <summary>
        /// 這件沒有送出、仍在市場上：只講原因並在這一輪跳過同款，**不等待、不重試**（市場自動化紅線）。
        /// 刻意不算進 <see cref="SkippedCount"/>：那個數字專指單價門檻留下的件數，收工訊息照它講門檻。
        /// </summary>
        private void LeaveForDataNotLoaded(DelistJob job, string via)
        {
            skipItemsThisRun.Add(job.ItemId);
            DataNotLoadedCount++;
            ProcessedSlots++;
            Log.Information(
                $"[MBDIAG] DELIST-DATA-NOT-LOADED engine=delist via={via} item={job.ItemId} slot={job.Slot} " +
                $"sinceBatchMs={(DateTime.UtcNow - startedAt).TotalMilliseconds:F0} sinceTerritoryMs={MsSinceTerritoryChange:F0}");
            ChatGui.Print("[Marketbuddy] ??: skipped - ??".Loc(job.Name,
                DescribeMoveError(MoveErrItemDataNotLoaded, toRetainerInventory)));
        }

        /// <summary>收工／停下時補一行「資料未載入略過幾件」；0 件不印。</summary>
        private void PrintDataNotLoadedSummary()
        {
            if (DataNotLoadedCount > 0)
                ChatGui.Print("[Marketbuddy] ?? listing(s) skipped because the game had not loaded the item data yet - still listed; wait a few seconds and run it again."
                    .Loc(DataNotLoadedCount));
        }

        /// <summary>
        /// 「目的地滿了」的說法。
        /// 🔑 刻意直接轉呼 <see cref="DescribeMoveError"/> 的 0x19 分支：停手原因與錯誤
        /// 字串共用**同一份來源**，措辭才不可能分岔成兩套。
        /// </summary>
        internal static string DestinationFullReason(bool toRetainerInventory)
            => DescribeMoveError(MoveErrNoSpace, toRetainerInventory);

        /// <summary>
        /// 把取回函式的回傳碼翻成一句人看得懂的原因。<see cref="BatchReprice.DelistSlot"/> 共用同一份。
        /// ⚠️ **必須知道目的地**：兩支取回函式的回傳碼數值相同，但 0x19／0x1C 的**主詞不同**
        /// （遊戲自己印的 LogMessage 就分成兩套）。
        /// </summary>
        /// <param name="toRetainerInventory">true = 收到僱員物品欄；false = 收到玩家背包。</param>
        internal static string DescribeMoveError(int result, bool toRetainerInventory) => result switch
        {
            MoveErrNoSpace => toRetainerInventory
                ? "retainer inventory is full, cannot delist".Loc()
                : "your inventory is full, cannot delist".Loc(),
            MoveErrUniqueAlreadyHeld => toRetainerInventory
                ? "the retainer already holds this unique item".Loc()
                : "you already hold this unique item".Loc(),
            MoveErrNotAllowedNow => "the game refused the delist right now".Loc(),
            MoveErrNoSourceSlot => "the market slot was already empty".Loc(),
            MoveErrItemDataNotLoaded =>
                "the game has not loaded this item's data yet at this moment - this one was not touched and is still listed; wait a few seconds and run it again".Loc(),
            _ => "the delist was rejected (code ??)".Loc(result),
        };

        /// <summary>
        /// 這名僱員目前還剩幾件**這一輪會處理的**掛單（每次都重新數，不留狀態）。
        /// ⚠️ <paramref name="aboveUnitPrice"/> 要跟著門檻走，不能永遠數全部：
        /// 這個數字出現在「清出空間再按一次就接著跑」那句話裡，所以它必須是「還剩幾件
        /// **會被下架**」而不是「還剩幾件掛著」。被門檻留下來的那些再按幾次都不會動，
        /// 把它們算進去等於叫使用者去追一個永遠追不完的數字。門檻 0 時兩者相同。
        /// </summary>
        internal static int CountRemainingListed(int aboveUnitPrice)
        {
            var inventoryManager = InventoryManager.Instance();
            return inventoryManager == null ? 0 : CountListedSlots(inventoryManager, aboveUnitPrice);
        }

        /// <summary>
        /// 這一輪佔掉了**目的地容器**幾格；量不到就回 null，**不編數字**。
        /// 開跑與收工兩次都用 <see cref="CountFreeDestinationSlots"/> 數同一個容器，
        /// 所以兩端一定對得起來。
        /// </summary>
        private int? DestinationSlotsUsed()
        {
            var inventoryManager = InventoryManager.Instance();
            if (inventoryManager == null)
                return null;
            var used = freeDestinationSlotsAtStart - CountFreeDestinationSlots(inventoryManager);
            return used < 0 ? null : used;
        }

        /// <summary>目的地容器目前的空格數：背包用遊戲自己的計數，僱員則逐頁數。</summary>
        private int CountFreeDestinationSlots(InventoryManager* inventoryManager)
            => toRetainerInventory
                ? CountFreeRetainerInventorySlots(inventoryManager)
                : (int)inventoryManager->GetEmptySlotsInBag();

        /// <summary>
        /// 目前這名僱員物品欄的空格數。
        /// ⚠️ 只數 <c>IsLoaded</c> 的頁：沒載入的頁我們**看不到內容**，把它當成「全空」
        /// 會憑空多報幾十格。⚠️ 這個數字跟背包那個一樣**只拿來顯示，不當閘門**——
        /// 它不會算「併進既有堆疊」，所以是個會低估的下界；權威永遠是取回函式的回傳碼。
        /// </summary>
        private static int CountFreeRetainerInventorySlots(InventoryManager* inventoryManager)
        {
            var free = 0;
            for (var type = InventoryType.RetainerPage1; type <= InventoryType.RetainerPage7; type++)
            {
                var container = inventoryManager->GetInventoryContainer(type);
                if (container == null || !container->IsLoaded)
                    continue;
                for (var i = 0; i < container->Size; i++)
                {
                    var slot = inventoryManager->GetInventorySlot(type, i);
                    if (slot != null && slot->ItemId == 0)
                        free++;
                }
            }

            return free;
        }

        /// <summary>
        /// 這一格的掛單過不過得了單價門檻。
        /// 🔑 <paramref name="aboveUnitPrice"/> &lt;= 0（預設）時**立刻回 true 且完全不查價**，
        /// 所以停用門檻時不多做任何原生呼叫。
        /// ⚠️ 查不到價（回 0）時回 false ＝ **留著不動**。這是刻意挑的失敗方向：
        /// 少下架一件，使用者再按一次就好；錯下架一件，他得重新上架，而且中間那段時間
        /// 東西不在市場上賣。「不確定就不要動」在這裡是唯一安全的預設。
        /// </summary>
        private static bool PassesPriceFilter(InventoryManager* inventoryManager, int slotIndex, int aboveUnitPrice)
        {
            if (aboveUnitPrice <= 0)
                return true;
            return RetainerMarketPrice.TryGet(inventoryManager, slotIndex, out var price) && price > (ulong)aboveUnitPrice;
        }

        /// <summary>
        /// 目前市場容器裡第一個**該下架**的格子（每次都重新找，見 <see cref="DelistJob"/> 的說明）。
        /// 🔴 有門檻時**必須跳過**不合格的格子繼續往後找，不能只看第一個有東西的格子：
        /// 被門檻留下來的那一格會一直待在那裡，只看第一格的話整輪會卡在它身上重試到看門狗。
        /// </summary>
        private static InventoryItem* FindFirstListedSlot(InventoryManager* inventoryManager, int aboveUnitPrice,
            HashSet<uint> excludedItems, out short slotIndex)
        {
            slotIndex = -1;
            var container = inventoryManager->GetInventoryContainer(InventoryType.RetainerMarket);
            if (container == null || !container->IsLoaded)
                return null;

            var slotCount = Math.Min((int)container->Size, MaxMarketSlots);
            for (var i = 0; i < slotCount; i++)
            {
                var slot = inventoryManager->GetInventorySlot(InventoryType.RetainerMarket, i);
                if (slot == null || slot->ItemId == 0)
                    continue;
                if (excludedItems.Contains(slot->ItemId) || RetainerMarketPrice.IsOnMannequin(inventoryManager, i))
                    continue;
                if (!PassesPriceFilter(inventoryManager, i, aboveUnitPrice))
                    continue;
                slotIndex = (short)i;
                return slot;
            }

            return null;
        }

        private static int CountMannequinSlots(InventoryManager* inventoryManager)
        {
            var count = 0;
            for (var i = 0; i < MaxMarketSlots; i++)
            {
                var slot = inventoryManager->GetInventorySlot(InventoryType.RetainerMarket, i);
                if (slot != null && slot->ItemId != 0 && RetainerMarketPrice.IsOnMannequin(inventoryManager, i))
                    count++;
            }

            return count;
        }

        /// <summary>
        /// 市場容器裡有幾件掛單（服裝模特上的不算，這個引擎不碰它們）。<paramref name="aboveUnitPrice"/> 傳 0 = 全部都數，
        /// 傳 &gt;0 則只數單價高於它的。
        /// </summary>
        private static int CountListedSlots(InventoryManager* inventoryManager, int aboveUnitPrice)
        {
            var container = inventoryManager->GetInventoryContainer(InventoryType.RetainerMarket);
            if (container == null || !container->IsLoaded)
                return 0;

            var count = 0;
            var slotCount = Math.Min((int)container->Size, MaxMarketSlots);
            for (var i = 0; i < slotCount; i++)
            {
                var slot = inventoryManager->GetInventorySlot(InventoryType.RetainerMarket, i);
                if (slot != null && slot->ItemId != 0 && !RetainerMarketPrice.IsOnMannequin(inventoryManager, i)
                    && PassesPriceFilter(inventoryManager, i, aboveUnitPrice))
                    count++;
            }

            return count;
        }

        private static string DescribeItem(InventoryItem* slot)
        {
            var itemSheet = DataManager.GetExcelSheet<Item>();
            var name = $"#{slot->ItemId}";
            if (itemSheet.TryGetRow(slot->ItemId, out var row))
                name = row.Name.ExtractText();
            if ((slot->Flags & InventoryItem.ItemFlags.HighQuality) != 0)
                name += $" {(char)SeIconChar.HighQuality}";
            return name;
        }

        private void OnQueueAborted(string reason)
        {
            ReleaseSuppressionIfHeld();
            CurrentItemName = string.Empty;

            // 🔑 「目的地滿了」與「出錯了」**必須長得不一樣**。
            // 前者是預期中的正常結束：用一般訊息（不是紅字錯誤）、講清楚進度與剩餘量、並且明說再按一次就會接著跑。
            // ⚠️ 但**兩條路徑都要發 BatchAborted**：巡迴是靠這個事件才知道要整個停下來。
            // 少發的話，巡迴會把這名僱員當成正常跑完、接著去下一個——而背包還是滿的，
            // 於是每個僱員都白跑一趟。單僱員直接跑時沒有訂閱者，發了也不會有副作用。
            if (StoppedForSpace)
            {
                // ⚠️ 講對是哪個容器滿了：使用者要去清的地方不一樣（背包 vs 這名僱員的
                // 物品欄），講錯等於叫他去整理一個根本沒滿的容器。
                ChatGui.Print((toRetainerInventory
                        ? "[Marketbuddy] This retainer's inventory is full - stopped here, this is not an error. ?? delisted, ?? still listed on this retainer. Make room in that retainer's inventory and press the button again to carry on."
                        : "[Marketbuddy] Bags are full - stopped here, this is not an error. ?? delisted, ?? still listed on this retainer. Free up space and press the button again to carry on.")
                    .Loc(DelistedCount, CountRemainingListed(aboveUnitPrice)));
            }
            else
            {
                ChatGui.PrintError("[Marketbuddy] Delist stopped: ?? (?? delisted, ?? failed)"
                    .Loc(reason, DelistedCount, FailedCount));
                if (AutoRetainerBridge.IsBusy)
                {
                    AutoRetainerBridge.ArmAvailabilityNotice();
                    ChatGui.Print("[Marketbuddy] Wait for AutoRetainer to finish, then press the button again.".Loc());
                }
            }

            PrintDataNotLoadedSummary();
            BatchAborted?.Invoke(reason);
        }

        private void OnQueueCompleted()
        {
            ReleaseSuppressionIfHeld();
            CurrentItemName = string.Empty;

            // 🔑 「佔掉幾格」在收回**玩家背包**時不只是副作用，而是這個功能的**產出**：
            // 使用者要的就是把散在各個僱員身上的同款道具併成堆疊，而「下架 N 件只佔掉 M 格」正是合併真的發生了的證據。
            // ⚠️ 收回**僱員自己的物品欄**時這個意義不成立：每名僱員的物品欄各自獨立，
            // 跨僱員合併根本不可能發生，所以那邊只講一句中性的「佔用 N 格」，不暗示一件不會發生的事。
            var used = DestinationSlotsUsed();
            ChatGui.Print(used is null
                ? "[Marketbuddy] Delist finished: ?? delisted, ?? failed".Loc(DelistedCount, FailedCount)
                : (toRetainerInventory
                        ? "[Marketbuddy] Delist finished: ?? delisted, ?? failed (?? retainer inventory slot(s) used)"
                        : "[Marketbuddy] Delist finished: ?? delisted, ?? failed (?? bag slot(s) used)")
                    .Loc(DelistedCount, FailedCount, used.Value));

            // ⚠️ 收工時再講一次「留了幾件」：使用者回頭看僱員身上還有東西時，
            // 要能在同一段訊息裡看到那是門檻擋的、不是漏掉的。門檻停用時不會出現。
            if (SkippedCount > 0)
                ChatGui.Print("[Marketbuddy] ?? listing(s) kept: unit price not above ?? gil."
                    .Loc(SkippedCount, aboveUnitPrice.ToString("N0")));
            PrintDataNotLoadedSummary();
        }
    }
}
