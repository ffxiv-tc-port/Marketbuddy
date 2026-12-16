using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Network.Structures;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using Lumina.Excel.Sheets;
using static Marketbuddy.Common.Dalamud;

namespace Marketbuddy
{
    /// <summary>
    /// 跨世界掛售價格巡檢。
    /// 「帶著自己正在賣的清單，站在某一個世界的市場前面，把每一件的行情逐一問過一遍並記下來」。
    /// 這個類別**沒有**訂閱 AutoRetainer 的任何事件、**沒有**訂閱任何 addon 生命週期事件，
    /// 也**不會**在 <c>Framework.Update</c> 裡因為任何遊戲狀態自己開始跑。
    /// 換世界一律走 Lifestream 的具名 IPC 端點，<b>絕不</b>用空參數的 <c>/li</c> 聊天指令。
    /// <para>⚠️ <b>未經實機證實的前提</b>：本功能假設「站在市場前面、**沒有**開啟僱員出售品視窗」
    /// 時 <c>RequestData()</c> 仍然送得出去。假設不成立時的表現被刻意設計成
    /// 「只是查不到東西」而不是崩潰：不對回應解參任何指標、不假設 <c>ListingCount</c>
    /// 會被寫、逾時走既有的重試路徑；而且**第一件連續逾時 3 次就停下來**並在畫面與
    /// 記錄檔上明說「這個情境送不出查詢」，不會傻跑幾百件。</para>
    /// </summary>
    internal sealed unsafe partial class PriceSurvey : IDisposable
    {
        // ---- 節奏常數 ---------------------------------------------------------
        // 🔑 這些值刻意與 BatchReprice 對齊（量測後定的），
        //    只有嘗試次數放少：巡檢沒有「這一格一定要有答案」的壓力，問不到就記一筆
        //    「問不到」往下走，比反覆重試更誠實也更快。
        private const int NoResponseDeadlineMs = 2500; // 什麼封包都沒來 => 大概被吞掉了
        private const int ResponseTimeoutMs = 3500;    // 有東西來了之後的硬上限
        private const int EmptyResultGraceMs = 1000;   // history 來了、offerings 沒來 => 沒人在賣
        private const int RetryBackoffBaseMs = 300;
        private const int RetryBackoffCapMs = 1200;
        private const int MaxAttempts = 3;
        private const int SalesWaitMs = 600;          // 答案到了、成交紀錄還沒到 => 再等一下

        /// <summary>第一件連續這麼多次「什麼都沒回來」就判定這個情境送不出查詢，整輪停下。</summary>
        private const int FirstItemGiveUpAfter = 3;

        /// <summary>準備階段最多等採購清單重讀這麼久；超過就用上一份繼續，不卡住。</summary>
        private const double ShoppingReloadWaitSeconds = 5;

        /// <summary>武裝中：請 Lifestream 送過去之後最多等這麼久，還沒到就解除武裝。</summary>
        private const double TourTravelTimeoutSeconds = 300;

        /// <summary>武裝中：抵達之後先站定這麼久再開始掃描（讓 Lifestream 把它自己的收尾做完）。</summary>
        private const double TourSettleSeconds = 8;

        /// <summary>
        /// 武裝中：等「現在可以動了」最多等這麼久（別的引擎在用市場、AR 忙、Lifestream 還在忙）。
        /// 🔴 一定要有上限：沒有的話它會安安靜靜地永遠等下去，而使用者看不出它其實卡住了。
        /// </summary>
        private const double TourWaitSeconds = 120;

        /// <summary>全市場掃描：一輪開始時向 Universalis 抓更新時間、排清單，最多等這麼久（抓取本身另有 10 分鐘上限）。</summary>
        private const double FullPlanTimeoutSeconds = 900;

        /// <summary>換世界的傳送沒開始時，隔這麼久再請 Lifestream 一次（只重試一次）。</summary>
        private const double TravelRetrySeconds = 10;

        /// <summary>身上的 Gil 少於這個數就在開始前提醒（不擋：免費傳送點的費用是 0）。</summary>
        internal const long LowGilWarning = 1000;

        /// <summary>還沒開始時「全市場掃描要多久」的預估多久重算一次。</summary>
        private static readonly TimeSpan FullPreviewInterval = TimeSpan.FromMinutes(2);

        private const string Diag = "[MBDIAG]";

        internal enum SurveyState
        {
            Idle,
            Preparing,
            Running,

            /// <summary>
            /// 暫停：整輪的清單、進度、統計全部留著，只是不再送任何查詢。
            /// 🔴 <b>離開暫停只有兩條路，兩條都要使用者按按鈕</b>：按「繼續掃描」
            /// （<see cref="RequestResume"/>）或按「停止」（<see cref="RequestStop"/>）。
            /// ⚠️ 暫停中 <see cref="IsRunning"/> 是 <c>false</c>：重掛／下架／手動重查
            /// 拿它當互斥判準，暫停的巡檢沒有在用市場查詢的額度，不該擋住它們。
            /// </summary>
            Paused,
        }

        private enum ItemPhase
        {
            Throttle,
            Request,
            Wait,
        }

        /// <summary>
        /// 自動續跑（武裝一輪）走到哪一步。
        /// ⚠️ 刻意給 <see cref="Off"/> 明確的 0：沒有零值的列舉會讓 <c>default</c>
        /// 落在一個無效值上，而那種壞法是靜默的。
        /// </summary>
        internal enum TourPhase
        {
            /// <summary>沒有武裝。</summary>
            Off = 0,

            /// <summary>正在（或即將）掃這個世界，等它收場。</summary>
            Scanning = 1,

            /// <summary>這個世界收場了，正在挑下一個世界。</summary>
            Choosing = 2,

            /// <summary>已經請 Lifestream 送過去，等抵達。</summary>
            Travelling = 3,

            /// <summary>到了，站定一下再開始掃描。</summary>
            Settling = 4,
        }

        private readonly MarketGuiEventHandler gui;

        // ---- 使用者按鈕交過來的意圖（唯一入口）--------------------------------
        private bool startRequested;
        private string? stopRequested;
        private string? pauseRequested;
        private bool resumeRequested;
        private DateTime pausedAt;

        // ---- 準備階段 --------------------------------------------------------
        private Task<PrepareResult>? prepareTask;

        // ---- 一輪的狀態 ------------------------------------------------------
        private PriceSurveyItemList? list;
        private readonly List<uint> itemQueue = [];
        private readonly Dictionary<uint, List<PriceSurveyItem>> byItemId = new();
        private int queueIndex;
        private uint worldId;
        private string worldName = string.Empty;
        private DateTime runStartedAt;
        private int recordedRows;
        private int okCount, emptyCount, refusedCount, timeoutCount, cacheCount;
        private int skippedAlreadyDone;

        // ---- 採購清單（第四種來源，與上面那份「我在賣什麼」完全分開）------------
        // 🔴 這一整組只有 conf.PriceSurveyShoppingList 打開時才有內容，而那個設定預設關。
        //    關著的時候下面每一個集合都是空的，整條路徑等於不存在。
        /// <summary>這一輪開始時的設定快照：中途改設定不會讓半輪的規則不一致。</summary>
        private bool shoppingEnabled;

        /// <summary>這一輪要順便查行情的採購清單道具（已經與掛售清單去重）。</summary>
        private readonly HashSet<uint> shoppingIds = [];

        /// <summary>這一輪因為採購清單而多排進佇列的件數（不含與掛售清單重疊、順路查到的）。</summary>
        private int shoppingExtraQueued;

        /// <summary>這一輪寫進 <see cref="ShoppingSurveyLog"/> 的列數。</summary>
        private int shoppingRecordedRows;

        /// <summary>因為保留時間內已經問過而略過的採購清單件數。</summary>
        private int shoppingSkippedAlreadyDone;

        /// <summary>開始這一輪時的 <see cref="ShoppingList.Generation"/>；用來等那次重讀回來。</summary>
        private int shoppingGenerationAtStart;

        /// <summary>
        /// 開始這一輪的是哪一個角色。
        /// 🔑 刻意在開始時抄下來、不在收場時現讀：登出那條收場路徑上
        /// <see cref="CurrentContentId"/> 已經變成 0，現讀會把「誰掃的」寫成「不知道」。
        /// </summary>
        private ulong runContentId;

        // ---- 代掃（主機經區網連線交過來的那一輪）--------------------------------
        // 🔴 代掃的列是市場觀測，只經 SurveyLink 送回主機、並在這台用自己的清單換成自己視角的列；
        //    這一輪的進度不寫進 PriceSurveyWorldLog，所以切回自己的清單時不會把代掃的進度當成自己的。

        /// <summary>主機最後一次推過來的清單（只在記憶體：這台重開遊戲照紅線不自動續跑）。</summary>
        private SharedList? remoteList;

        private PriceSurveyItemList? remoteItemList;

        /// <summary>主機要求這一輪只跑哪些世界；空＝全部（未排除的）。</summary>
        private HashSet<uint> remoteAssignedWorlds = [];

        /// <summary>代掃這一輪各世界的進度（挑「最舊的世界」用；與主機推來的進度合起來看）。</summary>
        private readonly Dictionary<uint, SurveyWorldRow> remoteRoundWorlds = new();

        /// <summary>這一輪是不是代掃（開始時定案，暫停續跑沿用）。</summary>
        private bool runIsProxy;

        /// <summary>這一次武裝是不是代掃（武裝時定案）。</summary>
        private bool tourProxy;

        /// <summary>遠端「繼續」：續跑成功後接著重新武裝代掃那一輪。</summary>
        private bool resumeArmsProxyTour;

        /// <summary>主機推來的清單的內容指紋（代掃世界進度存檔的分組）。</summary>
        private string remoteListKey = string.Empty;

        // ---- 全市場掃描（這台自己的道具表 × 這個資料中心的每個世界）---------------------------
        // 🔴 一輪＝使用者（這台或主機）按一次開始；跑完就待命。武裝狀態不存檔，重開遊戲不續跑；
        //    每個世界掃到哪存在 Link.Progress，再按開始時照「最舊優先」自然接續。

        /// <summary>這一次武裝是全市場掃描。</summary>
        private bool tourFull;

        /// <summary>這一次武裝是主機遠端開始的（代掃或全市場）。</summary>
        private bool tourByHost;

        /// <summary>這一輪（一個世界）是全市場掃描。</summary>
        private bool runIsFull;

        /// <summary>這一輪（一個世界）是主機遠端開始的。</summary>
        private bool runByHost;

        private bool armFullRequested;
        private Task<List<uint>>? fullItemsTask;
        private PriceSurveyItemList? fullItemList;
        private CancellationTokenSource? fullCts;
        private Task<(UploadTimes? Times, string Why)>? fullUploadTask;
        private UploadTimes? fullUploads;
        private bool fullUploadsReady;
        private volatile int fullUploadDone;
        private volatile int fullUploadTotal;
        private Task<Dictionary<uint, WorldPlan>>? fullChooseTask;
        private List<(uint WorldId, string Name)> fullRoundWorlds = [];
        private int fullWorldsStarted;
        private int fullWorldsTotal;
        private int fullPendingEstimate = -1;
        private bool fullPendingPlanned;
        private Task<int>? fullPreviewTask;
        private DateTime nextFullPreviewAt = DateTime.MinValue;

        /// <summary>上一次代掃／全市場武裝為什麼停下（主機畫面與伺服器資訊欄用）；武裝時清空。</summary>
        private string lastHalt = string.Empty;

        // ---- 被拒的道具：每個世界掃完當場補問一次 ----------------------------
        private readonly List<uint> refusedFirstPass = [];
        private int retryPassStart = -1;
        private int retryRecovered;

        // ---- 換世界：傳送有沒有真的開始 --------------------------------------
        private readonly TravelWatch travelWatch = new();
        private int travelAttempts;
        private DateTime travelRetryAt = DateTime.MaxValue;

        // ---- 同一次查詢回來的成交紀錄 ----------------------------------------
        private readonly List<(long UnitPrice, bool Hq, DateTime AtUtc)> capturedSales = [];
        private bool salesSeen;
        private DateTime salesAnswerAt = DateTime.MinValue;
        private DateTime nextGilAt = DateTime.MinValue;

        /// <summary>兩台電腦之間的區網連線（主機或代掃那一台）。</summary>
        internal SurveyLink Link { get; }

        /// <summary>這台正在替主機代掃或跑主機遠端開始的全市場掃描（掃描中、暫停中或武裝中）。畫面與伺服器資訊欄看它。</summary>
        internal bool IsRemoteControlled => (tourArmed && tourByHost) || (State != SurveyState.Idle && runByHost);

        /// <summary>這台正在跑全市場掃描（不管是誰按的）。</summary>
        internal bool IsFullMarketActive => (tourArmed && tourFull) || (State != SurveyState.Idle && runIsFull);

        /// <summary>這一輪不跟著巡檢視窗走（關視窗不暫停）：主機遠端開始的、或全市場掃描。</summary>
        internal bool RunsUnattended => IsRemoteControlled || IsFullMarketActive;

        /// <summary>角色身上的 Gil（framework 執行緒每 2 秒拍一次；-1＝不知道）。</summary>
        internal long CurrentGil { get; private set; } = -1;

        /// <summary>Gil 少到可能付不起傳送費（只提醒、不擋）。</summary>
        internal bool LowGil => CurrentGil >= 0 && CurrentGil < LowGilWarning;

        /// <summary>還沒開始時的全市場掃描待掃件數預估（只看兩台的觀測，沒扣 Universalis 新鮮的）；-1＝還沒算。</summary>
        internal int FullPendingEstimate => fullPendingEstimate;

        /// <summary><see cref="FullPendingEstimate"/> 是不是已經扣掉 Universalis 新鮮的（一輪開始之後）。</summary>
        internal bool FullPendingPlanned => fullPendingPlanned;

        internal int FullWorldsStarted => fullWorldsStarted;
        internal int FullWorldsTotal => Math.Max(fullWorldsTotal, fullWorldsStarted);

        /// <summary>上一次代掃／全市場武裝停下的原因；沒有時是空字串。</summary>
        internal string LastHalt => lastHalt;

        /// <summary>主機最後推過來的清單代號；沒有時是空字串。</summary>
        internal string RemoteListId => remoteList?.ListId ?? string.Empty;

        internal int RemoteListCount => remoteList?.Items.Count ?? 0;

        // ---- 目前這一件 -----------------------------------------------------
        private ItemPhase phase;
        private uint currentItemId;
        private int attempt;
        private DateTime notBefore;
        private DateTime waitStart;
        private double sendGapMs = -1;
        private bool probeAnswered, probeRefused, probeEmpty;
        private int firstItemNoResponseStreak;

        // ---- 換世界（Lifestream）------------------------------------------
        // 🔴 手動那條路刻意與掃描完全分離：按「前往」不會開始掃描。
        //    「到了下一個世界」之後仍然要使用者自己再按一次「掃描這個世界」——
        //    唯一的例外是使用者自己武裝過的那一輪自動續跑（見下面那一組）。
        private string? travelRequestWorld;
        private readonly List<(uint WorldId, string Name)> travelTargets = [];
        private uint travelTargetsBuiltFor = uint.MaxValue;

        /// <summary>上一次建 <see cref="travelTargets"/> 時看到的排除清單修訂號。</summary>
        private int travelTargetsExclusionRevision = -1;

        /// <summary>清單建出來是空的、而且是 Lifestream 說去不了：這個時刻之後再問一次。其餘情況＝不重問。</summary>
        private DateTime travelTargetsRetryAt = DateTime.MaxValue;

        private bool travelTargetsEmptyLogged;

        private bool lifestreamMissing;

