using Dalamud.Bindings.ImGui;
using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using Marketbuddy.Common;
using static Marketbuddy.Common.Dalamud;

namespace Marketbuddy;

/// <summary>
/// 多角色重掛：跟 AutoRetainer 的「多開模式」(MultiMode) 協作，在 AR 處理完一個角色、
/// **準備登出換下一角之前**接手，跑一輪既有的全僱員重掛巡迴
/// （<see cref="MultiRetainerTour"/>，<see cref="TourMode.Reprice"/>），跑完把控制權還給 AR。
/// 模式「背包上架＋重掛」（<see cref="MultiCharTourMode.BagListThenRelist"/>）每角先跑一趟 <see cref="TourMode.BagList"/>
/// （只上預先勾選命中的道具，見 <see cref="BatchLister.PrepareLegBagTicks"/>），同一個接手區間裡再重掛；🔴 不賣給商店。
/// </summary>
/// <remarks>
/// <para>🔴🔴 <b>AR 的等待沒有時限。</b>AR 端 <c>TaskPostprocessCharacterIPC</c> 排的等待任務是
/// <c>timeLimitMS: int.MaxValue</c>：我們只要有一條路徑忘記回覆
/// <c>AutoRetainer.FinishCharacterPostprocessRequest</c>，AR 就<b>永遠停在那裡</b>
/// （不會逾時、不會報錯）。所以「接手」與「歸還」由 <see cref="pendingFinish"/> 這一個旗標
/// 集中管理，成功／跳過／中止／逾時／使用者停止／外掛卸載每一條路徑都經過
/// <see cref="FinishIfPending"/>，而且它自己具冪等性。另外還有一道
/// <see cref="LegBackstopMinutes"/> 的總時限兜底，任何想不到的卡死都會在那裡歸還控制權。</para>
/// <para>🔑 <b>互斥靠的是 AR 自己的 TaskManager 而不是抑制旗標。</b>接手期間 AR 的
/// <c>TaskManager.IsBusy</c> 恆真（它正在跑那個等待任務），而 AR 兩條會搶僱員清單的路徑
/// （<c>SchedulerMain.Tick</c> 的接管、以及僱員感知自動開鈴）都寫著 <c>!TaskManager.IsBusy</c>，
/// 所以它不會來搶。⇒ 這裡<b>刻意不呼叫</b> <c>AutoRetainer.SetSuppressed</c>：那是給
/// 「使用者手動觸發、AR 不知情」的情境用的，在 AR 明明就在等我們的時候多按一個全域旗標，
/// 只會多出一條「忘記放開就永久癱瘓 AR」的失敗路徑。</para>
/// <para>🔴 <b>本外掛自己零走位。</b>接手當下鈴不在互動距離內就跳過這個角色；例外只有兩個預設關的開關
/// （工坊裡請 AR 走到鈴邊、沒有鈴時請 AR 回房），移動全由 AR 做。</para>
/// </remarks>
internal sealed unsafe class MultiCharacterTour : IDisposable
{
    /// <summary>
    /// 傳喚鈴的物件名來源：<c>EObjName</c> 第 2000401 列。
    /// 🔑 抄 AutoRetainer <c>Lang.BellName</c>（台服實戰驗證過的做法）——**不寫死中文字串**，
    /// 名字從遊戲自己的表讀出來，換語言／換版本都跟著走。
    /// </summary>
    private const uint SummoningBellEObjNameRow = 2000401;

    /// <summary>互動距離。抄 AutoRetainer <c>Utils.GetValidInteractionDistance</c>。</summary>
    /// <remarks>
    /// ⚠️ AR 對「旅館」另外放寬到 4.75；這裡沒有旅館地圖清單，所以一律用比較嚴的 4.6。
    /// 差別只會讓「站在 4.6～4.75 米之間」被判成搆不到 ⇒ 跳過這個角色，**不會做錯事**。
    /// </remarks>
    private const float HousingBellInteractDistance = 6.5f;

    private const float DefaultBellInteractDistance = 4.6f;

    private const int BellInteractThrottleMs = 3000;
    private const int CloseListThrottleMs = 1000;
    private const int OpenBellTimeoutSeconds = 25;

    /// <summary>請 AutoRetainer 走過去的整段上限；走路期間不套 <see cref="OpenBellTimeoutSeconds"/>，走完才重新計時。</summary>
    private const int ApproachWalkCapSeconds = 90;

    /// <summary>AR <c>GetWorkshopBellApproachState</c> 的值(AR 端承諾不改號)。</summary>
    private const int ApproachStateWalking = 1;
    private const int ApproachStateArrived = 2;
    private const int StartTourTimeoutSeconds = 15;
    private const int CloseListTimeoutSeconds = 15;

    /// <summary>背包段的預先勾選判不出來（製作清單、低於門檻紀錄還沒好）時最多等這麼久，之後這一角只重掛。</summary>
    private const int BagPrepWaitSeconds = 10;

    private const int BagPrepRetryMs = 1000;

    /// <summary>
    /// 單一角色從接手到歸還的總時限。
    /// 🔴 這是 AR 永不逾時的那個等待的**唯一**兜底，寧可切斷一趟跑很久的巡迴，
    /// 也不能讓 AR 卡死。一名僱員的批次自己就有 600 秒的看門狗，十名僱員的最壞情況
    /// 仍在這個數字之內。
    /// </summary>
    private const int LegBackstopMinutes = 120;

    private enum Phase
    {
        /// <summary>沒有接手中（可能已武裝、正在等 AR 叫號）。</summary>
        Idle,

        /// <summary>正在點傳喚鈴、等僱員選單開起來。</summary>
        OpeningBell,

        /// <summary>僱員選單開了，正在等巡迴可以起跑。</summary>
        StartingTour,

        /// <summary>巡迴跑著（結束由巡迴的事件通知）。</summary>
        Touring,

        /// <summary>收尾：把我們自己開的僱員選單關掉，然後歸還控制權。</summary>
        Closing,
    }

    /// <summary>這一名角色的結果。</summary>
    private enum LegOutcome
    {
        /// <summary>重掛跑完了（或這個角色本來就沒東西掛，那也是完成）。</summary>
        Done,

        /// <summary>沒做（搆不到鈴、起跑條件不成立…）。不是錯誤，整輪繼續。</summary>
        Skipped,

        /// <summary>跑到一半停了。整輪就此解除武裝。</summary>
        Aborted,
    }

    private readonly MarketGuiEventHandler gui;
    private readonly MultiRetainerTour tour;

    /// <summary>訂閱用的委派實例。Unsubscribe 必須傳**同一個實例**，所以存起來。</summary>
    private readonly Action onCharacterAdditionalTask;

    private readonly Action<string> onCharacterReadyForPostprocess;

    /// <summary>
    /// 本外掛在 Dalamud 眼中的名字。AR 的登記表與叫號都用這個字串比對，
    /// 🔴 <b>不寫死</b>：manifest 改名時寫死的那份會靜默失聯。
    /// </summary>
    private readonly string selfName;

    /// <summary>
    /// 這一輪還沒處理過的目標角色（CID）。武裝當下抄一份，處理完一個拿掉一個，
    /// 空了就是「整輪跑完」。
    /// </summary>
    private readonly HashSet<ulong> remaining = [];

    private readonly Dictionary<ulong, string> targetNames = [];

    /// <summary>
    /// 🔴 <b>「AR 正在等我們回覆」的唯一真相。</b>true 的期間，每一條離開路徑都必須經過
    /// <see cref="FinishIfPending"/>。
    /// </summary>
    private bool pendingFinish;

