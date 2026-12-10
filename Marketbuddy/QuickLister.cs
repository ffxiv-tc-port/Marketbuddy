using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.GamePad;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Game.Text;
using Dalamud.Hooking;
using Dalamud.Memory;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using Marketbuddy.Common;
using static Marketbuddy.Common.Dalamud;
using CSFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;
using ValueType = FFXIVClientStructs.FFXIV.Component.GUI.ValueType;

namespace Marketbuddy
{
    /// <summary>
    /// <see cref="QuickLister.OpenAndSelectVendorSell"/> 與 <see cref="QuickLister.OpenAndSelectPutUpForSale"/> 的結果。
    /// 只有 <see cref="Fired"/> 代表真的選了一項。
    /// </summary>
    internal enum VendorSellMenuResult
    {
        /// <summary>選單開了，但本外掛的 detour 沒有被呼叫到：什麼都沒選。</summary>
        NotCalled,
        Fired,
        SlotMismatch,
        MenuUnavailable,
        EntryMissing,
        EntryDisabled,
        NotSent,

        /// <summary>原生端這次沒有重建選單（agent 記的目標格不是這一格），選單內容是上一次的：什麼都沒選。</summary>
        MenuStale,
    }

    /// <summary>批次上架交給快速上架管線的那一件，最後怎麼了。</summary>
    internal enum BatchListingState
    {
        /// <summary>出現在市場格（<see cref="BatchListingOutcome.MarketSlot"/>）。價格由呼叫端自己核對。</summary>
        Listed,

        /// <summary>選了到市場出售，上架視窗卻沒在時限內開（遊戲拒絕了這一件）。</summary>
        WindowNotOpened,

        /// <summary>上架視窗開了但填價／按確認失敗，視窗留給使用者。</summary>
        FillFailed,

        /// <summary>按了確認，時限內市場格沒出現：不知道上架了沒有。</summary>
        ConfirmUnclear,

        /// <summary>確認前換了僱員。</summary>
        LeftRetainer,

        /// <summary>延後確認被放棄、視窗交給使用者（或使用者自己按了確認）。</summary>
        HandedToUser,
    }

    internal readonly record struct BatchListingOutcome(long Token, BatchListingState State, short MarketSlot, DateTime AtUtc);

    /// <summary>
    /// Native quick listing: while a configurable key is held and the retainer
    /// sell list is open, right-clicking a sellable item automatically picks
    /// the "Put up for sale" context menu entry (Addon sheet row 99 - no
    /// hardcoded strings).
    /// Strictly manual: one item per key-held right-click,
    /// nothing scans the inventory.
    /// </summary>
    internal sealed unsafe class QuickLister : IDisposable
    {
        private const int PendingTimeoutMs = QuickListAckTiming.MenuToWindowMs;       // menu jump -> RetainerSell must open within this

        /// <summary>
        /// 引擎必須在這麼久之內接手這一格。
        /// 🔑 這段時間<b>只在真的有機會推進時才倒數</b>：被我們自己合法佔用引擎而擋住的時間不算，不然道具會被靜默丟掉、永久留在 999999999。
        /// </summary>
        private const int RepriceQueueTimeoutMs = 30000;

        /// <summary>
        /// 不管被什麼擋住都算數的硬上限。軟期限會被暫停，所以需要一個逃生口，
        /// 免得「真的永遠不會好」的情況變成無限等待。設得比軟期限寬很多，
        /// 因為正常情況下根本碰不到它（巡迴自己的看門狗是 600 秒）。
        /// </summary>
        private const int RepriceQueueHardCapMs = 15 * 60 * 1000;

        /// <summary>Key codes offered in the settings combo (VirtualKey values; 0 = disabled).</summary>
        public static readonly int[] SelectableKeyCodes = [0, 0x10 /* SHIFT */, 0x11 /* CTRL */, 0x12 /* ALT */];

        private static readonly VirtualKey[] ModifierGroups = [VirtualKey.SHIFT, VirtualKey.CONTROL, VirtualKey.MENU];

        /// <summary>Shift／Ctrl／Alt（含左右鍵）歸到通用鍵碼；其他鍵回 0。</summary>
        private static int ModifierGroup(int vk) => vk switch
        {
            0x10 or 0xA0 or 0xA1 => 0x10,
            0x11 or 0xA2 or 0xA3 => 0x11,
            0x12 or 0xA4 or 0xA5 => 0x12,
            _ => 0,
        };

        /// <summary>Shift／Ctrl／Alt 中，<paramref name="ownKeyCode"/> 那一組以外的有沒有按著。</summary>
        private static bool OtherModifierHeld(int ownKeyCode)
        {
            var own = ModifierGroup(ownKeyCode);
            foreach (var group in ModifierGroups)
            {
                if ((int)group != own && Keys[group])
                    return true;
            }

            return false;
        }

        private static readonly InventoryType[] CanSellFrom =
        [
            InventoryType.Inventory1,
            InventoryType.Inventory2,
            InventoryType.Inventory3,
            InventoryType.Inventory4,
            InventoryType.ArmoryMainHand,
            InventoryType.ArmoryHead,
            InventoryType.ArmoryBody,
            InventoryType.ArmoryHands,
            InventoryType.ArmoryLegs,
            InventoryType.ArmoryFeets,
            InventoryType.ArmoryEar,
            InventoryType.ArmoryNeck,
            InventoryType.ArmoryWrist,
            InventoryType.ArmoryRings,
            InventoryType.ArmoryOffHand,
            InventoryType.RetainerPage1,
            InventoryType.RetainerPage2,
            InventoryType.RetainerPage3,
            InventoryType.RetainerPage4,
            InventoryType.RetainerPage5,
            InventoryType.RetainerPage6,
            InventoryType.RetainerPage7,
        ];

        private delegate void OpenForItemSlotDelegate(AgentInventoryContext* agent, InventoryType inventoryType, int slot, int a4, uint addonId);

        private sealed class ListingWatch
        {
            public required uint ItemId;
            public required string Name;

            /// <summary>確認前每一格的道具 id。只排除「確認前就是這件道具」的格：別的道具被引擎下架空出來的格，新上架的會補進去。</summary>
            public required Dictionary<short, uint> PreListingItems;

            /// <summary>已經在聊天講過「還在確認」；每筆只講一次。</summary>
            public bool SlowNoticeSent;

            /// <summary>掛在哪一名僱員身上。市場容器是「目前這名僱員的」，換人之後同一個索引指的是別的東西。</summary>
            public required ulong RetainerId;

            public required ListingSource Source;
            public required DateTime CreatedAt;

            /// <summary>false＝延後確認期間視窗被關掉、我們沒按確認；只等使用者自己按確認的那種結果，不擋下一筆。</summary>
            public bool Sent = true;

            /// <summary>false＝批次上架那一件：已經照算好的價上架，配到市場格後不交給引擎定價。</summary>
            public bool NeedsReprice = true;

            /// <summary>批次上架的識別；0＝一般快速上架。</summary>
            public long BatchToken;
        }

        /// <summary>上架視窗已開、確認延後到更早那筆上架出現在市場格。同時只會有一筆（遊戲只有一扇上架視窗）。</summary>
        private sealed class DeferredConfirm
        {
            public required PendingMenuSelect Pending;

            /// <summary>只做等值比較，不解參考。</summary>
            public required nint Addon;

            public required DateTime Since;
            public required ulong RetainerId;
            public required Dictionary<short, uint> PreListingItems;
            public required string WaitingFor;
        }

        private sealed class PendingReprice
        {
            public required short Slot;
            public required string Name;
            public required uint ItemId;

            /// <summary>
            /// 軟期限：**只在真的有機會推進時才倒數**（被我們自己的巡迴／引擎佔用時會往後推）。
            /// </summary>
            public required DateTime Deadline;

            /// <summary>
            /// 硬期限：不管被什麼擋住都算數的逃生口，避免軟期限被無限延後變成永遠等待。
            /// </summary>
            public required DateTime HardDeadline;

            /// <summary>
            /// 這名僱員的 ID。🔴 沒有它的話，使用者離開後換到另一名僱員時，
            /// 這個 Slot 索引指的會是**別人的**市場格子，於是去改到不相干的道具。
            /// </summary>
            public required ulong RetainerId;

            /// <summary>最後一次被擋住的原因，放棄時要講給使用者聽。</summary>
            public string LastBlock = string.Empty;
        }

        private sealed class PendingMenuSelect
        {
            public required uint ItemId;
            public required string Name;
            /// <summary>道具表的 Name／Singular 正規化後的候選；空陣列＝查不到表，任何上架視窗都配。</summary>
            public required string[] NameCandidates;
            public required DateTime Deadline;
            public required ListingSource Source;

            /// <summary>要填的價；null＝上限價（一般快速上架，之後交給引擎定價）。</summary>
            public uint? Price;

            /// <summary>批次上架的識別；0＝一般快速上架。</summary>
            public long BatchToken;
        }

        private readonly Hook<OpenForItemSlotDelegate> hook;
        private readonly MarketGuiEventHandler gui;
        private readonly BatchReprice engine;
        private readonly MultiRetainerTour tour;
        private readonly string putUpForSaleText; // Addon sheet row 99
        private readonly string retainerSellText; // Addon sheet row 5480

        private sealed class MenuArm
        {
            public required InventoryType Type { get; init; }
            public required int Slot { get; init; }
            public required VendorSellKey Key { get; init; }
            public required int Quantity { get; init; }

            /// <summary>要選的那一項（Addon 表文字）。</summary>
            public required string EntryText { get; init; }

            /// <summary>非 0＝批次上架：送出選取之前先排好帶這個 token 與 <see cref="Price"/> 的待處理項。</summary>
            public long BatchToken { get; init; }

            public uint Price { get; init; }
            public VendorSellMenuResult Result = VendorSellMenuResult.NotCalled;
            public string MenuDump = string.Empty;
        }

        /// <summary>
        /// 只在 <see cref="OpenAndSelectVendorSell"/>／<see cref="OpenAndSelectPutUpForSale"/> 同步呼叫開選單的那一小段期間不為 null。
        /// 不為 null 時 detour 只選它指名的那一項，快速上架整條不碰。
        /// </summary>
        private MenuArm? menuArm;

        private readonly Dictionary<long, BatchListingOutcome> batchOutcomes = new();

        /// <summary>批次上架按了確認、還沒關的那扇上架視窗；只做等值比較。</summary>
        private nint batchSellWindow;

        /// <summary>批次上架；建構後注入。沒有 arm 的右鍵選單在它跑的時候出現＝使用者或別的插件介入。</summary>
        internal BatchLister? BatchLister { get; set; }

        /// <summary>賣給商店；建構後注入。上架成功時只叫它把同一格從清單拿掉。</summary>
        internal VendorSeller? VendorSeller { get; set; }

        // Every quick-list still waiting for its menu-jump to open a RetainerSell
        // window. A list (not a single pending slot) so a fast burst of right-clicks
        // never has one selection clobber another before its window has opened;
        // each entry is matched to whichever RetainerSell instance shows its item
        // name and expires on its own if that never happens.
        private readonly List<PendingMenuSelect> pendingMenuSelects = [];

        // RetainerSell windows that are open because of our own automation (filled +
        // confirmed and waiting for the native close, or handed to the player after a
        // deferred confirm was abandoned) - as opposed to a genuine manual price adjustment.
        // BatchReprice reads IsCapListingInFlight to tell the two apart.
        private readonly SellWindowOwnership ownedSellWindows = new();

        // Listings confirmed at the cap that we are waiting to see land in a
        // market slot, plus slots waiting for their single-slot engine run.
        private readonly List<ListingWatch> watches = [];

        /// <summary>這一幀認領成功的一般上架；幀尾用來清掉同一格的重按。</summary>
        private readonly List<ListingWatch> claimedThisPump = [];
        private readonly List<PendingReprice> repriceQueue = [];
        private readonly HashSet<short> claimedSlots = [];

        /// <summary>認領過的市場格：只要那一格還是這件道具就一直佔著，引擎接手之後也不放，免得同一筆被認領兩次。</summary>
        private readonly Dictionary<short, MatchedListing> matchedSlots = [];
        private uint[] marketItemsScratch = new uint[32];