        /// <summary>
        /// 這個資料中心的全部世界（含目前所在的這一個，<b>不</b>套用排除清單）。
        /// </summary>
        /// <remarks>
        /// 🔴 <b>整份換掉，不就地改</b>：這份清單在 framework 執行緒上重建、由繪製執行緒讀，
        /// 組好一份新的再把參考換過去，繪製執行緒就永遠拿到一份完整的清單，
        /// 不會在別人 <c>Clear()</c> 到一半的時候去列舉它。
        /// </remarks>
        private IReadOnlyList<(uint WorldId, string Name)> dataCentreWorlds = [];

        // ---- 自動續跑（使用者手動武裝的那一輪）------------------------------
        // 🔴 這一整組都不存檔：重開遊戲、重載外掛一律回到解除狀態。
        private bool tourArmed;
        private TourPhase tourPhase;
        private bool armTourRequested;
        private string? disarmTourRequested;

        /// <summary>這一輪已經去過（或正要去）的世界：同一輪裡每個世界最多去一次。</summary>
        private readonly HashSet<uint> tourVisited = [];

        private int tourWorldsChanged;
        private int tourMaxWorlds;
        private uint tourTravelTargetId;
        private string tourTravelTargetName = string.Empty;

        /// <summary>目前這一步的耐心上限；<see cref="DateTime.MaxValue"/>＝這一步沒有上限。</summary>
        private DateTime tourDeadline = DateTime.MaxValue;

        /// <summary>抵達之後要站到什麼時候才開始掃描。</summary>
        private DateTime tourSettleUntil;

        /// <summary>這個世界收場了而且可以往下一個走。</summary>
        private bool tourAdvancePending;

        /// <summary>
        /// 這一輪收場的理由是「這個世界該問的都在保留時間內問過了」。
        /// 🔑 那不是失敗，所以武裝中可以往下一個世界走（見 <see cref="Finish"/>）。
        /// </summary>
        private bool nothingLeftOnThisWorld;

        // ---- 市場封包接收（形狀逐字比照 BatchReprice，只是不驅動任何改價）------
        // 🔑 這裡比 BatchReprice 多帶一個 Quantity：採購清單要回答「這個世界買得到幾個」。
        //    刻意只加在本類別自己的緩衝區上，MarketDataCache 與 BatchReprice 的三元組
        //    一個位元組都沒動——那條路上的定價邏輯不該因為一個顯示欄位而被碰。
        private readonly List<(uint Price, bool IsHq, ulong RetainerId, uint Quantity)> captured = [];
        private bool offeringsPending;
        private bool offeringsReceived;
        private bool historySeen;
        private DateTime historySeenAt;
        private uint pendingItemId;
        private int lastAcceptedRequestId = int.MinValue;

        private Configuration conf => Configuration.GetOrLoad();

        internal SurveyState State { get; private set; } = SurveyState.Idle;

        /// <summary>
        /// 其他引擎的互斥判準：巡檢在跑的時候大家讓開。
        /// ⚠️ <b>暫停中不算在跑</b>：暫停的巡檢一個查詢都沒在送，擋住重掛／下架只會讓人卡住。
        /// </summary>
        internal bool IsRunning => State is SurveyState.Preparing or SurveyState.Running;

        /// <summary>暫停中（清單與進度都還在，等使用者按「繼續掃描」或「停止」）。</summary>
        internal bool IsPaused => State == SurveyState.Paused;

        /// <summary>暫停的原因（已在地化）；沒有暫停時是空字串。</summary>
        internal string PauseReason { get; private set; } = string.Empty;

        /// <summary>暫停了多久（秒）；沒有暫停時 -1。</summary>
        internal double PausedForSeconds
            => State == SurveyState.Paused ? (DateTime.UtcNow - pausedAt).TotalSeconds : -1;

        /// <summary>
        /// 每一次一輪收場（跑完、停止、暫停）就 +1。
        /// 🔑 畫面拿它當「記錄檔可能變了」的訊號去重讀——少了它，
        /// 「哪些世界掃過」那份標示會停在視窗第一次打開時的樣子，掃完一個世界也不會更新。
        /// </summary>
        internal int RunSerial { get; private set; }

        internal int Total => itemQueue.Count;
        internal int Processed => queueIndex;
        internal uint CurrentItemId => currentItemId;
        internal string WorldName => worldName;
        internal int RecordedRows => recordedRows;
        internal int SkippedAlreadyDone => skippedAlreadyDone;

        /// <summary>這一輪因為採購清單而多排進佇列的件數（0＝沒開那個功能，或全部順路）。</summary>
        internal int ShoppingExtraQueued => shoppingExtraQueued;

        /// <summary>這一輪已經寫進採購記錄檔的列數。</summary>
        internal int ShoppingRecordedRows => shoppingRecordedRows;

        /// <summary>這一輪採購清單裡因為保留時間內已經問過而略過的件數。</summary>
        internal int ShoppingSkippedAlreadyDone => shoppingSkippedAlreadyDone;
        internal string SourceLabel => list?.SourceLabel ?? string.Empty;

        /// <summary>
        /// 目前所在世界的名稱，<b>在 framework 執行緒上拍好的快照</b>。
        /// 🔴 繪製執行緒不可以自己去讀 <c>PlayerState</c>：那是原生指標解參
        /// （<c>PlayerState.Instance()</c> / 本地玩家實體），由遊戲主執行緒每幀重建，
        /// 讀到一半被換掉就是 AccessViolationException，而 AVE 在 .NET Core 是
        /// corrupted-state exception，<c>try</c>/<c>catch</c> 攔不到。所以畫面一律讀這份快照。
        /// </summary>
        internal string CurrentWorldName { get; private set; } = string.Empty;

        /// <summary>目前所在世界的 id（framework 執行緒快照，0＝還沒登入）。</summary>
        internal uint CurrentWorldId { get; private set; }

        /// <summary>已經進到遊戲世界裡了（framework 執行緒快照）。</summary>
        internal bool LoggedIn { get; private set; }

        /// <summary>目前角色的 ContentId（framework 執行緒快照，0＝還沒登入）。</summary>
        internal ulong CurrentContentId { get; private set; }

        /// <summary>畫面上那一行狀態文字；閒置時是上一輪的結果或失敗原因。</summary>
        internal string StatusText { get; private set; } = string.Empty;

        /// <summary>
        /// 上一輪停下來的原因是「這個情境送不出查詢」。畫面用它顯示那句具體的建議。
        /// </summary>
        internal bool LastRunLookedUnsupported { get; private set; }

        /// <summary>
        /// 同一個資料中心裡、Lifestream 說去得了、<b>而且不在排除清單上</b>的世界
        /// （不含目前這一個）。換世界選單與自動續跑<b>共用這一份</b>——
        /// 🔑 一份真值，所以選單上看得到的世界就是自動續跑可能選到的世界，反之亦然。
        /// </summary>
        internal IReadOnlyList<(uint WorldId, string Name)> TravelTargets => travelTargets;

        /// <summary>這個資料中心的全部世界（含目前這一個、含被排除的）；畫面上的勾選清單用。</summary>
        internal IReadOnlyList<(uint WorldId, string Name)> DataCentreWorlds => dataCentreWorlds;

        /// <summary>問過 Lifestream 但它不在（或 IPC 還沒好）。畫面要說的話與「沒有可去的世界」不同。</summary>
        internal bool LifestreamMissing => lifestreamMissing;

        /// <summary>上一次換世界請求的結果，顯示在按鈕旁邊。</summary>
        internal string TravelStatus { get; private set; } = string.Empty;

        /// <summary>自動續跑武裝中嗎。</summary>
        internal bool IsTourArmed => tourArmed;

        /// <summary>這一輪武裝已經換過幾個世界。</summary>
        internal int TourWorldsChanged => tourWorldsChanged;

        /// <summary>這一輪武裝最多換幾個世界（武裝當下抄的，中途改設定不影響這一輪）。</summary>
        internal int TourMaxWorlds => tourMaxWorlds;

        /// <summary>正在前往的世界名（沒有在前往時是空字串）。</summary>
        internal string TourTravelTargetName => tourTravelTargetName;

        /// <summary>自動續跑那一行狀態文字（已在地化）。</summary>
        internal string TourStatus
        {
            get => tourStatus;
            private set
            {
                tourStatus = value;
                TourStatusPath = null;
            }
        }

        private string tourStatus = string.Empty;

        internal const string RetryingUnreadable = "Can't read ??, retrying every so often...";

        /// <summary>觀測記錄檔不自己排重讀，下一次有人用到它才重讀。</summary>
        private const string UnreadableTryLater = "Can't read ??, it will be tried again later.";

        /// <summary><see cref="TourStatus"/> 在講「讀不到某個檔」時那個檔的完整路徑（畫面放 tooltip）；換別的狀態就變回 null。</summary>
        internal string? TourStatusPath { get; private set; }

        /// <summary>每格都會進來：同一個檔已經在顯示就不重組字串。</summary>
        private void ShowTourUnreadable(string template, string fileName, string path)
        {
            if (ReferenceEquals(TourStatusPath, path))
                return;
            TourStatus = template.Loc(fileName);
            TourStatusPath = path;
        }

        private void DisarmTourUnreadable(string fileName, string path)
        {
            DisarmTour("?? could not be read".Loc(fileName));
            TourStatusPath = path;
        }

        internal int OkCount => okCount;
        internal int EmptyCount => emptyCount;
        internal int RefusedCount => refusedCount;
        internal int TimeoutCount => timeoutCount;
        internal int CacheCount => cacheCount;

        /// <summary>剩下的預估秒數（用閘門當下的間隔算）。還沒開始跑時 -1。</summary>
        internal double EstimatedRemainingSeconds
        {
            get
            {
                if (State != SurveyState.Running)
                    return -1;
                var remaining = itemQueue.Count - queueIndex;
                if (remaining <= 0)
                    return 0;
                return remaining * MarketRequestGate.IntervalMs / 1000.0;
            }
        }

        public PriceSurvey(MarketGuiEventHandler gui)
        {
            this.gui = gui;
            Link = new SurveyLink(this, gui);
            MarketBoard.OfferingsReceived += OnOfferingsReceived;
            MarketBoard.HistoryReceived += OnHistoryReceived;
            Framework.Update += OnFrameworkUpdate;
        }

        public void Dispose()
        {
            Framework.Update -= OnFrameworkUpdate;
            MarketBoard.HistoryReceived -= OnHistoryReceived;
            MarketBoard.OfferingsReceived -= OnOfferingsReceived;
            Link.Dispose();
            CancelFullTasks();
            // 🔴 卸載一律回到解除武裝，而且安靜地做：這條路不一定在 framework 執行緒上，
            //    不可以往聊天視窗印字（所以不走 DisarmTour）。
            tourArmed = false;
            tourPhase = TourPhase.Off;
            tourAdvancePending = false;
            armTourRequested = false;
            disarmTourRequested = null;

            // 卸載時安靜地收手；不重設 InfoProxy 以外的任何東西。
            if (State != SurveyState.Idle)
                ResetRun();
        }

        // =====================================================================
        //  使用者意圖（UI 執行緒 → framework 執行緒）
        // =====================================================================

        /// <summary>
        /// 🔴 <b>這是本功能唯一的啟動入口</b>，只由巡檢視窗上的按鈕呼叫。
        /// 這裡只立一個旗標，真正的檢查與啟動全部發生在 framework 執行緒上。
        /// </summary>
        internal void RequestStart()
        {
            if (IsRunning)
                return;
            localHalt.ClearByLocalUser();
            startRequested = true;
        }

        private readonly LocalHaltLatch localHalt = new();

        /// <summary>這台本機停過、主機的開始與繼續要等這台親手按過才收（畫面用）；null＝沒有。</summary>
        internal string? LocalHaltReason => localHalt.Reason;

        /// <summary>這台使用者重新勾選「允許主機控制」：視同親手按過，解除本機停過的門閂。</summary>
        internal void ClearLocalHaltByUser() => localHalt.ClearByLocalUser();

        /// <summary>Marketbuddy.StopAll：不論這台當下有沒有在掃，都設門閂。</summary>
        internal void NoteEmergencyStop(string reason) => localHalt.Set(reason);

        /// <summary>
        /// 🔴 <b>「去下一個世界」的唯一入口</b>，只由巡檢視窗上那顆按鈕呼叫，
        /// <b>按一次只換一次</b>：這裡只記下一個目的地，framework 執行緒上消費掉之後就清空，
        /// 沒有重試、沒有佇列、也沒有「到了就自動開始掃描」的串接。
        /// </summary>
        internal void RequestChangeWorld(string world)
        {
            // 🔴 暫停中也不換世界：換過去之後那一輪的進度就對不上這個世界了，
            //    與其偷偷把它丟掉，不如讓使用者先決定要「繼續掃描」還是「停止」。
            if (IsRunning || IsPaused || string.IsNullOrWhiteSpace(world))
                return;
            travelRequestWorld = world;
            TravelStatus = string.Empty;
        }

        /// <summary>
        /// 🔴 <b>「武裝一輪自動續跑」的唯一入口</b>，只由巡檢視窗上那顆按鈕呼叫。
        /// 這裡只立旗標：真正的武裝（以及它會不會被拒絕）發生在 framework 執行緒上，
        /// 因為它要讀遊戲狀態、還要往聊天視窗印一行。
        /// </summary>
        internal void RequestArmTour()
        {
            if (tourArmed)
                return;
            localHalt.ClearByLocalUser();
            armTourRequested = true;
        }

        /// <summary>
        /// 🔴 <b>「這台跑一輪全市場掃描」的本地入口</b>，只由巡檢視窗上那顆按鈕呼叫（另一個入口是主機遠端的指令）。只立旗標。
        /// </summary>
        internal void RequestArmFullMarket()
        {
            if (tourArmed)
                return;
            localHalt.ClearByLocalUser();
            armFullRequested = true;
        }

        /// <summary>
        /// 🔴 <b>解除武裝的唯一入口</b>（使用者按「解除武裝」）。同樣只立旗標。
        /// </summary>
        internal void RequestDisarmTour(string reason)
        {
            if (!tourArmed)
                return;
            localHalt.Set(reason);
            disarmTourRequested = reason;
        }

        /// <summary>
        /// 現在能不能武裝。回 false 時 <paramref name="reason"/> 是給使用者看的一句話。
        /// 🔴 這個方法每一幀都被繪製執行緒呼叫（按鈕要不要變灰），所以只讀 framework 執行緒
        /// 拍好的快照與設定，<b>不</b>碰 <c>PlayerState</c> 的原生指標、<b>不</b>改任何狀態。
        /// </summary>
        internal bool CanArmTour(out string reason)
        {
            reason = string.Empty;
            if (tourArmed)
            {
                reason = "Already armed".Loc();
                return false;
            }

            if (!conf.PriceSurveyEnabled)
            {
                reason = "This feature is not enabled yet".Loc();
                return false;
            }

            if (!conf.PriceSurveyAutoTour)
            {
                reason = "Automatic world hopping is turned off".Loc();
                return false;
            }

            if (IsPaused)
            {
                reason = "A price survey is paused - continue it or stop it first".Loc();
                return false;
            }

            if (!LoggedIn || CurrentWorldId == 0)
            {
                reason = "Not logged in".Loc();
                return false;
            }

            if (lifestreamMissing)
            {
                reason = "Lifestream is not installed".Loc();
                return false;
            }

            return true;
        }

        /// <summary>
        /// 取消整輪（進度丟掉）。按鈕與任何不可回復的讓路條件都走這裡。
        /// ⚠️ 暫停中也收：那是「放棄這次暫停」。
        /// </summary>
        internal void RequestStop(string reason)
        {
            if (!IsRunning && !IsPaused)
                return;
            localHalt.Set(reason);
            stopRequested = reason;
        }

        /// <summary>
        /// 暫停（進度留著）。按鈕、關視窗、以及可回復的讓路條件走這裡。
        /// 🔴 暫停<b>不會</b>自己解除：要繼續一定得使用者再按一次。
        /// </summary>
        internal void RequestPause(string reason)
        {
            if (!IsRunning)
                return;
            localHalt.Set(reason);
            pauseRequested = reason;
        }