    private bool armed;
    private bool disposed;
    private Phase phase = Phase.Idle;
    private DateTime phaseStartedAt = DateTime.MinValue;
    private DateTime legStartedAt = DateTime.MinValue;
    private DateTime lastBellInteract = DateTime.MinValue;
    private DateTime lastCloseAttempt = DateTime.MinValue;

    private readonly BellAbsenceGate bellGate = new();

    /// <summary>這一角已經問過 AR「走到工坊的鈴邊」(每角最多問一次)。</summary>
    private bool approachRequested;

    /// <summary>AR 正在走向鈴;這段期間本外掛不送互動,免得在跑動中開鈴。</summary>
    private bool approachInFlight;

    private DateTime approachStartedAt = DateTime.MinValue;

    /// <summary>AR 走路結束但沒說「到了」:重新找一次鈴,仍搆不到就直接跳過,不再等滿開鈴逾時。</summary>
    private bool skipIfStillOutOfReach;

    /// <summary>這一角已經請過 AR 回房(每角最多一次,見 <see cref="HomeReturnRules"/>)。</summary>
    private bool homeReturnRequested;

    /// <summary>AR 正在帶角色回房;這段期間不找鈴、不套開鈴逾時。</summary>
    private bool homeReturnInFlight;

    private DateTime homeReturnStartedAt = DateTime.MinValue;
    private DateTime lastHomeReturnPoll = DateTime.MinValue;

    /// <summary>上一次掃描看到的最近傳喚鈴距離(不論搆不搆得到);沒看到鈴是 -1。</summary>
    private float lastNearestBellDistance = -1f;

    /// <summary>本外掛看到的最近一次換區；沒看過是 MinValue。</summary>
    private DateTime lastTerritoryChangeAt = DateTime.MinValue;

    private readonly Action<ushort> onTerritoryChanged;

    /// <summary>
    /// 總時限已經觸發過了。🔴 沒有這個旗標的話,總時限的條件(以 <see cref="legStartedAt"/> 為準)
    /// 會每一幀都成立,把收尾流程一直打斷。
    /// </summary>
    private bool backstopFired;

    /// <summary>傳喚鈴名稱的快取（見 <see cref="SummoningBellName"/>）。</summary>
    private static string cachedBellName = string.Empty;

    /// <summary>互動距離診斷（見 <see cref="DiagnoseInteractRange"/>）：下一行最早何時可記、期間被壓下的差異數。</summary>
    private DateTime nextRangeDiagLogAt = DateTime.MinValue;
    private int rangeDiagSuppressed;
    private bool rangeDiagUnavailableLogged;

    private ulong currentLegCid;
    private LegOutcome legOutcome = LegOutcome.Skipped;
    private string legReason = string.Empty;

    // 整輪的統計（只用來寫收尾那一行，不影響任何行為）。
    private int roundTargets;
    private int roundDone;
    private int roundSkipped;
    private int roundRepriced;
    private int roundBagListed;

    /// <summary>這一輪（或上一輪）武裝時選的模式；「只重跑跳過的」沿用它。不存檔。</summary>
    private MultiCharTourMode roundMode = MultiCharTourMode.RelistOnly;

    /// <summary>這一角還沒跑背包段（接手時依 <see cref="roundMode"/> 設定，跑過或決定不跑就清掉）。</summary>
    private bool bagStagePending;

    /// <summary>此刻 Touring 中的那一趟是背包段（不是重掛）。</summary>
    private bool bagStageRunning;

    /// <summary>這一角背包段准上架的道具；null＝還沒判。</summary>
    private HashSet<VendorSellKey>? bagAllow;

    private DateTime lastBagPrepAttempt = DateTime.MinValue;
    private int legBagListed;

    /// <summary>這一輪（或上一輪）被跳過的角色；只放記憶體，重載插件就沒了。</summary>
    private readonly MultiCharSkipLedger skipLedger = new();

    private int skipTextVersion = -1;
    private string skippedNamesText = string.Empty;
    private string skippedDetailText = string.Empty;

    /// <summary>本插件看到的最近一次登出；沒看過是 MinValue。</summary>
    private DateTime lastLogoutAt = DateTime.MinValue;

    /// <summary>上一輪被登出或斷線中止：下次登入時在聊天欄提示一次還剩幾角（只提示，不武裝）。</summary>
    private bool abortNoticePending;

    private readonly IClientState.LogoutDelegate onLogout;
    private readonly Action onLogin;

    public MultiCharacterTour(MarketGuiEventHandler gui, MultiRetainerTour tour)
    {
        this.gui = gui;
        this.tour = tour;
        selfName = PluginInterface.InternalName;

        onCharacterAdditionalTask = OnCharacterAdditionalTask;
        onCharacterReadyForPostprocess = OnCharacterReadyForPostprocess;
        onTerritoryChanged = _ => lastTerritoryChangeAt = DateTime.UtcNow;
        ClientState.TerritoryChanged += onTerritoryChanged;
        onLogout = (_, _) => lastLogoutAt = DateTime.UtcNow;
        ClientState.Logout += onLogout;
        onLogin = OnLogin;
        ClientState.Login += onLogin;

        // 純通知用的抑制閘，形狀與 BatchReprice.ExternalDriverActive 相同：
        // 多角輪在跑的時候，每個角色各自的「全僱員重掛巡迴完成」都不響——
        // 使用者要的是整輪跑完才響那一聲（由 CompleteRound 負責）。
        tour.ExternalDriverActive = () => phase == Phase.Touring;
        tour.TourCompleted += OnTourCompleted;
        tour.TourAborted += OnTourAborted;

        IPCManager.SubscribeCharacterAdditionalTask(onCharacterAdditionalTask);
        IPCManager.SubscribeCharacterReadyForPostprocess(onCharacterReadyForPostprocess);
        IPCManager.SubscribeMainControlsDraw(DrawArMainControlsButton);

        Framework.Update += OnFrameworkUpdate;
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        // 先退訂再收尾：收尾會取消巡迴，取消會回呼進來，這裡不想再被回呼一次。
        Framework.Update -= OnFrameworkUpdate;
        ClientState.TerritoryChanged -= onTerritoryChanged;
        ClientState.Logout -= onLogout;
        ClientState.Login -= onLogin;
        IPCManager.UnsubscribeCharacterAdditionalTask(onCharacterAdditionalTask);
        IPCManager.UnsubscribeCharacterReadyForPostprocess(onCharacterReadyForPostprocess);
        IPCManager.UnsubscribeMainControlsDraw(DrawArMainControlsButton);
        tour.TourCompleted -= OnTourCompleted;
        tour.TourAborted -= OnTourAborted;
        tour.ExternalDriverActive = null;

        armed = false;
        if (phase == Phase.Touring && tour.IsRunning)
        {
            try
            {
                tour.CancelByButton();
            }
            catch (Exception e)
            {
                Log.Warning(e, "MultiCharacterTour: 卸載時取消巡迴失敗");
            }
        }

        phase = Phase.Idle;
        // 🔴 最後一道保險：外掛被卸載時 AR 可能正停在無限等待上。
        FinishIfPending("插件卸載");
    }

    /// <summary>這個功能有沒有武裝（＝正在等 AutoRetainer 叫號）。</summary>
    public bool IsArmed => armed;

    public int RoundTargets => roundTargets;

    public int RoundCompleted => roundDone + roundSkipped;

    public int RoundRepriced => roundRepriced;

    public int RoundBagListed => roundBagListed;

    /// <summary>這一輪（沒武裝時是上一輪）的模式。</summary>
    public MultiCharTourMode RoundMode => roundMode;

    public static string ModeLabel(MultiCharTourMode mode) => mode == MultiCharTourMode.BagListThenRelist
        ? "List from bags, then relist".Loc()
        : "Relist only".Loc();