        /// <summary>
        /// 最近認領成功的來源格。逾時的那一筆若同一格背包在它前後已有一筆上架成功，就是重按，不是上架失敗。
        /// </summary>
        private readonly List<SourceMatch> recentSourceMatches = [];

        private const int DuplicatePressWindowMs = 10000;

        private DeferredConfirm? deferredConfirm;

        /// <summary>被選單守衛擋下、等著在同一份選單上補選一次的那一件；同時最多一件（新的擋下取代舊的）。</summary>
        private sealed class GuardReplay
        {
            public required ReplaySlot Slot;
            public required string Name;
            public required DateTime BlockedAt;

            /// <summary>使用者那一次右鍵開出的選單；只做等值比較，不解參考。</summary>
            public required nint MenuAddress;
        }

        private GuardReplay? guardReplay;
        private InFlightListing[] gateScratch = new InFlightListing[8];
        private InFlightWatch[] watchScratch = new InFlightWatch[8];

        private bool suppressionHeld;

        // 最近一次 RetainerSell PostSetup 的樣子，只給選單逾時那行診斷用。
        private DateTime lastSellSetupAt = DateTime.MinValue;
        private string lastSellSetupShown = string.Empty;
        private bool lastSellSetupMatched;

        private Configuration conf => Configuration.GetOrLoad();

        /// <summary>True while at least one quick-list menu-jump is waiting for its RetainerSell window to open.</summary>
        public bool IsQuickListPending => pendingMenuSelects.Count > 0;

        /// <summary>
        /// True while a RetainerSell window open right now is our own doing
        /// (menu-jump pending, or filled+confirmed and not yet closed) rather
        /// than the player manually adjusting a price. See <see cref="ownedSellWindows"/>.
        /// </summary>
        public bool IsCapListingInFlight => IsQuickListPending || ownedSellWindows.AnyOpen || deferredConfirm != null;

        /// <summary>同 <see cref="IsCapListingInFlight"/>：語意是「快速上架（含批次上架）自己的上架視窗」，不只上限價那種。</summary>
        public bool IsOwnListingInFlight => IsCapListingInFlight;

        /// <summary>這扇上架視窗是快速上架開的（按了確認、延後中、或放棄後交給使用者）。只做位址等值比較。</summary>
        public bool OwnsSellWindow(nint addon) => ownedSellWindows.Owns(addon, deferredConfirm?.Addon ?? 0);

        /// <summary>Total items anywhere in the quick-list pipeline right now - surfaced in the overlay UI.</summary>
        public int PendingCount => pendingMenuSelects.Count + (deferredConfirm != null ? 1 : 0) + watches.Count + repriceQueue.Count;

        /// <summary>True while any stage of a quick listing is still in flight.</summary>
        private bool HasWorkInFlight => IsQuickListPending || ownedSellWindows.AnyOpen || deferredConfirm != null ||
                                        watches.Count > 0 || repriceQueue.Count > 0;

        private void AcquireSuppression()
        {
            if (suppressionHeld)
                return;
            suppressionHeld = true;
            AutoRetainerBridge.AcquireSuppression("quick listing");
        }

        private void ReleaseSuppressionIfHeld()
        {
            if (!suppressionHeld)
                return;
            suppressionHeld = false;
            AutoRetainerBridge.ReleaseSuppression();
        }

        /// <summary>
        /// Releases our suppression as soon as nothing is in flight any more.
        /// The engine holds its own reference while it reprices, so the
        /// hand-off never leaves a gap.
        /// </summary>
        private void UpdateSuppression()
        {
            if (suppressionHeld && !HasWorkInFlight && !engine.IsRunning)
                ReleaseSuppressionIfHeld();
        }

        /// <summary>false＝ClientStructs 沒解出右鍵選單函式的位址：不可建構本類別（建構子會在掛 hook 時擲）。</summary>
        internal static bool HookTargetResolved => AgentInventoryContext.Addresses.OpenForItemSlot.Value != 0;

        public QuickLister(MarketGuiEventHandler gui, BatchReprice engine, MultiRetainerTour tour)
        {
            this.gui = gui;
            this.engine = engine;
            this.tour = tour;

            var addonSheet = DataManager.GetExcelSheet<Addon>();
            putUpForSaleText = addonSheet != null && addonSheet.TryGetRow(99, out var row)
                ? row.Text.ExtractText()
                : string.Empty;
            retainerSellText = addonSheet != null && addonSheet.TryGetRow(5480, out var sellRow)
                ? sellRow.Text.ExtractText()
                : string.Empty;

            hook = Hook.HookFromAddress<OpenForItemSlotDelegate>(
                AgentInventoryContext.Addresses.OpenForItemSlot.Value, OpenForItemSlotDetour);
            hook.Enable();

            AddonLifecycle.RegisterListener(AddonEvent.PostSetup, "RetainerSell", OnRetainerSellSetup);
            AddonLifecycle.RegisterListener(AddonEvent.PreFinalize, "RetainerSell", OnRetainerSellFinalize);
            AddonLifecycle.RegisterListener(AddonEvent.PreReceiveEvent, "RetainerSell", OnRetainerSellReceiveEvent);
            Framework.Update += OnFrameworkUpdate;
        }

        public void Dispose()
        {
            Framework.Update -= OnFrameworkUpdate;
            AddonLifecycle.UnregisterListener(AddonEvent.PreReceiveEvent, "RetainerSell", OnRetainerSellReceiveEvent);
            AddonLifecycle.UnregisterListener(AddonEvent.PreFinalize, "RetainerSell", OnRetainerSellFinalize);
            AddonLifecycle.UnregisterListener(AddonEvent.PostSetup, "RetainerSell", OnRetainerSellSetup);
            hook.Dispose();
            ReleaseSuppressionIfHeld();
        }

        private void OpenForItemSlotDetour(AgentInventoryContext* agent, InventoryType inventoryType, int slot, int a4, uint addonId)
        {
            hook.OriginalDisposeSafe(agent, inventoryType, slot, a4, addonId);
            try
            {
                HandleContextMenuOpened(agent, inventoryType, slot);
            }
            catch (Exception e)
            {
                Log.Error(e, "QuickLister: error while handling inventory context menu");
            }
        }

        private void HandleContextMenuOpened(AgentInventoryContext* agent, InventoryType inventoryType, int slot)
        {
            if (menuArm is { } arm)
            {
                HandleArmedMenu(arm, agent, inventoryType, slot);
                return;
            }

            // 遊戲裡這支函式唯一的原生呼叫者是 UI 的右鍵處理：沒有 arm 就是使用者右鍵或別的插件，批次一律讓開。
            if (BatchLister is { IsRunning: true } lister)
            {
                lister.StopByUser("a right-click menu was opened on an item".Loc(), $"{inventoryType}#{slot}");
                return;
            }

            if (conf.QuickListKeyCode == 0 || putUpForSaleText.Length == 0)
                return;
            // 🔴 CSFramework.Instance() 是 [StaticAddress(..., isPointer: true)]:產生器讀
            //    「指標的位址」再解參考一層,所以它會回 null,特徵碼失配時則會擲。
            //    裸解參考 null 原生指標是 AccessViolationException,try/catch 攔不到 ⇒ 只能事前判空。
            //    這裡是 hook detour 內的處理常式,取不到就當成「不快速上架」(fail-closed),
            //    使用者按鍵時無事發生而不是崩潰。
            var csFramework = CSFramework.Instance();
            if (csFramework == null || csFramework->WindowInactive)
                return;
            if (!Keys[(VirtualKey)conf.QuickListKeyCode])
                return;
            // AutoRetainer 快捷出售與 TCToolbox 轉移也在同一支開選單函式上、用修飾鍵觸發；兩邊同時選會打在關閉中的選單上。
            // ⇒ 同時還按著 Shift／Ctrl／Alt 中其他的（不算自己那一組）就不快速上架。
            if (OtherModifierHeld(conf.QuickListKeyCode))
            {
                Log.Debug($"QuickLister: 快速上架鍵有按，但同時按著其他修飾鍵，不動作（{inventoryType}#{slot}）");
                return;
            }
            // Deliberately NOT gated on engine.IsRunning: listing item #2 must not wait
            // for item #1's headless reprice to finish. BatchReprice's own abort checks
            // read IsCapListingInFlight to avoid mistaking this window for a manual price
            // adjustment. The full-retainer tour is a different, exclusive automation and
            // still blocks quick listing outright.
            if (IPCManager.IsLocked || tour.IsRunning)
                return;
            if (AutoRetainerBridge.IsBusy)
            {
                AutoRetainerBridge.NotifySkippedWhileBusy();
                return;
            }

            if (!CanSellFrom.Contains(inventoryType))
                return;
            // The whole flow (cap listing + engine reprice) needs the sell list.
            if (!gui.IsRetainerSellListOpen)
                return;

            var inventoryManager = InventoryManager.Instance();
            var item = inventoryManager == null ? null : inventoryManager->GetInventorySlot(inventoryType, slot);
            if (item == null || item->ItemId == 0)
                return;

            if (!MenuBuiltFor(agent, inventoryType, slot))
            {
                WriteDiag("選單不是這一格", item->ItemId, ResolveItemName(item, out _),
                    $"原因=原生端這次沒有重建右鍵選單（選單目標={agent->TargetInventoryId}#{agent->TargetInventorySlotId}），沒有選出售");
                return;
            }

            // 選單留著不動：使用者想掛還是可以自己點「到市場出售」。
            if (QuickListSkipList.ShouldSkip(conf, item->ItemId, (item->Flags & InventoryItem.ItemFlags.HighQuality) != 0,
                    out var skipRecord))
            {
                var skipName = ResolveItemName(item, out _);
                ChatGui.Print(
                    "[Marketbuddy] ??: delisted ?? time(s) for a low price (last ??, ?? gil) - not quick-listed. Pick \"Put up for sale\" yourself to list it anyway, or remove it from the skip list in settings."
                        .Loc(skipName, skipRecord.Count, RelistPricing.FormatAt(skipRecord.LastDelistUtc),
                            skipRecord.LastTargetPrice > 0 ? skipRecord.LastTargetPrice.ToString("N0") : "?"));
                WriteDiag("低價下架過跳過", item->ItemId, skipName,
                    $"HQ={skipRecord.Key.Hq} 原因=低價下架紀錄 {skipRecord.Count} 次、最後 {RelistPricing.FormatAt(skipRecord.LastDelistUtc)}" +
                    $"（當時算出 {(skipRecord.LastTargetPrice > 0 ? skipRecord.LastTargetPrice.ToString() : "?")}）、" +
                    $"跳過天數={conf.QuickListSkipDays}，沒有選出售");
                return;
            }

            // 遊戲會拒絕的不選：選了也只會等到逾時。選單留給使用者。
            var refusal = MarketRefusalRules.OfSlot(item->SpiritbondOrCollectability, item->Condition, item->GlamourId);
            if (refusal != MarketRefusal.None)
            {
                var refusedName = ResolveItemName(item, out _);
                var why = BatchLister.RefusalText(refusal, false);
                ChatGui.Print("[Marketbuddy] ??: the game won't let it go up for sale (??) - not quick-listed".Loc(refusedName, why));
                WriteDiag("遊戲不讓上架", item->ItemId, refusedName,
                    $"原因={refusal}（精煉度={item->SpiritbondOrCollectability} 耐久={item->Condition} 投影ID={item->GlamourId}），沒有選出售");
                return;
            }

            // 再選出售會把正在等確認的那扇上架視窗換掉：這一件不做、立刻講，正在等的那件不丟。
            if (deferredConfirm is { } waiting)
            {
                var skippedName = ResolveItemName(item, out _);
                ChatGui.PrintError("[Marketbuddy] ??: the previous item is still waiting for its listing to go through - right-click this one again in a moment".Loc(skippedName));
                WriteDiag("延後確認中擋下", item->ItemId, skippedName,
                    $"原因=上一件（{waiting.Pending.Name}）的上架視窗還在等更早那筆上架出現在市場格，這次沒有選出售");
                return;
            }

            var contextAddonId = agent->AgentInterface.GetAddonId();
            if (contextAddonId == 0)
                return;
            // 🔴 底下的 addon == null 是半套判空:AtkStage.Instance() 是
            //    [StaticAddress(..., isPointer: true)],會回 null;RaptureAtkUnitManager
            //    是 AtkStage +0x20 的裸指標欄位,也可能是 null。兩層都沒檢查的話,
            //    真正的爆點在 GetAddonById 之前就已經發生了(AVE,try/catch 攔不到)
            //    ⇒ 只能事前逐層判空。
            var stage = AtkStage.Instance();
            if (stage == null || stage->RaptureAtkUnitManager == null)
                return;
            var addon = stage->RaptureAtkUnitManager->GetAddonById((ushort)contextAddonId);
            if (addon == null)
                return;

            switch (SelectPutUpForSale(agent, addon, contextAddonId, inventoryType, slot, item))
            {
                case QuickSelectResult.GuardBlocked:
                    QueueGuardReplay(inventoryType, slot, item, (nint)addon);
                    return;
                case QuickSelectResult.EntryDisabled:
                    WriteDiag("選單出售停用", item->ItemId, ResolveItemName(item, out _), "原因=右鍵選單的出售那一項是停用的");
                    return;
                case QuickSelectResult.NoEntry:
                    // No "Put up for sale" entry (item cannot be listed): do nothing.
                    WriteDiag("選單沒有出售", item->ItemId, ResolveItemName(item, out _), "原因=右鍵選單裡沒有出售那一項");
                    return;
            }
        }

