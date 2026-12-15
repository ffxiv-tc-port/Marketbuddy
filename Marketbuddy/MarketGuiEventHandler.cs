using System;
using System.Numerics;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Game.Text;
using Dalamud.Logging;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.Attributes;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.NativeWrapper;
using Marketbuddy.Common;
using static Marketbuddy.Common.Dalamud;

namespace Marketbuddy
{
    public unsafe class MarketGuiEventHandler : IDisposable
    {
        internal Configuration conf => Configuration.GetOrLoad();

        /// <summary>Injected after construction; shares the delist thresholds and tax logic with the batch engine.</summary>
        internal BatchReprice? BatchEngine { get; set; }

        /// <summary>Injected after construction; shares the mutual-exclusion state with the delist engine.</summary>
        internal BatchDelist? DelistEngine { get; set; }

        /// <summary>Injected after construction; the cross-world price survey (read-only, manual only).</summary>
        internal PriceSurvey? Survey { get; set; }

        /// <summary>Injected after construction; lets the quick-list flow take over RetainerSell when it opened it.</summary>
        internal QuickLister? QuickLister { get; set; }

        /// <summary>
        /// Injected after construction; the pending-actions worklist driver.
        /// 🔴 純計算與「把某一格交給既有的重掛引擎」，本身不改任何價格。
        /// </summary>
        internal PendingActionsBuilder? Pending { get; set; }

        /// <summary>
        /// Injected after construction; the retainer sales observer.
        /// 🔴 純唯讀：畫面只跟它要診斷字串，沒有任何路徑會透過它改變遊戲狀態。
        /// </summary>
        internal RetainerMarketWatcher? SalesWatcher { get; set; }

        /// <summary>Injected after construction; 下架回背包之後交給僱員賣給商店（只在使用者按下按鈕時動）。</summary>
        internal VendorSeller? VendorSeller { get; set; }

        /// <summary>Injected after construction; 批次上架（只在使用者按下按鈕時動）。</summary>
        internal BatchLister? BatchLister { get; set; }

        // 三扇視窗的位址每次都向遊戲重查，不跨幀保存。「開著」＝查得到且版面已載入
        // （對應原本 PostSetup 之後才算開；建立中、版面還沒載好的那幾幀不算）。不看 IsVisible：隱藏中仍算開著。
        internal bool IsRetainerSellListOpen => IsLoaded(Commons.GetUnitBase("RetainerSellList"));

        internal bool IsRetainerListOpen => IsLoaded(Commons.GetUnitBase("RetainerList"));

        private static bool IsLoaded(AtkUnitBase* addon)
            => addon != null && addon->UldManager.LoadedState == AtkLoadState.Loaded;

        /// <summary>
        /// True while the market price list (ItemSearchResult) is open, be it
        /// the standalone market board search or the "compare prices" popup
        /// opened from a retainer's sell window. Used by <see cref="ManualRequery"/>
        /// to know when to watch for a stalled/throttled query.
        /// </summary>
        internal bool IsItemSearchResultOpen => IsLoaded(Commons.GetUnitBase("ItemSearchResult"));

        public MarketGuiEventHandler()
        {
            AddonLifecycle.RegisterListener(AddonEvent.PostReceiveEvent, "ItemSearchResult", OnItemSearchResultReceiveEvent);

            AddonLifecycle.RegisterListener(AddonEvent.PostSetup, "RetainerSell", OnRetainerSellSetup);
            AddonLifecycle.RegisterListener(AddonEvent.PostSetup, "ItemSearchResult", OnItemSearchResultSetup);
        }

        /// <summary>
        /// 僱員選單目前的螢幕矩形：左上角座標與**已套用縮放**的尺寸。
        /// 巡迴面板靠它貼在原生視窗右邊並跟著它跑。
        /// 🔴 與 <see cref="AddonRetainerSellList_Frame"/> 同一套作法，只讀已建模的**純欄位**，
        /// 不呼叫任何特徵碼解析的原生函式（理由見那個方法的說明）。
        /// </summary>
        internal unsafe bool AddonRetainerList_Frame(out Vector2 topLeft, out Vector2 size)
        {
            topLeft = Vector2.Zero;
            size = Vector2.Zero;
            var addon = Commons.GetUnitBase("RetainerList");
            if (addon == null || !addon->IsVisible || addon->RootNode == null ||
                addon->UldManager.LoadedState != AtkLoadState.Loaded)
                return false;

            var scale = PanelPlacementMath.SafeScale(addon->Scale);

            topLeft = new Vector2(addon->X, addon->Y);
            size = new Vector2(addon->RootNode->Width * scale, addon->RootNode->Height * scale);
            return true;
        }