    /// <summary>武裝時會用的模式：設定檔裡選的那一個。</summary>
    public static MultiCharTourMode SelectedMode => MultiCharTourRules.ModeOf(Configuration.GetOrLoad().MultiCharTourListFromBags);

    /// <summary>還沒輪到的角色名（畫在 UI 上用；空集合＝都跑完了）。</summary>
    public IEnumerable<string> RemainingNames()
    {
        foreach (var cid in remaining)
            yield return targetNames.TryGetValue(cid, out var name) ? name : $"CID {cid:X}";
    }

    /// <summary>目前正在處理哪一個角色（沒在處理時是空字串）。</summary>
    public string CurrentCharacterName =>
        currentLegCid != 0 && targetNames.TryGetValue(currentLegCid, out var name) ? name : string.Empty;

    /// <summary>這一輪到目前（或上一輪）被跳過幾角。</summary>
    public int SkippedCount => skipLedger.Count;

    /// <summary>被跳過的角色名，以頓號串起（沒有就是空字串）。只在框架執行緒上讀。</summary>
    public string SkippedNamesText
    {
        get
        {
            RefreshSkipTexts();
            return skippedNamesText;
        }
    }

    /// <summary>一角一行「名字：原因」。只在框架執行緒上讀。</summary>
    public string SkippedDetailText
    {
        get
        {
            RefreshSkipTexts();
            return skippedDetailText;
        }
    }

    private void RefreshSkipTexts()
    {
        if (skipTextVersion == skipLedger.Version)
            return;
        skipTextVersion = skipLedger.Version;
        skippedNamesText = skipLedger.Join("、", static (name, _) => name);
        skippedDetailText = skipLedger.Join("\n", static (name, why) => "??: ??".Loc(name, why));
    }

    /// <summary>
    /// 只重跑上一輪被跳過的角色。與 <see cref="TryArm(out string)"/> 相同：每輪手動、不存檔、急停照停。
    /// </summary>
    public bool TryArmSkippedOnly(out string reason)
    {
        reason = string.Empty;
        if (armed)
            return true;

        var only = skipLedger.RerunTargets();
        if (only == null)
        {
            reason = "no character was skipped last round".Loc();
            return false;
        }

        return TryArm(out reason, only, roundMode);
    }

    /// <summary>
    /// 武裝：抄一份「這一輪要跑哪些角色」，然後等 AutoRetainer 叫號。
    /// </summary>
    /// <remarks>
    /// ⚠️ 武裝狀態<b>刻意不存檔</b>：重開遊戲／重載外掛一律回到解除狀態。
    /// 「上次忘了關」的自動化是這一類功能最容易出事的地方。
    /// </remarks>
    public bool TryArm(out string reason) => TryArm(out reason, null, SelectedMode);

    /// <param name="only">非 null 時只取這些角色（仍要在 AutoRetainer 多角色模式裡勾著）。</param>
    /// <param name="mode">這一輪的模式；武裝成功才記成 <see cref="roundMode"/>。</param>
    private bool TryArm(out string reason, HashSet<ulong>? only, MultiCharTourMode mode)
    {
        reason = string.Empty;
        if (armed)
            return true;

        var conf = Configuration.GetOrLoad();
        switch (MultiCharTourRules.ArmBlock(mode, conf.BagListTourEnabled, conf.BatchListPreTick,
                    tour.BatchLister?.IsAvailable == true))
        {
            case BagModeArmBlock.BagListTourOff:
                reason = "\"List from bags, then relist\" needs \"List from your bags at retainers with free slots\" turned on in /mbuddy".Loc();
                return false;
            case BagModeArmBlock.PreTickOff:
                reason = "\"List from bags, then relist\" only lists what the pre-tick picks - turn on \"Tick items that can be listed in advance (from your bags)\" in /mbuddy first".Loc();
                return false;
            case BagModeArmBlock.MenuHookUnavailable:
                reason = "the right-click menu hook is not available".Loc();
                return false;
        }

        var cids = IPCManager.GetAutoRetainerRegisteredCids();
        if (cids == null)
        {
            reason = "AutoRetainer is not installed or not ready".Loc();
            return false;
        }

        remaining.Clear();
        targetNames.Clear();
        foreach (var cid in cids)
        {
            var data = IPCManager.GetAutoRetainerCharacterData(cid);
            if (data == null || !data.Enabled || data.ExcludeRetainer)
                continue;
            var key = data.CID != 0 ? data.CID : cid;
            if (only != null && !only.Contains(key))
                continue;
            remaining.Add(key);
            targetNames[key] = string.IsNullOrEmpty(data.Name) ? $"CID {cid:X}" : data.Name;
        }

        if (remaining.Count == 0)
        {
            reason = only != null
                ? "none of the skipped characters is enabled in AutoRetainer's multi mode any more".Loc()
                : "no character is enabled in AutoRetainer's multi mode".Loc();
            targetNames.Clear();
            return false;
        }

        armed = true;
        roundMode = mode;
        roundTargets = remaining.Count;
        roundDone = 0;
        roundSkipped = 0;
        roundRepriced = 0;
        roundBagListed = 0;
        skipLedger.BeginRound();
        abortNoticePending = false;

        ChatGui.Print((only != null
                ? "[Marketbuddy] Multi-character relisting armed for last round's skipped characters only: ?? character(s)."
                : "[Marketbuddy] Multi-character relisting armed: ?? character(s) this round.")
            .Loc(roundTargets));
        if (MultiCharTourRules.HasBagStage(mode))
            ChatGui.Print("[Marketbuddy] Mode this round: list from bags, then relist - each character first lists the pre-ticked items from its bags; nothing is sold to the shop.".Loc());
        Log.Information($"[MultiCharacterTour] 武裝{(only != null ? "（只重跑上一輪跳過的角色）" : string.Empty)}：模式={(MultiCharTourRules.HasBagStage(mode) ? "背包上架＋重掛" : "只重掛")}，本輪目標 {roundTargets} 角（{string.Join(", ", RemainingNames())}）。");

        // ⚠️ 沒開多開模式不是「不能武裝」——使用者可能正要去按 AR 的開關。
        // 但要當場講清楚，否則他會坐在那裡等一個永遠不會來的叫號。
        if (IPCManager.IsAutoRetainerMultiModeEnabled() != true)
            ChatGui.Print("[Marketbuddy] AutoRetainer's multi mode is not running yet - nothing will happen until you start it.".Loc());

        return true;
    }

    /// <summary>
    /// 解除武裝。正握著控制權的話會收尾（取消巡迴 → 關僱員選單 → 歸還控制權給 AutoRetainer）。
    /// </summary>
    public void Stop(string reason)
    {
        if (!armed && phase == Phase.Idle && !pendingFinish)
            return;

        armed = false;
        Log.Information($"[MultiCharacterTour] 解除武裝：{reason}。");
        if (homeReturnInFlight)
            Log.Information($"[MultiCharacterTour] {CurrentCharacterName}：回房途中停止；交還控制權後 AutoRetainer 會中止回房。");
        ChatGui.Print("[Marketbuddy] Multi-character relisting stopped: ??".Loc(reason));

        if (phase == Phase.Touring && tour.IsRunning)
        {
            // 巡迴中止的回呼（OnTourAborted）會接手走完收尾流程。
            tour.CancelByButton();
            return;
        }

        if (phase != Phase.Idle)
        {
            legOutcome = LegOutcome.Skipped;
            legReason = reason;
            EnterPhase(Phase.Closing);
            return;
        }

        // 沒有進行中的工作，但控制權還在手上（理論上不該發生）——立刻還回去。
        FinishIfPending(reason);
        ReportSkippedOnce();
    }