        private enum QuickSelectResult
        {
            Fired,
            MarketFull,
            GuardBlocked,
            NotSent,
            NoEntry,
            EntryDisabled,
        }

        /// <summary>
        /// 在呼叫端這一幀剛從遊戲拿到的選單上找「到市場出售」並選取（一般快速上架，上限價）。
        /// 守衛擋下時什麼都沒做、回 <see cref="QuickSelectResult.GuardBlocked"/>；排不排補送由呼叫端決定。
        /// </summary>
        private QuickSelectResult SelectPutUpForSale(AgentInventoryContext* agent, AtkUnitBase* addon, uint contextAddonId,
            InventoryType inventoryType, int slot, InventoryItem* item)
        {
            var sawDisabledEntry = false;
            for (var i = 0; i < agent->ContextItemCount; i++)
            {
                var param = agent->EventParams[agent->ContexItemStartIndex + i];
                if (param.Type != ValueType.String)
                    continue;
                // GetValueAsString() decodes the string pointer as raw UTF-8, so
                // an entry that carries SeString payloads never compares equal to
                // the plain sheet text. Decode through SeString and compare
                // TextValue, which puts this side on the same basis as
                // putUpForSaleText (Addon row 99, already ExtractText()ed).
                if (param.String.Value == null)
                    continue;
                var entryText = MemoryHelper
                    .ReadSeStringNullTerminated((nint)param.String.Value).TextValue;
                if (entryText != putUpForSaleText)
                    continue;
                if (agent->IsContextItemDisabled(i))
                {
                    Log.Debug($"QuickLister: found '{putUpForSaleText}' at {i} but it is disabled");
                    sawDisabledEntry = true;
                    continue;
                }

                // 市場滿了遊戲不開上架視窗，送出去只會白等到逾時。讀不到容器時照舊送（fail-open）。
                if (TryReadFullMarket(out var occupiedSlots, out var inFlightListings, out var marketCapacity))
                {
                    var fullName = ResolveItemName(item, out _);
                    var peersText = MarketFullPeers.Describe(ReadPeerRetainers(), marketCapacity, DateTime.UtcNow);
                    ChatGui.PrintError("[Marketbuddy] ??: this retainer's market is full (?? slots) - not listed".Loc(fullName, marketCapacity) + peersText);
                    WriteDiag("市場已滿未送出", item->ItemId, fullName,
                        $"原因=送出前讀到這名僱員的市場已佔 {occupiedSlots}＋已送出還沒出現 {inFlightListings}/上限 {marketCapacity}，沒有選出售；附帶顯示={OrUnknown(peersText.Trim())}");
                    return QuickSelectResult.MarketFull;
                }

                // 守衛要在建立呼叫端狀態**之前**問，因為底下那發 callback 可能同步
                // 開出 RetainerSell，待處理項必須先排好。CanPress 只問不記，
                // 同一幀同一執行緒接著呼叫的 TryPress 一定得到相同答案。
                var contextMenuName = AddonHelpers.ReadAddonName(addon);
                if (contextMenuName.Length == 0)
                    contextMenuName = "ContextMenu";
                if (!AddonPressGuard.CanPress(contextMenuName, (nint)addon, PressKind.Terminal))
                    return QuickSelectResult.GuardBlocked;

                var name = ResolveItemName(item, out var nameCandidates);
                var pending = new PendingMenuSelect
                {
                    ItemId = item->ItemId,
                    Name = name,
                    NameCandidates = nameCandidates,
                    Deadline = DateTime.UtcNow.AddMilliseconds(PendingTimeoutMs),
                    Source = new ListingSource((int)inventoryType, slot, item->Quantity),
                };
                pendingMenuSelects.Add(pending);
                // Hold AutoRetainer off from the menu jump until the whole
                // list-then-reprice flow has drained (see UpdateSuppression).
                AcquireSuppression();

                // 🔴🔴 送出這一發之後，**不准在同一個呼叫堆疊裡再碰這扇窗**。
                //    ⇒ 緊接在後面再 Hide()+Close(true) 就是「對正在關閉／已經關掉的窗
                //      再操作一次」，也就是原生 AccessViolationException。AVE 在 .NET Core 屬
                //      corrupted-state exception，try/catch（包含外層那個 detour 的 catch）
                //      完全攔不到 ⇒ 唯一的防護是不要送第二次。
                if (!AddonHelpers.FireContextMenuSelect(addon, i, contextMenuName, out var closedByCallback))
                {
                    // 守衛在 CanPress 之後才擋下（同一幀同一執行緒理論上不會發生，但回傳值
                    // 不能吞掉）：把剛排進去的待處理項收回來，否則它會一直掛到逾時，期間
                    // IsCapListingInFlight 為真，引擎會誤判有上限掛單正在飛。
                    // 抑制旗標不必手動放：UpdateSuppression 下一幀看到沒有在飛的工作就會放掉。
                    pendingMenuSelects.Remove(pending);
                    Log.Information(
                        "QuickLister: 守衛擋下了這一次的選單選取，本次快速上架取消（待處理項已收回）");
                    WriteDiag("選單守衛擋下", pending.ItemId, pending.Name, "原因=送出選單選取時被守衛擋下");
                    return QuickSelectResult.NotSent;
                }

                if (closedByCallback)
                {
                    // 原生端已經在回到這裡之前跑完 Hide+Close 了 —— 這裡什麼都不做才是對的。
                    MarketDiag.Trace(
                        $"QuickLister: 已選取『{putUpForSaleText}』({i}) 給 {inventoryType}#{slot}；選單已由原生端關閉");
                    return QuickSelectResult.Fired;
                }

                // 回 false ＝原生端走的是不關窗那條。剩下唯一沒被排除的情形是「處理常式自己把窗關掉了」——
                // 那件事離線證不出來，所以碰它之前用 addon id 重查一次，當作額外一道閘門（加分，不是證明；
                // 真正把這個站移出危險窗口的是上面那個 closedByCallback 分歧）。
                // 🔴 這裡對存下來的位址**只做等值比較**：存的是 id，解參考的是遊戲這一幀自己
                //    交回來的指標。同 id 換成另一扇窗時比較會不相等，一樣不碰。
                var afterStage = AtkStage.Instance();
                var afterManager = afterStage == null ? null : afterStage->RaptureAtkUnitManager;
                var stillOpen = afterManager == null
                    ? null
                    : afterManager->GetAddonById((ushort)contextAddonId);
                if (stillOpen != addon)
                {
                    // 走到這裡＝這扇窗已經不在 AllLoadedUnitsList 裡了（被 Finalize／釋放，
                    // 或同一個 id 換成別的實例）。離線證不出來這會不會真的發生，
                    // 所以這一行是要使用者回報的診斷。
                    Log.Information(
                        $"QuickLister: 已選取『{putUpForSaleText}』({i}) 給 {inventoryType}#{slot}；callback 說沒關窗，但選單已經不在載入清單裡（已釋放或換了實例），不再動它");
                    return QuickSelectResult.Fired;
                }

                agent->AgentInterface.Hide();
                stillOpen->Close(true);
                Log.Debug(
                    $"QuickLister: 已選取『{putUpForSaleText}』({i}) 給 {inventoryType}#{slot}；選單由我們自己關掉");
                return QuickSelectResult.Fired;
            }

            return sawDisabledEntry ? QuickSelectResult.EntryDisabled : QuickSelectResult.NoEntry;
        }

        /// <summary>
        /// 選單真的是為這一格建的。原生端開頭的「封鎖格」檢查成立時直接返回、不更新目標與選單，
        /// detour 仍會被呼叫 ⇒ 只看 detour 參數會在上一個選單上選項目。
        /// </summary>
        private static bool MenuBuiltFor(AgentInventoryContext* agent, InventoryType inventoryType, int slot)
            => agent->TargetInventoryId == inventoryType && agent->TargetInventorySlotId == slot;

        private static ReplaySlot ReadReplaySlot(InventoryType inventoryType, int slot, InventoryItem* item)
            => new((int)inventoryType, slot, item->ItemId, item->Quantity,
                (item->Flags & InventoryItem.ItemFlags.HighQuality) != 0);

        /// <summary>
        /// 守衛擋下時記下這一格，等上一個選單的守衛紀錄解除後，在使用者這一次右鍵開出的同一份選單上補選一次出售。
        /// 只補這一件、只補一次；判斷見 <see cref="QuickListReplay.Decide"/>。
        /// </summary>
        private void QueueGuardReplay(InventoryType inventoryType, int slot, InventoryItem* item, nint menuAddress)
        {
            var name = ResolveItemName(item, out _);
            if (guardReplay is { } replaced)
                DropGuardReplay(replaced, $"等待期間又擋下一件（{name}），改補新的那一件");
            guardReplay = new GuardReplay
            {
                Slot = ReadReplaySlot(inventoryType, slot, item),
                Name = name,
                BlockedAt = DateTime.UtcNow,
                MenuAddress = menuAddress,
            };
            // 清掉「上次查詢後按過」的位元：之後只算等待期間的輸入。
            ReplayInputSeen();
            Log.Information(
                $"QuickLister: 上一個右鍵選單還沒關乾淨，這一次先不選；{QuickListReplay.WindowMs} ms 內守衛解除就在同一份選單上補選一次（不對可能正在關閉的選單再按一次）");
            WriteDiag("選單守衛擋下", item->ItemId, name, $"原因=上一個右鍵選單還沒關乾淨，排隊補送（{QuickListReplay.WindowMs} ms 內）");
        }

        private void DropGuardReplay(GuardReplay replay, string reason)
        {
            if (guardReplay == replay)
                guardReplay = null;
            WriteDiag("選單守衛補送放棄", replay.Slot.ItemId, replay.Name,
                $"原因={reason}，等了 {(DateTime.UtcNow - replay.BlockedAt).TotalMilliseconds:0} ms，沒有選出售");
        }