        /// <summary>
        /// 🔴 <b>「繼續掃描」的入口</b>：巡檢視窗上那顆按鈕。另一個入口是主機上使用者按的遠端「繼續」
        /// （<see cref="ExecuteRemote"/>，要過這台的同意與遊戲狀態閘門）——兩條都一定是有人按的。
        /// 這裡只立旗標，真正的檢查與續跑發生在 framework 執行緒上。
        /// </summary>
        internal void RequestResume()
        {
            if (!IsPaused)
                return;
            localHalt.ClearByLocalUser();
            resumeRequested = true;
        }

        /// <summary>
        /// 現在能不能開始。回 false 時 <paramref name="reason"/> 是給使用者看的一句話。
        /// </summary>
        internal bool CanStart(out string reason) => CanStartCore(out reason, true, tourArmed && tourProxy);

        /// <param name="checkWorld">false＝不看「站的世界能不能掃」（遠端開始會先換世界，那一項交給武裝處理）。</param>
        /// <param name="proxy">代掃：站的世界另外要套主機的排除清單與指定世界。</param>
        private bool CanStartCore(out string reason, bool checkWorld, bool proxy)
        {
            reason = string.Empty;
            if (IsRunning)
            {
                reason = "A price survey is already running".Loc();
                return false;
            }

            if (IsPaused)
            {
                reason = "A price survey is paused - continue it or stop it first".Loc();
                return false;
            }

            if (BlockedForStartOrResume(out reason))
                return false;

            // 🔴 排除清單的第三個用途：站在被排除的世界上也不准開始掃描。
            //    ⚠️ 刻意<b>不</b>套用在 CanResume 上——暫停中的那一輪已經收了一半的資料，
            //    讓它跑完永遠比把它擱在那裡好；要丟掉有「停止並放棄」那顆按鈕。
            if (checkWorld && IsWorldOffLimits(CurrentWorldId, proxy))
            {
                reason = "?? is on your excluded list".Loc(
                    CurrentWorldName.Length > 0 ? CurrentWorldName : $"#{CurrentWorldId}");
                return false;
            }

            return true;
        }

        /// <summary>
        /// 暫停中的這一輪現在能不能接著跑。回 false 時 <paramref name="reason"/> 是給使用者看的一句話。
        /// 🔴 這個方法每一幀都被繪製執行緒呼叫（按鈕要不要變灰），所以只讀 framework 執行緒
        /// 拍好的快照，不直接碰 <c>PlayerState</c> 的原生指標。
        /// </summary>
        internal bool CanResume(out string reason)
        {
            reason = string.Empty;
            if (State != SurveyState.Paused)
            {
                reason = "Nothing is paused".Loc();
                return false;
            }

            if (queueIndex >= itemQueue.Count)
            {
                reason = "That round has nothing left to survey".Loc();
                return false;
            }

            if (BlockedForStartOrResume(out reason))
                return false;

            // 🔴 這一輪的每一列都記著它是在 worldId 問到的。在別的世界接著跑會把
            //    另一個世界的行情寫成這個世界的，那是靜默的資料汙染，不是小問題。
            if (CurrentWorldId != worldId)
            {
                reason = "That round belongs to ??, and you are not there".Loc(worldName);
                return false;
            }

            return true;
        }

        /// <summary>
        /// 這個世界這一輪不能掃。本機的排除清單永遠算數；代掃另外加上主機的排除清單，
        /// 以及主機指定了世界時「不在指定裡的」。
        /// </summary>
        private bool IsWorldOffLimits(uint worldId, bool proxy) => IsWorldOffLimits(worldId, proxy, remoteAssignedWorlds);

        private bool IsWorldOffLimits(uint worldId, bool proxy, HashSet<uint> assigned)
        {
            if (conf.IsWorldExcluded(worldId))
                return true;
            if (!proxy)
                return false;
            if (remoteList != null && remoteList.ExcludedWorlds.Contains(worldId))
                return true;
            return assigned.Count > 0 && !assigned.Contains(worldId);
        }

        // =====================================================================
        //  代掃：主機經區網連線交過來的清單與指令（全部在 framework 執行緒上，由 SurveyLink.Pump 呼叫）
        // =====================================================================

        /// <summary>
        /// 收下主機推來的清單。🔴 收清單不會讓任何事開始；正在跑的代掃也不換清單——一輪照開始當下的原計畫跑完。
        /// </summary>
        /// <returns>null＝收下；否則是傳回主機的原因。</returns>
        internal string? ApplyRemoteList(SharedList list)
        {
            if (IsRemoteControlled)
                return "a round from the host is still running here; it keeps the list it started with".Loc();

            var items = new List<PriceSurveyItem>(list.Items.Count);
            foreach (var item in list.Items)
                items.Add(new PriceSurveyItem(item.ItemId, item.Hq, -1));
            items.Sort((a, b) =>
            {
                var c = a.ItemId.CompareTo(b.ItemId);
                return c != 0 ? c : a.Hq.CompareTo(b.Hq);
            });

            remoteList = list;
            remoteItemList = new PriceSurveyItemList
            {
                SourceKey = list.SourceKey,
                SourceLabel = "List from the host computer (sent ??)".Loc(
                    list.ExportedUtc.ToLocalTime().ToString("MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)),
                Items = items,
                // 🔑 空集合＝不知道我方僱員：這台不寫主機視角的列，留空正好讓任何誤用都只會寫 -1。
                OwnRetainerIds = [],
            };
            remoteRoundWorlds.Clear();
            remoteListKey = SurveyRoundProgress.ListKeyOf(list.Items);
            foreach (var row in Link.Progress.Rows(SurveyRoundProgress.ModeProxy, remoteListKey))
                remoteRoundWorlds[row.WorldId] = row;
            Log.Information(
                $"[Marketbuddy] [巡檢連線] 收下主機的清單 {list.ListId}：{items.Count} 件，主機排除世界 {list.ExcludedWorlds.Count} 個，" +
                $"主機世界進度 {list.HostWorlds.Count} 個，這台存檔裡同一份清單的世界進度 {remoteRoundWorlds.Count} 個。收清單不會開始任何事。");
            return null;
        }

        /// <summary>代掃挑世界：這一輪的進度與主機推來的進度，取較新的那一列。</summary>
        internal bool TryGetProxyWorld(uint worldId, out SurveyWorldRow row)
        {
            var has = remoteRoundWorlds.TryGetValue(worldId, out row);
            if (remoteList == null)
                return has;
            foreach (var hostRow in remoteList.HostWorlds)
            {
                if (hostRow.WorldId == worldId && (!has || hostRow.AtUtc > row.AtUtc))
                {
                    row = hostRow;
                    has = true;
                }
            }

            return has;
        }

        /// <summary>
        /// 主機的一則巡檢指令。🔴 只有開始一輪／暫停／繼續／停止，不存在別的指令；
        /// 開始與繼續要過這台的同意、遊戲狀態與跟本地按鈕相同的檢查。本地的停止與 Marketbuddy.StopAll 永遠優先。
        /// </summary>
        /// <returns>null＝已照做；否則是傳回主機畫面的拒絕原因。</returns>
        internal string? ExecuteRemote(RemoteCommand command)
        {
            var byHost = "stopped by the host computer".Loc();
            switch (command.Kind)
            {
                case RemoteCommandKind.Start:
                {
                    if (conf.SurveyLinkAllowRemoteControl && LocalHaltRefusal(command.Kind) is { } haltedStart)
                        return haltedStart;
                    var block = RemoteStartBlockText(command.ListId);
                    if (block != null)
                        return block;
                    var assigned = new HashSet<uint>(command.Worlds);
                    if (RemoteListAllFreshText(assigned) is { } fresh)
                        return fresh;
                    remoteAssignedWorlds = assigned;
                    ArmTour(true);
                    return tourArmed ? null : TourStatus;
                }

                case RemoteCommandKind.FullStart:
                {
                    if (conf.SurveyLinkAllowRemoteControl && LocalHaltRefusal(command.Kind) is { } haltedFull)
                        return haltedFull;
                    var block = RemoteStartBlockText(null);
                    if (block != null)
                        return block;
                    ArmFullMarket(byHost: true);
                    return tourArmed ? null : TourStatus;
                }

                case RemoteCommandKind.Pause:
                    if (!IsRemoteControlled)
                        return "nothing from the host is running here".Loc();
                    if (IsRunning)
                        pauseRequested = "paused by the host computer".Loc();
                    else if (tourArmed)
                        disarmTourRequested = "paused by the host computer".Loc();
                    return null;

                case RemoteCommandKind.Resume:
                {
                    if (!conf.SurveyLinkAllowRemoteControl)
                        return RemoteBlockText("consent");
                    if (!IsPaused || !runByHost)
                        return "nothing from the host is paused here".Loc();
                    if (LocalHaltRefusal(command.Kind) is { } haltedResume)
                        return haltedResume;
                    if (RemoteBusyReason() is { } busy)
                        return busy;
                    if (!CanResume(out var why))
                        return why;
                    resumeRequested = true;
                    resumeArmsProxyTour = true;
                    return null;
                }

                default:
                    if (!IsRemoteControlled)
                        return "nothing from the host is running here".Loc();
                    if (IsRunning || IsPaused)
                        stopRequested = byHost;
                    if (tourArmed)
                        disarmTourRequested = byHost;
                    return null;
            }
        }

        /// <summary>遠端開始現在會不會被拒；null＝不會。<paramref name="listId"/> 為 null＝不比對清單（狀態列預覽用）。</summary>
        private string? RemoteStartBlockText(string? listId)
        {
            if (conf.SurveyLinkAllowRemoteControl && localHalt.Reason is { } halted)
                return LocalHaltText(halted);
            var already = IsRunning || IsPaused || tourArmed
                ? "this computer is already surveying (or has a paused round)".Loc()
                : null;
            var canArm = CanArmTour(out var armWhy) ? null : armWhy;
            var canStart = CanStartCore(out var startWhy, false, true) ? null : startWhy;
            var block = SurveyShare.RemoteStartBlock(
                conf.SurveyLinkAllowRemoteControl,
                listId == null || (remoteList != null && remoteList.ListId == listId),
                RemoteBusyReason(),
                already,
                canArm,
                canStart);
            return block is "consent" or "list" ? RemoteBlockText(block) : block;
        }

        /// <summary>
        /// 遠端開始：這台能掃的世界都在保留時數內整份掃過這份清單＝拒絕並說是哪些世界（否則照做之後會一收到就收場）。
        /// 可前往清單還沒為站的世界建好＝不知道，不拒。主機自己按開始不經過這裡。
        /// </summary>
        private string? RemoteListAllFreshText(HashSet<uint> assigned)
        {
            if (!TravelTargetsAreFresh())
                return null;
            var fresh = SurveyShare.RemoteListAllFresh(
                CurrentWorldId,
                CurrentWorldName,
                travelTargets,
                id => IsWorldOffLimits(id, true, assigned),
                id => TryGetProxyWorld(id, out var row) ? row : (SurveyWorldRow?)null,
                conf.PriceSurveySkipHours,
                DateTime.UtcNow);
            if (fresh == null)
                return null;

            var names = new System.Text.StringBuilder();
            var detail = new System.Text.StringBuilder();
            foreach (var (name, hours) in fresh)
            {
                if (names.Length > 0)
                {
                    names.Append('、');
                    detail.Append('、');
                }

                names.Append(name);
                detail.Append(name).Append('=').Append(hours.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)).Append(" 小時前");
            }

            Log.Information(
                $"[Marketbuddy] [巡檢連線] 遠端開始拒絕：這台能掃的 {fresh.Count} 個世界都在保留 {conf.PriceSurveySkipHours} 小時內整份掃過這份清單" +
                $"（{detail}）；沒有武裝、沒有開始任何事。");
            return "every world this computer can scan (??) was already fully surveyed for this list within the last ?? hour(s) (the \"skip items already surveyed\" setting)"
                .Loc(names.ToString(), conf.PriceSurveySkipHours);
        }

        private static string LocalHaltText(string reason)
            => "this computer was stopped here (??); press start or continue on this computer first".Loc(reason);

        /// <summary>遠端的開始／繼續撞到本機停過的門閂：回拒絕原因，同一個門閂期間在這台聊天欄與 log 各說一次。</summary>
        private string? LocalHaltRefusal(RemoteCommandKind kind)
        {
            if (!localHalt.Blocks(kind) || localHalt.Reason is not { } reason)
                return null;
            if (!localHalt.Announced)
            {
                localHalt.Announced = true;
                Log.Information(
                    $"[Marketbuddy] [巡檢連線] 主機要求{(kind == RemoteCommandKind.Resume ? "繼續" : "開始")}，但這台在本機停過（{reason}）；" +
                    "拒絕，等這台的使用者親手按開始／繼續或重新勾選允許主機控制。");
                ChatGui.Print(
                    "[Marketbuddy] The host asked this computer to start or continue the price survey, but it was stopped here (??). Press start or continue here (or tick the box that allows the host again) to let the host take over again."
                        .Loc(reason));
            }

            return LocalHaltText(reason);
        }

        private static string RemoteBlockText(string code) => code == "consent"
            ? "this computer has not allowed remote control yet (tick it in its own survey window)".Loc()
            : "the list has not arrived on this computer".Loc();

        /// <summary>
        /// 角色在忙別的事。🔴 這台平常可能掛著別的自動化（例如金碟的 GATE）：硬叫 Lifestream 換世界會跟它打架。
        /// Saucy 沒有「忙碌中」的 IPC，所以用遊戲狀態判斷，再加上 vnavmesh 正在走路。
        /// </summary>
        private static string? RemoteBusyReason()
        {
            var c = global::Marketbuddy.Common.Dalamud.Condition;
            if (c[ConditionFlag.BoundByDuty] || c[ConditionFlag.BoundByDuty56]
                || c[ConditionFlag.BoundByDuty95])
                return "the character is in a duty".Loc();
            if (c[ConditionFlag.OccupiedInEvent] || c[ConditionFlag.OccupiedInQuestEvent]
                || c[ConditionFlag.OccupiedInCutSceneEvent] || c[ConditionFlag.WatchingCutscene]
                || c[ConditionFlag.WatchingCutscene78])
                return "the character is in an event or a cutscene".Loc();
            if (c[ConditionFlag.BetweenAreas] || c[ConditionFlag.BetweenAreas51])
                return "the character is changing areas".Loc();
            if (c[ConditionFlag.InCombat])
                return "the character is in combat".Loc();
            if (c[ConditionFlag.PlayingMiniGame])
                return "the character is playing a mini game (for example a GATE)".Loc();
            if (c[ConditionFlag.Crafting] || c[ConditionFlag.Gathering] || c[ConditionFlag.Fishing])
                return "the character is crafting, gathering or fishing".Loc();
            if (IsVnavmeshMoving())
                return "another plugin is moving the character (vnavmesh)".Loc();
            if (IPCManager.IsLifestreamBusy())
                return "Lifestream is busy right now.".Loc();
            return null;
        }

        /// <summary>沒裝 vnavmesh／IPC 還沒好＝沒有在走。</summary>
        private static bool IsVnavmeshMoving()
            => IPCManager.QueryOrNull<bool>("vnavmesh.Path.IsRunning") ?? false;

        /// <summary>送給主機的狀態快照。framework 執行緒每秒一次。</summary>
        internal ClientStatus BuildLinkStatus(int outbox)
        {
            var plan = 0;
            var step = 0;
            KickFullPreview();
            if (tourArmed && tourFull)
            {
                plan = FullWorldsTotal;
                step = fullWorldsStarted;
            }
            else if (tourArmed)
            {
                foreach (var (id, _) in dataCentreWorlds)
                {
                    if (IsWorldOffLimits(id, tourProxy))
                        continue;
                    plan++;
                    if (tourVisited.Contains(id))
                        step++;
                }
            }

            return new ClientStatus(
                LoggedIn,
                CurrentWorldId,
                CurrentWorldName,
                State switch
                {
                    SurveyState.Preparing => "preparing",
                    SurveyState.Running => "running",
                    SurveyState.Paused => "paused",
                    _ => "idle",
                },
                Processed,
                Total,
                tourArmed,
                IsRemoteControlled,
                StatusText,
                TourStatus,
                RemoteStartBlockText(null) ?? string.Empty,
                conf.SurveyLinkAllowRemoteControl,
                RemoteListId,
                outbox,
                step,
                plan,
                ClientStatus.CapFullMarket,
                IsFullMarketActive ? "full" : IsRemoteControlled ? "proxy" : string.Empty,
                fullWorldsStarted,
                FullWorldsTotal,
                fullPendingEstimate,
                fullPendingPlanned,
                lastHalt,
                CurrentGil);
        }

        // =====================================================================
        //  幀時鐘
        // =====================================================================

        private bool frameTickFailureLogged;

        /// <summary>
        /// 🔴 同一插件的 Framework.Update 處理器共用一個 try/catch：這裡擲出去，之後訂閱的
        /// （多角色巡迴與它的兜底計時）那一幀全被跳過。所以自己整段包住，只記第一次。
        /// </summary>
        private void OnFrameworkUpdate(IFramework framework)
        {
            try
            {
                FrameTick();
            }
            catch (Exception e)
            {
                if (frameTickFailureLogged)
                    return;
                frameTickFailureLogged = true;
                Log.Information(e, "[Marketbuddy] 價格巡檢的每幀處理擲出例外（這一格跳過、下一格照常）；之後同樣的錯誤不再重複記錄。");
            }
        }

        private void FrameTick()
        {
            UpdateWorldSnapshot();
            UpdateGilSnapshot();
            KickFullPreviewIfWanted();

            // 區網連線：設定變了就開關、網路收到的清單與指令在這裡（framework 執行緒）才照做。
            Link.Pump();

            // 「哪些世界掃過」那份小記錄檔：第一次讀在執行緒池上，之後是 no-op。
            PriceSurveyWorldLog.BeginLoad();

            // 採購清單：讀檔在執行緒池上，名稱換 id 在這條（framework）執行緒上。
            // 🔴 沒有人要求重讀時這兩行都是 no-op；它們不會讓任何事情開始跑。
            ShoppingList.BeginLoad();
            ShoppingList.PumpLoad();

            // 🔴 武裝／解除武裝的旗標在<b>任何</b>狀態下都要收得到：使用者掃到一半按
            //    「解除武裝」時，這個類別正在 Running，TickIdle 根本不會跑。
            TourConsumeRequests();

            if (State == SurveyState.Idle)
            {
                TickIdle();
                return;
            }

            if (State == SurveyState.Paused)
            {
                TickPaused();
                return;
            }

            startRequested = false;
            resumeRequested = false;

            if (stopRequested is { } reason)
            {
                stopRequested = null;
                Finish(reason, unsupported: false);
                return;
            }

            if (pauseRequested is { } pauseReason)
            {
                pauseRequested = null;
                PauseOrFinish(pauseReason);
                return;
            }

            // 讓路條件：任何一個成立就立刻收手。
            // 🔑 可回復的（別的引擎在用市場、視窗關了）改成**暫停**，進度留著；
            //    不可回復的（登出、世界換了）才是真的結束——那兩種情況下的進度
            //    接不回去，留著只會讓人在錯的世界按「繼續」。
            if (CheckStandDown(out var standDownReason, out var recoverable))
            {
                if (recoverable)
                    PauseOrFinish(standDownReason);
                else
                    Finish(standDownReason, unsupported: false);
                return;
            }

            switch (State)
            {
                case SurveyState.Preparing:
                    TickPreparing();
                    return;
                case SurveyState.Running:
                    TickRunning(DateTime.UtcNow);
                    return;
            }
        }

        /// <summary>
        /// 暫停時的一格。
        /// 🔴 這裡<b>只</b>消費使用者的兩個旗標，外加一道「這一輪還接得回去嗎」的守衛。
        /// 沒有任何路徑會讓它自己恢復掃描。
        /// </summary>
        private void TickPaused()
        {
            // 暫停中不接受「開始」與「換世界」；旗標消費掉，免得之後莫名其妙生效。
            startRequested = false;
            travelRequestWorld = null;

            if (stopRequested is { } reason)
            {
                stopRequested = null;
                resumeRequested = false;
                Finish(reason, unsupported: false);
                return;
            }

            pauseRequested = null;

            // 🔴 守衛：登出或換了世界，這一輪就再也接不回去了——與其讓它掛在那裡，
            //    不如當場結束並說清楚，這樣「繼續掃描」永遠不會把別的世界的行情
            //    寫成這個世界的。
            if (!LoggedIn)
            {
                resumeRequested = false;
                Finish("Left the game world, the paused round was dropped".Loc(), unsupported: false);
                return;
            }

            if (CurrentWorldId != worldId)
            {
                resumeRequested = false;
                Finish("The world changed, the paused round was dropped".Loc(), unsupported: false);
                return;
            }

            if (!resumeRequested)
                return;
            resumeRequested = false;
            var armProxy = resumeArmsProxyTour;
            resumeArmsProxyTour = false;
            ResumeRun();

            // 遠端「繼續」：暫停時已經解除武裝了，續跑成功才重新武裝，這一輪才會接著換世界。
            if (armProxy && State == SurveyState.Running && runByHost && !tourArmed)
            {
                if (runIsFull)
                    ArmFullMarket(byHost: true);
                else
                    ArmTour(true);
            }
        }

        /// <summary>
        /// 閒置時的一格。
        /// 🔴 這裡會做的事每一件都要有使用者按過按鈕才會發生：
        /// 消費「開始掃描」旗標、消費「去某個世界」旗標、推進使用者武裝過的那一輪自動續跑，以及在所在世界變了之後
        /// 重建可前往世界的清單（那只是一份下拉選單的內容，不會讓任何事情開始跑）。
        /// </summary>
        private void TickIdle()
        {
            if (CurrentWorldId != 0 && !TravelTargetsAreFresh())
                RebuildTravelTargets(CurrentWorldId);

            if (travelRequestWorld is { } destination)
            {
                travelRequestWorld = null;
                ChangeWorldOnce(destination);
            }

            // 🔴 只有使用者自己武裝過的那一輪，這一步才會做事；沒武裝時它整個是 no-op。
            //    刻意排在「重建可前往世界清單」之後、「消費開始旗標」之前：
            //    它挑世界要用剛建好的那一份，而它要求開始掃描的方式就是立同一個旗標。
            TourTick();

            // 🔴 沒有任何遊戲狀態可以讓巡檢自己開始跑：只有這個旗標。
            if (!startRequested)
                return;
            startRequested = false;
            BeginRun();
        }

        /// <summary>
        /// 「可前往世界清單」還算不算數。
        /// 🔑 除了換世界之外，<b>排除清單改過也要重建</b>——少了後面那個條件，
        /// 勾掉一個世界之後選單會維持舊內容直到下一次換世界，而那是靜默的。
        /// </summary>
        private bool TravelTargetsAreFresh()
            => CurrentWorldId == travelTargetsBuiltFor &&
               travelTargetsExclusionRevision == conf.WorldExclusionRevision &&
               !(travelTargets.Count == 0 && DateTime.UtcNow >= travelTargetsRetryAt);

        /// <summary>
        /// 重建「這裡去得了哪些世界」的下拉選單內容。
        /// 🔑 刻意<b>不</b>自己維護一份世界名單，也不靠 <c>IsPublic</c>（台服八個正式世界
        /// 的 <c>IsPublic</c> 全是 false，照它篩會得到空清單）。Lifestream 才是
        /// 「這個角色現在去得了哪裡」的權威。
        /// </summary>
        private void RebuildTravelTargets(uint currentWorldId)
        {
            travelTargets.Clear();
            travelTargetsBuiltFor = currentWorldId;
            travelTargetsExclusionRevision = conf.WorldExclusionRevision;
            travelTargetsRetryAt = DateTime.MaxValue;
            lifestreamMissing = false;

            var currentRow = PlayerState.CurrentWorld.ValueNullable;
            if (currentRow == null)
            {
                // 讀不到就當作還沒建起來，下一格再試。
                travelTargetsBuiltFor = uint.MaxValue;
                return;
            }

            var dataCentre = currentRow.Value.DataCenter.RowId;
            var sheet = DataManager.GetExcelSheet<World>();

            // ① 先把這個資料中心的世界整份列出來（含目前所在的、含被排除的）。
            //    🔑 這一份要完整：畫面上的勾選清單靠它，而下面問 Lifestream 的迴圈
            //    可能中途就 return（沒裝），半份清單會讓被排除的世界從畫面上消失，
            //    使用者就再也勾不掉它了。
            var everyWorld = new List<(uint WorldId, string Name)>();
            foreach (var row in sheet)
            {
                if (row.DataCenter.RowId != dataCentre)
                    continue;
                var name = row.Name.ExtractText();
                if (name.Length == 0)
                    continue;
                everyWorld.Add((row.RowId, name));
            }

            everyWorld.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
            dataCentreWorlds = everyWorld;

            // ② 再篩出「去得了、而且使用者沒排除」的。
            var refused = 0;
            foreach (var (worldId, name) in everyWorld)
            {
                if (worldId == currentWorldId)
                    continue;

                // 🔴 排除清單在這裡就把世界拿掉，所以換世界選單與自動續跑一次搞定：
                //    兩邊讀的都是 travelTargets，不可能只有一邊漏掉。
                if (conf.IsWorldExcluded(worldId))
                    continue;

                var reachable = IPCManager.CanLifestreamVisit(name);
                if (reachable == null)
                {
                    // 端點不存在 ⇒ Lifestream 沒裝。不必再問剩下的世界。
                    lifestreamMissing = true;
                    travelTargets.Clear();
                    return;
                }

                if (reachable == true)
                    travelTargets.Add((worldId, name));
                else
                    refused++;
            }

            travelTargets.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));