    // ── AutoRetainer 事件 ────────────────────────────────────────────────

    /// <summary>
    /// AR 要換角前的廣播：「想做角色收尾的外掛現在登記」。
    /// </summary>
    /// <remarks>
    /// ⚠️ AR 每次廣播前會先把登記表清空，所以每次都要重新登記；
    /// 但同一次廣播裡重複登記它會 <c>throw</c>，因此整段包在 try 裡。
    /// </remarks>
    private void OnCharacterAdditionalTask()
    {
        if (!armed || disposed)
            return;

        try
        {
            IPCManager.RequestAutoRetainerCharacterPostprocess(selfName);
            Log.Information($"[MultiCharacterTour] 已向 AutoRetainer 登記角色收尾（{selfName}）。");
        }
        catch (Exception e)
        {
            // 登記不上就是這一角不接手，AR 照常換角，不是災難。
            Log.Information($"[MultiCharacterTour] 向 AutoRetainer 登記角色收尾失敗：{e.Message}");
        }
    }

    /// <summary>
    /// 輪到我們了。
    /// 🔴 從這一刻起 AR 停在無限等待上，<see cref="pendingFinish"/> 必須為 true，
    /// 而且**每一條**離開路徑都要把它還回去。
    /// </summary>
    private void OnCharacterReadyForPostprocess(string pluginName)
    {
        // ⚠️ 這個事件是廣播給所有訂閱者的，參數才是「輪到誰」。不是我們就一定要忽略，
        // 否則會替別的外掛把它的回合結束掉。
        if (!string.Equals(pluginName, selfName, StringComparison.Ordinal))
            return;
        if (disposed)
            return;

        // ⚠️ 已經在接手中又被叫一次(理論上 AR 不會這樣做)：忽略。
        //    重設狀態會把正在跑的那一趟弄丟，而我們手上的 Finish 只有一次要還。
        if (pendingFinish || phase != Phase.Idle)
        {
            Log.Information($"[MultiCharacterTour] 收到重複的接手通知（phase={phase}），忽略。");
            return;
        }

        pendingFinish = true;
        backstopFired = false;
        legStartedAt = DateTime.UtcNow;
        legOutcome = LegOutcome.Skipped;
        legReason = string.Empty;
        currentLegCid = PlayerState.ContentId;

        // 接手期間 AR 是「在等我們」而不是「在跟我們搶」，所以本外掛內部所有
        // 「AutoRetainer 忙碌中就不要動」的閘門要一起讓開（見 AutoRetainerBridge）。
        AutoRetainerBridge.ExternalDriveActive = true;

        if (!armed)
        {
            FinishIfPending("已解除武裝");
            return;
        }

        // 🔴 別人已經在驅動巡迴（使用者手動按的那顆按鈕）：不要插隊，更不要在收尾時
        //    把他的僱員選單關掉。直接把控制權還回去，這一角本輪算跳過。
        if (tour.IsRunning)
        {
            Log.Information("[MultiCharacterTour] 已經有一趟巡迴在跑（手動觸發），這一角不接手。");
            // 只記進跳過清單；remaining 與計數照舊不動。
            if (remaining.Contains(currentLegCid))
                skipLedger.Record(currentLegCid, CurrentCharacterName, "a tour you started by hand was running".Loc());
            FinishIfPending("已有巡迴在跑");
            return;
        }

        if (currentLegCid == 0 || !remaining.Contains(currentLegCid))
        {
            // 武裝之後才登入的新角色，或不在多開名單裡的角色：不是我們的目標。
            Log.Information($"[MultiCharacterTour] 目前角色（CID {currentLegCid:X}）不在本輪目標裡，直接把控制權還給 AutoRetainer。");
            FinishIfPending("不在本輪目標");
            return;
        }

        Log.Information($"[MultiCharacterTour] 接手角色 {CurrentCharacterName}（CID {currentLegCid:X}），開始開鈴。");
        bellGate.Reset();
        bagStagePending = MultiCharTourRules.HasBagStage(roundMode);
        bagStageRunning = false;
        bagAllow = null;
        lastBagPrepAttempt = DateTime.MinValue;
        legBagListed = 0;
        approachRequested = false;
        approachInFlight = false;
        skipIfStillOutOfReach = false;
        homeReturnRequested = false;
        homeReturnInFlight = false;
        lastNearestBellDistance = -1f;
        EnterPhase(Phase.OpeningBell);
    }

    // ── 巡迴事件 ────────────────────────────────────────────────────────

    private void OnTourCompleted()
    {
        if (phase != Phase.Touring)
            return;
        if (bagStageRunning)
        {
            EndBagStage();
            if (MultiCharTourRules.AfterBagStage(bagCompleted: true, armed) == LegAfterBag.Relist)
            {
                EnterPhase(Phase.StartingTour);
                return;
            }

            legOutcome = LegOutcome.Skipped;
            legReason = "the round was stopped".Loc();
            EnterPhase(Phase.Closing);
            return;
        }

        roundRepriced += tour.TotalRepriced;
        legOutcome = LegOutcome.Done;
        legReason = string.Empty;
        EnterPhase(Phase.Closing);
    }

    private void OnTourAborted(string reason)
    {
        if (phase != Phase.Touring)
            return;
        if (bagStageRunning)
            EndBagStage();
        else
            roundRepriced += tour.TotalRepriced;
        legOutcome = LegOutcome.Aborted;
        legReason = reason;
        EnterPhase(Phase.Closing);
    }

    /// <summary>背包段結束（跑完或中止）：記上架件數，這一角不再跑背包段。</summary>
    private void EndBagStage()
    {
        bagStageRunning = false;
        bagStagePending = false;
        bagAllow = null;
        legBagListed += tour.BagTourListed;
        roundBagListed += tour.BagTourListed;
    }

    // ── 狀態機 ──────────────────────────────────────────────────────────

    private void EnterPhase(Phase next)
    {
        phase = next;
        phaseStartedAt = DateTime.UtcNow;
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        if (phase == Phase.Idle)
            return;

        // 🔴 總時限兜底。任何想不到的卡死都在這裡把控制權還給 AutoRetainer。
        // ⚠️ 走的是正常的收尾階段（Closing）而不是直接歸還：僱員選單開著的時候
        //    AR 的 IsOccupied() 是真的，它接著要跑的登出會卡住。Closing 自己有 15 秒
        //    的看門狗，所以「關不掉」也一定會走到歸還。
        if (!backstopFired && DateTime.UtcNow - legStartedAt > TimeSpan.FromMinutes(LegBackstopMinutes))
        {
            backstopFired = true;
            Log.Information($"[MultiCharacterTour] 單一角色超過 {LegBackstopMinutes} 分鐘上限，強制收尾並歸還控制權。");
            if (tour.IsRunning)
                tour.CancelByButton();
            legOutcome = LegOutcome.Aborted;
            legReason = "timed out".Loc();
            armed = false;
            EnterPhase(Phase.Closing);
            return;
        }

        switch (phase)
        {
            case Phase.OpeningBell:
                TickOpeningBell();
                break;
            case Phase.StartingTour:
                TickStartingTour();
                break;
            case Phase.Touring:
                // 巡迴自己有看門狗，結束時一定會發出 TourCompleted 或 TourAborted。
                // 這一條只是保險：真的兩者都沒來的話不要無限等下去。
                if (!tour.IsRunning && DateTime.UtcNow - phaseStartedAt > TimeSpan.FromSeconds(10))
                {
                    if (bagStageRunning)
                        EndBagStage();
                    legOutcome = LegOutcome.Skipped;
                    legReason = "tour ended without a result".Loc();
                    EnterPhase(Phase.Closing);
                }

                break;
            case Phase.Closing:
                TickClosing();
                break;
        }
    }