        /// <summary>每幀：同一份選單、同一格同一件、沒有輸入，守衛一放行就補選；任何一項不成立就放棄。</summary>
        private void PumpGuardReplay()
        {
            var replay = guardReplay!;
            var elapsed = (DateTime.UtcNow - replay.BlockedAt).TotalMilliseconds;
            // 每幀都查，讓「按過」位元只涵蓋上一幀到這一幀。
            var userInput = ReplayInputSeen();
            var blockedBy = ReplayBlockedBy();

            // 指標全部是這一幀向遊戲重拿的；存下來的選單位址只做等值比較。
            var agent = AgentInventoryContext.Instance();
            AtkUnitBase* menu = null;
            uint contextAddonId = 0;
            if (agent != null && agent->AgentInterface.IsAgentActive())
            {
                contextAddonId = agent->AgentInterface.GetAddonId();
                var stage = AtkStage.Instance();
                if (contextAddonId != 0 && stage != null && stage->RaptureAtkUnitManager != null)
                    menu = stage->RaptureAtkUnitManager->GetAddonById((ushort)contextAddonId);
            }

            var menuOpen = menu != null && (nint)menu == replay.MenuAddress && menu->IsVisible;
            var type = (InventoryType)replay.Slot.Container;
            var inventoryManager = InventoryManager.Instance();
            var item = inventoryManager == null ? null : inventoryManager->GetInventorySlot(type, replay.Slot.Slot);
            ReplaySlot? current = item == null || item->ItemId == 0 ? null : ReadReplaySlot(type, replay.Slot.Slot, item);
            var guardAllows = false;
            if (menuOpen)
            {
                var menuName = AddonHelpers.ReadAddonName(menu);
                guardAllows = AddonPressGuard.CanPress(menuName.Length == 0 ? "ContextMenu" : menuName, (nint)menu, PressKind.Terminal);
            }

            var verdict = QuickListReplay.Decide(replay.Slot, elapsed, blockedBy, userInput, menuOpen,
                agent == null ? -1 : (int)agent->TargetInventoryId, agent == null ? -1 : agent->TargetInventorySlotId,
                current, guardAllows, out var reason);
            if (verdict == ReplayVerdict.Wait)
                return;
            if (verdict == ReplayVerdict.Abandon)
            {
                DropGuardReplay(replay, reason);
                return;
            }

            guardReplay = null;
            var result = SelectPutUpForSale(agent, menu, contextAddonId, type, replay.Slot.Slot, item);
            Log.Information($"QuickLister: 選單守衛補送：{replay.Name}（{type}#{replay.Slot.Slot}）等了 {elapsed:0} ms，結果={result}");
            if (result is QuickSelectResult.EntryDisabled or QuickSelectResult.NoEntry or QuickSelectResult.GuardBlocked)
                WriteDiag("選單守衛補送放棄", replay.Slot.ItemId, replay.Name, $"原因=補送時選單結果={result}，沒有選出售");
        }

        /// <summary>和右鍵當下同一組前提；任何一項不成立就不補送（回原因），全部成立回 null。</summary>
        private string? ReplayBlockedBy()
        {
            if (conf.QuickListKeyCode == 0)
                return "快速上架已關閉";
            if (IPCManager.IsLocked || tour.IsRunning)
                return "別的插件鎖住了 Marketbuddy，或多僱員巡迴在跑";
            if (AutoRetainerBridge.IsBusy)
                return "AutoRetainer 正在跑";
            if (BatchLister is { IsRunning: true })
                return "批次上架在跑";
            if (!gui.IsRetainerSellListOpen)
                return "出售清單關了";
            if (deferredConfirm != null)
                return "上一件的上架視窗還在等確認";
            if (Commons.GetUnitBase("RetainerSell") != null)
                return "上架視窗開著";
            var csFramework = CSFramework.Instance();
            if (csFramework == null || csFramework->WindowInactive)
                return "遊戲視窗不在前景";
            if (OtherModifierHeld(conf.QuickListKeyCode))
                return "按著其他修飾鍵";
            return null;
        }

        /// <summary>
        /// 滑鼠左鍵或 Esc 按著或「上次查詢後按過」，或確定鍵／手把任一鈕按著。
        /// 使用者自己點選單時選單會在幾幀內關閉而看起來仍可見：看到輸入就放棄，不對它補選。
        /// </summary>
        private static bool ReplayInputSeen()
        {
            var mouseOrEsc = ((GetAsyncKeyState(0x01) | GetAsyncKeyState(0x1B)) & 0x8001) != 0;
            return HeldConfirmInput(out _, out _) || mouseOrEsc;
        }

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        /// <summary>Addon 表第 5480 列（「委託僱員出售物品」）讀得到，<see cref="VendorSeller"/> 才能用。</summary>
        internal bool CanVendorSell => retainerSellText.Length > 0;

        /// <summary>Addon 表第 99 列（「到市場出售」）讀得到，<see cref="BatchLister"/> 才能用。</summary>
        internal bool CanPutUpForSale => putUpForSaleText.Length > 0;

        /// <summary>
        /// 批次上架停了：這個 token 還沒按的不再替使用者按（撤掉待處理項）；延後確認中的那扇窗交給使用者。
        /// 已經按了確認的那一件照常等它出現，不再碰窗。
        /// </summary>
        internal void ReleaseBatch(long token)
        {
            if (token == 0)
                return;
            var removed = pendingMenuSelects.RemoveAll(p => p.BatchToken == token);
            if (deferredConfirm is { } deferred && deferred.Pending.BatchToken == token)
                AbandonDeferredConfirm(deferred, "批次上架停止", handOver: true);
            batchOutcomes.Remove(token);
            if (removed > 0)
                Log.Information($"QuickLister: 批次上架停止，撤掉 {removed} 筆還沒開窗的待處理項（之後開出的上架視窗留給使用者）");
        }

        /// <summary>
        /// 全艦隊急停：還沒開窗的待處理項全撤、延後確認中的窗交給使用者、掛在上限價等定價的不再交給引擎（聊天講是哪幾件）。
        /// 已經按了確認的那一件照常等它出現，不再碰窗。只在框架執行緒呼叫。
        /// </summary>
        /// <returns>撤掉或交出去的件數。</returns>
        internal int EmergencyStop(string reason)
        {
            var released = pendingMenuSelects.Count;
            pendingMenuSelects.Clear();
            if (guardReplay is { } replay)
            {
                DropGuardReplay(replay, $"急停（{reason}）");
                released++;
            }
            if (deferredConfirm is { } deferred)
            {
                AbandonDeferredConfirm(deferred, reason, handOver: true);
                released++;
            }

            foreach (var watch in watches)
            {
                if (!watch.NeedsReprice)
                    continue;
                watch.NeedsReprice = false;
                released++;
                ChatGui.PrintError("[Marketbuddy] ??: left at the price cap (??) because of the emergency stop - reprice it manually!"
                    .Loc(watch.Name, Configuration.MAX_PRICE));
            }

            foreach (var entry in repriceQueue)
            {
                claimedSlots.Remove(entry.Slot);
                released++;
                ChatGui.PrintError("[Marketbuddy] ??: left at the price cap (??) because of the emergency stop - reprice it manually!"
                    .Loc(entry.Name, Configuration.MAX_PRICE));
            }

            repriceQueue.Clear();
            if (released > 0)
                Log.Information($"QuickLister: 急停（{reason}），撤掉或交出 {released} 件快速上架待處理項");
            return released;
        }

        /// <summary>
        /// 替 <see cref="VendorSeller"/> 打開某一格的右鍵選單並選「委託僱員出售物品」。
        /// 🔑 選取發生在同一個呼叫堆疊裡的 detour：原生端剛開好選單，走的是與快速上架相同的守衛與送出路徑。
        /// </summary>
        /// <param name="menuDump">沒選成（找不到／停用）時的選單內容，給呼叫端寫進 log。</param>
        internal VendorSellMenuResult OpenAndSelectVendorSell(InventoryType type, short slot, uint ownerAddonId,
            VendorSellKey key, int quantity, out string menuDump)
        {
            menuDump = string.Empty;
            if (retainerSellText.Length == 0)
                return VendorSellMenuResult.NotSent;
            return OpenArmed(new MenuArm
            {
                Type = type, Slot = slot, Key = key, Quantity = quantity, EntryText = retainerSellText,
            }, ownerAddonId, out menuDump);
        }

        /// <summary>
        /// 替批次上架打開某一格的右鍵選單並選「到市場出售」（Addon 表第 99 列）。選取前先排好帶
        /// <paramref name="price"/> 與 <paramref name="token"/> 的待處理項，上架視窗開了就照這個價填、按確認。
        /// 結果用 <see cref="TryTakeBatchOutcome"/> 取。
        /// </summary>
        internal VendorSellMenuResult OpenAndSelectPutUpForSale(InventoryType type, short slot, uint ownerAddonId,
            VendorSellKey key, int quantity, uint price, long token, out string menuDump)
        {
            menuDump = string.Empty;
            if (putUpForSaleText.Length == 0 || token == 0 || price == 0)
                return VendorSellMenuResult.NotSent;
            return OpenArmed(new MenuArm
            {
                Type = type, Slot = slot, Key = key, Quantity = quantity, EntryText = putUpForSaleText,
                BatchToken = token, Price = Math.Min(price, (uint)Configuration.MAX_PRICE),
            }, ownerAddonId, out menuDump);
        }

        private VendorSellMenuResult OpenArmed(MenuArm arm, uint ownerAddonId, out string menuDump)
        {
            menuDump = string.Empty;
            if (menuArm != null)
                return VendorSellMenuResult.NotSent;
            var agent = AgentInventoryContext.Instance();
            if (agent == null)
                return VendorSellMenuResult.MenuUnavailable;

            menuArm = arm;
            try
            {
                agent->OpenForItemSlot(arm.Type, arm.Slot, 0, ownerAddonId);
            }
            finally
            {
                menuArm = null;
            }

            menuDump = arm.MenuDump;
            return arm.Result;
        }

        /// <summary>批次上架那一件的結果；還沒有回 false。取走即刪。</summary>
        internal bool TryTakeBatchOutcome(long token, out BatchListingOutcome outcome)
            => batchOutcomes.Remove(token, out outcome);

        private void NoteBatchOutcome(long token, BatchListingState state, short marketSlot = -1)
        {
            if (token == 0)
                return;
            var now = DateTime.UtcNow;
            if (batchOutcomes.Count > 16)
            {
                foreach (var stale in batchOutcomes.Where(o => (now - o.Value.AtUtc).TotalMinutes > 5).Select(o => o.Key).ToList())
                    batchOutcomes.Remove(stale);
            }

            batchOutcomes[token] = new BatchListingOutcome(token, state, marketSlot, now);
        }