            // PlayerState 在登入讀圖時就有世界，Lifestream 要等角色真的出現才建世界清單；
            // 太早問會全部回「去不了」，而這份清單要到換世界才重建。
            if (travelTargets.Count == 0 && refused > 0)
            {
                travelTargetsRetryAt = DateTime.UtcNow.AddSeconds(TravelTargetsRetrySeconds);
                if (!travelTargetsEmptyLogged)
                    Log.Information($"[Marketbuddy] 巡檢：可前往世界清單是空的，Lifestream 對 {refused} 個沒排除的世界都說去不了" +
                                    $"（可能剛登入、它還沒建好世界清單），{TravelTargetsRetrySeconds} 秒後再問。");
                travelTargetsEmptyLogged = true;
            }
            else if (travelTargetsEmptyLogged && travelTargets.Count > 0)
            {
                travelTargetsEmptyLogged = false;
                Log.Information($"[Marketbuddy] 巡檢：再問一次之後可前往世界有 {travelTargets.Count} 個。");
            }
        }

        private const int TravelTargetsRetrySeconds = 5;

        /// <summary>
        /// 🔴 <b>呼叫一次只換一次。</b>沒有重試、沒有排程。
        /// 抵達之後<b>不會</b>自己開始掃描——除非使用者武裝了自動續跑，那時候是
        /// <see cref="TourTickSettling"/> 在抵達之後另外立一次開始旗標。
        /// </summary>
        /// <returns>Lifestream 收下這次請求了才是 true。</returns>
        private bool ChangeWorldOnce(string destination)
        {
            if (IPCManager.IsLocked)
            {
                TravelStatus = "Halted by another plugin via IPC".Loc();
                return false;
            }

            if (AutoRetainerBusyForSurvey)
            {
                TravelStatus = "AutoRetainer is busy (or MultiMode is enabled), stop it first".Loc();
                return false;
            }

            if (IPCManager.IsLifestreamBusy())
            {
                TravelStatus = "Lifestream is busy right now.".Loc();
                return false;
            }

            var accepted = IPCManager.LifestreamChangeWorld(destination);
            TravelStatus = accepted
                ? "Asked Lifestream to travel to ??. Press Scan this world again once you get there.".Loc(destination)
                : "Lifestream did not accept that request (it may be busy, or that world is not reachable right now).".Loc();
            Log.Information(
                $"[Marketbuddy] 巡檢：向 Lifestream 請求前往 {destination}，接受={accepted}。" +
                $"這次呼叫只換一次世界，自動續跑武裝中={tourArmed}。");
            return accepted;
        }

        // =====================================================================
        //  自動續跑（使用者手動武裝的那一輪）。🔴 換世界一律走 Lifestream 的具名 IPC 端點，絕不用空參數的 /li 聊天指令。
        //  🔴 三道停止閘，缺一不可：①同一輪裡每個世界最多去一次（tourVisited）②一輪最多換 tourMaxWorlds 個世界
        //     ③只有「整份掃完」或「這個世界該問的都在保留時間內問過了」才往下走
        // =====================================================================

        /// <summary>消費使用者的武裝／解除武裝旗標。🔴 任何狀態下每幀都跑。</summary>
        private void TourConsumeRequests()
        {
            if (disarmTourRequested is { } disarmReason)
            {
                disarmTourRequested = null;
                armTourRequested = false;
                DisarmTour(disarmReason);
            }

            if (armFullRequested)
            {
                armFullRequested = false;
                armTourRequested = false;
                ArmFullMarket(byHost: false);
                return;
            }

            if (!armTourRequested)
                return;
            armTourRequested = false;
            ArmTour();
        }

        /// <summary>
        /// 武裝一輪。🔴 只從 framework 執行緒呼叫（<see cref="TourConsumeRequests"/>）。
        /// </summary>
        /// <param name="proxy">代掃：清單與排除世界用主機推來的那一份，一輪＝所有（未排除的）世界。</param>
        private void ArmTour(bool proxy = false)
        {
            if (tourArmed)
                return;

            if (!CanArmTour(out var why))
            {
                TourStatus = "Cannot arm: ??".Loc(why);
                return;
            }

            tourArmed = true;
            tourProxy = proxy;
            tourFull = false;
            tourByHost = proxy;
            travelTargetsBuiltFor = uint.MaxValue; // 每一輪用剛問過 Lifestream 的清單，不沿用登入時那一份。
            if (proxy)
                lastHalt = string.Empty;
            tourVisited.Clear();

            // 🔴 起點也算「去過了」：同一輪裡不會再繞回來。
            tourVisited.Add(CurrentWorldId);
            tourWorldsChanged = 0;
            tourMaxWorlds = proxy
                ? Configuration.MAX_TOUR_WORLDS
                : conf.PriceSurveyAutoTourMaxWorlds;
            tourAdvancePending = false;
            tourTravelTargetId = 0;
            tourTravelTargetName = string.Empty;
            EnterTourPhase(TourPhase.Scanning, 0);

            string opening;
            if (IsRunning)
            {
                // 已經在掃了：等它收場，Finish 會接手。
                opening = "the scan already running";
            }
            else if (IsWorldOffLimits(CurrentWorldId, proxy))
            {
                // 站在被排除的世界上：這裡不掃，直接去挑下一個。
                tourAdvancePending = true;
                opening = "travelling on (this world is excluded)";
            }
            else
            {
                // 🔴 走既有的唯一啟動入口，同一格稍後就會被 TickIdle 消費掉。
                startRequested = true;
                opening = "scanning this world";
            }

            TourStatus = "Automatic world hopping armed: up to ?? world(s) this round.".Loc(tourMaxWorlds);
            Log.Information(
                $"[Marketbuddy] 巡檢自動續跑武裝{(proxy ? "（代掃，主機遠端開始）" : string.Empty)}：起點 {CurrentWorldName}({CurrentWorldId})，" +
                $"上限 {tourMaxWorlds} 個世界，開場動作={opening}。" +
                "武裝狀態不存檔；只有「整份掃完」才會往下一個世界走，其餘任何收場都會當場解除武裝。");
            ChatGui.Print("[Marketbuddy] " + TourStatus);
        }