    private void TickOpeningBell()
    {
        if (gui.IsRetainerListOpen)
        {
            EnterPhase(Phase.StartingTour);
            return;
        }

        if (homeReturnInFlight)
        {
            TickHomeReturn();
            return;
        }

        var timeoutSeconds = approachInFlight ? ApproachWalkCapSeconds : OpenBellTimeoutSeconds;
        var timeoutSince = approachInFlight ? approachStartedAt : phaseStartedAt;
        if (DateTime.UtcNow - timeoutSince > TimeSpan.FromSeconds(timeoutSeconds))
        {
            // 本外掛自己不走位；工坊裡要走過去只能經 MultiCharTourApproachWorkshopBell 請 AR 走。
            legOutcome = LegOutcome.Skipped;
            legReason = "no summoning bell within reach".Loc();
            Log.Information($"[MultiCharacterTour] {CurrentCharacterName}：{timeoutSeconds} 秒內沒能開起僱員選單（多半是身邊沒有搆得到的傳喚鈴），跳過。區域 {ClientState.TerritoryType}，最近的鈴 {(lastNearestBellDistance < 0 ? "沒看到" : $"{lastNearestBellDistance:F1} 米")}，請 AR 走過去={(approachRequested ? "問過" : "沒問")}。");
            EnterPhase(Phase.Closing);
            return;
        }

        // ⚠️ 節流的是**嘗試**不是成功：找不到鈴的時候如果不記時間戳，這個函式會把
        //    整張物件表每一幀掃一次、掃滿 25 秒。25 秒 ÷ 3 秒 ≈ 8 次就夠了。
        //    表裡完全沒有鈴時改成每秒確認一次（不送互動），見 BellAbsenceGate。
        if (approachInFlight)
        {
            if (DateTime.UtcNow - lastBellInteract < TimeSpan.FromMilliseconds(250))
                return;
            lastBellInteract = DateTime.UtcNow;
            // 問不到(AR 中途卸載)也當作走完:下面重新找一次鈴,搆不到就跳過。
            var approachState = IPCManager.GetAutoRetainerWorkshopBellApproachState();
            if (approachState == ApproachStateWalking)
                return;
            approachInFlight = false;
            phaseStartedAt = DateTime.UtcNow;
            lastBellInteract = DateTime.MinValue;
            skipIfStillOutOfReach = approachState != ApproachStateArrived;
            Log.Information($"[MultiCharacterTour] {CurrentCharacterName}：AutoRetainer 走鈴結束（{(approachState == ApproachStateArrived ? "到了" : approachState == null ? "問不到狀態" : $"沒走到，狀態 {approachState}，原因見 AutoRetainer 的 [WorkshopBellApproach] 那行")}），重新找鈴。");
            return;
        }

        var interval = bellGate.NextScanInterval(TimeSpan.FromMilliseconds(BellInteractThrottleMs));
        if (DateTime.UtcNow - lastBellInteract < interval)
            return;
        lastBellInteract = DateTime.UtcNow;

        var scan = TryInteractWithReachableBell();
        if (scan == BellScan.NoneInTable &&
            (Condition[ConditionFlag.BetweenAreas] || Condition[ConditionFlag.BetweenAreas51]))
            scan = BellScan.Unknown;

        if (scan == BellScan.OutOfReach && skipIfStillOutOfReach)
        {
            legOutcome = LegOutcome.Skipped;
            legReason = "no summoning bell within reach".Loc();
            Log.Information($"[MultiCharacterTour] {CurrentCharacterName}：AutoRetainer 沒走到鈴邊，鈴仍在 {lastNearestBellDistance:F1} 米外搆不到，跳過。");
            EnterPhase(Phase.Closing);
            return;
        }

        if (scan == BellScan.OutOfReach && !approachRequested && Configuration.GetOrLoad().MultiCharTourApproachWorkshopBell)
        {
            approachRequested = true;
            var started = IPCManager.TryStartAutoRetainerWorkshopBellApproach();
            if (started == true)
            {
                approachInFlight = true;
                // 走路的時間不算進開鈴逾時：走路期間改看 ApproachWalkCapSeconds，走完（見上）再重置 phaseStartedAt。
                approachStartedAt = DateTime.UtcNow;
                phaseStartedAt = approachStartedAt;
                Log.Information($"[MultiCharacterTour] {CurrentCharacterName}：鈴在 {lastNearestBellDistance:F1} 米外搆不到，請 AutoRetainer 走到工坊的鈴邊。");
                return;
            }
            Log.Information(started == null
                ? $"[MultiCharacterTour] {CurrentCharacterName}：鈴在 {lastNearestBellDistance:F1} 米外搆不到，問不到 AutoRetainer 的走鈴介面，照舊等。"
                : $"[MultiCharacterTour] {CurrentCharacterName}：鈴在 {lastNearestBellDistance:F1} 米外搆不到，AutoRetainer 沒有接下走過去的請求（原因見 AutoRetainer 那行），照舊等。");
        }

        var sinceZoneChange = lastTerritoryChangeAt == DateTime.MinValue
            ? TimeSpan.MaxValue
            : DateTime.UtcNow - lastTerritoryChangeAt;
        if (bellGate.Observe(scan, sinceZoneChange))
        {
            if (TryRequestHomeReturn())
                return;
            legOutcome = LegOutcome.Skipped;
            legReason = "no summoning bell in this area".Loc();
            Log.Information($"[MultiCharacterTour] {CurrentCharacterName}：連續 {BellAbsenceGate.RequiredAbsentScans} 次（約每秒一次）物件表裡都沒有傳喚鈴（區域 {ClientState.TerritoryType}），不等滿 {OpenBellTimeoutSeconds} 秒，直接跳過。");
            EnterPhase(Phase.Closing);
        }
    }

    /// <summary>
    /// 確定這一區沒有鈴時，照設定請 AR 帶角色回房。true＝AR 出發了，呼叫端不要跳過。
    /// 本外掛自己仍然不走位、不傳送、不按任何視窗；回房全程由 AR（與它叫的 Lifestream）做。
    /// </summary>
    private bool TryRequestHomeReturn()
    {
        if (!HomeReturnRules.ShouldAsk(Configuration.GetOrLoad().MultiCharTourReturnHomeWhenNoBell, homeReturnRequested))
            return false;
        homeReturnRequested = true;

        var result = IPCManager.TryStartAutoRetainerPostprocessHomeReturn();
        switch (HomeReturnRules.ClassifyStart(result))
        {
            case HomeReturnAsk.Started:
                homeReturnInFlight = true;
                homeReturnStartedAt = DateTime.UtcNow;
                lastHomeReturnPoll = DateTime.UtcNow;
                Log.Information($"[MultiCharacterTour] {CurrentCharacterName}：區域 {ClientState.TerritoryType} 沒有傳喚鈴，AutoRetainer 接下回房（傳送約 250 Gil），最多等 {HomeReturnRules.WaitCap.TotalMinutes:F0} 分鐘。");
                return true;
            case HomeReturnAsk.NoHouse:
                Log.Information($"[MultiCharacterTour] {CurrentCharacterName}：區域 {ClientState.TerritoryType} 沒有傳喚鈴，AutoRetainer 說這個角色沒有房子，照舊跳過。");
                return false;
            case HomeReturnAsk.Refused:
                Log.Information($"[MultiCharacterTour] {CurrentCharacterName}：區域 {ClientState.TerritoryType} 沒有傳喚鈴，AutoRetainer 拒絕回房（原因見 AutoRetainer 的 [PostprocessHomeReturn] 那行），照舊跳過。");
                return false;
            default:
                Log.Information($"[MultiCharacterTour] {CurrentCharacterName}：區域 {ClientState.TerritoryType} 沒有傳喚鈴，問不到 AutoRetainer 的回房端點（沒載入或版本太舊），照舊跳過。");
                return false;
        }
    }