        private void OnItemSearchResultSetup(AddonEvent type, AddonArgs args)
        {
            DebugMessage("AddonItemSearchResult.OnSetup");
            IntPtr addon = args.Addon;

            if (!IPCManager.IsLocked)
            {
                bool shouldOpenHistory = conf.AutoOpenHistory && !conf.HoldAltHistoryHandling
                                     || conf.AutoOpenHistory && conf.HoldAltHistoryHandling && !Keys[VirtualKey.MENU]
                                     || !conf.AutoOpenHistory && conf.HoldAltHistoryHandling && Keys[VirtualKey.MENU];

                if (shouldOpenHistory)
                    try
                    {
                        //open history on opening the list
                        var history = ((AddonItemSearchResult*)addon)->History->AtkComponentBase.OwnerNode;
                        //Client::UI::AddonItemSearchResult.ReceiveEvent this=0x1CC2BF42BD0 evt=EventType.CHANGE               a3=23  a4=0x1CCD86C1460 a5=0x90EF96E598
                        // 切頁籤不會關掉視窗，所以是 Auxiliary（各自 key）；
                        // 但那扇窗若已經被「回答」過（例如已經送出關閉），守衛一樣會擋下。
                        if (AddonPressGuard.TryPress("ItemSearchResult", addon, PressKind.Auxiliary, 23))
                            Commons.SendClick(addon, EventType.CHANGE, 23, history);
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "Houston, we have a problem");
                    }
            }
        }