        private void HandleArmedMenu(MenuArm arm, AgentInventoryContext* agent, InventoryType inventoryType, int slot)
        {
            // 只認第一次、而且是我們指名的那一格；其餘一律不選任何一項。
            if (arm.Result != VendorSellMenuResult.NotCalled)
                return;
            if (inventoryType != arm.Type || slot != arm.Slot)
            {
                arm.Result = VendorSellMenuResult.SlotMismatch;
                return;
            }

            if (!MenuBuiltFor(agent, inventoryType, slot))
            {
                arm.Result = VendorSellMenuResult.MenuStale;
                Log.Information(
                    $"QuickLister: 要開 {inventoryType}#{slot} 的右鍵選單，但原生端沒有重建（選單目標={agent->TargetInventoryId}#{agent->TargetInventorySlotId}），沒有選任何一項");
                return;
            }

            var inventoryManager = InventoryManager.Instance();
            var item = inventoryManager == null ? null : inventoryManager->GetInventorySlot(inventoryType, slot);
            if (item == null || item->ItemId != arm.Key.ItemId || item->Quantity != arm.Quantity ||
                ((item->Flags & InventoryItem.ItemFlags.HighQuality) != 0) != arm.Key.Hq)
            {
                arm.Result = VendorSellMenuResult.SlotMismatch;
                return;
            }

            arm.Result = VendorSellMenuResult.MenuUnavailable;
            var contextAddonId = agent->AgentInterface.GetAddonId();
            if (contextAddonId == 0)
                return;
            // 與快速上架同一套逐層判空：AtkStage.Instance() 與 RaptureAtkUnitManager 都可能是 null。
            var stage = AtkStage.Instance();
            if (stage == null || stage->RaptureAtkUnitManager == null)
                return;
            var addon = stage->RaptureAtkUnitManager->GetAddonById((ushort)contextAddonId);
            if (addon == null)
                return;

            var start = Math.Clamp(agent->ContexItemStartIndex, 0, agent->EventParams.Length);
            var count = Math.Clamp(agent->ContextItemCount, 0, agent->EventParams.Length - start);
            var labels = new List<string>(count);
            var sawDisabled = false;
            for (var i = 0; i < count; i++)
            {
                var param = agent->EventParams[start + i];
                var entryText = param.Type == ValueType.String && param.String.Value != null
                    ? MemoryHelper.ReadSeStringNullTerminated((nint)param.String.Value).TextValue
                    : string.Empty;
                labels.Add($"{i}:{entryText}");
                if (entryText != arm.EntryText)
                    continue;
                if (agent->IsContextItemDisabled(i))
                {
                    sawDisabled = true;
                    continue;
                }

                var contextMenuName = AddonHelpers.ReadAddonName(addon);
                if (contextMenuName.Length == 0)
                    contextMenuName = "ContextMenu";
                if (!AddonPressGuard.CanPress(contextMenuName, (nint)addon, PressKind.Terminal))
                {
                    arm.Result = VendorSellMenuResult.NotSent;
                    return;
                }

                // 上架視窗可能在這一發 callback 裡同步開出來：待處理項一定要先排好。
                PendingMenuSelect? pending = null;
                if (arm.BatchToken != 0)
                {
                    var name = ResolveItemName(item, out var nameCandidates);
                    pending = new PendingMenuSelect
                    {
                        ItemId = item->ItemId, Name = name, NameCandidates = nameCandidates,
                        Deadline = DateTime.UtcNow.AddMilliseconds(PendingTimeoutMs),
                        Source = new ListingSource((int)inventoryType, slot, item->Quantity),
                        Price = arm.Price, BatchToken = arm.BatchToken,
                    };
                    pendingMenuSelects.Add(pending);
                    AcquireSuppression();
                }

                if (!AddonHelpers.FireContextMenuSelect(addon, i, contextMenuName, out var closedByCallback))
                {
                    if (pending != null)
                        pendingMenuSelects.Remove(pending);
                    arm.Result = VendorSellMenuResult.NotSent;
                    return;
                }

                arm.Result = VendorSellMenuResult.Fired;
                // 🔴 原生端說它關了窗，就一個字都不再碰（理由同上方快速上架那一段）。
                if (closedByCallback)
                    return;

                var afterStage = AtkStage.Instance();
                var afterManager = afterStage == null ? null : afterStage->RaptureAtkUnitManager;
                var stillOpen = afterManager == null ? null : afterManager->GetAddonById((ushort)contextAddonId);
                if (stillOpen != addon)
                {
                    Log.Information(
                        $"QuickLister: 已選取『{arm.EntryText}』({i}) 給 {inventoryType}#{slot}；callback 說沒關窗，但選單已經不在載入清單裡，不再動它");
                    return;
                }

                agent->AgentInterface.Hide();
                stillOpen->Close(true);
                Log.Information(
                    $"QuickLister: 已選取『{arm.EntryText}』({i}) 給 {inventoryType}#{slot}；原生端沒關窗，選單由我們自己關掉");
                return;
            }

            arm.Result = sawDisabled ? VendorSellMenuResult.EntryDisabled : VendorSellMenuResult.EntryMissing;
            arm.MenuDump = string.Join(" | ", labels);
        }

        private void OnRetainerSellSetup(AddonEvent type, AddonArgs args)
        {
            ownedSellWindows.OnSetup();
            if (deferredConfirm is { } replaced)
                AbandonDeferredConfirm(replaced, "上架視窗在等待期間換成別的道具", handOver: false);

            if (pendingMenuSelects.Count == 0)
                return;

            // Identity guard: take over the oldest pending entry whose sheet name equals the
            // window's item name (ItemNameMatch, normalized). A Singular hit beats a Name-only hit:
            // 鮮奶油's Name is 奶油, the same as another item. The window exposes no item id.
            // No match (a genuine manual open) is left alone; pending entries expire on their own.
            var itemNameNode = ((AddonRetainerSell*)(IntPtr)args.Addon)->ItemName;
            var shownName = itemNameNode != null ? Commons.Utf8StringToString(itemNameNode->NodeText) : string.Empty;

            var matchIndex = -1;
            var bestRank = int.MaxValue;
            for (var i = 0; i < pendingMenuSelects.Count; i++)
            {
                var candidates = pendingMenuSelects[i].NameCandidates;
                var rank = candidates.Length == 0 ? 0 : ItemNameMatch.MatchRank(candidates, shownName);
                if (rank < 0 || rank >= bestRank)
                    continue;
                matchIndex = i;
                bestRank = rank;
                if (rank == 0)
                    break;
            }

            lastSellSetupAt = DateTime.UtcNow;
            lastSellSetupShown = shownName;
            lastSellSetupMatched = matchIndex >= 0;

            if (matchIndex < 0)
            {
                Log.Debug($"QuickLister: RetainerSell shows '{shownName}', no pending quick-list matches, not taking over");
                return;
            }

            var pending = pendingMenuSelects[matchIndex];
            pendingMenuSelects.RemoveAt(matchIndex);

            // 更早送出的上架還沒出現在市場格時就按確認，這一筆常被遊戲吞掉（前一筆照樣上架）：先等它，最多 3 秒。
            var setupAt = DateTime.UtcNow;
            var retainerId = CurrentRetainerId();
            if (DecideConfirmGate(retainerId, setupAt, setupAt, out _) == ConfirmGateVerdict.Wait)
            {
                deferredConfirm = new DeferredConfirm
                {
                    Pending = pending,
                    Addon = args.Addon,
                    Since = setupAt,
                    RetainerId = retainerId,
                    PreListingItems = GetOccupiedMarketItems(),
                    WaitingFor = InFlightListingsText(retainerId, setupAt),
                };
                return;
            }

            ConfirmListing(args.Addon, pending);
        }

        /// <summary>填上限價並按確認，成功就掛一筆等待。回 false＝填價失敗（已告訴使用者）。</summary>
        private bool ConfirmListing(nint addon, PendingMenuSelect pending)
        {
            // Snapshot the occupied market slots BEFORE confirming so the new
            // listing can be identified when the server ack lands.
            var preItems = GetOccupiedMarketItems();

            var price = pending.Price is { } fixedPrice ? (int)fixedPrice : Configuration.MAX_PRICE;
            if (!gui.QuickListFillAndConfirm(addon, price, out var fillFailReason))
            {
                ChatGui.PrintError("[Marketbuddy] ??: quick listing failed - set the price manually".Loc(pending.Name));
                WriteDiag("填價失敗", pending.ItemId, pending.Name, $"原因={fillFailReason}");
                NoteBatchOutcome(pending.BatchToken, BatchListingState.FillFailed);
                return false;
            }

            // 自己的確認已經送完才記：送確認本身也會經過上架視窗的 ReceiveEvent。
            if (pending.BatchToken != 0)
                batchSellWindow = addon;

            // The window is still open pending the server's confirmation ack;
            // BatchReprice must not mistake it for a manual price adjustment
            // if a previous quick-list's headless reprice is running right now.
            ownedSellWindows.Confirmed(addon);

            var now = DateTime.UtcNow;
            watches.Add(new ListingWatch
            {
                ItemId = pending.ItemId,
                Name = pending.Name,
                PreListingItems = preItems,
                RetainerId = CurrentRetainerId(),
                Source = pending.Source,
                CreatedAt = now,
                NeedsReprice = pending.Price == null,
                BatchToken = pending.BatchToken,
            });
            return true;
        }

        private ConfirmGateVerdict DecideConfirmGate(ulong retainerId, DateTime since, DateTime now, out int blocking)
        {
            if (gateScratch.Length < watches.Count)
                gateScratch = new InFlightListing[watches.Count * 2];
            for (var i = 0; i < watches.Count; i++)
                gateScratch[i] = new InFlightListing(watches[i].RetainerId, watches[i].CreatedAt, watches[i].Sent);
            return QuickListConfirmGate.Decide(gateScratch.AsSpan(0, watches.Count), retainerId, since, now, out blocking);
        }

        /// <summary>擋住這一筆的那幾筆上架：道具名與送出了多久。只在開始等的那一刻呼叫一次。</summary>
        private string InFlightListingsText(ulong retainerId, DateTime since)
        {
            var parts = new List<string>();
            foreach (var w in watches)
            {
                if (QuickListConfirmGate.BlocksGate(new InFlightListing(w.RetainerId, w.CreatedAt, w.Sent), retainerId, since, since))
                    parts.Add($"{w.Name}(#{w.ItemId}) 已送出 {(since - w.CreatedAt).TotalMilliseconds:0} ms");
            }

            return $"{parts.Count} 筆更早送出、市場格還沒出現的上架：{string.Join("、", parts)}";
        }

        private static readonly GamepadButtons[] AllGamepadButtons = Enum.GetValues<GamepadButtons>();

        /// <summary>手把任一鈕或確定鍵按著（level）。只在延後中呼叫；不配置。</summary>
        internal static bool HeldConfirmInput(out ushort gamepadMask, out int keyCode)
        {
            gamepadMask = 0;
            foreach (var button in AllGamepadButtons)
            {
                if (button != GamepadButtons.None && Gamepad.Raw(button) > 0)
                    gamepadMask |= (ushort)button;
            }

            Span<int> held = stackalloc int[QuickListConfirmGate.ConfirmKeys.Length];
            var count = 0;
            foreach (var key in QuickListConfirmGate.ConfirmKeys)
            {
                if (Keys.IsVirtualKeyValid(key) && Keys[key])
                    held[count++] = key;
            }

            keyCode = count > 0 ? held[0] : 0;
            return QuickListConfirmGate.ShouldAbandonOnInput(gamepadMask, held[..count]);
        }

        /// <summary>每幀：更早那幾筆都出現在市場格（或等到上限）就按確認；視窗不在了或有鍵盤／手把輸入就放棄。</summary>
        private void PumpDeferredConfirm()
        {
            var deferred = deferredConfirm!;
            var addon = Commons.GetUnitBase("RetainerSell");
            if (addon == null || (nint)addon != deferred.Addon)
            {
                AbandonDeferredConfirm(deferred, "上架視窗在等待期間不見了", handOver: false);
                return;
            }

            if (CurrentRetainerId() != deferred.RetainerId)
            {
                AbandonDeferredConfirm(deferred, "等待期間換了僱員", handOver: true);
                return;
            }

            // Framework.Update 早於遊戲處理輸入：上一幀被遊戲當成確定的按鍵，這一幀讀到的仍是按著。
            if (HeldConfirmInput(out var gamepadMask, out var keyCode))
            {
                AbandonDeferredConfirm(deferred, $"等待期間有鍵盤／手把輸入（{(gamepadMask != 0 ? $"手把 {(GamepadButtons)gamepadMask}" : $"鍵 {(VirtualKey)keyCode}")}）", handOver: true);
                return;
            }

            var now = DateTime.UtcNow;
            var verdict = DecideConfirmGate(deferred.RetainerId, deferred.Since, now, out var blocking);
            // 剛開的窗可能還沒顯示：沒顯示就不按，等到上限仍沒顯示才放棄。
            if (!addon->IsVisible)
            {
                if ((now - deferred.Since).TotalMilliseconds >= QuickListConfirmGate.WaitCapMs)
                    AbandonDeferredConfirm(deferred, "上架視窗等到上限都沒顯示", handOver: true);
                return;
            }

            if (verdict == ConfirmGateVerdict.Wait)
                return;

            var source = deferred.Pending.Source;
            var sourceItemId = ReadSourceItemId(source);
            if (!QuickListConfirmGate.SourceStillHoldsItem(sourceItemId, deferred.Pending.ItemId))
            {
                AbandonDeferredConfirm(deferred,
                    $"背包原格（{(InventoryType)source.Container}#{source.Slot}）已經不是這件道具（現在=#{sourceItemId}）", handOver: true);
                return;
            }

            deferredConfirm = null;
            var confirmed = ConfirmListing((nint)addon, deferred.Pending);
            Log.Information(
                $"[QuickListGate] 道具={deferred.Pending.Name}(#{deferred.Pending.ItemId}) 等了 {(now - deferred.Since).TotalMilliseconds:0} ms " +
                $"結果={(verdict == ConfirmGateVerdict.CapReached ? $"等到 {QuickListConfirmGate.WaitCapMs} ms 上限還有 {blocking} 筆沒出現，照送" : $"更早那幾筆都已出現在市場格或已送出超過 {QuickListConfirmGate.BlockerMaxAgeMs / 1000} 秒不再等")}" +
                $"{(confirmed ? "，已按確認" : "，填價失敗沒按確認")} 等的是={deferred.WaitingFor}");
        }