        /// <summary>
        /// 解除武裝並說清楚為什麼。
        /// 🔴 只從 framework 執行緒呼叫（它會往聊天視窗印字）。
        /// </summary>
        private void DisarmTour(string reason)
        {
            if (!tourArmed)
            {
                tourPhase = TourPhase.Off;
                return;
            }

            if (tourByHost || tourFull)
                lastHalt = reason;
            tourArmed = false;
            tourPhase = TourPhase.Off;
            tourAdvancePending = false;
            tourTravelTargetId = 0;
            tourTravelTargetName = string.Empty;
            tourDeadline = DateTime.MaxValue;
            travelRetryAt = DateTime.MaxValue;
            CancelFullTasks();

            TourStatus = "Automatic world hopping stopped: ??".Loc(reason);
            Log.Information(
                $"[Marketbuddy] 巡檢自動續跑解除武裝（{reason}）：" +
                $"本輪換了 {tourWorldsChanged}/{tourMaxWorlds} 個世界，去過 {tourVisited.Count} 個。");
            ChatGui.Print("[Marketbuddy] " + TourStatus);
        }

        private void EnterTourPhase(TourPhase phase, double timeoutSeconds)
        {
            tourPhase = phase;
            tourDeadline = timeoutSeconds > 0
                ? DateTime.UtcNow.AddSeconds(timeoutSeconds)
                : DateTime.MaxValue;
        }

        /// <summary>
        /// 自動續跑的一格。🔴 只在 <see cref="SurveyState.Idle"/> 時被呼叫
        /// （<see cref="TickIdle"/>）——掃描中什麼都不必做，收場時 <see cref="Finish"/> 會接手。
        /// </summary>
        private void TourTick()
        {
            if (!tourArmed)
                return;

            // 使用者中途把設定關掉＝他不要這個功能了，當場解除。
            if (!conf.PriceSurveyEnabled || !conf.PriceSurveyAutoTour)
            {
                DisarmTour("the setting was turned off".Loc());
                return;
            }

            if (tourByHost && !conf.SurveyLinkAllowRemoteControl)
            {
                DisarmTour("remote control was turned off on this computer".Loc());
                return;
            }

            switch (tourPhase)
            {
                case TourPhase.Scanning:
                    TourTickScanning();
                    return;
                case TourPhase.Choosing:
                    TourChooseNextWorld();
                    return;
                case TourPhase.Travelling:
                    TourTickTravelling();
                    return;
                case TourPhase.Settling:
                    TourTickSettling();
                    return;
            }
        }

        /// <summary>
        /// 掃描那一步：只有兩種合法結果——收場時 <see cref="Finish"/> 立了
        /// <see cref="tourAdvancePending"/>，或者開始旗標還沒被消費掉。
        /// </summary>
        /// <remarks>
        /// 🔑 其餘情況表示這一輪<b>根本沒開始</b>（<see cref="BeginRun"/> 的
        /// <see cref="CanStart"/> 擋下了它，那條路不會走到 <see cref="Finish"/>）。
        /// </remarks>
        private void TourTickScanning()
        {
            if (tourAdvancePending)
            {
                tourAdvancePending = false;
                EnterTourPhase(TourPhase.Choosing, TourWaitSeconds);
                TourChooseNextWorld();
                return;
            }

            if (startRequested)
                return;

            DisarmTour(StatusText.Length > 0
                ? "the scan did not start (??)".Loc(StatusText)
                : "the scan did not start".Loc());
        }

        /// <summary>
        /// 挑下一個世界：<b>資料最舊的優先</b>，從來沒掃過的算最舊。
        /// </summary>
        /// <remarks>
        /// 🔑 候選就是換世界選單那一份（<see cref="travelTargets"/>）——已經濾掉排除清單、
        /// 濾掉 Lifestream 說去不了的，所以「選單上看得到的」與「自動續跑可能選到的」
        /// 是同一組，不可能一邊漏掉。
        /// 🔑 「最舊」讀的是 <see cref="PriceSurveyWorldLog"/> 現成的 <c>AtUtc</c>，
        /// 不另外存一份時間——兩份時間遲早會不一致，而不一致是靜默的。
        /// </remarks>
        private void TourChooseNextWorld()
        {
            if (!tourFull && tourWorldsChanged >= tourMaxWorlds)
            {
                DisarmTour("this round's limit of ?? world(s) was reached".Loc(tourMaxWorlds));
                return;
            }

            if (lifestreamMissing)
            {
                DisarmTour("Lifestream is not installed".Loc());
                return;
            }

            // 讓路條件：這些都是「現在不行」，所以等一下再看，但不是無限期地等。
            if (!TourCanProceed(out var blocked))
            {
                if (DateTime.UtcNow > tourDeadline)
                {
                    DisarmTour(blocked);
                    return;
                }

                TourStatus = "Waiting before travelling on: ??".Loc(blocked);
                return;
            }

            // 可前往世界清單還沒為現在這個世界建好（剛換完世界的那幾格）：下一格再挑。
            if (!TravelTargetsAreFresh())
            {
                if (DateTime.UtcNow > tourDeadline)
                    DisarmTour("the list of worlds you can travel to never became available".Loc());
                return;
            }

            if (tourFull)
            {
                TourChooseFullMarketWorld();
                return;
            }

            // 🔴 進度記錄檔還沒讀回來就挑，「資料最舊」會靜默退化成「名字排最前面」——
            //    每一個世界都會被當成「從來沒掃過」。那不是錯誤訊息，是一個看起來正常的錯答案。
            if (!tourProxy && !PriceSurveyWorldLog.Loaded)
            {
                var unreadable = PriceSurveyWorldLog.ReadFailing;
                if (DateTime.UtcNow > tourDeadline)
                {
                    if (unreadable)
                        DisarmTourUnreadable(PriceSurveyWorldLog.FileName, PriceSurveyWorldLog.FilePath);
                    else
                        DisarmTour("the world progress file never finished loading".Loc());
                }
                else if (unreadable)
                    ShowTourUnreadable(RetryingUnreadable, PriceSurveyWorldLog.FileName, PriceSurveyWorldLog.FilePath);
                else
                    TourStatus = "Reading the world progress file...".Loc();
                return;
            }

            uint bestId = 0;
            var bestName = string.Empty;
            var bestAt = DateTime.MaxValue;
            foreach (var (worldId, name) in travelTargets)
            {
                // 🔴 同一輪裡每個世界最多去一次。
                if (tourVisited.Contains(worldId))
                    continue;

                // 🔴 排除清單其實已經在 RebuildTravelTargets 濾掉了；這裡再擋一次，
                //    成本是零，而漏掉的代價是把角色送去一個去不了的世界。
                if (IsWorldOffLimits(worldId, tourProxy))
                    continue;

                // 從來沒掃過＝最舊。代掃看兩邊合起來的進度，保留時間內已經整份掃完的世界不再去。
                DateTime at;
                if (tourProxy)
                {
                    if (!TryGetProxyWorld(worldId, out var proxyRow))
                        at = DateTime.MinValue;
                    else if (proxyRow.Completed && conf.PriceSurveySkipHours > 0
                             && DateTime.UtcNow - proxyRow.AtUtc < TimeSpan.FromHours(conf.PriceSurveySkipHours))
                        continue;
                    else
                        at = proxyRow.AtUtc;
                }
                else
                {
                    at = PriceSurveyWorldLog.TryGet(worldId, out var row) ? row.AtUtc : DateTime.MinValue;
                }
                if (bestId != 0 && at >= bestAt)
                    continue;

                bestId = worldId;
                bestName = name;
                bestAt = at;
            }

            if (bestId == 0)
            {
                DisarmTour(ExplainNoNextWorld());
                return;
            }

            // 🔴 先記成「去過」再請它送人：這樣連請求失敗都不會變成反覆重試同一個世界。
            tourVisited.Add(bestId);
            tourTravelTargetId = bestId;
            tourTravelTargetName = bestName;

            Log.Information(
                $"[Marketbuddy] 巡檢自動續跑：挑中 {bestName}({bestId})，" +
                $"它的巡檢資料時間＝{(bestAt == DateTime.MinValue ? "從來沒掃過" : bestAt.ToString("u"))}，" +
                $"這是本輪第 {tourWorldsChanged + 1}/{tourMaxWorlds} 次換世界。");

            if (!ChangeWorldOnce(bestName))
            {
                DisarmTour(TravelStatus.Length > 0
                    ? TravelStatus
                    : "Lifestream did not accept the travel request".Loc());
                return;
            }

            tourWorldsChanged++;
            StartTravelWatch(bestId);
            TourStatus = "Travelling to ?? (?? / ?? world(s) this round)".Loc(
                bestName, tourWorldsChanged, tourMaxWorlds);
        }

        /// <summary>
        /// 沒有下一個世界可去：逐世界把原因寫進 log（判斷順序與 <see cref="TourChooseNextWorld"/> 相同），
        /// 回傳給使用者看的那一句。「去過」以外的原因要說出來，否則看起來像只掃了一個世界就壞掉。
        /// </summary>
        private string ExplainNoNextWorld()
        {
            var reachable = new HashSet<uint>();
            foreach (var (id, _) in travelTargets)
                reachable.Add(id);
            int visited = 0, offLimits = 0, unreachable = 0, fresh = 0;
            var now = DateTime.UtcNow;
            var detail = new System.Text.StringBuilder();
            foreach (var (worldId, name) in dataCentreWorlds)
            {
                string why;
                if (tourVisited.Contains(worldId))
                {
                    visited++;
                    why = "去過";
                }
                else if (IsWorldOffLimits(worldId, tourProxy))
                {
                    offLimits++;
                    why = conf.IsWorldExcluded(worldId) ? "這台排除" : "主機排除或不在指定";
                }
                else if (!reachable.Contains(worldId))
                {
                    unreachable++;
                    why = "Lifestream 說去不了";
                }
                else if (tourProxy && TryGetProxyWorld(worldId, out var row) && row.Completed)
                {
                    fresh++;
                    why = $"{(now - row.AtUtc).TotalHours:0.0} 小時前整份掃完";
                }
                else
                {
                    why = "?";
                }

                if (detail.Length > 0)
                    detail.Append('、');
                detail.Append(name).Append('=').Append(why);
            }

            Log.Information(
                $"[Marketbuddy] 巡檢自動續跑：沒有下一個世界可去{(tourProxy ? "（代掃）" : string.Empty)}：可前往清單 {travelTargets.Count} 個，" +
                $"去過 {visited}、排除 {offLimits}、Lifestream 去不了 {unreachable}、保留 {conf.PriceSurveySkipHours} 小時內已整份掃完 {fresh}。" +
                $"逐世界：{detail}");

            if (travelTargets.Count == 0 && unreachable > 0)
                return "Lifestream says there is no other world you can travel to right now".Loc();
            if (tourProxy)
                return "this list has no world left to scan here (the other worlds are excluded, or were fully surveyed within the last ?? hour(s))"
                    .Loc(conf.PriceSurveySkipHours);
            if (fresh > 0)
                return "the other worlds were all fully surveyed within the last ?? hour(s) (the \"skip items already surveyed\" setting)"
                    .Loc(conf.PriceSurveySkipHours);
            return "every world you can travel to has been visited this round".Loc();
        }

        /// <summary>
        /// 前往中：等抵達；傳送根本沒開始（Lifestream 放棄了、人還在原地）就隔一下再請一次，還是不行就停下並說原因；
        /// 都不是就等到不耐煩。
        /// </summary>
        private void TourTickTravelling()
        {
            var now = DateTime.UtcNow;
            if (travelRetryAt != DateTime.MaxValue && !(LoggedIn && CurrentWorldId == tourTravelTargetId))
            {
                if (now < travelRetryAt)
                    return;
                travelRetryAt = DateTime.MaxValue;
                if (!ChangeWorldOnce(tourTravelTargetName))
                {
                    DisarmTour(TravelStatus.Length > 0 ? TravelStatus : TravelNotStartedText());
                    return;
                }

                travelAttempts++;
                travelWatch.Start(now, tourTravelTargetId);
                EnterTourPhase(TourPhase.Travelling, TourTravelTimeoutSeconds);
                TourStatus = "Travelling to ?? (?? / ?? world(s) this round)".Loc(
                    tourTravelTargetName, tourWorldsChanged, tourMaxWorlds);
                return;
            }

            var c = global::Marketbuddy.Common.Dalamud.Condition;
            var watch = travelWatch.Tick(now, LoggedIn, CurrentWorldId, IPCManager.IsLifestreamBusy(),
                c[ConditionFlag.BetweenAreas] || c[ConditionFlag.BetweenAreas51]);
            if (watch == TravelWatch.Result.NotStarted)
            {
                if (travelAttempts < 2)
                {
                    travelRetryAt = now.AddSeconds(TravelRetrySeconds);
                    TourStatus = "The travel to ?? did not start; trying once more in ?? seconds.".Loc(
                        tourTravelTargetName, (int)TravelRetrySeconds);
                    Log.Information(
                        $"[Marketbuddy] 巡檢自動續跑：前往 {tourTravelTargetName}({tourTravelTargetId}) 的傳送沒有開始" +
                        $"（Lifestream 已不忙、沒有進讀取畫面、人還在 {CurrentWorldName}），{TravelRetrySeconds:F0} 秒後再請求一次。");
                    return;
                }

                Log.Information(
                    $"[Marketbuddy] 巡檢自動續跑：前往 {tourTravelTargetName}({tourTravelTargetId}) 的傳送重試後仍沒有開始，" +
                    $"停在 {CurrentWorldName}；身上 Gil={(CurrentGil >= 0 ? CurrentGil.ToString() : "?")}。");
                DisarmTour(TravelNotStartedText());
                return;
            }

            if (LoggedIn && CurrentWorldId == tourTravelTargetId)
            {
                EnterTourPhase(TourPhase.Settling, TourWaitSeconds);
                tourSettleUntil = DateTime.UtcNow.AddSeconds(TourSettleSeconds);
                TourStatus = "Arrived at ??, waiting a moment before scanning".Loc(tourTravelTargetName);
                Log.Information(
                    $"[Marketbuddy] 巡檢自動續跑：已抵達 {tourTravelTargetName}({tourTravelTargetId})，" +
                    $"先站定 {TourSettleSeconds:F0} 秒再開始掃描。");
                return;
            }

            if (DateTime.UtcNow > tourDeadline)
                DisarmTour("travelling to ?? took too long".Loc(tourTravelTargetName));
        }

        private void StartTravelWatch(uint targetWorldId)
        {
            travelAttempts = 1;
            travelRetryAt = DateTime.MaxValue;
            travelWatch.Start(DateTime.UtcNow, targetWorldId);
            EnterTourPhase(TourPhase.Travelling, TourTravelTimeoutSeconds);
        }

        private static string TravelNotStartedText()
            => "Lifestream's travel did not start. Most likely the character does not have enough gil for the teleport (it may also be sitting, moving, or somewhere teleporting is not allowed). Set Lifestream's departure city to a free aetheryte, or keep some gil on the character."
                .Loc();