    /// <summary>回房途中：每半秒問一次 AR；到了就重新找鈴（之後搆不到的工坊鈴照舊交給走鈴選項），其餘跳過。</summary>
    private void TickHomeReturn()
    {
        var now = DateTime.UtcNow;
        if (now - lastHomeReturnPoll < TimeSpan.FromMilliseconds(500))
            return;
        lastHomeReturnPoll = now;

        var state = IPCManager.GetAutoRetainerPostprocessHomeReturnState();
        var verdict = HomeReturnRules.ClassifyState(state, now - homeReturnStartedAt);
        if (verdict == HomeReturnWait.Waiting)
            return;

        homeReturnInFlight = false;
        if (verdict == HomeReturnWait.Arrived)
        {
            phaseStartedAt = now;
            lastBellInteract = DateTime.MinValue;
            bellGate.Reset();
            Log.Information($"[MultiCharacterTour] {CurrentCharacterName}：AutoRetainer 已把角色帶回房子（區域 {ClientState.TerritoryType}，花了 {(now - homeReturnStartedAt).TotalSeconds:F0} 秒），重新找鈴。");
            return;
        }

        legOutcome = LegOutcome.Skipped;
        legReason = "could not get back to a house with a summoning bell".Loc();
        Log.Information(verdict switch
        {
            HomeReturnWait.TimedOut => $"[MultiCharacterTour] {CurrentCharacterName}：等 AutoRetainer 回房超過 {HomeReturnRules.WaitCap.TotalMinutes:F0} 分鐘（狀態 {state?.ToString() ?? "?"}），跳過；交還控制權後 AutoRetainer 會中止回房。",
            HomeReturnWait.Lost => $"[MultiCharacterTour] {CurrentCharacterName}：回房途中問不到 AutoRetainer 的狀態，跳過。",
            _ => $"[MultiCharacterTour] {CurrentCharacterName}：AutoRetainer 放棄回房（狀態 {state}，原因見 AutoRetainer 的 [PostprocessHomeReturn] 那行），跳過。",
        });
        EnterPhase(Phase.Closing);
    }

    /// <summary>
    /// 找一個搆得到的傳喚鈴並且跟它互動。
    /// </summary>
    /// <returns>這次掃描的結果；只有 <see cref="BellScan.Interacted"/> 送出了互動。</returns>
    /// <remarks>
    /// 🔴 <b>不跨幀保存任何原生指標。</b>物件在這一幀找到、在這一幀用掉；
    /// <c>IGameObject</c> 的包裝是每格重用、存取時就地改寫位址的，存起來下一幀會靜默換人。
    /// </remarks>
    private BellScan TryInteractWithReachableBell()
    {
        var bellName = SummoningBellName();
        if (bellName.Length == 0)
            return BellScan.Unknown;

        var local = Objects.LocalPlayer;
        if (local == null)
            return BellScan.Unknown;

        var targetSystem = TargetSystem.Instance();
        if (targetSystem == null)
            return BellScan.Unknown;

        var sawBell = false;
        lastNearestBellDistance = -1f;
        foreach (var obj in Objects)
        {
            if (obj.ObjectKind != ObjectKind.Housing && obj.ObjectKind != ObjectKind.EventObj)
                continue;
            if (!string.Equals(obj.Name.TextValue, bellName, StringComparison.OrdinalIgnoreCase))
                continue;
            sawBell = true;
            if (!obj.IsTargetable)
                continue;

            var distance = Vector3.Distance(obj.Position, local.Position);
            if (lastNearestBellDistance < 0 || distance < lastNearestBellDistance)
                lastNearestBellDistance = distance;
            var maxDistance = obj.ObjectKind == ObjectKind.Housing
                ? HousingBellInteractDistance
                : DefaultBellInteractDistance;
            DiagnoseInteractRange(local, obj, distance, maxDistance);
            if (distance >= maxDistance)
                continue;

            var address = obj.Address;
            if (address == IntPtr.Zero)
                continue;

            targetSystem->InteractWithObject(
                (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)address, false);
            Log.Information($"[MultiCharacterTour] {CurrentCharacterName}：已對傳喚鈴送出互動。");
            return BellScan.Interacted;
        }

        return sawBell ? BellScan.OutOfReach : BellScan.NoneInTable;
    }

    /// <summary>
    /// 常數判定與遊戲 <c>EventFramework.CheckInteractRange</c> 不同時記 Information（最多每 30 秒一行）。
    /// 只記錄，判斷照舊用常數。兩個物件都是呼叫端這一幀從物件表拿到的，位址不留到下一幀。
    /// </summary>
    private void DiagnoseInteractRange(IGameObject local, IGameObject bell, float distance, float maxDistance)
    {
        var game = IsWithinGameInteractRange(local.Address, bell.Address);
        if (game == null)
        {
            if (!rangeDiagUnavailableLogged)
            {
                rangeDiagUnavailableLogged = true;
                Log.Information("[MultiCharacterTour][互動距離] 問不到遊戲的互動距離判定，無法比對（之後同樣情況不再記；不影響判斷）。");
            }
            return;
        }

        var byConstant = distance < maxDistance;
        if (game.Value == byConstant)
            return;

        var now = DateTime.UtcNow;
        if (now < nextRangeDiagLogAt)
        {
            rangeDiagSuppressed++;
            return;
        }

        nextRangeDiagLogAt = now.AddSeconds(30);
        Log.Information($"[MultiCharacterTour][互動距離] 傳喚鈴判定不同（只記錄，照常數判斷）：常數={Reach(byConstant)}（{distance:F2} 米，門檻 {maxDistance:F2} 米，{bell.ObjectKind}），遊戲={Reach(game.Value)}；高低差 {bell.Position.Y - local.Position.Y:F2} 米，區域 {ClientState.TerritoryType}，上一行之後另有 {rangeDiagSuppressed} 次不同。");
        rangeDiagSuppressed = 0;
    }

    private static string Reach(bool reachable) => reachable ? "搆得到" : "搆不到";