        /// <summary>
        /// 放棄延後確認：沒按確認。照樣掛一筆不擋下一筆的等待，只回報結果——使用者自己按了確認的那一件
        /// 價格是使用者填的，不交給引擎；沒出現就由逾時那條告訴使用者還在背包。
        /// </summary>
        /// <param name="handOver">視窗若還在就交給使用者：算快速上架開的窗、到它自己關掉才清，並在聊天講一句。</param>
        private void AbandonDeferredConfirm(DeferredConfirm deferred, string reason, bool handOver)
        {
            deferredConfirm = null;
            var handedOver = handOver && (nint)Commons.GetUnitBase("RetainerSell") == deferred.Addon;
            if (handedOver)
            {
                ownedSellWindows.HandedOver(deferred.Addon);
                ChatGui.Print("[Marketbuddy] ??: automatic confirm cancelled - this sale window is left to you, the price is whatever you enter"
                    .Loc(deferred.Pending.Name));
            }

            var now = DateTime.UtcNow;
            watches.Add(new ListingWatch
            {
                ItemId = deferred.Pending.ItemId,
                Name = deferred.Pending.Name,
                PreListingItems = deferred.PreListingItems,
                RetainerId = deferred.RetainerId,
                Source = deferred.Pending.Source,
                CreatedAt = now,
                Sent = false,
                NeedsReprice = false,
                BatchToken = deferred.Pending.BatchToken,
            });
            NoteBatchOutcome(deferred.Pending.BatchToken, BatchListingState.HandedToUser);
            Log.Information(
                $"[QuickListGate] 道具={deferred.Pending.Name}(#{deferred.Pending.ItemId}) 等了 {(now - deferred.Since).TotalMilliseconds:0} ms " +
                $"結果=放棄：{reason}，沒按確認，視窗{(handedOver ? "交給使用者" : "已不在")} 等的是={deferred.WaitingFor}");
        }

        private void OnRetainerSellFinalize(AddonEvent type, AddonArgs args)
        {
            ownedSellWindows.OnFinalize(args.Addon);
            if (args.Addon == batchSellWindow)
                batchSellWindow = 0;
            if (deferredConfirm is { } deferred && deferred.Addon == args.Addon)
                AbandonDeferredConfirm(deferred, "上架視窗在等待期間被關掉", handOver: false);
        }

        /// <summary>
        /// 延後期間視窗開著、使用者按得到：自己按了確認之後窗會留到伺服器回應才關，我們再按就是重送。
        /// 我們自己的填價與確認在 <see cref="deferredConfirm"/> 清成 null 之後才送，不會走進來。
        /// </summary>
        private void OnRetainerSellReceiveEvent(AddonEvent type, AddonArgs args)
        {
            if (batchSellWindow != 0 && args.Addon == batchSellWindow && BatchLister is { IsRunning: true } lister &&
                args is AddonReceiveEventArgs batchEvent && QuickListConfirmGate.ShouldAbandonOnEvent(batchEvent.AtkEventType))
                lister.StopByUser("you operated the sale window".Loc(), $"事件={batchEvent.AtkEventType}");

            if (deferredConfirm is not { } deferred || deferred.Addon != args.Addon ||
                args is not AddonReceiveEventArgs eventArgs || !QuickListConfirmGate.ShouldAbandonOnEvent(eventArgs.AtkEventType))
                return;
            AbandonDeferredConfirm(deferred,
                $"使用者在等待期間操作了上架視窗（事件={(AtkEventType)eventArgs.AtkEventType}({eventArgs.AtkEventType}) 參數={eventArgs.EventParam}）",
                handOver: true);
        }

        private void OnFrameworkUpdate(IFramework framework)
        {
            if (ownedSellWindows.HandedOverOpen)
                ownedSellWindows.OnFrame((nint)Commons.GetUnitBase("RetainerSell"));
            if (pendingMenuSelects.Count > 0)
                ExpirePendingMenuSelects();
            if (matchedSlots.Count > 0 || recentSourceMatches.Count > 0)
                PruneMatchedSlots();
            if (watches.Count > 0)
                PumpListingWatches();
            if (deferredConfirm != null)
                PumpDeferredConfirm();
            if (repriceQueue.Count > 0)
                PumpRepriceQueue();
            if (guardReplay != null)
                PumpGuardReplay();
            PrefetchLastSoldPrices();
            UpdateSuppression();
        }

        /// <summary>這一段快速上架已經替哪些道具排過最近成交價查詢；管線清空就整份忘掉。</summary>
        private readonly HashSet<uint> lastSoldPrefetched = [];

        private readonly List<uint> lastSoldPrefetchScratch = [];

        /// <summary>
        /// 快速上架的道具一進管線（右鍵選了出售那一刻）就排 Universalis 的最近成交價查詢，
        /// 不等它上架完、輪到引擎定價時才問。批次上架那幾件已經照算好的價上架、不再定價，不排。
        /// 🔴 framework 執行緒；只排查詢，不碰任何上架或改價。
        /// </summary>
        private void PrefetchLastSoldPrices()
        {
            if (PendingCount == 0)
            {
                lastSoldPrefetched.Clear();
                return;
            }

            if (!conf.RelistUseLastSoldPrice)
                return;

            lastSoldPrefetchScratch.Clear();
            foreach (var pending in pendingMenuSelects)
            {
                if (pending.Price == null)
                    AddLastSoldPrefetch(pending.ItemId);
            }

            if (deferredConfirm is { Pending.Price: null } deferred)
                AddLastSoldPrefetch(deferred.Pending.ItemId);
            foreach (var watch in watches)
            {
                if (watch.NeedsReprice)
                    AddLastSoldPrefetch(watch.ItemId);
            }

            foreach (var entry in repriceQueue)
                AddLastSoldPrefetch(entry.ItemId);

            if (lastSoldPrefetchScratch.Count > 0)
                BatchReprice.RequestLastSoldPrices(lastSoldPrefetchScratch);
        }

        private void AddLastSoldPrefetch(uint itemId)
        {
            if (itemId != 0 && lastSoldPrefetched.Add(itemId))
                lastSoldPrefetchScratch.Add(itemId);
        }

        private void ExpirePendingMenuSelects()
        {
            for (var i = pendingMenuSelects.Count - 1; i >= 0; i--)
            {
                if (DateTime.UtcNow <= pendingMenuSelects[i].Deadline)
                    continue;
                var expired = pendingMenuSelects[i];
                pendingMenuSelects.RemoveAt(i);
                NoteBatchOutcome(expired.BatchToken, BatchListingState.WindowNotOpened);
                Log.Debug($"QuickLister: pending menu-select for '{expired.Name}' expired without a matching RetainerSell window");

                var createdAt = expired.Deadline.AddMilliseconds(-PendingTimeoutMs);
                var sellSeen = lastSellSetupAt >= createdAt
                    ? $"等待期間上架視窗開過（{(DateTime.UtcNow - lastSellSetupAt).TotalSeconds:0.0} 秒前，顯示『{lastSellSetupShown}』，" +
                      (lastSellSetupMatched ? "配給了某一筆待辦）" : "沒配上任何待辦）")
                    : "等待期間沒有上架視窗開啟";
                WriteDiag("選單逾時", expired.ItemId, expired.Name, $"原因=選了出售之後 {PendingTimeoutMs / 1000} 秒內沒等到對應的上架視窗；{sellSeen}");
            }
        }

        private void PumpListingWatches()
        {
            var slotCount = ReadMarketItems(requireLoaded: false);
            var activeRetainer = CurrentRetainerId();

            for (var w = watches.Count - 1; w >= 0; w--)
            {
                var watch = watches[w];

                // 🔴 換僱員之後這個容器是**另一個人的**，同一個索引指的是別的東西。
                // 比對名稱／ItemId 也不夠：同款道具很可能同時掛在好幾名僱員身上。
                if (activeRetainer != 0 && watch.RetainerId != activeRetainer)
                {
                    watches.RemoveAt(w);
                    NoteBatchOutcome(watch.BatchToken, BatchListingState.LeftRetainer);
                    ChatGui.PrintError(watch.Sent
                        ? "[Marketbuddy] ??: you left that retainer before the listing was confirmed - check its price!".Loc(watch.Name)
                        : "[Marketbuddy] ??: automatic confirm was cancelled and you left that retainer - check whether it was put up for sale".Loc(watch.Name));
                    WriteDiag("上架後換僱員", watch.ItemId, watch.Name,
                        $"原因=上架確認前換到別的僱員；{SameItemSlotsText(watch.ItemId, watch.PreListingItems)}（以下格數是新僱員的）");
                    continue;
                }

                var matchedSlot = slotCount < 0
                    ? (short)-1
                    : QuickListMatch.FindNewListingSlot(marketItemsScratch.AsSpan(0, slotCount), watch.ItemId,
                        watch.PreListingItems, claimedSlots, matchedSlots);

                if (matchedSlot >= 0)
                {
                    watches.RemoveAt(w);
                    matchedSlots[matchedSlot] = new MatchedListing(watch.ItemId, watch.RetainerId);
                    recentSourceMatches.Add(new SourceMatch(watch.RetainerId, watch.ItemId, watch.Source, matchedSlot, DateTime.UtcNow));
                    VendorSeller?.NoteQuickListed(watch.Source.Container, watch.Source.Slot, watch.ItemId, watch.Name);
                    if (watch.Sent && watch.BatchToken == 0)
                        claimedThisPump.Add(watch);
                    // 刻意不交給引擎：沒按確認的那一件是使用者自己上架、價格自己填的。認領照留，免得別筆再認到它。
                    if (!watch.Sent)
                    {
                        NoteBatchOutcome(watch.BatchToken, BatchListingState.HandedToUser, matchedSlot);
                        WriteDiag("使用者自行上架", watch.ItemId, watch.Name,
                            $"原因=延後確認放棄後市場格 {matchedSlot} 出現這件道具，是使用者自己按的確認，不交給引擎定價");
                        continue;
                    }

                    // 批次上架那一件已經照算好的價上架：不交給引擎，價格由批次自己核對。
                    if (!watch.NeedsReprice)
                    {
                        NoteBatchOutcome(watch.BatchToken, BatchListingState.Listed, matchedSlot);
                        continue;
                    }

                    claimedSlots.Add(matchedSlot);
                    ChatGui.Print("[Marketbuddy] ??: listed at the price cap, now finding the right price...".Loc(watch.Name));
                    repriceQueue.Add(new PendingReprice
                    {
                        Slot = matchedSlot,
                        Name = watch.Name,
                        ItemId = watch.ItemId,
                        Deadline = DateTime.UtcNow.AddMilliseconds(RepriceQueueTimeoutMs),
                        HardDeadline = DateTime.UtcNow.AddMilliseconds(RepriceQueueHardCapMs),
                        RetainerId = watch.RetainerId,
                    });
                    continue;
                }

                var ageMs = (DateTime.UtcNow - watch.CreatedAt).TotalMilliseconds;
                var stage = QuickListAckTiming.Classify(watch.Sent, ageMs, watch.SlowNoticeSent);
                if (stage == QuickListAckTiming.Stage.Slow)
                {
                    watch.SlowNoticeSent = true;
                    NoteSlowAck(watch, activeRetainer);
                }

                if (stage == QuickListAckTiming.Stage.TimedOut)
                {
                    var waitedSec = QuickListAckTiming.TimeoutMs(watch.Sent) / 1000;
                    watches.RemoveAt(w);
                    NoteBatchOutcome(watch.BatchToken,
                        watch.Sent ? BatchListingState.ConfirmUnclear : BatchListingState.HandedToUser);
                    var retainerState = activeRetainer == 0 ? "目前不在僱員身上" : "還在同一名僱員";
                    var slotsText = SameItemSlotsText(watch.ItemId, watch.PreListingItems);

                    var sourceText = $"{(InventoryType)watch.Source.Container}#{watch.Source.Slot}";

                    // 同一格背包連按兩次：只會有一筆上架，另一筆已經認領並交給引擎了。
                    if (QuickListMatch.FindSiblingMatch(recentSourceMatches, watch.RetainerId, watch.ItemId,
                            watch.Source, watch.CreatedAt, DuplicatePressWindowMs) is { } sibling)
                    {
                        var offset = (sibling.At - watch.CreatedAt).TotalSeconds;
                        WriteDiag("上架確認重複", watch.ItemId, watch.Name,
                            $"原因=同一格背包（{sourceText}）在這次按鍵{(offset >= 0 ? "後" : "前")} {Math.Abs(offset):0.0} 秒已有一筆上架並認領市場格 {sibling.Slot}，這次按鍵沒有另外上架；{retainerState}；{slotsText}");
                        continue;
                    }

                    var timeoutStage = watch.Sent ? "上架確認逾時" : "延後確認未送出";
                    var timeoutWhat = watch.Sent ? "按下確認後" : "延後確認的上架視窗關掉後（沒按確認）";
                    if (SourceStillHoldsStack(watch.Source, watch.ItemId))
                    {
                        ChatGui.PrintError("[Marketbuddy] ??: was not put up for sale (it is still in your bag) - right-click it again".Loc(watch.Name));
                        WriteDiag(timeoutStage, watch.ItemId, watch.Name,
                            $"原因={timeoutWhat} {waitedSec} 秒內市場格沒出現這件道具，背包原格（{sourceText}）還是同一件同數量 {watch.Source.Quantity}；{retainerState}；{slotsText}");
                        continue;
                    }

                    ChatGui.PrintError(watch.Sent
                        ? "[Marketbuddy] ??: could not confirm the listing; if it is up, its price is the cap - check it!".Loc(watch.Name)
                        : "[Marketbuddy] ??: automatic confirm was cancelled and it could not be told whether it was put up for sale - check the sale list".Loc(watch.Name));
                    WriteDiag(timeoutStage, watch.ItemId, watch.Name,
                        $"原因={timeoutWhat} {waitedSec} 秒內市場格沒出現這件道具，背包原格（{sourceText}）已經不是原本那一疊；{retainerState}；{slotsText}");
                }
            }

            if (claimedThisPump.Count > 0)
                DropDuplicatePressWatches();
        }