        private void OnRetainerSellSetup(AddonEvent type, AddonArgs args)
        {
            DebugMessage("AddonRetainerSell.OnSetup");
            IntPtr addon = args.Addon;

            // A quick-list opened this window: its own listener fills the cap price and
            // confirms (or defers the confirm); skip the normal accelerator flow (auto
            // compare / CTRL paste) entirely. Both checks are needed because the two
            // PostSetup listeners run in no guaranteed order.
            if (QuickLister is { } quickLister && (quickLister.IsQuickListPending || quickLister.OwnsSellWindow(addon)))
                return;

            if (!IPCManager.IsLocked)
            {
                if (conf.HoldCtrlToPaste && Keys[VirtualKey.CONTROL])
                {
                    var cbValue = ImGuiEx.GetClipboardText();
                    if (int.TryParse(cbValue, out var priceValue) && priceValue > 0)
                        SetPrice(priceValue, CtrlPasteHold(addon, priceValue));
                    else
                        ChatGui.PrintError("[Marketbuddy] Clipboard does not contain a valid price".Loc());
                }
                else if (conf.AutoOpenComparePrices && !conf.HoldShiftToStop ||
                         conf.AutoOpenComparePrices && conf.HoldShiftToStop && !Keys[VirtualKey.SHIFT] ||
                         !conf.AutoOpenComparePrices && conf.HoldShiftToStop && Keys[VirtualKey.SHIFT])
                {
                    try
                    {
                        //open compare prices list on opening sell price selection
                        var comparePrices = ((AddonRetainerSell*)addon)->ComparePrices->AtkComponentBase.OwnerNode;
                        // Client::UI::AddonRetainerSell.ReceiveEvent this=0x214C05CB480 evt=EventType.CHANGE               a3=4   a4=0x2146C18C210 (src=0x214C05CB480; tgt=0x214606863B0) a5=0xBB316FE6C8
                        // 開比價視窗不會關掉 RetainerSell，所以是 Auxiliary。
                        if (AddonPressGuard.TryPress("RetainerSell", addon, PressKind.Auxiliary, 4))
                            Commons.SendClick(addon, EventType.CHANGE, 4, comparePrices);
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "Houston, we have a problem");
                    }
                }
            }
        }

        private void OnItemSearchResultReceiveEvent(AddonEvent type, AddonArgs args)
        {
            var eventArgs = (AddonReceiveEventArgs)args;
            var eventType = eventArgs.AtkEventType;
            var nodeParam = eventArgs.Data;
            if (!IPCManager.IsLocked)
            {
                if (conf.AutoInputNewPrice || conf.SaveToClipboard)
                    if (eventType == 35 && nodeParam != IntPtr.Zero) // && (*eventInfoStruct) != null ) // click
                        try
                        {
                            var picked = getPricePerItem(nodeParam, out var unreadableWhy);
                            if (RelistPricing.ComparePickPrice(picked, conf.UndercutRuleSnapshot()) is not { } price)
                            {
                                OnUnreadablePick(unreadableWhy);
                                return;
                            }

                            // 🔴 異常低價保護：點到的那一列如果就是整頁最便宜的、而且它比
                            //    下一位賣家便宜太多倍，那多半是對方少打一個 0。
                            //    ⚠️ 這裡刻意**只**用同業基準：手動上架時「我現在賣多少」根本不存在
                            //    （出售品視窗第一次上架時也是這條路），所以查不到掛單快取時一律放行 ——
                            //    寧可不擋，也不要擋住使用者自己按下去的那一下。
                            if (TryBlockAnomalousPick(picked))
                                return;

                            SetPrice(price);
                        }
                        catch (Exception e)
                        {
                            ChatGui.PrintError(
                                "[Marketbuddy] Error getting price per item or setting the new price. Use /xllog to see the error and submit it in a github issue"
                                    .Loc());
                            Log.Error(e, "Error getting price per item or setting the new price");
                        }
            }
        }

        /// <summary>
        /// 出售品視窗目前的螢幕矩形：左上角座標與**已套用縮放**的尺寸。
        /// 重掛面板靠它貼在原生視窗下方並跟著它跑。
        /// 🔴 與 <see cref="LiveSellList"/> 同一套作法，刻意只讀已建模的**純欄位**
        /// （X / Y / RootNode->Width / RootNode->Height / Scale），不呼叫
        /// GetScaledWidth() 之類**特徵碼解析**的原生函式——台服上解到錯的函式就是
        /// AccessViolation，而 AVE 在 .NET Core 是 corrupted-state exception，try/catch 攔不到。
        /// </summary>
        internal unsafe bool AddonRetainerSellList_Frame(out Vector2 topLeft, out Vector2 size)
        {
            topLeft = Vector2.Zero;
            size = Vector2.Zero;
            var addon = Commons.GetUnitBase("RetainerSellList");
            if (addon == null || !addon->IsVisible || addon->RootNode == null ||
                addon->UldManager.LoadedState != AtkLoadState.Loaded)
                return false;

            var scale = PanelPlacementMath.SafeScale(addon->Scale);

            topLeft = new Vector2(addon->X, addon->Y);
            size = new Vector2(addon->RootNode->Width * scale, addon->RootNode->Height * scale);
            return true;
        }

        public void Dispose()
        {
            AddonLifecycle.UnregisterListener(AddonEvent.PostReceiveEvent, "ItemSearchResult", OnItemSearchResultReceiveEvent);

            AddonLifecycle.UnregisterListener(AddonEvent.PostSetup, "RetainerSell", OnRetainerSellSetup);
            AddonLifecycle.UnregisterListener(AddonEvent.PostSetup, "ItemSearchResult", OnItemSearchResultSetup);
        }

        /// <param name="holdConfirm">非 null＝只填價、不關比價窗、不按確認，並把這段話印到聊天欄（CTRL 貼上的保護）。</param>
        private unsafe void SetPrice(int newPrice, string? holdConfirm = null)
        {
            var retainerSell = Commons.GetUnitBase("RetainerSell");
            if (retainerSell == null) return;

            if (TryBlockListing(retainerSell, newPrice))
                return;

            if (retainerSell->UldManager.NodeListCount != 23)
                throw new MarketException("Unexpected fields in addon RetainerSell");

            var priceComponentNumericInput = GetNumericInput(retainerSell, 15);
            var quantityComponentNumericInput = GetNumericInput(retainerSell, 11);
            DebugMessage($"componentNumericInput: {new IntPtr(priceComponentNumericInput).ToString("X")}");
            DebugMessage($"componentNumericInput: {new IntPtr(quantityComponentNumericInput).ToString("X")}");

            if (conf.AutoInputNewPrice && priceComponentNumericInput != null)
            {
                priceComponentNumericInput->SetValue(newPrice);

                if (conf.UseMaxStackSize && quantityComponentNumericInput != null)
                {
                    var quantityTextNode =
                        quantityComponentNumericInput->AtkComponentInputBase.AtkTextNode;
                    if (quantityTextNode != null)
                    {
                        var quantityValueString = Commons.Utf8StringToString(quantityTextNode->NodeText);
                        DebugMessage($"qty: {quantityValueString}");
                        if (int.TryParse(quantityValueString, out var quantityValue))
                        {
                            if (quantityValue > conf.MaximumStackSize)
                                quantityComponentNumericInput->SetValue(conf.MaximumStackSize);
                        }
                    }
                }
            }

            if (conf.SaveToClipboard)
                ImGui.SetClipboardText(newPrice.ToString());

            DebugMessage($"Asking price of {newPrice} gil set and copied to clipboard.");

            if (!conf.AutoConfirmNewPrice) return;

            if (holdConfirm != null)
            {
                ChatGui.PrintError("[Marketbuddy] " + holdConfirm);
                return;
            }

            // close ItemSearchResult
            // Component::GUI::AtkComponentWindow.ReceiveEvent this=0x1AC801863B0 evt=EventType.CHANGE               a3=2   a4=0x1AC66640090 (src=0x1AC801863B0; tgt=0x1AC98B47EA0) a5=0x4AAAEFE388
            CloseItemSearchResultWindow();

            // click confirm on RetainerSell
            // Client::UI::AddonRetainerSell.ReceiveEvent this=0x214B4D360E0 evt=EventType.CHANGE               a3=21  a4=0x214B920D2E0 (src=0x214B4D360E0; tgt=0x21460686550) a5=0xBB316FE6C8
            // 🔴 Confirm 送出之後視窗會留到伺服器回應才關 —— 那幾幀裡 GetUnitBase 仍然
            //    回得到它。SetPrice 可以被第二次列項事件重入，重送 Confirm 就是原生 AVE。
            var addonRetainerSell = (AddonRetainerSell*)retainerSell;
            if (AddonPressGuard.TryPress("RetainerSell", (nint)retainerSell, PressKind.Terminal))
                Commons.SendClick(new IntPtr(addonRetainerSell), EventType.CHANGE, 21, addonRetainerSell->Confirm);
        }

        /// <summary>
        /// 取出 RetainerSell 底下第 nodeIndex 個節點所掛的數值輸入元件,取不到就回 null。
        ///
        /// 呼叫端已經用 NodeListCount == 23 擋掉版面不符的情況,但那只保證索引在範圍內 ——
        /// NodeList[n] 本身仍可能是 null,而 AtkResNode.GetComponent() 是 [MemberFunction]
        /// 原生呼叫,對 null 節點呼叫就是攔不到的 AVE。這裡把「節點存在」與「索引在範圍內」
        /// 兩件事都驗過再呼叫。
        /// </summary>
        private static unsafe AtkComponentNumericInput* GetNumericInput(AtkUnitBase* addon, int nodeIndex)
        {
            if (addon == null)
                return null;

            ref var uld = ref addon->UldManager;
            if (uld.NodeList == null || nodeIndex < 0 || nodeIndex >= uld.NodeListCount)
                return null;

            var node = uld.NodeList[nodeIndex];
            if (node == null || (int)node->Type < 1000)
                return null;

            return (AtkComponentNumericInput*)((AtkComponentNode*)node)->Component;
        }

        /// <summary>
        /// Closes the "compare prices" window by replaying the window-close event.
        /// WindowNode / Component / NodeList[7] / GetComponent() 任何一層是 null 都會解參考,
        /// 而 GetComponent() 本身是 [MemberFunction] 原生呼叫、對 null 節點呼叫即 AVE;
        /// AVE 在 .NET Core 屬於 corrupted-state exception,try/catch 完全攔不到。
        /// NodeList 又是原生指標陣列,沒有 Length 可以靠 —— 索引 7 一定要先比對 NodeListCount,
        /// 只驗 != null 是半套(越界讀到的是垃圾不是 null)。
        /// </summary>
        private unsafe void CloseItemSearchResultWindow()
        {
            var addon = Commons.GetUnitBase("ItemSearchResult");
            if (addon == null)
                return;

            var windowNode = addon->WindowNode;
            if (windowNode == null)
                return;

            var windowComponent = windowNode->Component;
            if (windowComponent == null)
                return;

            ref var uld = ref windowComponent->UldManager;
            if (uld.LoadedState != AtkLoadState.Loaded || uld.NodeList == null || uld.NodeListCount <= 7)
            {
                DebugMessage("CloseItemSearchResultWindow: window component uld not usable");
                return;
            }

            var closeButtonNode = uld.NodeList[7];
            // AtkResNode 的大小是 0xB0,而 AtkComponentNode.Component 位在 0xB0 ——
            // 對非 component 節點取 Component 就是讀出界。CS 對 component 節點的 Type 一律 >= 1000。
            if (closeButtonNode == null || (int)closeButtonNode->Type < 1000)
            {
                DebugMessage("CloseItemSearchResultWindow: node 7 is not a component node");
                return;
            }

            var closeButtonComponent = ((AtkComponentNode*)closeButtonNode)->Component;
            if (closeButtonComponent == null)
                return;

            // 守衛記的是 ItemSearchResult 這扇**視窗**（不是那個 window component）：
            // 關閉事件送出後的幾幀它還在，重送就是對關閉中的視窗再按一次。
            if (!AddonPressGuard.TryPress("ItemSearchResult", (nint)addon, PressKind.Terminal))
                return;

            Commons.SendClick(new IntPtr(windowComponent), EventType.CHANGE, 2, closeButtonComponent->OwnerNode);
        }

        /// <summary>
        /// Interactive-listing guard (covers the manual flow and listings
        /// initiated by AutoRetainer's quick "put up for sale" key, which only
        /// auto-selects the context menu entry and then hands the RetainerSell
        /// window to us). Purely synchronous - nothing here waits, so nothing
        /// can hang; worst case the price is simply not filled in.
        /// Gated by the same opt-in thresholds as the batch delist feature.
        /// </summary>
        private unsafe bool TryBlockListing(AtkUnitBase* retainerSell, int newPrice)
        {
            var engine = BatchEngine;
            if (engine == null || newPrice <= 0)
                return false;

            // Item identity: while the compare-prices list is open,
            // InfoProxyItemSearch.SearchItemId is authoritative for the item
            // being priced. Without it only the item-independent minimum-price
            // check applies.
            uint itemId = 0;
            if (Commons.GetUnitBase("ItemSearchResult") != null)
            {
                var infoModule = FFXIVClientStructs.FFXIV.Client.UI.Info.InfoModule.Instance();
                var proxy = infoModule == null
                    ? null
                    : (FFXIVClientStructs.FFXIV.Client.UI.Info.InfoProxyItemSearch*)infoModule->GetInfoProxyById(
                        FFXIVClientStructs.FFXIV.Client.UI.Info.InfoProxyId.ItemSearch);
                if (proxy != null)
                    itemId = proxy->SearchItemId;
            }

            // HQ-ness from the sell window's displayed item name (HQ icon char).
            var isHq = false;
            var itemNameNode = ((AddonRetainerSell*)retainerSell)->ItemName;
            if (itemNameNode != null)
                isHq = Commons.Utf8StringToString(itemNameNode->NodeText)
                    .Contains((char)SeIconChar.HighQuality);

            if (!engine.ShouldBlockListing((uint)newPrice, itemId, isHq, out var reason))
                return false;

            ChatGui.PrintError("[Marketbuddy] Price not set: ??".Loc(reason));

            if (conf.AutoConfirmNewPrice)
            {
                // The auto flow would have confirmed immediately; cancel the
                // whole listing instead so the item stays where it was. Both
                // closes are one-shot native calls, nothing waits on them.
                // 這兩個 Close 也是「對可能正在關閉中的視窗做原生呼叫」，
                // 而 SetPrice 可以被第二次列項事件重入 —— 一樣過守衛。
                var addonItemSearchResult = Commons.GetUnitBase("ItemSearchResult");
                if (addonItemSearchResult != null &&
                    AddonPressGuard.TryPress("ItemSearchResult", (nint)addonItemSearchResult, PressKind.Terminal))
                    addonItemSearchResult->Close(true);
                if (AddonPressGuard.TryPress("RetainerSell", (nint)retainerSell, PressKind.Terminal))
                    retainerSell->Close(true);
                ChatGui.Print("[Marketbuddy] Listing cancelled, the item stays where it was".Loc());
            }

            return true;
        }

        /// <summary>
        /// Quick-list path: unconditionally fills the asking price and clicks
        /// confirm on RetainerSell (independent of the accelerator settings -
        /// this flow's contract is fully automatic listing). Respects the
        /// stack-size limit setting. Returns false when the addon does not
        /// look like the expected RetainerSell layout.
        /// </summary>
        /// <param name="failReason">回 false 時是哪一關沒過（給診斷 log）；回 true 時是空字串。</param>
        internal unsafe bool QuickListFillAndConfirm(IntPtr addonPtr, int price, out string failReason)
        {
            failReason = string.Empty;
            var retainerSell = (AtkUnitBase*)addonPtr;
            if (retainerSell == null)
            {
                failReason = "上架視窗位址是空的";
                return false;
            }

            if (retainerSell->UldManager.NodeListCount != 23)
            {
                Log.Warning("QuickList: unexpected fields in addon RetainerSell");
                failReason = $"上架視窗節點數 {retainerSell->UldManager.NodeListCount}，不是預期的 23";
                return false;
            }

            var priceComponentNumericInput = GetNumericInput(retainerSell, 15);
            var quantityComponentNumericInput = GetNumericInput(retainerSell, 11);
            if (priceComponentNumericInput == null)
            {
                failReason = "找不到價格輸入框";
                return false;
            }

            // 守衛擋下就整個不做（不要填了價格才發現不能按，留下一個半完成的視窗）。
            if (!AddonPressGuard.TryPress("RetainerSell", addonPtr, PressKind.Terminal))
            {
                failReason = "上架視窗守衛擋下（這扇窗剛按過、可能正在關閉）";
                return false;
            }

            priceComponentNumericInput->SetValue(price);

            if (conf.UseMaxStackSize && quantityComponentNumericInput != null)
            {
                var quantityTextNode = quantityComponentNumericInput->AtkComponentInputBase.AtkTextNode;
                if (quantityTextNode != null)
                {
                    var quantityValueString = Commons.Utf8StringToString(quantityTextNode->NodeText);
                    if (int.TryParse(quantityValueString, out var quantityValue) && quantityValue > conf.MaximumStackSize)
                        quantityComponentNumericInput->SetValue(conf.MaximumStackSize);
                }
            }

            var addonRetainerSell = (AddonRetainerSell*)retainerSell;
            Commons.SendClick(addonPtr, EventType.CHANGE, 21, addonRetainerSell->Confirm);
            return true;
        }

        /// <summary>
        /// 比價視窗上被點到的那個價看起來是打錯的嗎；是的話<b>不填價、不確認</b>，回 <c>true</c>。
        /// </summary>
        /// <remarks>
        /// 🔴 與 <see cref="TryBlockListing"/>（最低價／小販價那兩道門檻）刻意<b>不同</b>的地方：
        /// 那兩道在自動確認開著時會把整筆上架取消掉，這一道<b>只是不填價</b>，
        /// 兩扇視窗都留著。理由是這一道判的是「別人的價可疑」而不是「你的價不該掛」，
        /// 誤判的時候使用者只要自己把價打進去就好，不該被關掉視窗。
        /// 🔑 只在「點到的就是整頁最便宜那一列」時才作用：刻意挑一個比較貴的列
        /// 是使用者自己的決定，沒有什麼好保護的。
        /// </remarks>
        private bool TryBlockAnomalousPick(int pickedUnitPrice)
        {
            if (!conf.AnomalyGuardEnabled || pickedUnitPrice <= 0)
                return false;

            var itemId = SearchedItemId();
            if (itemId == 0)
                return false;

            // 🔴 只讀已經被動收下來的掛單快取，不送任何查詢。
            if (!MarketDataCache.TryGet(itemId, conf.MarketDataCacheSeconds, out var listings, out _)
                || listings.Count == 0)
                return false;

            var ownRetainers = OwnRetainers.Snapshot(conf);
            long lowest = -1;
            ulong lowestRetainerId = 0;
            var lowestHq = false;
            foreach (var listing in listings)
            {
                if (ownRetainers.Contains(listing.RetainerId))
                    continue;
                if (lowest >= 0 && listing.Price >= lowest)
                    continue;
                lowest = listing.Price;
                lowestRetainerId = listing.RetainerId;
                lowestHq = listing.IsHq;
            }

            if (lowest < 0 || pickedUnitPrice > lowest)
                return false;

            var peer = PriceAnomalyGuard.PeerBaseline(listings, lowestRetainerId, ownRetainers);
            var saleWitness = conf.RelistUseLastSoldPrice
                              && LastSoldPriceSource.TryGet(itemId, lowestHq, conf.RelistLastSoldIgnoreQuality, out var sold)
                              && !RelistPricing.IsSaleStale(sold.SoldAtUtc, DateTime.UtcNow, conf.RelistLastSoldMaxAgeDays)
                ? sold.UnitPrice
                : -1L;
            var rule = conf.AnomalyRuleSnapshot();
            var peerRef = NewListingFallback.PeerReference(itemId, lowestHq, rule.Ratio, conf.PriceConsensusWindowDays,
                DateTime.UtcNow);
            if (rule.UseHistory)
                peer = PriceConsensus.SanitizePeer(lowest, peer, peerRef, rule.Ratio);
            var anomaly = PriceAnomalyGuard.Evaluate(lowest, peer,
                // 🔴 -1＝「我現在賣多少」不知道，所以自家現價那條退路整個不走。
                -1L, rule, LastSoldPriceSource.SaleConsensusOrUnknown(itemId, lowestHq), peerRef,
                [peer, saleWitness], [saleWitness]);
            // 偏高不擋：手動點了一個偏高的最低價不會賤賣任何東西。
            if (!anomaly.IsAnomalous || anomaly.Baseline == AnomalyBaseline.HistoryHigh)
                return false;

            Log.Information(
                $"[Marketbuddy] ANOMALY-PICK item={itemId} picked={pickedUnitPrice} " +
                $"reference={anomaly.Reference} normal={anomaly.NormalPrice} " +
                $"baseline={anomaly.Tag} ratio={anomaly.RatioText}x " +
                $"minNormal={conf.AnomalyGuardMinNormalPrice} mult={conf.AnomalyGuardRatio}");

            ChatGui.PrintError(
                "[Marketbuddy] Price not filled in: ?? gil looks like a mistyped listing (??x below the ?? gil that looks normal). Type a price in yourself if you really mean it."
                    .Loc(anomaly.Reference.ToString("N0"), anomaly.RatioText,
                        anomaly.NormalPrice.ToString("N0")));
            return true;
        }

        /// <summary>
        /// 比價清單目前問的是哪一件道具；問不出來時 0（＝不知道）。
        /// 逐字比照 <see cref="TryBlockListing"/> 用的那條路。
        /// </summary>
        private static uint SearchedItemId()
        {
            var infoModule = FFXIVClientStructs.FFXIV.Client.UI.Info.InfoModule.Instance();
            if (infoModule == null)
                return 0;
            var proxy = (FFXIVClientStructs.FFXIV.Client.UI.Info.InfoProxyItemSearch*)
                infoModule->GetInfoProxyById(FFXIVClientStructs.FFXIV.Client.UI.Info.InfoProxyId.ItemSearch);
            return proxy == null ? 0 : proxy->SearchItemId;
        }

        /// <param name="why">回 0 時是哪一關沒過（給診斷 log）。</param>
        private unsafe int getPricePerItem(IntPtr /* AtkResNode* */ nodeParam, out string why)
        {
            why = string.Empty;
            var listAtkResNode = (AtkResNode*)nodeParam;

            // list item renderer component
            var listAtkComponentBase = *(AtkComponentBase**)nodeParam;

            DebugMessage(
                $"component={(ulong)listAtkResNode->GetComponent():X}, childCount={listAtkResNode->ChildCount}, target={*(ulong*)nodeParam:X}, gotit={(ulong)listAtkComponentBase:X}");

            if (listAtkComponentBase == null)
            {
                why = "列元件是空的";
                return 0;
            }

            var uldManager = listAtkComponentBase->UldManager;

            var isMarketOpen = Commons.GetUnitBase("ItemSearch") != null;
            DebugMessage("1");

            if (isMarketOpen)
            {
                why = "市場板搜尋視窗開著";
                return 0;
            }

            DebugMessage("2");

            // NodeListCount 是上界的真值來源,但 NodeList 本身也可能還沒配置 ——
            // 兩個都要驗,只驗其中一個是半套。
            if (uldManager.NodeListCount < 14 || uldManager.NodeList == null)
            {
                why = $"列的節點數 {uldManager.NodeListCount}，少於預期的 14";
                return 0;
            }

            DebugMessage("3");

            var singlePriceNode = (AtkTextNode*)uldManager.NodeList[10];

            // AtkTextNode.NodeText 位在 AtkResNode(0xB0)之後,對非文字節點讀它就是讀出界。
            if (singlePriceNode == null || singlePriceNode->AtkResNode.Type != NodeType.Text)
            {
                DebugMessage($"singlePriceNode == null {singlePriceNode == null}");
                why = "第 10 個節點不是文字";
                return 0;
            }

            var priceString = Commons.Utf8StringToString(singlePriceNode->NodeText)
                .Replace($"{(char)SeIconChar.Gil}", "")
                .Replace(",", "")
                .Replace(" ", "")
                .Replace(".", "");

            DebugMessage(
                $"priceString: '{priceString}', original: '{Commons.Utf8StringToString(singlePriceNode->NodeText)}'");

            if (!int.TryParse(priceString, out var priceValue) || priceValue <= 0)
            {
                why = $"價格文字解析不了：'{priceString}'";
                return 0;
            }

            return priceValue;
        }

        /// <summary>
        /// 比價列讀不到單價：不填價、不確認，聊天欄說一聲。
        /// 上架視窗沒開（市場板自己的搜尋）時本來就不會填價，安靜略過。
        /// </summary>
        private void OnUnreadablePick(string why)
        {
            if (Commons.GetUnitBase("RetainerSell") == null)
                return;

            Log.Information($"[Marketbuddy] 比價列讀不到單價（{why}）：這一下不填價、不自動確認。");
            ChatGui.PrintError(
                "[Marketbuddy] Could not read the unit price of that row, so no price was filled in and nothing was confirmed. Type the price in yourself."
                    .Loc());
        }

        /// <summary>
        /// CTRL 貼上的價要不要擋下自動確認；null＝照常確認。市價只讀被動收下的掛單快取，不送任何查詢。
        /// 只在自動確認開著時才算（第一次要建道具名索引）。
        /// </summary>
        private unsafe string? CtrlPasteHold(IntPtr addon, int pasted)
        {
            if (!conf.AutoConfirmNewPrice || !conf.CtrlPasteGuardEnabled)
                return null;

            var nameNode = ((AddonRetainerSell*)addon)->ItemName;
            var shown = nameNode != null ? Commons.Utf8StringToString(nameNode->NodeText) : string.Empty;
            var hq = shown.Contains((char)SeIconChar.HighQuality);
            var itemId = ItemNames().Resolve(shown);
            long reference = -1;
            if (itemId != 0 && MarketDataCache.TryPeek(itemId, CtrlPasteGuard.ReferenceMaxAgeSeconds, out var listings, out _))
                reference = CtrlPasteGuard.LowestForQuality(listings, hq);
            var ratio = CtrlPasteGuard.ClampRatio(conf.CtrlPasteGuardRatio);
            var verdict = CtrlPasteGuard.Judge(itemId, reference, pasted, ratio);
            if (verdict == CtrlPasteGuard.Verdict.Confirm)
                return null;

            Log.Information(
                $"[Marketbuddy] CTRL 貼上不自動確認：{verdict} item={itemId} hq={hq} pasted={pasted} reference={reference} ratio={ratio:0.##}");
            var pastedText = pasted.ToString("N0");
            return verdict switch
            {
                CtrlPasteGuard.Verdict.UnknownItem =>
                    "Pasted ?? gil but did not confirm: could not tell which item this is, so it cannot be checked against the market. Check the price and press Confirm yourself."
                        .Loc(pastedText),
                CtrlPasteGuard.Verdict.NoMarketPrice =>
                    "Pasted ?? gil but did not confirm: no current market price for this item (open Compare Prices for it first). Check the price and press Confirm yourself."
                        .Loc(pastedText),
                _ =>
                    "Pasted ?? gil but did not confirm: it is more than ??x away from the current lowest listing of ?? gil. Check the price and press Confirm yourself."
                        .Loc(pastedText, ratio.ToString("0.##"), reference.ToString("N0")),
            };
        }

        private static CtrlPasteGuard.NameIndex? itemNames;

        /// <summary>可在市場買賣的道具名→id。第一次用到才建，只在 framework 執行緒上建；建失敗就是空的（＝全部認不出、不自動確認）。</summary>
        private static CtrlPasteGuard.NameIndex ItemNames()
        {
            if (itemNames != null)
                return itemNames;

            var index = new CtrlPasteGuard.NameIndex();
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                foreach (var row in DataManager.GetExcelSheet<Lumina.Excel.Sheets.Item>())
                {
                    if (row.ItemSearchCategory.RowId == 0)
                        continue;
                    index.Add(row.RowId, row.Name.ExtractText(), row.Singular.ExtractText());
                }
            }
            catch (Exception e)
            {
                Log.Information(e, "[Marketbuddy] CTRL 貼上保護：建立道具名稱索引時發生例外，索引可能不完整（認不出的道具不會自動確認）。");
            }

            Log.Information($"[Marketbuddy] CTRL 貼上保護：道具名稱索引建好了（{index.Count} 個名字，{stopwatch.ElapsedMilliseconds} ms）。");
            itemNames = index;
            return index;
        }

        private void DebugMessage(string msg)
        {
#if DEBUG
            Log.Debug(msg);
#endif
        }
    }
}