    /// <returns>遊戲的答案；<see langword="null"/>＝問不到（位址為零、函式沒解析到，或單例還沒建立）。</returns>
    private static bool? IsWithinGameInteractRange(nint source, nint target)
    {
        if (source == 0 || target == 0) return null;
        if (EventFramework.MemberFunctionPointers.CheckInteractRange is null) return null;

        try
        {
            var framework = EventFramework.Instance();
            if (framework == null) return null;

            return framework->CheckInteractRange(
                (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)source,
                (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)target, 1, false);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// 傳喚鈴的物件名（讀遊戲自己的 <c>EObjName</c> 表，不寫死字串）。
    /// 查一次就記住：表的內容在執行期不會變。空字串代表查不到，那種情況下每次都會重查。
    /// </summary>
    private static string SummoningBellName()
    {
        if (cachedBellName.Length > 0)
            return cachedBellName;

        try
        {
            // ⚠️ 全名：Lumina.Excel.Sheets 有一個 Action 型別，整個 namespace 引進來會跟
            //    System.Action 撞名（本檔用了好幾個委派），所以只在這裡指名要哪一張表。
            var sheet = DataManager.GetExcelSheet<Lumina.Excel.Sheets.EObjName>();
            if (sheet != null && sheet.TryGetRow(SummoningBellEObjNameRow, out var row))
                return cachedBellName = row.Singular.ExtractText();
        }
        catch (Exception e)
        {
            Log.Warning(e, "MultiCharacterTour: EObjName 查表失敗");
        }

        return string.Empty;
    }

    private void TickStartingTour()
    {
        if (bagStagePending)
        {
            // 擲例外的話這一階段每幀都會再擲、直到兜底；當場改成不做背包段。
            try
            {
                TickStartingBagStage();
            }
            catch (Exception e)
            {
                Log.Warning(e, "[MultiCharacterTour] 背包段起跑時發生例外");
                if (tour.IsRunning && tour.Mode == TourMode.BagList)
                {
                    bagStageRunning = true;
                    EnterPhase(Phase.Touring);
                }
                else
                {
                    SkipBagStage(e.GetType().Name);
                }
            }

            return;
        }

        // 這個角色一件都沒掛：不是失敗，是「沒事可做」。
        // 🔴 僱員資料還沒 ready 的時候計數也是 0，跟「真的沒東西」同形——先確認讀得到，
        //    否則僱員選單剛開起來的那幾幀會被判成「沒事可做」而整個跳過。
        //    讀不到就什麼都不做，這一階段的看門狗會處理真的一直讀不到的情況。
        if (MultiRetainerTour.IsRetainerDataReady() && MultiRetainerTour.CountRetainersWithListings() == 0)
        {
            legOutcome = LegOutcome.Done;
            legReason = string.Empty;
            Log.Information($"[MultiCharacterTour] {CurrentCharacterName}：沒有僱員有掛單，視為完成。");
            EnterPhase(Phase.Closing);
            return;
        }

        if (tour.CanStart(TourMode.Reprice, out var reason))
        {
            var stableConf = Configuration.GetOrLoad();
            tour.StartForMultiCharReprice(stableConf.MultiCharTourSkipStable ? stableConf.MultiCharTourSkipStableRuns : 0);
            if (tour.IsRunning)
            {
                EnterPhase(Phase.Touring);
                return;
            }
        }

        if (DateTime.UtcNow - phaseStartedAt > TimeSpan.FromSeconds(StartTourTimeoutSeconds))
        {
            legOutcome = LegOutcome.Skipped;
            legReason = reason.Length > 0 ? reason : "could not start the tour".Loc();
            Log.Information($"[MultiCharacterTour] {CurrentCharacterName}：巡迴無法起跑（{legReason}），跳過。");
            EnterPhase(Phase.Closing);
        }
    }

    /// <summary>
    /// 背包段起跑：先照面板同一套規則判准上架的道具，再起跑 <see cref="TourMode.BagList"/>。
    /// 判不出來、沒有可上的、起跑被拒或逾時一律<b>不做背包段</b>、接著重掛（少上架的方向）。
    /// </summary>
    private void TickStartingBagStage()
    {
        var now = DateTime.UtcNow;
        if (bagAllow == null)
        {
            if (!MultiRetainerTour.IsRetainerDataReady() || now - lastBagPrepAttempt < TimeSpan.FromMilliseconds(BagPrepRetryMs))
            {
                if (now - phaseStartedAt > TimeSpan.FromSeconds(BagPrepWaitSeconds))
                    SkipBagStage("僱員資料或預先勾選一直沒好");
                return;
            }

            lastBagPrepAttempt = now;
            var lister = tour.BatchLister;
            if (lister == null)
            {
                SkipBagStage("批次上架沒有建立");
                return;
            }

            var prep = lister.PrepareLegBagTicks(out var allow, out var listText, out var why);
            if (prep == LegBagPrep.NotReady)
            {
                if (now - phaseStartedAt > TimeSpan.FromSeconds(BagPrepWaitSeconds))
                    SkipBagStage(why);
                return;
            }

            if (prep == LegBagPrep.Nothing)
            {
                SkipBagStage(why);
                return;
            }

            bagAllow = allow;
            phaseStartedAt = now;
            Log.Information($"[MultiCharacterTour] {CurrentCharacterName}：排進背包上架 {allow.Count} 種：{listText}。");
        }

        if (tour.CanStart(TourMode.BagList, out var reason, fromMultiCharLeg: true))
        {
            tour.StartForMultiCharLeg(TourMode.BagList, bagAllow);
            if (tour.IsRunning)
            {
                bagStageRunning = true;
                EnterPhase(Phase.Touring);
                return;
            }
        }

        // 有原因的拒絕不會自己消失（功能關了、僱員都滿了…），不必等滿逾時。
        if (reason.Length > 0 || now - phaseStartedAt > TimeSpan.FromSeconds(StartTourTimeoutSeconds))
            SkipBagStage(reason.Length > 0 ? reason : "背包上架巡迴起跑逾時");
    }

    private void SkipBagStage(string why)
    {
        Log.Information($"[MultiCharacterTour] {CurrentCharacterName}：這一角不做背包上架（{why}），接著重掛。");
        bagStagePending = false;
        bagAllow = null;
        phaseStartedAt = DateTime.UtcNow;
    }

    private void TickClosing()
    {
        // 契約要求把畫面恢復成接手前的樣子：我們自己開的鈴自己關。
        if (!gui.IsRetainerListOpen)
        {
            CompleteLeg();
            return;
        }

        if (DateTime.UtcNow - phaseStartedAt > TimeSpan.FromSeconds(CloseListTimeoutSeconds))
        {
            Log.Information($"[MultiCharacterTour] {CurrentCharacterName}：僱員選單關不掉，仍然把控制權還給 AutoRetainer。");
            CompleteLeg();
            return;
        }

        if ((DateTime.UtcNow - lastCloseAttempt).TotalMilliseconds < CloseListThrottleMs)
            return;

        var retainerList = AddonHelpers.GetReadyAddon("RetainerList");
        if (retainerList == null)
            return;

        // 這是一個刻意的重試迴圈（關不掉就每秒再試一次，最多 15 秒）。
        // 守衛讓「同一扇窗」在它走完生命週期之前只按一次，逃生口之後才准補按；
        // 被擋下時不推進牆鐘，下一幀就能重新評估。
        if (AddonHelpers.FireIntCallback(retainerList, "RetainerList", -1))
            lastCloseAttempt = DateTime.UtcNow;
    }

    /// <summary>一名角色處理完（不論結果）：記帳 → 歸還控制權 → 看看整輪是不是跑完了。</summary>
    private void CompleteLeg()
    {
        var cid = currentLegCid;
        var name = CurrentCharacterName;
        remaining.Remove(cid);
        if (legReason.Length == 0)
            legReason = "no reason recorded".Loc();

        switch (legOutcome)
        {
            case LegOutcome.Done:
                roundDone++;
                Log.Information(MultiCharTourRules.HasBagStage(roundMode)
                    ? $"[MultiCharacterTour] {name}：背包上架 {legBagListed} 件、重掛完成（本輪累計背包上架 {roundBagListed} 件、重掛 {roundRepriced} 件）。"
                    : $"[MultiCharacterTour] {name}：重掛完成（本輪累計重掛 {roundRepriced} 件）。");
                break;
            case LegOutcome.Skipped:
                roundSkipped++;
                skipLedger.Record(cid, name, legReason);
                ChatGui.Print("[Marketbuddy] ??: skipped (??)".Loc(name, legReason));
                break;
            case LegOutcome.Aborted:
                roundSkipped++;
                armed = false;
                skipLedger.Record(cid, name, legReason);
                ChatGui.PrintError("[Marketbuddy] Multi-character relisting stopped at ??: ??".Loc(name, legReason));
                if (MultiCharTourRules.AbortedByLogout(ClientState.IsLoggedIn, lastLogoutAt, DateTime.UtcNow))
                    NoteUnstartedAfterLogout();
                break;
        }

        phase = Phase.Idle;
        currentLegCid = 0;
        bagStagePending = false;
        bagStageRunning = false;
        bagAllow = null;

        // 🔴 歸還控制權必須在記帳之後、而且不論結果都要做。
        FinishIfPending(legOutcome.ToString());

        if (armed && remaining.Count == 0)
            CompleteRound();
        else if (!armed)
            ReportSkippedOnce();
    }

    /// <summary>被登出或斷線中止：還沒輪到的角色也進「只重跑跳過的」清單，下次登入提示一次。</summary>
    private void NoteUnstartedAfterLogout()
    {
        var added = skipLedger.RecordUnstarted(remaining,
            c => targetNames.TryGetValue(c, out var n) ? n : $"CID {c:X}",
            "not started: the round stopped when the game logged out or lost connection".Loc());
        abortNoticePending = true;
        Log.Information($"[MultiCharacterTour] 中止時遊戲已登出或斷線：還沒輪到的 {added} 角也列進「只重跑跳過的」，" +
                        $"清單共 {skipLedger.Count} 角；下次登入提示一次，不會自動開始。");
    }

    private void OnLogin()
    {
        if (!abortNoticePending || armed || disposed)
            return;
        abortNoticePending = false;
        ChatGui.Print("[Marketbuddy] The last multi-character round stopped when the game logged out or lost connection - ?? character(s) were not done. The rerun button next to \"Arm for one round\" arms a round for just them."
            .Loc(skipLedger.Count));
        Log.Information($"[MultiCharacterTour] 登入提示：上一輪中止，還有 {skipLedger.Count} 角沒做（只提示，沒有武裝）。");
    }

    /// <summary>一輪結束（跑完或中途停）時印一次跳過清單：聊天一行＋log 一行。</summary>
    private void ReportSkippedOnce()
    {
        if (!skipLedger.TryTakeSummary(out var skipped))
            return;
        var list = skipLedger.Join("、", static (name, why) => "?? (??)".Loc(name, why));
        ChatGui.Print("[Marketbuddy] Skipped this round (?? character(s)): ??. The rerun button next to \"Arm for one round\" arms a round for just them."
            .Loc(skipped.Count, list));
        Log.Information($"[MultiCharacterTour] 本輪跳過 {skipped.Count} 角：{list}。");
    }

    /// <summary>整輪跑完：這才是使用者要的那一聲。</summary>
    private void CompleteRound()
    {
        armed = false;
        ChatGui.Print("[Marketbuddy] Multi-character relisting finished: ?? character(s) relisted, ?? skipped, ?? item(s) repriced in total."
            .Loc(roundDone, roundSkipped, roundRepriced));
        if (MultiCharTourRules.HasBagStage(roundMode))
            ChatGui.Print("[Marketbuddy] Listed from bags during the round: ?? item(s).".Loc(roundBagListed));
        Log.Information($"[MultiCharacterTour] 整輪完成：{roundDone} 角完成、{roundSkipped} 角跳過、共重掛 {roundRepriced} 件" +
                        (MultiCharTourRules.HasBagStage(roundMode) ? $"、背包上架 {roundBagListed} 件。" : "。"));
        ReportSkippedOnce();

        // 純通知，零行為。⚠️ 只有這裡響：途中每一角的巡迴收尾都被
        // tour.ExternalDriverActive 擋掉了。
        // 🔴 這裡在 Framework.Update 的鏈上，是主執行緒。
        TataruPraiseIPC.TryPraise("多角色重掛全完成");
    }

    /// <summary>AR 控制列按鈕繪製失敗只報一次的旗標。</summary>
    private bool arDrawFaultReported;

    /// <summary>
    /// 畫在 AutoRetainer 主視窗控制列（「重設計數器」那一列尾端）與僱員清單懸浮窗的
    /// 「武裝一輪」按鈕。AR 每幀 SendMessage 呼叫進來。
    /// 🔴 例外絕不能洩出去：這是 AR 的 Draw 鏈，SendMessage 不接例外，擲出去會讓人家的視窗改顯示錯誤畫面。
    /// 第一次失敗印一行 Information，之後靜默。
    /// </summary>
    private void DrawArMainControlsButton()
    {
        try
        {
            if (!Configuration.GetOrLoad().MultiCharTourEnabled)
                return;

            ImGui.SameLine();
            if (!IsArmed)
            {
                var bagMode = MultiCharTourRules.HasBagStage(SelectedMode);
                if (ImGui.Button(DrawText.Concat(bagMode ? "Arm for one round (bags + relist)".Loc() : "Arm for one round".Loc(),
                        "##mbmcarm_armain")))
                {
                    if (!TryArm(out var reason))
                        ChatGui.Print("[Marketbuddy] " + "Cannot arm: ??".Loc(reason));
                }
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(bagMode
                        ? "Marketbuddy multi-character round: arm one round that lists the pre-ticked items from each character's bags, then relists. Nothing is sold to the shop. Change the mode in /mbuddy.".Loc()
                        : "Marketbuddy multi-character relist: arm one round. Tataru praises only when every character is done.".Loc());

                if (SkippedCount > 0)
                {
                    ImGui.SameLine();
                    if (ImGui.Button(DrawText.Concat(DrawText.Loc("Rerun the ?? skipped", SkippedCount), "##mbmcrerun_armain")))
                    {
                        if (!TryArmSkippedOnly(out var reason))
                            ChatGui.Print("[Marketbuddy] " + "Cannot arm: ??".Loc(reason));
                    }
                    if (ImGui.IsItemHovered())
                        ImGui.SetTooltip(DrawText.Loc("Arm one round for only the characters skipped last round:\n??", SkippedDetailText) +
                                         "\n" + DrawText.Loc("Mode: ??", ModeLabel(roundMode)));
                }
            }
            else
            {
                if (ImGui.Button(DrawText.Loc("Stop round ??/??", (RoundCompleted, RoundTargets),
                        static (t, a) => t.Loc(a.RoundCompleted, a.RoundTargets) + "##mbmcstop_armain")))
                    Stop("stopped by user".Loc());
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(MultiCharTourRules.HasBagStage(roundMode)
                        ? "Multi-character round armed (list from bags, then relist). Click to stop this round.".Loc()
                        : "Multi-character relisting armed. Click to stop this round.".Loc());
            }
        }
        catch (Exception e)
        {
            if (!arDrawFaultReported)
            {
                arDrawFaultReported = true;
                Log.Information($"[MultiCharacterTour] AR 控制列按鈕繪製失敗（只報這一次）：{e.Message}");
            }
        }
    }

    /// <summary>
    /// 🔴🔴 歸還 AutoRetainer 的控制權。具冪等性，而且**只有這一個地方**會呼叫 AR 的 Finish。
    /// </summary>
    private void FinishIfPending(string why)
    {
        AutoRetainerBridge.ExternalDriveActive = false;

        if (!pendingFinish)
            return;
        pendingFinish = false;

        try
        {
            IPCManager.FinishAutoRetainerCharacterPostprocess();
            Log.Information($"[MultiCharacterTour] 已把控制權還給 AutoRetainer（{why}）。");
        }
        catch (Exception e)
        {
            // 🔴 這一條是真正危險的失敗：AR 端的等待沒有時限。
            // 要使用者回報的診斷。
            Log.Information($"[MultiCharacterTour] 🔴 歸還控制權失敗（{why}）：{e.Message}。AutoRetainer 可能停在等待狀態，請手動關掉它的多開模式。");
        }
    }
}