        /// <summary>
        /// 同一格背包重按的另一筆永遠認領不到市場格；認領成功的當下就收掉，免得它佔著「在途上架」45 秒。
        /// 批次上架與沒按確認的不動。
        /// </summary>
        private void DropDuplicatePressWatches()
        {
            foreach (var claimed in claimedThisPump)
            {
                var claimedKey = new PressKey(claimed.RetainerId, claimed.ItemId, claimed.Source, claimed.CreatedAt);
                for (var j = watches.Count - 1; j >= 0; j--)
                {
                    var other = watches[j];
                    if (!other.Sent || other.BatchToken != 0 ||
                        !QuickListMatch.IsDuplicatePress(claimedKey,
                            new PressKey(other.RetainerId, other.ItemId, other.Source, other.CreatedAt), DuplicatePressWindowMs))
                        continue;
                    watches.RemoveAt(j);
                    WriteDiag("上架確認重複", other.ItemId, other.Name,
                        $"原因=同一格背包（{(InventoryType)other.Source.Container}#{other.Source.Slot}）的另一次按鍵已認領市場格，這次按鍵沒有另外上架，不再等逾時");
                }
            }

            claimedThisPump.Clear();
        }

        /// <summary>
        /// 按下確認後 <see cref="QuickListAckTiming.SlowNoticeMs"/> 還沒看到市場格：繼續等，只告訴使用者還在確認。
        /// 同一格背包已有別筆認領＝這筆是重按，不再提示。批次上架自己會講結果。
        /// </summary>
        private void NoteSlowAck(ListingWatch watch, ulong activeRetainer)
        {
            if (QuickListMatch.FindSiblingMatch(recentSourceMatches, watch.RetainerId, watch.ItemId,
                    watch.Source, watch.CreatedAt, DuplicatePressWindowMs) != null)
                return;

            if (watch.BatchToken == 0)
                ChatGui.Print("[Marketbuddy] ??: still waiting for the server to confirm the listing - please don't press again, pricing continues once it shows up".Loc(watch.Name));
            var sourceText = $"{(InventoryType)watch.Source.Container}#{watch.Source.Slot}";
            WriteDiag("上架確認較慢", watch.ItemId, watch.Name,
                $"原因=按下確認後 {QuickListAckTiming.SlowNoticeMs / 1000} 秒市場格還沒出現這件道具，繼續等到 {QuickListAckTiming.SentTimeoutMs / 1000} 秒；" +
                $"背包原格（{sourceText}）{(SourceStillHoldsStack(watch.Source, watch.ItemId) ? "還是同一件同數量" : "已經不是原本那一疊")}；" +
                $"{(activeRetainer == 0 ? "目前不在僱員身上" : "還在同一名僱員")}；{SameItemSlotsText(watch.ItemId, watch.PreListingItems)}");
        }

        /// <summary>背包原格還是同一件、同數量＝這次確認什麼都沒搬走。只在呼叫當幀讀；讀不到算「不是」。</summary>
        private static bool SourceStillHoldsStack(ListingSource source, uint itemId)
        {
            var item = ReadSlotChecked((InventoryType)source.Container, source.Slot);
            return item != null && item->ItemId == itemId && item->Quantity == source.Quantity;
        }

        /// <summary>背包原格現在的道具 id；空格或讀不到回 0。只在呼叫當幀讀。</summary>
        private static uint ReadSourceItemId(ListingSource source)
        {
            var item = ReadSlotChecked((InventoryType)source.Container, source.Slot);
            return item == null ? 0 : item->ItemId;
        }

        /// <summary>
        /// 當幀讀某一格；容器沒載入、Items 是 null 或格號越界回 null。
        /// 🔴 不可只靠 GetInventorySlot 的回傳值非 null：Items 為 null 時它回的是假指標（例如離開僱員之後的僱員物品欄）。
        /// </summary>
        internal static InventoryItem* ReadSlotChecked(InventoryType type, int index)
        {
            var inventoryManager = InventoryManager.Instance();
            var container = inventoryManager == null ? null : inventoryManager->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded || container->Items == null || index < 0 || index >= container->Size)
                return null;
            return container->GetInventorySlot(index);
        }

        /// <summary>
        /// 把目前這名僱員的市場容器讀進 <see cref="marketItemsScratch"/>（空格＝0），回格數；讀不到回 -1。只在呼叫當幀讀。
        /// </summary>
        private int ReadMarketItems(bool requireLoaded)
        {
            var inventoryManager = InventoryManager.Instance();
            var container = inventoryManager == null
                ? null
                : inventoryManager->GetInventoryContainer(InventoryType.RetainerMarket);
            if (container == null || container->Size <= 0 || (requireLoaded && !container->IsLoaded))
                return -1;

            var size = (int)container->Size;
            if (marketItemsScratch.Length < size)
                marketItemsScratch = new uint[size];
            for (short i = 0; i < size; i++)
            {
                var slot = inventoryManager->GetInventorySlot(InventoryType.RetainerMarket, i);
                marketItemsScratch[i] = slot == null ? 0 : slot->ItemId;
            }

            return size;
        }

        /// <summary>認領過的格一旦換了道具（下架、賣掉）或換了僱員就放掉；容器沒載入時只看僱員。</summary>
        private void PruneMatchedSlots()
        {
            var cutoff = DateTime.UtcNow.AddMilliseconds(-QuickListAckTiming.SiblingRetentionMs(DuplicatePressWindowMs));
            for (var i = recentSourceMatches.Count - 1; i >= 0; i--)
            {
                if (recentSourceMatches[i].At < cutoff)
                    recentSourceMatches.RemoveAt(i);
            }
            if (matchedSlots.Count == 0)
                return;

            var slotCount = ReadMarketItems(requireLoaded: true);
            var drop = QuickListMatch.StaleReservations(matchedSlots, CurrentRetainerId(),
                slotCount < 0 ? null : marketItemsScratch, slotCount);
            if (drop == null)
                return;
            foreach (var slotIndex in drop)
                matchedSlots.Remove(slotIndex);
        }

        /// <summary>
        /// 目前這名僱員的 ID；不在僱員身上時回 0。
        /// 佇列裡的市場格索引只在**同一名僱員**身上有意義，所以每個項目都要綁著它。
        /// </summary>
        /// <summary>
        /// 這個角色其他可用僱員的掛單數（鈴清單順序）；當幀抄值、不留指標、不發請求。僱員資料沒載入回 null。
        /// 本插件的紀錄只在僱員銷售紀錄開著且已讀回時採用：關著時紀錄不會跟著上架更新。
        /// </summary>
        private static List<PeerRetainer>? ReadPeerRetainers()
        {
            var retainerManager = RetainerManager.Instance();
            if (retainerManager == null || !retainerManager->IsReady)
                return null;

            var activeId = CurrentRetainerId();
            var useSnapshots = Configuration.GetOrLoad().RetainerSalesLogEnabled && RetainerMarketState.Loaded;
            var peers = new List<PeerRetainer>();
            var count = retainerManager->GetRetainerCount();
            for (var i = 0u; i < count; i++)
            {
                var retainer = retainerManager->GetRetainerBySortedIndex(i);
                if (retainer == null || retainer->RetainerId == 0 || !retainer->Available || retainer->RetainerId == activeId)
                    continue;
                var slots = RetainerSlotsReader.Of(retainer->RetainerId, string.Empty, retainer->MarketItemCount, useSnapshots);
                peers.Add(new PeerRetainer(retainer->NameString, slots.Listed, slots.RecordedAtUtc, retainer->MarketItemCount));
            }

            return peers;
        }

        private static ulong CurrentRetainerId()
        {
            var retainerManager = RetainerManager.Instance();
            var active = retainerManager == null ? null : retainerManager->GetActiveRetainer();
            return active == null ? 0 : active->RetainerId;
        }

        /// <summary>上一次記錄過的阻塞原因；只在原因改變時才寫 log，避免每幀洗版。</summary>
        private string lastBlockReason = string.Empty;

        private void NoteBlockReason(string reason)
        {
            if (reason == lastBlockReason)
                return;
            lastBlockReason = reason;
            // 診斷開關關著時不寫；把「詳細市場診斷」打開才寫 Information。
            MarketDiag.Trace($"[Marketbuddy] [MBDIAG] QUICKLIST-BLOCKED {reason}");
        }

        /// <summary>上一次跑 <see cref="PumpRepriceQueue"/> 的時刻，用來算出要把軟期限往後推多久。</summary>
        private DateTime lastQueuePump = DateTime.MinValue;

        private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