        /// <summary>到了：站定一下、確認沒有人在用市場，然後立開始旗標。</summary>
        private void TourTickSettling()
        {
            // 使用者自己先按了「掃描這個世界」也算數，跟著它走就好。
            if (IsRunning)
            {
                EnterTourPhase(TourPhase.Scanning, 0);
                return;
            }

            if (DateTime.UtcNow < tourSettleUntil)
                return;

            if (CurrentWorldId != tourTravelTargetId)
            {
                DisarmTour("the world changed while waiting to scan".Loc());
                return;
            }

            // 🔴 Lifestream 可能還在做它自己的收尾（走去市場、關視窗）。
            if (IPCManager.IsLifestreamBusy())
            {
                if (DateTime.UtcNow > tourDeadline)
                    DisarmTour("Lifestream was still busy after arriving".Loc());
                return;
            }

            // 🔴 與批次改價／下架共用同一個市場請求槽，所以要確認那道互斥仍然成立。
            if (!CanStart(out var why))
            {
                if (DateTime.UtcNow > tourDeadline)
                    DisarmTour(why);
                else
                    TourStatus = "Waiting before scanning ??: ??".Loc(tourTravelTargetName, why);
                return;
            }

            startRequested = true;
            EnterTourPhase(TourPhase.Scanning, 0);
            TourStatus = "Scanning ?? automatically (?? / ?? world(s) this round)".Loc(
                tourTravelTargetName, tourWorldsChanged, tourMaxWorlds);
            Log.Information(
                $"[Marketbuddy] 巡檢自動續跑：在 {tourTravelTargetName}({tourTravelTargetId}) 自動開始掃描" +
                $"（本輪第 {tourWorldsChanged}/{tourMaxWorlds} 次換世界）。");
        }

        /// <summary>
        /// 開始、接續、自動續跑共用的四道：AutoRetainer 在跑、重掛中、下架中、沒登入。回 true＝擋下（<paramref name="reason"/> 是給使用者看的一句話）。
        /// 🔴 每一幀都被繪製執行緒呼叫（按鈕要不要變灰），所以只讀 framework 執行緒拍好的快照，不直接碰 PlayerState 的原生指標。
        /// </summary>
        /// <summary>
        /// AutoRetainer 忙，或正在等多角色巡迴做完角色收尾（<see cref="AutoRetainerBridge.ExternalDriveActive"/>）。
        /// 🔑 後者 <see cref="AutoRetainerBridge.IsBusy"/> 刻意回 false（讓巡迴自己的閘門讓開），但巡檢不是那段交接的一部分，照樣要讓。
        /// </summary>
        private static bool AutoRetainerBusyForSurvey => AutoRetainerBridge.IsBusy || AutoRetainerBridge.ExternalDriveActive;

        /// <summary>開始與接續共用的三道：功能沒開、被 IPC 鎖住、<see cref="BlockedByOtherWork"/>（依此順序）。回 true＝擋下。</summary>
        private bool BlockedForStartOrResume(out string reason)
        {
            if (!conf.PriceSurveyEnabled)
            {
                reason = "This feature is not enabled yet".Loc();
                return true;
            }

            if (IPCManager.IsLocked)
            {
                reason = "locked via IPC by another plugin".Loc();
                return true;
            }

            return BlockedByOtherWork(out reason);
        }

        private bool BlockedByOtherWork(out string reason)
        {
            if (AutoRetainerBusyForSurvey)
            {
                reason = "AutoRetainer is busy (or MultiMode is enabled), stop it first".Loc();
                return true;
            }

            if (gui.BatchEngine?.IsRunning == true)
            {
                reason = "A relist is running".Loc();
                return true;
            }

            if (gui.DelistEngine?.IsRunning == true)
            {
                reason = "A delist is running".Loc();
                return true;
            }

            if (!LoggedIn || CurrentWorldId == 0)
            {
                reason = "Not logged in".Loc();
                return true;
            }

            reason = string.Empty;
            return false;
        }

        /// <summary>
        /// 自動續跑現在可不可以動。
        /// 🔑 這一組與 <see cref="CanStart"/> 的讓路條件是同一組，
        /// 只是少了「登入後才有的那些」——換世界之前本來就不必問得起掃描。
        /// </summary>
        private bool TourCanProceed(out string reason)
        {
            reason = string.Empty;

            if (IPCManager.IsLocked)
            {
                reason = "Halted by another plugin via IPC".Loc();
                return false;
            }

            if (BlockedByOtherWork(out reason))
                return false;

            return true;
        }

        /// <summary>
        /// 把「我在哪個世界、有沒有登入」拍成快照給繪製執行緒用。
        /// 🔴 只在這裡（framework 執行緒）讀 <c>PlayerState</c>。
        /// </summary>
        private void UpdateWorldSnapshot()
        {
            CurrentContentId = PlayerState.ContentId;
            LoggedIn = CurrentContentId != 0;
            var world = PlayerState.CurrentWorld;
            CurrentWorldId = world.RowId;
            if (CurrentWorldId == 0)
            {
                CurrentWorldName = string.Empty;
                worldNameFor = 0;
                return;
            }

            // 每幀都跑：同一個世界 id 的名字是固定的表資料，只在 id 變了才重新取字串。
            if (CurrentWorldId == worldNameFor)
                return;
            CurrentWorldName = world.ValueNullable?.Name.ExtractText() ?? $"#{CurrentWorldId}";
            worldNameFor = CurrentWorldId;
        }

        /// <summary><see cref="CurrentWorldName"/> 是哪一個世界 id 取出來的；0＝沒有。</summary>
        private uint worldNameFor;

        /// <param name="recoverable">
        /// true＝這個理由消失之後這一輪還接得回去（暫停就好）；
        /// false＝這一輪的前提沒了（登出、換世界），只能結束。
        /// </param>
        private bool CheckStandDown(out string reason, out bool recoverable)
        {
            reason = string.Empty;
            recoverable = true;

            if (IPCManager.IsLocked)
            {
                reason = "Halted by another plugin via IPC".Loc();
                return true;
            }

            if (AutoRetainerBusyForSurvey)
            {
                reason = "AutoRetainer started working, the survey stands down".Loc();
                return true;
            }

            if (gui.BatchEngine?.IsRunning == true || gui.DelistEngine?.IsRunning == true)
            {
                reason = "A relist or delist started, the survey stands down".Loc();
                return true;
            }

            if (!LoggedIn)
            {
                reason = "Left the game world".Loc();
                recoverable = false;
                return true;
            }

            if (State == SurveyState.Running && CurrentWorldId != worldId)
            {
                reason = "The world changed, this round stops here".Loc();
                recoverable = false;
                return true;
            }

            return false;
        }

        // =====================================================================
        //  準備
        // =====================================================================

        private void BeginRun()
        {
            if (!CanStart(out var why))
            {
                StatusText = "Cannot start: ??".Loc(why);
                return;
            }

            // 🔑 代掃只有一條路：主機遠端開始、武裝成代掃的那一輪（含它武裝期間使用者自己按的掃描）。
            var proxy = tourArmed && tourProxy;
            var full = tourArmed && tourFull;
            if (proxy && remoteItemList == null)
            {
                StatusText = "Cannot start: ??".Loc("no list has been received from the host yet".Loc());
                return;
            }

            if (full && (fullItemList == null || fullItemsTask is not { IsCompletedSuccessfully: true }))
            {
                StatusText = "Cannot start: ??".Loc("the list of marketable items is not ready yet".Loc());
                return;
            }

            runIsFull = full;
            runByHost = proxy || (full && tourByHost);
            proxy |= full;
            runIsProxy = proxy;
            worldId = CurrentWorldId;
            worldName = CurrentWorldName;
            runContentId = CurrentContentId;

            // 🔴 來源①②讀遊戲／IPC，只能在這裡（framework 執行緒）做。
            list = full
                ? fullItemList
                : proxy
                ? remoteItemList
                : conf.PriceSurveyAllCharacters
                    ? null
                    : PriceSurveyItemSource.TryFromSellList(gui) ?? PriceSurveyItemSource.TryFromAllaganTools();

            var needCsvList = list == null;
            var csvPath = needCsvList ? PriceSurveyItemSource.InventoryToolsCsvPath() : null;

            // 🔴 這一輪要不要順便查採購清單，在這裡定案；之後改設定不會讓半輪的規則不一致。
            //    代掃不帶採購清單：那份清單是這台自己的，不是主機交代的。
            shoppingEnabled = !proxy && conf.PriceSurveyShoppingList;
            shoppingIds.Clear();
            shoppingExtraQueued = 0;
            shoppingRecordedRows = 0;
            shoppingSkippedAlreadyDone = 0;
            shoppingGenerationAtStart = ShoppingList.Generation;
            if (shoppingEnabled)
            {
                // 每一輪都重讀一次清單檔：使用者剛改完檔就按掃描是最自然的順序。
                // 讀檔在執行緒池上、名稱換 id 在 framework 執行緒上，兩段都由
                // OnFrameworkUpdate 開頭那兩行推動；TickPreparing 會等它回來。
                ShoppingList.RequestReload();
            }

            var wantShoppingHistory = shoppingEnabled;
            var skipCutoff = conf.PriceSurveySkipHours > 0
                ? DateTime.UtcNow.AddHours(-conf.PriceSurveySkipHours)
                : DateTime.MaxValue;
            var scanWorld = worldId;

            // 記錄檔的讀取（續掃用的「已掃過」集合、以及「只掃被壓價的」需要的上一輪資料）
            // 一律在執行緒池上做——那個檔案會長到幾萬列。
            // 代掃的「已掃過」看觀測索引（兩台合起來），不看這台自己視角的 price_survey.csv。
            var fullPlanner = full ? FullPlanJob([(scanWorld, worldName)]) : null;
            prepareTask = Task.Run(() => new PrepareResult(
                needCsvList ? PriceSurveyItemSource.TryFromInventoryToolsCsv(csvPath) : null,
                proxy ? [] : PriceSurveyLog.LoadAll(),
                wantShoppingHistory ? ShoppingSurveyLog.LoadAll() : [],
                proxy && !full ? Link.AnsweredSince(scanWorld, skipCutoff) : null,
                fullPlanner?.Invoke().GetValueOrDefault(scanWorld)));

            State = SurveyState.Preparing;
            LastRunLookedUnsupported = false;
            nothingLeftOnThisWorld = false;
            PauseReason = string.Empty;
            pauseRequested = null;
            resumeRequested = false;
            runStartedAt = DateTime.UtcNow;
            recordedRows = 0;
            okCount = emptyCount = refusedCount = timeoutCount = cacheCount = 0;
            skippedAlreadyDone = 0;
            queueIndex = 0;
            itemQueue.Clear();
            byItemId.Clear();
            refusedFirstPass.Clear();
            retryPassStart = -1;
            retryRecovered = 0;
            StatusText = "Building the list to survey...".Loc();
        }

        private void TickPreparing()
        {
            var task = prepareTask;
            if (task == null)
            {
                Finish("Could not build the list".Loc(), unsupported: false);
                return;
            }

            if (!task.IsCompleted)
                return;

            // 🔑 還要等那次採購清單重讀回來（判準是「世代號變了」，不是 IsLoading——
            //    後者在「要求了但工作還沒被踢出去」那一格會誤判成已完成）。
            //    ⚠️ 給它一個上限：等不到就用手上這一份繼續，寧可清單舊一點也不要卡在準備階段。
            if (shoppingEnabled && ShoppingList.Generation == shoppingGenerationAtStart)
            {
                if ((DateTime.UtcNow - runStartedAt).TotalSeconds < ShoppingReloadWaitSeconds)
                    return;

                Log.Information(
                    $"[Marketbuddy] 巡檢：等採購清單重讀超過 {ShoppingReloadWaitSeconds} 秒，" +
                    "改用上一次讀到的那一份繼續。");
            }

            prepareTask = null;

            PrepareResult prepared;
            try
            {
                prepared = task.GetAwaiter().GetResult();
            }
            catch (Exception e)
            {
                Log.Information(e, "[Marketbuddy] 巡檢：準備清單時發生例外。");
                Finish("Could not build the list".Loc(), unsupported: false);
                return;
            }

            list ??= prepared.CsvList;

            // 🔑 沒有任何掛售中的道具，但採購清單上有東西時仍然可以跑：那是「我只想查要買的」。
            //    這時候用一份空的清單頂著（來源標成 shopping-only），既有的收場文字與
            //    OwnRetainerIds 判斷全部照舊成立。
            var shoppingOnly = false;
            if (!runIsFull && (list == null || list.Items.Count == 0))
            {
                if (!shoppingEnabled || ShoppingList.Items.Count == 0)
                {
                    Finish(
                        "No listed items found (needs InventoryTools/AllaganTools, or open a retainer's sell list first).".Loc(),
                        unsupported: false);
                    return;
                }

                shoppingOnly = true;
                list = new PriceSurveyItemList
                {
                    SourceKey = "shopping-only",
                    SourceLabel = "Shopping list only (nothing of yours is listed)".Loc(),
                    Items = [],
                    OwnRetainerIds = [],
                };
            }

            if (runIsFull)
            {
                if (prepared.FullPlan is not { } plan)
                {
                    Finish("Could not build the list".Loc(), unsupported: false);
                    return;
                }

                itemQueue.AddRange(plan.Queue);
                skippedAlreadyDone = plan.SkippedFresh + plan.SkippedNoData;
                Log.Information(
                    $"[Marketbuddy] 全市場掃描：{worldName}({worldId}) 待掃 {plan.Queue.Count} 件，" +
                    $"跳過最近 {conf.FullMarketFreshHours} 小時內有人更新的 {plan.SkippedFresh} 件、" +
                    $"每個世界都沒人賣也沒成交而降頻的 {plan.SkippedNoData} 件；" +
                    $"Universalis 時間={(fullUploads != null ? "有" : "沒有（用本機觀測時間）")}。");
            }
            else
            {
                BuildQueue(prepared.History, prepared.ShoppingHistory, prepared.ProxyAnswered);
            }

            if (itemQueue.Count == 0)
            {
                // 🔑 「整份都在保留時間內問過了」＝這個世界該問的都問完了，那不是失敗，
                //    所以武裝中的自動續跑可以接著往下一個世界走（見 Finish）。
                //    ⚠️ 另一條（篩選之後什麼都不剩）刻意<b>不</b>算：那是篩選的結果，
                //    不是「這個世界掃完了」。
                nothingLeftOnThisWorld = skippedAlreadyDone + shoppingSkippedAlreadyDone > 0;
                Finish(
                    nothingLeftOnThisWorld
                        ? "Everything on this world's list was already surveyed within the keep-for window (?? item(s)).".Loc(
                            skippedAlreadyDone + shoppingSkippedAlreadyDone)
                        : "No item matches the current filters.".Loc(),
                    unsupported: false);
                return;
            }

            State = SurveyState.Running;
            phase = ItemPhase.Throttle;
            attempt = 0;
            firstItemNoResponseStreak = 0;
            currentItemId = itemQueue[0];
            notBefore = DateTime.MinValue;
            Log.Information(
                $"[Marketbuddy] 巡檢開始：世界 {worldName}({worldId})，{itemQueue.Count} 件，" +
                $"來源={list!.SourceKey}{(shoppingOnly ? "（只有採購清單）" : string.Empty)}，" +
                $"略過已掃 {skippedAlreadyDone} 件，" +
                $"採購清單多排 {shoppingExtraQueued} 件（略過已掃 {shoppingSkippedAlreadyDone} 件），" +
                $"閘門 {MarketRequestGate.IntervalMs} ms。");
        }

        private void BuildQueue(List<PriceSurveyRow> history, List<ShoppingSurveyRow> shoppingHistory,
            HashSet<uint>? proxyAnswered)
        {
            byItemId.Clear();
            foreach (var item in list!.Items)
            {
                if (!byItemId.TryGetValue(item.ItemId, out var bucket))
                    byItemId[item.ItemId] = bucket = [];
                bucket.Add(item);
            }

            // 續掃：這個世界在保留時間內已經有結論的道具就不必再問一次。
            var alreadyDone = new HashSet<uint>();
            if (proxyAnswered != null)
            {
                alreadyDone = proxyAnswered;
            }
            else if (conf.PriceSurveySkipHours > 0)
            {
                var cutoff = DateTime.UtcNow.AddHours(-conf.PriceSurveySkipHours);
                foreach (var row in history)
                {
                    if (row.WorldId != worldId || row.AtUtc <= cutoff)
                        continue;
                    // 只有真的問到答案才算「掃過」；被拒絕／逾時的要再問一次。
                    if (row.Verdict is "ok" or "empty")
                        alreadyDone.Add(row.ItemId);
                }
            }

            // 「只掃被壓價的」：需要上一輪的資料才知道誰被壓價。
            // 代掃不套：被壓價講的是主機的掛單，這台沒有那一側的資料。
            HashSet<uint>? undercut = null;
            if (conf.PriceSurveyOnlyUndercut && !runIsProxy)
            {
                undercut = [];
                foreach (var row in history)
                {
                    if (row.UndercutBy > 0)
                        undercut.Add(row.ItemId);
                }
            }

            var seen = new HashSet<uint>();
            foreach (var item in list.Items)
            {
                if (!seen.Add(item.ItemId))
                    continue;
                if (undercut != null && !undercut.Contains(item.ItemId))
                    continue;
                if (alreadyDone.Contains(item.ItemId))
                {
                    skippedAlreadyDone++;
                    continue;
                }

                itemQueue.Add(item.ItemId);
            }

            AppendShoppingList(shoppingHistory);
        }

        /// <summary>
        /// 把採購清單的道具接在佇列<b>後面</b>。
        /// 🔑 <b>刻意接在後面而不是混進去</b>：這樣「我在賣的那份」永遠先跑完，
        /// 中途被打斷時損失的一定是採購清單那一段——那一段本來就是順路的。
        /// 🔑 <b>與掛售清單重疊的道具不會多查一次</b>：它已經在佇列裡了，
        /// 這裡只把它記進 <see cref="shoppingIds"/>，一次查詢兩份記錄。
        /// <para>⚠️ 「只巡檢被壓價的」那個篩選<b>不套用</b>在採購清單上：被壓價講的是我方掛單，
        /// 而採購清單上的東西我根本沒掛。</para>
        /// </summary>
        /// <param name="shoppingHistory">採購清單的歷史行情（續掃用）。</param>
        private void AppendShoppingList(List<ShoppingSurveyRow> shoppingHistory)
        {
            if (!shoppingEnabled)
                return;

            var wanted = ShoppingList.Items;
            if (wanted.Count == 0)
                return;

            // 續掃：這個世界在保留時間內已經有結論的採購道具就不必再問一次。
            // 判準與掛售清單那邊逐字相同（被拒絕與逾時都不算掃過）。
            var alreadyDone = new HashSet<uint>();
            if (conf.PriceSurveySkipHours > 0)
            {
                var cutoff = DateTime.UtcNow.AddHours(-conf.PriceSurveySkipHours);
                foreach (var row in shoppingHistory)
                {
                    if (row.WorldId != worldId || row.AtUtc <= cutoff || !row.Answered)
                        continue;
                    alreadyDone.Add(row.ItemId);
                }
            }

            // 🔴 判準是「真的排進佇列了沒」，不是「掛售清單走訪過沒」——後者也包含
            //    被「已經掃過」「只掃被壓價的」篩掉的那些，拿它當順路的依據會讓那幾件
            //    永遠不會被查，而且是靜默的。
            var queued = new HashSet<uint>(itemQueue);

            foreach (var item in wanted)
            {
                // 已經在佇列裡（我自己也在賣這件）＝順路，一次查詢寫兩份記錄，不多送任何請求。
                if (queued.Contains(item.ItemId))
                {
                    shoppingIds.Add(item.ItemId);
                    continue;
                }

                if (alreadyDone.Contains(item.ItemId))
                {
                    shoppingSkippedAlreadyDone++;
                    continue;
                }

                shoppingIds.Add(item.ItemId);
                itemQueue.Add(item.ItemId);
                queued.Add(item.ItemId);
                shoppingExtraQueued++;
            }
        }

        // =====================================================================
        //  逐件查價
        // =====================================================================

        private void TickRunning(DateTime now)
        {
            if (queueIndex >= itemQueue.Count)
            {
                // 被拒的道具當場補問一次（只一次）：同一個世界、同一輪，不多開任何市場動作。
                if (retryPassStart < 0 && refusedFirstPass.Count > 0)
                {
                    retryPassStart = itemQueue.Count;
                    itemQueue.AddRange(refusedFirstPass);
                    Log.Information(
                        $"[Marketbuddy] 巡檢：{worldName}({worldId}) 第一遍掃完，被拒的 {refusedFirstPass.Count} 件當場補問一次。");
                    refusedFirstPass.Clear();
                    currentItemId = itemQueue[queueIndex];
                    StatusText = "Surveying: ?? / ??".Loc(queueIndex, itemQueue.Count);
                    return;
                }

                // 🔴 這是唯一一條「整份掃完」的出口，也是唯一一條會通知塔塔露的出口。
                Finish("Done".Loc(), unsupported: false, completed: true);
                return;
            }

            currentItemId = itemQueue[queueIndex];

            switch (phase)
            {
                case ItemPhase.Throttle:
                {
                    // 快取命中就完全不必送請求。預設 0 秒（＝每一件都重新問伺服器），
                    // 因為巡檢要的就是「現在的行情」；使用者可以自己把秒數調大。
                    if (MarketDataCache.TryGet(currentItemId, conf.PriceSurveyCacheSeconds, out var cached, out _))
                    {
                        captured.Clear();
                        // ⚠️ 共用快取沒有存件數（那是採購清單才要的欄位，不值得為它動
                        //    BatchReprice 的定價路徑）。件數在這裡一律寫 0，
                        //    CompleteItem 看到 source=="cache" 就把它記成 -1＝「不知道」。
                        foreach (var (price, isHq, retainerId) in cached)
                            captured.Add((price, isHq, retainerId, 0u));
                        cacheCount++;
                        CompleteItem(cached.Count > 0 ? "ok" : "empty", "cache", cached.Count);
                        return;
                    }

                    if (now < notBefore)
                        return;
                    if (!MarketRequestGate.IsReady(now))
                        return;

                    phase = ItemPhase.Request;
                    return;
                }

                case ItemPhase.Request:
                {
                    var proxy = GetItemSearchProxy();
                    if (proxy == null)
                    {
                        Finish("The market query interface is unavailable (InfoProxyItemSearch)".Loc(), unsupported: false);
                        return;
                    }

                    attempt++;

                    // ⚠️ 台服的 vf10 (EndRequest) 是空函式，所以真正的重設是下面兩行。
                    //    形狀與 BatchReprice 的 ResetRequestState 逐字相同（說明在那裡）。
                    proxy->EndRequest();
                    proxy->ListingCount = 0;
                    proxy->EntryCount = 0;

                    proxy->SearchItemId = currentItemId;
                    captured.Clear();
                    capturedSales.Clear();
                    salesSeen = false;
                    salesAnswerAt = DateTime.MinValue;
                    offeringsReceived = false;
                    historySeen = false;
                    pendingItemId = currentItemId;
                    offeringsPending = true;
                    probeAnswered = probeRefused = probeEmpty = false;
                    MarketRequestResultProbe.ArmForRequest();
                    sendGapMs = MarketRequestGate.MsSinceLastRequest(now);
                    var waitReason = MarketRequestGate.NoteRequestSent(now, currentItemId);
                    waitStart = now;

                    var sent = proxy->RequestData();
                    MarketDiag.Trace(
                        $"{Diag} SURVEY-REQUEST item={currentItemId} attempt={attempt} RequestData={sent} " +
                        $"sendGapMs={sendGapMs:F0} gate={MarketRequestGate.IntervalMs} world={worldId}{waitReason}");

                    if (!sent)
                    {
                        offeringsPending = false;
                        if (NoteNoResponseAndShouldGiveUp())
                            return;
                        if (attempt >= MaxAttempts)
                        {
                            CompleteItem("timeout", "live", -1);
                            return;
                        }

                        notBefore = now.AddMilliseconds(RetryBackoffFor(attempt));
                        phase = ItemPhase.Throttle;
                        return;
                    }

                    phase = ItemPhase.Wait;
                    return;
                }

                case ItemPhase.Wait:
                {
                    if (!probeAnswered && MarketRequestResultProbe.TryTakeResult(currentItemId, out var verdict))
                    {
                        probeAnswered = true;
                        probeRefused = verdict.Refused;
                        probeEmpty = !verdict.Refused && verdict.ListingCount == 0;
                    }

                    if (offeringsReceived)
                    {
                        if (!salesSeen && WaitingForSales(now))
                            return;
                        MarketRequestGate.NoteAccepted();
                        firstItemNoResponseStreak = 0;
                        CompleteItem(captured.Count > 0 ? "ok" : "empty", "live", captured.Count);
                        return;
                    }

                    if (probeRefused)
                    {
                        Log.Information(
                            $"{Diag} SURVEY-REFUSED item={currentItemId} attempt={attempt} " +
                            $"afterMs={(now - waitStart).TotalMilliseconds:F0} (伺服器真值，不是逾時)");
                        offeringsPending = false;
                        firstItemNoResponseStreak = 0;
                        MarketRequestGate.NoteRefused(sendGapMs);

                        if (attempt >= MaxAttempts)
                        {
                            CompleteItem("refused", "live", -1);
                            return;
                        }

                        notBefore = now.AddMilliseconds(RetryBackoffFor(attempt));
                        phase = ItemPhase.Throttle;
                        return;
                    }

                    if (probeEmpty || (historySeen && (now - historySeenAt).TotalMilliseconds >= EmptyResultGraceMs))
                    {
                        if (!salesSeen && WaitingForSales(now))
                            return;
                        offeringsPending = false;
                        MarketRequestGate.NoteAccepted();
                        firstItemNoResponseStreak = 0;
                        captured.Clear();
                        MarketDataCache.StoreConfirmedEmpty(currentItemId);
                        CompleteItem("empty", "live", 0);
                        return;
                    }

                    var waitedMs = (now - waitStart).TotalMilliseconds;
                    var swallowed = !historySeen && waitedMs > NoResponseDeadlineMs;
                    if (!swallowed && waitedMs <= ResponseTimeoutMs)
                        return;

                    Log.Information(
                        $"{Diag} SURVEY-TIMEOUT item={currentItemId} attempt={attempt} historySeen={historySeen} " +
                        $"swallowed={swallowed} waitedMs={waitedMs:F0} " +
                        $"probeInstalled={MarketRequestResultProbe.IsInstalled}");
                    offeringsPending = false;

                    if (swallowed)
                    {
                        MarketRequestGate.NoteRefused(sendGapMs);
                        if (NoteNoResponseAndShouldGiveUp())
                            return;
                    }
                    else
                    {
                        firstItemNoResponseStreak = 0;
                    }

                    if (attempt >= MaxAttempts)
                    {
                        CompleteItem("timeout", "live", -1);
                        return;
                    }

                    notBefore = now.AddMilliseconds(RetryBackoffFor(attempt));
                    phase = ItemPhase.Throttle;
                    return;
                }
            }
        }

        /// <summary>
        /// 答案（掛單或「沒人賣」）已經到了、成交紀錄還沒到：最多再等 <see cref="SalesWaitMs"/>。
        /// 🔑 不拖慢整輪：查價間隔本來就是 2 秒，這段等待落在下一件可以送出之前。
        /// </summary>
        private bool WaitingForSales(DateTime now)
        {
            if (salesAnswerAt == DateTime.MinValue)
                salesAnswerAt = now;
            return (now - salesAnswerAt).TotalMilliseconds < SalesWaitMs;
        }

        /// <summary>
        /// ⚠️ 類別說明裡那個未證實前提不成立時的守衛：**第一件**連續 <see cref="FirstItemGiveUpAfter"/> 次
        /// 什麼都沒回來，就判定這個情境（站在市場前但沒開出售品視窗）根本送不出查詢，
        /// 整輪停下並給一句可以照做的建議 —— 而不是拿幾百件去撞同一堵牆。
        /// </summary>
        /// <returns>true＝已經收手，呼叫端要立刻 return。</returns>
        private bool NoteNoResponseAndShouldGiveUp()
        {
            if (queueIndex != 0)
                return false;

            firstItemNoResponseStreak++;
            if (firstItemNoResponseStreak < FirstItemGiveUpAfter)
                return false;

            Finish(
                "Market queries cannot be sent in this situation: the first item got no response ?? times in a row. Walk up to a market board, or open a retainer's sell list first, then try again."
                    .Loc(firstItemNoResponseStreak),
                unsupported: true);
            return true;
        }

        /// <summary>把這一件的結果寫成記錄，並前進到下一件。</summary>
        private void CompleteItem(string verdict, string source, int listingCount)
        {
            long lowestNq = -1, lowestHq = -1;
            ulong lowestNqRetainer = 0, lowestHqRetainer = 0;

            // 採購清單要的「這裡買得到幾個」：這一頁掛單的合計件數，分品質算。
            // 🔑 沒有掛單時是 0（＝確認沒得買），快取來的答案是 -1（＝不知道）——
            //    兩者對使用者的意思完全不同，畫面也畫成不同的東西。
            long nqQuantity = 0, hqQuantity = 0;

            if (verdict is "ok" or "empty")
            {
                foreach (var (price, isHq, retainerId, quantity) in captured)
                {
                    if (isHq)
                    {
                        hqQuantity += quantity;
                        if (lowestHq < 0 || price < lowestHq)
                        {
                            lowestHq = price;
                            lowestHqRetainer = retainerId;
                        }
                    }
                    else
                    {
                        nqQuantity += quantity;
                        if (lowestNq < 0 || price < lowestNq)
                        {
                            lowestNq = price;
                            lowestNqRetainer = retainerId;
                        }
                    }
                }
            }
            else
            {
                nqQuantity = hqQuantity = -1;
            }

            // 共用快取沒有存件數 ⇒ 這一次的件數是「不知道」，不是 0。
            if (string.Equals(source, "cache", StringComparison.Ordinal))
            {
                if (lowestNq >= 0)
                    nqQuantity = -1;
                if (lowestHq >= 0)
                    hqQuantity = -1;
            }

            var now = DateTime.UtcNow;
            var gate = MarketRequestGate.IntervalMs;
            // 成交摘要只取這一次真的從伺服器回來的那一頁；快取命中、被拒、逾時都是「不知道」。
            var sales = salesSeen && source == "live" && verdict is "ok" or "empty"
                ? SaleSummary.FromPage(capturedSales, now)
                : default;
            var observation = new MarketObservation(now, worldId, worldName, currentItemId, lowestNq,
                lowestNqRetainer, lowestHq, lowestHqRetainer, listingCount, source, gate, verdict, sales);

            // 🔴 代掃不寫這台的 price_survey.csv：清單是主機的，這台沒有它的我方價與僱員。
            //    那一筆觀測交給 Link：送回主機，並在這台用自己的清單換成自己視角的列。
            if (!runIsProxy && byItemId.TryGetValue(currentItemId, out var ours) && list != null)
            {
                foreach (var mine in ours)
                {
                    // 🔑 「不知道」寫 -1，不是 0（規則在 SurveyShare.ToRow，收到的觀測也走同一支）。
                    PriceSurveyLog.Append(SurveyShare.ToRow(observation, mine.Hq, mine.OurPrice, list.OwnRetainerIds));
                }
            }

            if (byItemId.ContainsKey(currentItemId))
                recordedRows += byItemId[currentItemId].Count;
            Link.NoteObservation(observation, runIsProxy, runIsFull);

            // 🔑 採購清單的記錄寫在<b>另一個檔</b>：這幾件我根本沒有掛，寫進 price_survey.csv
            //    只會讓比價分頁與待處理清單多出一堆「我方價＝不知道」的幽靈列。
            //    同一次查詢可以同時滿足兩份清單，這裡不會多送任何一個請求。
            if (shoppingIds.Contains(currentItemId))
            {
                ShoppingSurveyLog.Append(new ShoppingSurveyRow(
                    now, worldId, worldName, currentItemId,
                    lowestNq, nqQuantity, lowestHq, hqQuantity, listingCount, source, verdict));
                shoppingRecordedRows++;
            }

            if (retryPassStart >= 0 && queueIndex >= retryPassStart && verdict is "ok" or "empty")
                retryRecovered++;

            switch (verdict)
            {
                case "ok":
                    okCount++;
                    break;
                case "empty":
                    emptyCount++;
                    break;
                case "refused":
                    refusedCount++;
                    if (retryPassStart < 0)
                        refusedFirstPass.Add(currentItemId);
                    break;
                default:
                    timeoutCount++;
                    break;
            }

            ClearCaptured();

            queueIndex++;
            attempt = 0;
            phase = ItemPhase.Throttle;
            notBefore = DateTime.MinValue;

            if (queueIndex < itemQueue.Count)
            {
                currentItemId = itemQueue[queueIndex];
                StatusText = "Surveying: ?? / ??".Loc(queueIndex, itemQueue.Count);
            }
        }