        private void PumpRepriceQueue()
        {
            var now = DateTime.UtcNow;
            // ⚠️ 這個函式只在佇列非空時才被呼叫，所以 lastQueuePump 可能是「上一批處理完」
            // 的很久以前——直接拿差值去延後期限，會在第一幀就把軟期限推掉好幾分鐘，
            // 等於期限形同虛設。夾在一幀的合理上限（遊戲卡頓／alt-tab 也一樣安全）。
            var elapsed = lastQueuePump == DateTime.MinValue
                ? TimeSpan.Zero
                : Min(now - lastQueuePump, TimeSpan.FromSeconds(1));
            lastQueuePump = now;

            // 🔴 為什麼要先判斷「被誰擋住」再決定期限要不要倒數：
            // 被**我們自己的**巡迴／引擎佔用時，這一格並沒有卡住，只是還沒輪到它。
            // 讓期限在那段時間繼續倒數，等於「使用者一邊巡迴一邊快速上架就會有道具
            // 被靜默丟掉、永久停在 999999999」。
            var blocked =
                engine.IsRunning ? "engine already running"
                : tour.IsRunning ? "multi-retainer tour running"
                : IPCManager.IsLocked ? "IPC locked by another plugin"
                : !gui.IsRetainerSellListOpen ? "RetainerSellList not open"
                : string.Empty;

            // 前三個是「我們（或別的外掛）合法佔著引擎，等一下就會輪到」——暫停倒數。
            // 「出售品視窗沒開」不算：那代表使用者已經走開，這一格在這個僱員身上，
            // 不會自己好起來，該讓它照常到期並告訴使用者。
            var pauseCountdown = blocked.Length > 0 && blocked != "RetainerSellList not open";

            var activeRetainer = CurrentRetainerId();

            for (var i = repriceQueue.Count - 1; i >= 0; i--)
            {
                var entry = repriceQueue[i];
                if (blocked.Length > 0)
                    entry.LastBlock = blocked;

                // 🔴 使用者換到別的僱員了：這個 Slot 索引在新僱員的市場容器裡指的是
                // 不相干的道具，繼續留著遲早會改到別人的東西。立刻放棄並說清楚。
                if (activeRetainer != 0 && entry.RetainerId != activeRetainer)
                {
                    repriceQueue.RemoveAt(i);
                    claimedSlots.Remove(entry.Slot);
                    ChatGui.PrintError("[Marketbuddy] ??: still listed at the price cap (??) - you moved to another retainer, so reprice it manually!"
                        .Loc(entry.Name, Configuration.MAX_PRICE));
                    WriteDiag("定價佇列換僱員", entry.ItemId, entry.Name,
                        $"原因=輪到定價前換到別的僱員（原市場格 {entry.Slot}）；最後擋住的原因={OrUnknown(entry.LastBlock)}（以下格數是新僱員的）");
                    continue;
                }

                if (pauseCountdown)
                {
                    // 還沒輪到它，不算它的時間。硬期限照走。
                    entry.Deadline += elapsed;
                }

                if (now <= entry.Deadline && now <= entry.HardDeadline)
                    continue;

                repriceQueue.RemoveAt(i);
                claimedSlots.Remove(entry.Slot);
                // 🔑 放棄時**要講為什麼**：只說「請手動定價」使用者看不出是撞到什麼。
                ChatGui.PrintError(entry.LastBlock.Length > 0
                    ? "[Marketbuddy] ??: still listed at the price cap (??) - gave up after being blocked by: ?? - reprice it manually!"
                        .Loc(entry.Name, Configuration.MAX_PRICE, entry.LastBlock)
                    : "[Marketbuddy] ??: still listed at the price cap (??) - reprice it manually!"
                        .Loc(entry.Name, Configuration.MAX_PRICE));
                var whichDeadline = now > entry.HardDeadline ? $"{RepriceQueueHardCapMs / 60000} 分鐘硬上限" : $"{RepriceQueueTimeoutMs / 1000} 秒期限";
                WriteDiag("定價佇列放棄", entry.ItemId, entry.Name,
                    $"原因=引擎沒在{whichDeadline}內接手（市場格 {entry.Slot}）；最後擋住的原因={OrUnknown(entry.LastBlock)}；引擎上次拒絕={OrUnknown(engine.LastStartRefusalReason)}");
            }

            if (repriceQueue.Count == 0)
            {
                lastBlockReason = string.Empty;
                return;
            }

            // 🔴 佇列非空卻動不了時把原因記下來（否則「排進佇列卻沒人接手」在 log 裡完全沒有線索）——
            // 只在原因「改變」時記一次，不會洗版。
            if (blocked.Length > 0)
            {
                NoteBlockReason($"{blocked} (queued={repriceQueue.Count}, head='{repriceQueue[0].Name}'" +
                                (pauseCountdown ? ", countdown paused" : "") + ")");
                return;
            }

            var next = repriceQueue[0];
            // 引擎照格號接手、讀到什麼就定什麼價；那一格已經換成別的道具時交出去會改到不相干的東西。
            if (MarketSlotHoldsOtherItem(next.Slot, next.ItemId, out var otherItemId))
            {
                repriceQueue.RemoveAt(0);
                claimedSlots.Remove(next.Slot);
                WriteDiag("定價佇列道具已離開", next.ItemId, next.Name,
                    $"原因=輪到定價時市場格 {next.Slot} 已經是別的道具（#{otherItemId}），沒有交給引擎");
                return;
            }

            if (engine.StartQuickReprice(next.Slot))
            {
                lastBlockReason = string.Empty;
                repriceQueue.RemoveAt(0);
                claimedSlots.Remove(next.Slot);
                return;
            }

            // On false: the engine cannot start right now; retry until the deadline.
            // StartQuickReprice 內部自己有更細的原因（CanStart 的 reason），這裡把它撈出來。
            NoteBlockReason($"engine refused: {engine.LastStartRefusalReason} (queued={repriceQueue.Count}, head='{next.Name}')");
        }

        /// <summary>容器已載入且那一格是另一件（非空）道具才回 true；空格或讀不到交給原本的重試路徑。</summary>
        private static bool MarketSlotHoldsOtherItem(short slotIndex, uint itemId, out uint otherItemId)
        {
            otherItemId = 0;
            var inventoryManager = InventoryManager.Instance();
            var container = inventoryManager == null
                ? null
                : inventoryManager->GetInventoryContainer(InventoryType.RetainerMarket);
            if (container == null || !container->IsLoaded)
                return false;
            var slot = inventoryManager->GetInventorySlot(InventoryType.RetainerMarket, slotIndex);
            if (slot == null || slot->ItemId == 0 || slot->ItemId == itemId)
                return false;
            otherItemId = slot->ItemId;
            return true;
        }

        private static string ResolveItemName(InventoryItem* item, out string[] nameCandidates)
        {
            var baseName = string.Empty;
            nameCandidates = [];
            var itemSheet = DataManager.GetExcelSheet<Item>();
            if (itemSheet != null && itemSheet.TryGetRow(item->ItemId, out var row))
            {
                baseName = row.Name.ExtractText();
                nameCandidates = ItemNameMatch.Candidates(baseName, row.Singular.ExtractText());
            }

            var name = baseName.Length > 0 ? baseName : $"#{item->ItemId}";
            if ((item->Flags & InventoryItem.ItemFlags.HighQuality) != 0)
                name += $" {(char)SeIconChar.HighQuality}";
            return name;
        }

        private static string OrUnknown(string s) => s.Length > 0 ? s : "不知道";

        /// <summary>
        /// 快速上架失敗出口的診斷，前綴 <c>[QuickListDiag]</c>。只在失敗事件當下呼叫一次（不是每幀）；
        /// 不掛詳細市場診斷開關。讀不到的欄位寫「不知道」，不省略。原生物件只在這一幀讀、不保存。
        /// </summary>
        private void WriteDiag(string stage, uint itemId, string name, string detail)
        {
            try
            {
                var engineText = engine.IsRunning ? $"跑中（佇列 {engine.QueuedJobCount}）" : "閒置";
                Log.Information(
                    $"[QuickListDiag] 階段={stage} 道具={OrUnknown(name)}(#{itemId}) {detail} " +
                    $"市場格={MarketSlotsText()} 上架視窗={RetainerSellStateText()} " +
                    $"出售清單={(gui.IsRetainerSellListOpen ? "開著" : "關著")} 引擎={engineText} " +
                    $"快速上架待辦=選單{pendingMenuSelects.Count}/等確認{watches.Count}/等定價{repriceQueue.Count}");
            }
            catch (Exception e)
            {
                Log.Information($"[QuickListDiag] 階段={stage} 道具={OrUnknown(name)}(#{itemId}) 診斷本身失敗：{e.Message}");
            }
        }

        /// <summary>「已佔 N/上限 M（僱員資料報 K）」；容器沒載入時整段寫不知道。</summary>
        private static string MarketSlotsText()
        {
            var retainerManager = RetainerManager.Instance();
            var active = retainerManager == null ? null : retainerManager->GetActiveRetainer();
            var retainerCount = active == null ? "不知道" : active->MarketItemCount.ToString();

            var inventoryManager = InventoryManager.Instance();
            var container = inventoryManager == null
                ? null
                : inventoryManager->GetInventoryContainer(InventoryType.RetainerMarket);
            if (container == null || !container->IsLoaded || container->Size <= 0)
                return $"不知道（僱員資料報 {retainerCount}）";

            var occupied = 0;
            for (short i = 0; i < container->Size; i++)
            {
                var slot = inventoryManager->GetInventorySlot(InventoryType.RetainerMarket, i);
                if (slot != null && slot->ItemId != 0)
                    occupied++;
            }

            return $"已佔 {occupied}/上限 {container->Size}（僱員資料報 {retainerCount}）";
        }

        /// <summary>
        /// 目前這名僱員的市場容器已載入，且已佔＋已送出還沒出現在市場格的筆數 ≥ 上限才回 true。不在僱員身上、容器沒載入、
        /// 上限讀不到一律回 false（照舊送出）。已經出現在市場格、只是還沒認領的那筆不重複算。只在呼叫當幀讀，不保存指標。
        /// </summary>
        internal bool TryReadFullMarket(out int occupied, out int inFlight, out int capacity)
        {
            occupied = 0;
            inFlight = 0;
            capacity = 0;
            var retainerId = CurrentRetainerId();
            if (retainerId == 0)
                return false;
            var size = ReadMarketItems(requireLoaded: true);
            if (size <= 0)
                return false;

            capacity = size;
            var slotItems = marketItemsScratch.AsSpan(0, size);
            foreach (var itemId in slotItems)
            {
                if (itemId != 0)
                    occupied++;
            }

            if (watchScratch.Length < watches.Count)
                watchScratch = new InFlightWatch[watches.Count * 2];
            for (var i = 0; i < watches.Count; i++)
                watchScratch[i] = new InFlightWatch(watches[i].RetainerId, watches[i].ItemId, watches[i].Sent, watches[i].PreListingItems);
            inFlight = QuickListMatch.CountUnlandedInFlight(slotItems, retainerId, watchScratch.AsSpan(0, watches.Count), claimedSlots, matchedSlots);

            return occupied + inFlight >= capacity;
        }

        /// <summary>以名稱查當幀的 RetainerSell；不保存位址。</summary>
        private static string RetainerSellStateText()
        {
            var addon = Commons.GetUnitBase("RetainerSell");
            if (addon == null)
                return "沒開";
            return addon->IsVisible ? "看得到" : "已載入但隱藏";
        }

        /// <summary>市場裡同一個道具 id 現在佔了幾格、其中幾格是上架前就有的、幾格已被別的快速上架認領。</summary>
        private string SameItemSlotsText(uint itemId, Dictionary<short, uint> preListingItems)
        {
            var inventoryManager = InventoryManager.Instance();
            var container = inventoryManager == null
                ? null
                : inventoryManager->GetInventoryContainer(InventoryType.RetainerMarket);
            if (container == null || !container->IsLoaded || container->Size <= 0)
                return "同道具在市場的格數=不知道";

            int total = 0, pre = 0, claimed = 0;
            for (short i = 0; i < container->Size; i++)
            {
                var slot = inventoryManager->GetInventorySlot(InventoryType.RetainerMarket, i);
                if (slot == null || slot->ItemId != itemId)
                    continue;
                total++;
                if (preListingItems.TryGetValue(i, out var preItem) && preItem == itemId)
                    pre++;
                else if (claimedSlots.Contains(i) || matchedSlots.ContainsKey(i))
                    claimed++;
            }

            return $"同道具在市場 {total} 格（上架前已有 {pre}、已被別的快速上架認領 {claimed}）";
        }

        private static Dictionary<short, uint> GetOccupiedMarketItems()
        {
            var occupied = new Dictionary<short, uint>();
            var inventoryManager = InventoryManager.Instance();
            var container = inventoryManager == null
                ? null
                : inventoryManager->GetInventoryContainer(InventoryType.RetainerMarket);
            if (container == null)
                return occupied;

            for (short i = 0; i < container->Size; i++)
            {
                var slot = inventoryManager->GetInventorySlot(InventoryType.RetainerMarket, i);
                if (slot != null && slot->ItemId != 0)
                    occupied[i] = slot->ItemId;
            }

            return occupied;
        }
    }
}