        // =====================================================================
        //  暫停與續跑
        // =====================================================================

        /// <summary>
        /// 能暫停就暫停，不能就結束。
        /// ⚠️ 只有 <see cref="SurveyState.Running"/> 暫停得起來：<see cref="SurveyState.Preparing"/>
        /// 階段還沒有佇列可以留（清單正在執行緒池上組），留一個空殼只會讓「繼續掃描」按下去什麼都沒有。
        /// </summary>
        private void PauseOrFinish(string reason)
        {
            // ⚠️ 最後一件已經處理完、只差下一格收尾的那一瞬間不可以暫停：
            //    那會把「整份掃完」的收場（塔塔露、待處理重算、世界標成掃完）
            //    擋在一個 <see cref="CanResume"/> 永遠不會放行的暫停後面。
            //    這時候該做的事跟 <see cref="TickRunning"/> 下一格會做的完全一樣。
            if (State == SurveyState.Running && queueIndex >= itemQueue.Count)
            {
                Finish("Done".Loc(), unsupported: false, completed: true);
                return;
            }

            if (State != SurveyState.Running)
            {
                Finish(reason, unsupported: false);
                return;
            }

            PauseRun(reason);
        }

        /// <summary>
        /// 把整輪凍住：清單、進度、統計全部原地留著，只把「正在等的那一件」清乾淨。
        /// 🔴 那一件<b>刻意不算數</b>——它還沒被寫進記錄檔，續跑時會重新問一次，
        /// 比留著半個等待狀態誠實得多。
        /// </summary>
        private void PauseRun(string reason)
        {
            State = SurveyState.Paused;
            pausedAt = DateTime.UtcNow;
            PauseReason = reason;
            RunSerial++;

            ClearInFlight();
            currentItemId = queueIndex < itemQueue.Count ? itemQueue[queueIndex] : 0;

            StatusText = "Paused: ?? (?? / ?? item(s) done)".Loc(reason, queueIndex, itemQueue.Count);

            Log.Information(
                $"[Marketbuddy] 巡檢暫停（{reason}）：世界 {worldName}({worldId})，" +
                $"處理 {queueIndex}/{itemQueue.Count} 件，記錄 {recordedRows} 列，" +
                "進度留著，要繼續必須使用者自己按「繼續掃描」——不會自己恢復。");

            MarketRequestGate.LogSummary("price survey paused");
            NoteWorldProgress();

            // 🔴 暫停＝有人介入了（使用者按的、視窗關了、別的引擎要用市場）。
            //    自動續跑<b>只</b>在「整份掃完」之後接續，所以這裡一律當場解除武裝，
            //    不可以讓它在暫停後面等著、然後在使用者已經忘記的時候突然自己換世界。
            if (tourArmed)
                DisarmTour("the survey was paused (??)".Loc(reason));
        }

        /// <summary>
        /// 從暫停處接著跑。
        /// 🔴 <b>不重建清單、不重讀任何檔案、不多送一次市場查詢</b>：佇列與
        /// <see cref="queueIndex"/> 從來沒被清掉，接的就是原來那一份。
        /// </summary>
        private void ResumeRun()
        {
            if (!CanResume(out var why))
            {
                StatusText = "Cannot continue: ??".Loc(why);
                return;
            }

            var pausedSeconds = (DateTime.UtcNow - pausedAt).TotalSeconds;

            State = SurveyState.Running;
            PauseReason = string.Empty;
            ClearInFlight();
            currentItemId = itemQueue[queueIndex];
            StatusText = "Surveying: ?? / ??".Loc(queueIndex, itemQueue.Count);

            Log.Information(
                $"[Marketbuddy] 巡檢續跑：世界 {worldName}({worldId})，" +
                $"從第 {queueIndex + 1} 件接續（共 {itemQueue.Count} 件），暫停了 {pausedSeconds:F0} 秒，" +
                $"閘門 {MarketRequestGate.IntervalMs} ms。清單沒有重建，已經問過的不會再問一次。");
        }

        /// <summary>這一件收到的掛單與成交紀錄全部作廢（換下一件、暫停、重設時用）。</summary>
        private void ClearCaptured()
        {
            offeringsPending = false;
            offeringsReceived = false;
            historySeen = false;
            captured.Clear();
            capturedSales.Clear();
            salesSeen = false;
        }

        /// <summary>
        /// 把「正在等的那一件」的狀態清乾淨——<b>不動</b>佇列、進度與統計。
        /// <see cref="ResetRun"/> 與 <see cref="PauseRun"/> 共用這一段。
        /// </summary>
        private void ClearInFlight()
        {
            phase = ItemPhase.Throttle;
            attempt = 0;
            notBefore = DateTime.MinValue;
            ClearCaptured();

            // 探針槽裡任何還沒被取走的答覆都已經無主。
            MarketRequestResultProbe.ArmForRequest();

            var proxy = GetItemSearchProxy();
            if (proxy == null)
                return;
            proxy->EndRequest();
            proxy->ListingCount = 0;
            proxy->EntryCount = 0;
        }

        /// <summary>
        /// 把「這個世界掃到哪了」寫進 <see cref="PriceSurveyWorldLog"/>。
        /// 🔑 <c>plannedTotal</c> 是<b>這個世界的完整清單</b>（這一輪的佇列 ＋ 因為
        /// 保留時間內已經問過而被略過的），所以連著跑好幾段的結果會自然累加：
        /// 第一段 78/633、第二段 127/633，而不是每段各自從 0 開始。
        /// ⚠️ 開著「只巡檢被壓價的」時<b>不記</b>：那一輪的佇列是被篩過的，
        /// 拿它當「這個世界掃到哪」會把一份挑過的子集講成整個世界的進度。
        /// </summary>
        private void NoteWorldProgress()
        {
            if (worldId == 0 || (conf.PriceSurveyOnlyUndercut && !runIsProxy))
                return;

            // 🔴 採購清單那一段<b>不算進</b>「這個世界的掛售清單掃到哪」：那份進度是拿來
            //    回答「我在賣的東西比完了沒」的，混進採購件數會讓已經掃完的世界看起來沒掃完。
            //    採購清單刻意排在佇列最後（見 AppendShoppingList），所以扣掉尾巴就是掛售那段。
            var ownQueued = (retryPassStart >= 0 ? retryPassStart : itemQueue.Count) - shoppingExtraQueued;
            var plannedTotal = ownQueued + skippedAlreadyDone;
            if (plannedTotal <= 0)
                return;

            // 真的問到答案的：這一輪查到的 ok／empty（快取命中已經算在裡面），
            // 加上一開始就因為「保留時間內已經問過」而略過的那些。
            // ⚠️ 進到採購那一段之後 ok+empty 會超過 plannedTotal，Math.Min 把它夾回
            //    「掛售那段全部做完」，那正是當下的事實。
            var surveyed = Math.Min(plannedTotal, skippedAlreadyDone + okCount + emptyCount);

            var row = new SurveyWorldRow(
                DateTime.UtcNow,
                worldId,
                worldName,
                runIsProxy ? 0 : runContentId,
                list?.SourceKey ?? string.Empty,
                plannedTotal,
                surveyed,
                queueIndex >= ownQueued);

            // 🔴 全市場與代掃的進度都不進這台的世界進度檔（那是「我在賣的東西」的進度）；各自存在 Link.Progress。
            //    全市場的不送回主機：主機的世界進度講的是主機自己的清單。
            if (runIsFull)
            {
                Link.Progress.Record(SurveyRoundProgress.ModeFull, string.Empty, row with { SourceKey = "full-market" });
                return;
            }

            if (runIsProxy)
            {
                remoteRoundWorlds[worldId] = row;
                Link.NoteProxyWorld(row);
                Link.Progress.Record(SurveyRoundProgress.ModeProxy, remoteListKey, row);
                return;
            }

            PriceSurveyWorldLog.Record(row);
        }

        /// <param name="reason">給使用者看的收場原因（已在地化）。</param>
        /// <param name="unsupported">true＝這一輪看起來是「這個情境根本送不出查詢」。</param>
        /// <param name="completed">
        /// true＝清單整份掃完才收的。🔴 <b>只有這條路徑會通知塔塔露</b>：使用者按停、讓路退讓、
        /// 第一件連續沒回應而放棄、清單建不起來，一律用預設的 false。
        /// </param>
        private void Finish(string reason, bool unsupported, bool completed = false)
        {
            var elapsed = runStartedAt == DateTime.MinValue ? 0 : (DateTime.UtcNow - runStartedAt).TotalSeconds;
            var wasRunning = State is SurveyState.Running or SurveyState.Preparing or SurveyState.Paused;

            // 🔴 IPC 的實作跑在呼叫端的執行緒上。Finish 的每一個呼叫點都在 OnFrameworkUpdate
            //    的鏈上（framework 執行緒），所以這裡直接打過去就好，不必 marshal。
            //    對方沒裝／開關關著時這整條是安靜的 no-op，回 false。
            var praised = completed && wasRunning && TataruPraiseIPC.TryPraiseSurveyDone("跨世界價格巡檢完成");

            // 剛掃完的資料就是最新的，這時候把「待處理」清單重算一次。
            // 🔴 純計算：不改任何價格、不下架任何東西、不多送一次市場查詢（見
            //    PendingActionsBuilder 的類別註解）。與上面那個通知共用同一道
            //    「整份掃到最後才算數」的閘門——半份資料算出來的清單會誤導人。
            if (completed && wasRunning && conf.PendingRecomputeAfterSurvey && !runIsProxy)
                gui.Pending?.RequestRecompute("survey finished");

            if (wasRunning)
                Log.Information(
                    $"[Marketbuddy] 巡檢結束（{reason}）{(runIsFull ? "［全市場］" : runIsProxy ? "［代掃］" : string.Empty)}：世界 {worldName}({worldId})，" +
                    $"處理 {queueIndex}/{itemQueue.Count} 件，記錄 {recordedRows} 列，" +
                    $"被拒補問 {(retryPassStart >= 0 ? itemQueue.Count - retryPassStart : 0)} 件、補到 {retryRecovered} 件，" +
                    $"採購清單 {shoppingRecordedRows} 列（多查 {shoppingExtraQueued} 件），" +
                    $"ok={okCount} empty={emptyCount} refused={refusedCount} timeout={timeoutCount} cache={cacheCount}，" +
                    $"耗時 {elapsed:F0} 秒，閘門 {MarketRequestGate.IntervalMs} ms，已通知塔塔露={praised}。");

            MarketRequestGate.LogSummary("price survey finished");
            LastRunLookedUnsupported = unsupported;
            StatusText = itemQueue.Count > 0
                ? "?? (?? / ?? item(s), ?? row(s) recorded)".Loc(reason, queueIndex, itemQueue.Count, recordedRows)
                : reason;

            // 🔑 這一輪的進度要在 ResetRun 之前記下來（那裡會把狀態收乾淨）。
            if (wasRunning)
            {
                NoteWorldProgress();
                RunSerial++;
            }

            // 🔴 自動續跑的分岔就在這裡，而且<b>只有兩條路會往下一個世界走</b>：
            //    ①completed＝這個世界的清單整份掃到最後
            //    ②nothingLeftOnThisWorld＝該問的都在保留時間內問過了（空佇列，不是失敗）
            //    其餘一律當場解除武裝：逾時、使用者按停、離開遊戲世界、世界被動改變、
            //    讓路給重掛／下架、清單建不起來、篩選之後什麼都不剩。
            if (tourArmed)
            {
                if ((completed && wasRunning) || nothingLeftOnThisWorld)
                {
                    tourAdvancePending = true;
                    tourPhase = TourPhase.Scanning;
                    Log.Information(
                        $"[Marketbuddy] 巡檢自動續跑：{worldName}({worldId}) 收場（{reason}），" +
                        $"整份掃完={completed}，沒有需要掃的={nothingLeftOnThisWorld}，接著去挑資料最舊的世界。");
                }
                else
                {
                    DisarmTour(reason);
                }
            }

            ResetRun();
        }

        private void ResetRun()
        {
            State = SurveyState.Idle;
            prepareTask = null;
            currentItemId = 0;
            nothingLeftOnThisWorld = false;
            PauseReason = string.Empty;
            pauseRequested = null;
            resumeRequested = false;
            resumeArmsProxyTour = false;

            // 這一輪結束了，進行中那一件的狀態與探針槽一起清掉。
            ClearInFlight();
        }

        private static int RetryBackoffFor(int attemptNumber)
            => Math.Min(RetryBackoffBaseMs * attemptNumber, RetryBackoffCapMs);

        // =====================================================================
        //  市場封包（形狀比照 BatchReprice；只收自己正在等的那一件）
        // =====================================================================

        private void OnOfferingsReceived(IMarketBoardCurrentOfferings offerings)
        {
            if (!offeringsPending)
                return;

            var listings = offerings.ItemListings;
            if (listings.Count > 0)
            {
                if (offerings.RequestId == lastAcceptedRequestId)
                    return;
                if (listings[0].ItemId != pendingItemId)
                    return;
            }

            lastAcceptedRequestId = offerings.RequestId;
            captured.Clear();
            foreach (var listing in listings)
                captured.Add((listing.PricePerUnit, listing.IsHq, listing.RetainerId, listing.ItemQuantity));

            offeringsPending = false;
            offeringsReceived = true;
        }

        private void OnHistoryReceived(IMarketBoardHistory history)
        {
            if (history.ItemId != pendingItemId || phase != ItemPhase.Wait || State != SurveyState.Running)
                return;

            // 成交紀錄可能比掛單晚一點到：掛單收到、這一件還沒寫進記錄之前到的都收（同一次查詢的同一頁）。
            if (offeringsPending || offeringsReceived)
            {
                capturedSales.Clear();
                foreach (var sale in history.HistoryListings)
                    capturedSales.Add((sale.SalePrice, sale.IsHq, sale.PurchaseTime));
                salesSeen = true;
            }

            if (!offeringsPending)
                return;
            historySeen = true;
            historySeenAt = DateTime.UtcNow;
        }

        private static InfoProxyItemSearch* GetItemSearchProxy()
        {
            var infoModule = InfoModule.Instance();
            return infoModule == null
                ? null
                : (InfoProxyItemSearch*)infoModule->GetInfoProxyById(InfoProxyId.ItemSearch);
        }

        /// <summary>準備階段在執行緒池上算出來的三份東西。</summary>
        /// <param name="ShoppingHistory">
        /// 採購清單的歷史行情；沒開那個功能時是空清單（那時候完全不讀那個檔）。
        /// </param>
        /// <param name="ProxyAnswered">代掃：這個世界保留時間內兩台合起來問過的道具；不是代掃時 null。</param>
        /// <param name="FullPlan">全市場掃描：這個世界的待掃清單（舊的在前）；不是全市場時 null。</param>
        private readonly record struct PrepareResult(
            PriceSurveyItemList? CsvList,
            List<PriceSurveyRow> History,
            List<ShoppingSurveyRow> ShoppingHistory,
            HashSet<uint>? ProxyAnswered,
            WorldPlan? FullPlan);
    }
}
