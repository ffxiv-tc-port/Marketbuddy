using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Networking.Http;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using static Marketbuddy.Common.Dalamud;

namespace Marketbuddy
{
    /// <summary>
    /// 一件道具的「歷史最近賣出價」目前是什麼狀態。
    /// 🔴 <see cref="Unknown"/> 刻意給明確的 0：沒有零值的列舉會讓 <c>default</c> 落在一個
    /// 無效值上，而那種壞法是靜默的。
    /// 🔑 「查不到」（<see cref="NoData"/>）與「查詢中」（<see cref="Loading"/>）是<b>兩件事</b>，
    /// 而且兩個都必須在畫面上分得出來。把任何一種畫成 0 或空白會被讀成「這件賣過 0 gil」。
    /// </summary>
    internal enum LastSoldState
    {
        /// <summary>還沒有問過。</summary>
        Unknown = 0,

        /// <summary>已排進佇列或請求已送出，還在等答覆。</summary>
        Loading = 1,

        /// <summary>問到了，而且至少有一種品質有成交紀錄。</summary>
        Ready = 2,

        /// <summary>問到了，但 Universalis 手上沒有這件的成交紀錄。</summary>
        NoData = 3,

        /// <summary>問失敗（連線、逾時、伺服器錯誤）。與 <see cref="NoData"/> 不同，這是暫時的。</summary>
        Failed = 4,
    }

    /// <summary>
    /// 一筆「最近一次賣出」。
    /// </summary>
    /// <param name="UnitPrice">成交的單價（未扣稅，與遊戲市場板上顯示的掛售價同一個口徑）。</param>
    /// <param name="SoldAtUtc">成交時間；<see cref="DateTime.MinValue"/>＝時間戳不可用。</param>
    /// <param name="Hq">這筆成交是優質品還是普通品。</param>
    /// <param name="World">成交發生在哪個世界；空＝回應裡沒有帶世界。</param>
    internal readonly record struct LastSoldEntry(long UnitPrice, DateTime SoldAtUtc, bool Hq, string World);

    /// <summary>
    /// 一個「目前最低掛售價」的資料點。
    /// 🔑 這是 <c>struct?</c> 的形式在用：<b>沒有資料時是 null，不是 0</b>。
    /// </summary>
    /// <param name="UnitPrice">最低掛售單價（未扣稅）。</param>
    /// <param name="World">掛在哪個世界；空＝回應裡沒有帶世界。</param>
    internal readonly record struct MarketPricePoint(long UnitPrice, string World);

    /// <summary>
    /// 「歷史最近賣出價」的來源：Universalis 的 <c>aggregated</c> 端點，取<b>整個資料中心</b>的
    /// <c>recentPurchase</c>。
    /// 🔴 <b>範圍是「整個資料中心，但扣掉世界排除清單上的世界」</b>，不是整個資料中心。
    /// 執行緒：<see cref="Request"/>／<see cref="EnsureWorldNames"/> 只從 framework 執行緒呼叫
    /// （它們會讀遊戲資料表）；HTTP 與解析全在執行緒池上，<b>續行不會回到 framework 執行緒，
    /// 所以那一段不碰任何遊戲狀態</b>——世界名稱是在 framework 執行緒先建好的唯讀字典。
    /// </summary>
    internal static partial class LastSoldPriceSource
    {
        /// <summary>兩次 HTTP 請求之間的最小間隔。Universalis 是公開服務，不要打快。</summary>
        private const int MinRequestGapMs = 1200;

        /// <summary>
        /// 單一 HTTP 請求的時間預算。
        /// 這個值只管請求本身；呼叫端（重掛批次）另有自己的 25 秒等待上限。
        /// </summary>
        private const int RequestTimeoutSeconds = 30;

        /// <summary>問到答案的道具，這麼久之後才會再問一次。</summary>
        private const int FreshMinutes = 30;

        /// <summary>「Universalis 沒有這件的資料」也要記住一段時間，否則每一幀都會重問。</summary>
        private const int NoDataMinutes = 30;

        /// <summary>問失敗的道具比較快重試，但也不是立刻。</summary>
        private const int FailedMinutes = 2;

        /// <summary>
        /// 連續失敗之後的退避（毫秒）。
        /// 使用者看得到的差別只有「這段期間重掛照原本的市場比價進行」，那本來就是安全的退路。
        /// </summary>
        private const int FailureBackoffMs = 30000;

        /// <summary>
        /// 暫時性錯誤（408／429／5xx）之後重試一次的等待（毫秒）。
        /// 📌 Universalis 是免費的公開服務，偶發的 429／504／520 是常態不是故障。
        /// </summary>
        private const int TransientRetryDelayMs = 2000;

        /// <summary>伺服器自己在 <c>Retry-After</c> 裡建議的等待，最多採信到這麼久。</summary>
        private const int MaxRetryAfterSeconds = 30;

        /// <summary>
        /// v3 補查一次同時打幾件。
        /// v3 是「一件一個請求」，所以這是唯一會扇出的地方；照 PriceInsight 實測可行的 3。
        /// </summary>
        private const int FallbackChunkSize = 3;

        /// <summary>Universalis 自己回報的資料中心組成表要快取多久（小時）。</summary>
        private const int DataCentersCacheHours = 12;

        /// <summary>
        /// 回應內容（解壓後）上限。正常一批遠小於 1 MB，接近這個量的不會是價格資料；
        /// 超過時 GetAsync 擲 <see cref="HttpRequestError.ConfigurationLimitExceeded"/>，記一行 Warning、放棄這次回應、不重試。
        /// </summary>
        private const long MaxResponseBytes = 8 * 1024 * 1024;

        private sealed class ItemEntry
        {
            public required LastSoldState State;
            public LastSoldEntry? Nq;
            public LastSoldEntry? Hq;

            /// <summary>目前本世界的最低掛售價（依品質分開）。null＝沒有資料，<b>不是 0</b>。</summary>
            public MarketPricePoint? MinWorldNq;

            public MarketPricePoint? MinWorldHq;

            /// <summary>目前整個資料中心的最低掛售價（依品質分開）。null＝沒有資料。</summary>
            public MarketPricePoint? MinDcNq;

            public MarketPricePoint? MinDcHq;

            /// <summary>
            /// 普通品<b>有</b>成交紀錄，但可以用的那幾筆全部落在被排除的世界上。
            /// 🔑 與「從來沒賣過」必須分得出來：兩者都不定價，但原因不同，
            /// 而只有知道原因的使用者才決定得了要不要把那個世界勾回來。
            /// </summary>
            public bool ExcludedNq;

            /// <summary>優質品同上。</summary>
            public bool ExcludedHq;

            /// <summary>
            /// 這筆答案是照哪一版排除清單算出來的
            /// （<see cref="ExclusionSnapshot.Revision"/>）。
            /// 🔴 在解析時過濾等於<b>把過濾結果寫進快取</b>，所以少了這個版號，
            /// 使用者把一個世界勾回來之後拿到的還是舊的過濾結果——而且完全無聲。
            /// </summary>
            public int ExclusionRevision;

            /// <summary>近期成交共識價（扣掉排除清單上的世界）；null＝這一輪沒查到。</summary>
            public RecentSales? Sales;

            /// <summary>資料中心別的世界現在的掛單；null＝這一輪沒查到。內容見 <see cref="DcListings"/>。</summary>
            public DcListings? Dc;

            public DateTime StampUtc;
        }

        /// <summary>一件道具的近期成交共識價：依品質分開，以及兩種品質合併算的一份。</summary>
        internal sealed record RecentSales(ConsensusResult Nq, ConsensusResult Hq, ConsensusResult Any);

        /// <summary>
        /// 資料中心<b>別的世界</b>現在的掛單（未稅單價、依品質分開、由低到高）。
        /// 🔴 已經扣掉掛售所在的世界（那是自己的板，L 已經看過）與排除清單上的世界，只留窗內有人看過的。
        /// </summary>
        internal sealed record DcListings(long[] NqPrices, uint[] NqWorlds, long[] HqPrices, uint[] HqWorlds);

        /// <summary>近期成交與別的世界掛單要不要查、怎麼算；換規則＝整份快取作廢。</summary>
        /// <param name="Want">要不要查（異常價保護用成交紀錄判，或新上架退路開著）。</param>
        internal sealed record HistoryRule(bool Want, int WindowDays, int Entries, int Ratio);

        /// <summary>
        /// 排除清單的一份不可變快照。
        /// 🔴 <see cref="Configuration.PriceSurveyExcludedWorlds"/> 是一個裸
        /// <c>List&lt;uint&gt;</c>，勾選框在<b>繪製執行緒</b>上改它，而這裡的解析跑在
        /// 執行緒池上 ⇒ <b>絕不</b>從背景執行緒直接讀那個 List。作法與待處理清單重算
        /// （<c>PendingActionsBuilder</c>）同一個形狀：在 framework 執行緒當場拍一份快照，
        /// 之後全程只讀快照。
        /// </summary>
        internal sealed class ExclusionSnapshot(
            int configRevision, uint sellingWorldId, IReadOnlySet<uint> worlds)
        {
            private static int stampCounter;

            /// <summary>
            /// 這份快照的編號。🔴 <b>設定的版號或掛售所在的世界任一變了就是新的一號</b>，
            /// 所以快取裡的答案只要編號對不上就一律作廢重問。
            /// ⚠️ 這<b>不是</b> <see cref="Configuration.WorldExclusionRevision"/>：換成一個
            /// 家世界不同的角色時那個版號不會動，但「該扣掉哪個世界」變了——只比版號會拿到
            /// 一份對不上的舊答案，而那種壞法是靜默的。
            /// </summary>
            public int Revision { get; } = Interlocked.Increment(ref stampCounter);

            /// <summary>拍這份快照時設定裡的版號（只拿來判斷要不要重拍，以及寫 log）。</summary>
            public int ConfigRevision { get; } = configRevision;

            /// <summary>
            /// 拍這份快照時掛售發生在哪個世界（已經從 <see cref="Worlds"/> 裡扣掉了）。
            /// 0＝當時還沒登入，那一份什麼都沒扣。
            /// </summary>
            public uint SellingWorldId { get; } = sellingWorldId;

            private IReadOnlySet<uint> Worlds { get; } = worlds;

            /// <summary>排除清單是空的（＝這次不做任何過濾）。</summary>
            public bool IsEmpty => Worlds.Count == 0;

            /// <summary>0＝不知道是哪個世界；<b>不知道一律當成沒被排除</b>。</summary>
            public bool IsExcluded(uint worldId) => worldId != 0 && Worlds.Contains(worldId);
        }

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true,
        };

        /// <summary>除了目前世界之外，最多留幾個世界查過的答案（台服 8 個世界，加上目前那個剛好全留）。</summary>
        private const int MaxRetainedWorlds = 7;

        /// <summary>
        /// 每個世界各一份「道具 id → 目前知道的事」。換世界時收起來、換回來拿回同一份（過期與還在查的先篩掉）。
        /// 🔴 本世界最低價與資料中心的答案都綁在查詢的那個世界上：查詢結果一律寫回<b>發出查詢時</b>那個世界的份，不寫目前那份。
        /// </summary>
        private static readonly WorldCacheShelf<ItemEntry> Shelf = new(MaxRetainedWorlds);

        /// <summary>目前世界那一份。項目發布之後不再修改，換值一律整個換掉一個新實例。</summary>
        private static ConcurrentDictionary<uint, ItemEntry> Cache => Shelf.Current;

        /// <summary>拍過的排除清單快照（同一個版號、同一個掛售世界拿回同一個，換角色再換回來時快取裡的答案仍算數）。只在 framework 執行緒上碰。</summary>
        private static readonly SnapshotBook<ExclusionSnapshot> Snapshots = new();

        /// <summary>
        /// 目前生效的排除清單快照。
        /// 🔴 初始版號刻意是 <c>-1</c>（<see cref="Configuration.WorldExclusionRevision"/> 最小是 0）：
        /// 這樣第一次 <see cref="Request"/> 一定會去同步一次。寫成 0 會把「還沒問過設定」
        /// 誤當成「清單是空的」——而使用者的清單在版號 0 的時候就可能已經有內容了。
        /// </summary>
        private static volatile ExclusionSnapshot exclusion = new(-1, 0, new HashSet<uint>());

        /// <summary>🔴 只在持有這把鎖時碰 <see cref="Queue"/>／<see cref="queueWorldId"/>。鎖內不做 I/O、不寫 log、不碰 ImGui。</summary>
        private static readonly object Gate = new();

        /// <summary>每批大小（背景 60 件、使用者正在等的 20 件）與先後見 <see cref="LastSoldRequestQueue"/>。</summary>
        private static readonly LastSoldRequestQueue Queue = new();

        private static uint queueWorldId;

        /// <summary>
        /// 這一輪要不要順便查近期成交與別的世界掛單、怎麼算（<see cref="Request"/> 在 framework 執行緒上照設定寫入）。
        /// 📌 規則一變就整份快取作廢：留著的答案是照舊規則算的，等 TTL 到期才補會讓設定看起來沒作用。
        /// </summary>
        private static volatile HistoryRule historyRule = new(false, 30, 20, 5);

        /// <summary>每件道具最多取幾筆成交（Universalis 由新到舊回傳）。</summary>
        private const int MedianEntriesPerItem = 200;

        /// <summary>
        /// 近期成交、別的世界掛單各自那一次 GET 的時間上限（含重試）。🔴 它們排在最近成交價查詢前面，而重掛每一格最多只等 25 秒
        /// 最近成交價——慢的這兩條不能把那一條也拖成逾時。
        /// </summary>
        private const int MedianTimeoutSeconds = 8;

        /// <summary>每件道具最多取幾筆別的世界的掛單（Universalis 由便宜到貴回傳）。</summary>
        private const int DcListingsPerItem = 50;

        private static int medianFailureLogged;

        private static int dcListingFailureLogged;

        /// <summary>單一飛行閘：0＝沒有 pump 在跑。</summary>
        private static int pumping;

        private static long lastRequestTicks;
        private static long backoffUntilTicks;

        private static HttpClient? http;
        private static HappyEyeballsCallback? eyeballs;
        private static CancellationTokenSource? cts;

        /// <summary>
        /// 世界 id → 名稱。<b>在 framework 執行緒建好</b>之後只讀，供解析用。
        /// <c>volatile</c>：寫在 framework 執行緒、讀在執行緒池，發布之後內容不再改動。
        /// </summary>
        private static volatile IReadOnlyDictionary<uint, string> worldNames = new Dictionary<uint, string>();

        private static int failureLogged;

        private static int overviewFailureLogged;

        /// <summary>成功路徑只在第一次報告一行，之後安靜。</summary>
        private static int successLogged;

        /// <summary>
        /// Universalis 不認得的世界 id。
        /// 📌 台服的 <c>World</c> 資料表裡混著測試世界與已退役世界，而<b>台服每一個世界的
        /// <c>IsPublic</c> 都是 false</b>（活的那八個也是），所以那個旗標當不了過濾條件。
        /// ⇒ 只有 Universalis 自己答得出來，記住它拒絕過的世界就不要再問。
        /// 刻意只活在這一次遊戲期間、不落地：重載會重新探一次，一次連線異常不會永久註銷一個
        /// 真的存在的世界。
        /// </summary>
        private static readonly ConcurrentDictionary<uint, byte> UnknownWorlds = new();

        private static readonly SemaphoreSlim DataCentersGate = new(1, 1);

        private static uint[]? dcWorlds;

        /// <summary>Universalis 對這個資料中心的稱呼（歷史端點要用它）；空＝還沒問到。</summary>
        private static volatile string dcName = string.Empty;

        private static uint dcWorldsForWorld;

        private static DateTime dcWorldsExpiryUtc = DateTime.MinValue;

        /// <summary>每小時一行 Information 的請求彙總（最近成交價與看盤共用這一份）。</summary>
        private static readonly UniversalisRequestStats Stats = new("[Marketbuddy]", Environment.TickCount64);

        /// <summary>🔴 同一插件的 Framework.Update 共用一個 try/catch：這裡自己吞掉，不能讓後面的處理常式那一幀被跳過。</summary>
        private static void OnStatsTick(IFramework framework)
        {
            try
            {
                if (Stats.TryFlush(Environment.TickCount64) is { } summary)
                    Log.Information(summary);
            }
            catch
            {
                // 只是診斷。
            }
        }

        internal static void Init()
        {
            if (http != null)
                return;

            eyeballs = new HappyEyeballsCallback();
            http = new HttpClient(new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                ConnectCallback = eyeballs.ConnectCallback,
            })
            {
                Timeout = TimeSpan.FromSeconds(RequestTimeoutSeconds),
                // 必須在第一次請求前設定（送過請求後再設會擲 InvalidOperationException）。
                MaxResponseContentBufferSize = MaxResponseBytes,
            };
            http.DefaultRequestHeaders.UserAgent.ParseAdd(
                $"Marketbuddy/{Assembly.GetExecutingAssembly().GetName().Version}");
            cts = new CancellationTokenSource();
            hub = TcUniversalisHubClient.Create(PluginInterface, "Marketbuddy", msg => Log.Information(msg));
            sharedTable = TcUniversalisHubPeek.Create(PluginInterface, "Marketbuddy", msg => Log.Information(msg));

            // 一次性的「只講一次」旗標在這裡歸零，重新載入外掛就會再報告一次第一筆成功。
            Volatile.Write(ref failureLogged, 0);
            Volatile.Write(ref overviewFailureLogged, 0);
            Volatile.Write(ref successLogged, 0);
            Volatile.Write(ref medianFailureLogged, 0);
            Volatile.Write(ref dcListingFailureLogged, 0);
            Volatile.Write(ref watchFailureLogged, 0);
            Volatile.Write(ref watchSuccessLogged, 0);

            Stats.Reset(Environment.TickCount64);
            Framework.Update += OnStatsTick;
        }

        internal static void Shutdown()
        {
            Framework.Update -= OnStatsTick;
            // 卸載時補寫未滿一小時的部分（標「近 N 分」）。
            if (Stats.TryFlush(Environment.TickCount64, force: true) is { } summary)
                Log.Information(summary);

            try
            {
                cts?.Cancel();
            }
            catch
            {
                // 取消失敗不能擋住後面的釋放。
            }

            var client = http;
            http = null;
            hub = null;
            sharedTable = null;
            client?.Dispose();
            eyeballs?.Dispose();
            eyeballs = null;
            cts?.Dispose();
            cts = null;

            lock (Gate)
            {
                Queue.Clear();
                WatchQueue.Clear();
            }

            Shelf.Clear();
            WatchCache.Clear();
            UnknownWorlds.Clear();
            dcWorlds = null;
            dcWorldsForWorld = 0;
            dcWorldsExpiryUtc = DateTime.MinValue;
        }

        /// <summary>
        /// 世界 id → 名稱的對照表。
        /// 🔴 只從 framework 執行緒呼叫：它會讀遊戲的資料表。建好之後執行緒池那一側只讀。
        /// </summary>
        private static void EnsureWorldNames()
        {
            if (worldNames.Count > 0)
                return;

            var map = new Dictionary<uint, string>();
            foreach (var world in DataManager.GetExcelSheet<World>())
            {
                var name = world.Name.ExtractText();
                if (name.Length > 0)
                    map[world.RowId] = name;
            }

            worldNames = map;
        }

        /// <summary>
        /// 把排除清單同步成一份新快照（版號沒變就沿用舊的那一份，不重新配置）。
        /// 🔴 只從 framework 執行緒呼叫：它會讀設定裡那個裸 <c>List</c>。
        /// </summary>
        private static ExclusionSnapshot SyncExclusions()
        {
            var current = exclusion;
            var conf = Configuration.GetOrLoad();

            // 🔴 兩個條件都要成立才可以沿用舊快照：設定版號沒變，但換成一個家世界不同的
            //    角色時「該扣掉哪個世界」就變了。只比版號會拿到一份對不上的清單，
            //    而失敗形式是靜默的——價格照算，只是多算或少算了一個世界。
            var selling = Configuration.SellingWorldId();
            if (current.ConfigRevision == conf.WorldExclusionRevision &&
                current.SellingWorldId == selling)
                return current;

            if (Snapshots.TryGet(conf, conf.WorldExclusionRevision, selling, out var kept))
            {
                exclusion = kept;
                return kept;
            }

            // 🔴 清單一律走這條唯一實作點拿：掛售發生的那個世界永遠不在裡面。
            //    id 用上面讀好的那一個，不讓它自己再讀一次——兩次讀到不同答案時
            //    會產生「清單扣掉 A、快照卻說扣掉 B」那種自相矛盾的組合。
            var worlds = conf.BuildPricingExclusions(selling);
            var next = new ExclusionSnapshot(conf.WorldExclusionRevision, selling, worlds);
            exclusion = next;
            Snapshots.Add(conf, conf.WorldExclusionRevision, selling, next);

            // 要使用者回報的診斷一律寫 Information。
            var names = worlds.Count == 0
                ? "（空）"
                : string.Join("、", worlds.Select(x =>
                    worldNames.TryGetValue(x, out var n) ? $"{n}({x})" : x.ToString()));
            Log.Information(
                $"[Marketbuddy] 歷史賣出價：套用世界排除清單（第 {next.ConfigRevision} 版，{worlds.Count} 個）：{names}。" +
                "這些世界的成交紀錄不會被拿來當「最近成交價重掛」的價格；" +
                "已經查到的答案會照新清單重新查一次。");
            if (selling != 0 && conf.IsWorldExcluded(selling))
            {
                var sellingLabel = worldNames.TryGetValue(selling, out var sellingName)
                    ? $"{sellingName}({selling})"
                    : selling.ToString();
                Log.Information(
                    $"[Marketbuddy] 歷史賣出價：掛售所在的世界（{sellingLabel}）在排除清單上，" +
                    "但定價一律不排除它——那是你自己要定價的那一個市場。" +
                    "勾選仍然會讓它從換世界選單、自動續跑、掃描與比價／採購兩張表上消失。");
            }

            return next;
        }

        /// <summary>
        /// 這件道具目前是什麼狀態。任何執行緒都可以呼叫。
        /// 🔴 照<b>舊版</b>排除清單算出來的答案一律回 <see cref="LastSoldState.Unknown"/>。
        /// 那不是「沒有資料」：呼叫端看到 Unknown 會自己補排一次查詢，所以這條路的語意是
        /// 「重新問一次」，而落在中間的那幾幀畫面上顯示的是「查詢中」而不是某個舊價。
        /// </summary>
        internal static LastSoldState StateOf(uint itemId)
            => Cache.TryGetValue(itemId, out var entry) && entry.ExclusionRevision == exclusion.Revision
                ? entry.State
                : LastSoldState.Unknown;

        /// <summary>
        /// 取這件道具的「歷史最近賣出價」。
        /// </summary>
        /// <param name="hq">這一格掛的是優質品嗎。</param>
        /// <param name="ignoreQuality">
        /// true＝忽略優質狀態，把同一個 itemId 的優質與普通成交<b>視為同一件道具</b>，
        /// 取<b>時間最近</b>的那一筆（那才符合「最近賣出價」的字面）。
        /// </param>
        internal static bool TryGet(uint itemId, bool hq, bool ignoreQuality, out LastSoldEntry entry)
        {
            entry = default;
            if (!Cache.TryGetValue(itemId, out var item) || item.State != LastSoldState.Ready ||
                item.ExclusionRevision != exclusion.Revision)
                return false;

            var mine = hq ? item.Hq : item.Nq;
            if (!ignoreQuality)
            {
                if (mine == null)
                    return false;
                entry = mine.Value;
                return true;
            }

            var other = hq ? item.Nq : item.Hq;
            if (mine == null && other == null)
                return false;
            if (mine == null)
            {
                entry = other!.Value;
                return true;
            }

            if (other == null)
            {
                entry = mine.Value;
                return true;
            }

            entry = other.Value.SoldAtUtc > mine.Value.SoldAtUtc ? other.Value : mine.Value;
            return true;
        }

        /// <summary>
        /// 這件道具「<b>有</b>成交紀錄，但能用的那幾筆全部來自被排除的世界」嗎。
        /// 🔑 存在的理由只有一個：它與「從來沒賣過」<b>必須在畫面上分得出來</b>。
        /// 兩者的處置相同（都不定價、落回原本的市場比價），但原因完全不同——
        /// 前者只要把那個世界勾回來就有價格了，後者勾什麼都沒用。
        /// </summary>
        internal static bool IsSaleExcluded(uint itemId, bool hq, bool ignoreQuality)
        {
            if (!Cache.TryGetValue(itemId, out var item) ||
                item.ExclusionRevision != exclusion.Revision)
                return false;

            var mine = hq ? item.ExcludedHq : item.ExcludedNq;
            if (!ignoreQuality)
                return mine;

            return mine || (hq ? item.ExcludedNq : item.ExcludedHq);
        }

        /// <summary>這一份答案還算數（照現行排除清單算的、已經問完）時的近期成交資料；否則 null。</summary>
        private static ItemEntry? Settled(uint itemId)
            => Cache.TryGetValue(itemId, out var item) && item.ExclusionRevision == exclusion.Revision &&
               item.State is LastSoldState.Ready or LastSoldState.NoData
                ? item
                : null;

        /// <summary>
        /// 這件道具這個品質的近期成交共識價（資料中心、扣掉排除清單上的世界、窗與筆數照設定）。
        /// 🔴 沒查到或筆數不足一律回 <see cref="ConsensusResult.None"/>，<b>價格不回 0</b>。
        /// </summary>
        internal static ConsensusResult ConsensusOf(uint itemId, bool hq)
        {
            var sales = Settled(itemId)?.Sales;
            return sales == null ? ConsensusResult.None : hq ? sales.Hq : sales.Nq;
        }

        /// <summary>
        /// 新上架退路用的共識價：先看這個品質；不夠而且 <paramref name="allowMixed"/>（使用者開了「忽略優質狀態」）時改用兩種品質合併算的那一份。
        /// </summary>
        internal static ConsensusResult FallbackConsensusOf(uint itemId, bool hq, bool allowMixed, out bool mixed)
        {
            mixed = false;
            var sales = Settled(itemId)?.Sales;
            if (sales == null)
                return ConsensusResult.None;
            var own = hq ? sales.Hq : sales.Nq;
            if (own.IsKnown || !allowMixed || !sales.Any.IsKnown)
                return own;
            mixed = true;
            return sales.Any;
        }

        /// <summary>同 <see cref="ConsensusOf"/> 的價格，查不到回 -1。給異常價判定當「近期成交基準」。</summary>
        internal static long SaleConsensusOrUnknown(uint itemId, bool hq)
        {
            var consensus = ConsensusOf(itemId, hq);
            return consensus.IsKnown ? consensus.Price : -1;
        }

        /// <summary>
        /// 把這件道具這個品質「別的世界現在的掛單」抄進 <paramref name="prices"/>／<paramref name="worlds"/>（由低到高），回傳筆數。
        /// 沒查到回 0。任何執行緒都可以呼叫（快取是不可變實例）。
        /// </summary>
        internal static int CopyDcListings(uint itemId, bool hq, Span<long> prices, Span<uint> worlds)
        {
            var dc = Settled(itemId)?.Dc;
            if (dc == null)
                return 0;
            var source = hq ? dc.HqPrices : dc.NqPrices;
            var sourceWorlds = hq ? dc.HqWorlds : dc.NqWorlds;
            var n = Math.Min(Math.Min(source.Length, prices.Length), worlds.Length);
            source.AsSpan(0, n).CopyTo(prices);
            sourceWorlds.AsSpan(0, n).CopyTo(worlds);
            return n;
        }

        /// <summary>目前資料中心的世界（Universalis 回報的）；還沒問到時空的。給巡檢記錄那一半的退路資料用。</summary>
        internal static uint[] DataCenterWorlds => dcWorlds ?? [];

        /// <summary>現行排除清單快照：掛售所在的世界（0＝不知道）。</summary>
        internal static uint SellingWorldId => exclusion.SellingWorldId;

        /// <summary>現行排除清單快照裡這個世界有沒有被排除（掛售所在的世界永遠不在裡面）。</summary>
        internal static bool IsWorldExcluded(uint worldId) => exclusion.IsExcluded(worldId);

        /// <summary>🔴 只從 framework 執行緒呼叫（讀設定）。</summary>
        private static HistoryRule ReadHistoryRule()
        {
            var conf = Configuration.GetOrLoad();
            var want = (conf.AnomalyGuardEnabled && conf.AnomalyGuardUseSaleHistory) || conf.NewListingFallbackEnabled;
            return new HistoryRule(want, conf.PriceConsensusWindowDays, conf.PriceConsensusEntries, conf.AnomalyGuardRatio);
        }

        /// <summary>
        /// 這件道具目前的最低掛售價：本世界一個、整個資料中心一個。
        /// 🔴 兩個都是 <c>MarketPricePoint?</c>：<b>「查不到」是 null，不會是 0</b>。
        /// ⚠️ 這裡<b>一律照這一格自己的品質</b>取，不受「忽略優質狀態」影響：
        /// 那個選項的用途是找「最近賣出價」，而拿自己的優質品去跟普通品的最低價比是錯的比較。
        /// 📌 <b>這兩個值刻意不套世界排除清單</b>，而且也不受清單版號影響。
        /// </summary>
        internal static bool TryGetMinPrices(uint itemId, bool hq,
            out MarketPricePoint? world, out MarketPricePoint? datacenter)
        {
            world = null;
            datacenter = null;
            if (!Cache.TryGetValue(itemId, out var item) || item.State != LastSoldState.Ready)
                return false;

            world = hq ? item.MinWorldHq : item.MinWorldNq;
            datacenter = hq ? item.MinDcHq : item.MinDcNq;
            return world != null || datacenter != null;
        }

        /// <summary>
        /// 無條件捨去到百位。
        /// 🔴 <b>全程整數運算</b>（<c>p / 100 * 100</c>）：浮點數在邊界值上會給錯答案，
        /// 而價格是錢。
        /// 捨去之後小於 100 就用 100——絕不掛出 0 gil。上限夾在
        /// <see cref="Configuration.MAX_PRICE"/>。
        /// </summary>
        internal static uint RoundDownToHundred(long unitPrice)
        {
            var floored = unitPrice <= 0 ? 0L : unitPrice / 100L * 100L;
            if (floored < 100L)
                floored = 100L;
            if (floored > Configuration.MAX_PRICE)
                floored = Configuration.MAX_PRICE;
            return (uint)floored;
        }

        /// <summary>
        /// 把這些道具排進查詢佇列（已經有夠新的答案就跳過）。
        /// 🔴 只從 framework 執行緒呼叫。
        /// </summary>
        /// <param name="worldId">目前所在世界的 id；0＝還沒登入，直接不做事。</param>
        /// <param name="urgent">
        /// 使用者按了重掛／上架、正在等這幾件的答案：照 <paramref name="itemIds"/> 的順序排在背景預取前面，每批最多 20 件。
        /// </param>
        internal static void Request(uint worldId, IReadOnlyCollection<uint> itemIds, bool urgent = false)
        {
            if (http == null || worldId == 0 || itemIds.Count == 0)
                return;

            EnsureWorldNames();
            var snapshot = SyncExclusions();

            var rule = ReadHistoryRule();
            if (rule != historyRule)
            {
                historyRule = rule;
                // 留著的答案（每個世界的）都是照舊規則算的。
                Shelf.Clear();
                lock (Gate)
                {
                    Queue.Clear();
                }
            }

            if (worldId != Shelf.CurrentWorld)
            {
                // 佇列只認一個世界，排著的那幾件丟掉；它們的「查詢中」也一起篩掉，換回來時才會重排。
                var switchedAt = DateTime.UtcNow;
                Shelf.Switch(worldId, entry => IsReusable(entry, switchedAt));
                lock (Gate)
                {
                    Queue.Clear();
                }
            }

            if (UnknownWorlds.ContainsKey(worldId))
            {
                // Universalis 不認得這個世界，問了只會再拿一次 404。直接標成「沒有資料」，
                // 讓呼叫端立刻落回它原本的定價方式——標成「查詢中」會讓每一格白等 25 秒逾時。
                Mark(worldId, itemIds.Where(x => x != 0), LastSoldState.NoData);
                return;
            }

            var now = DateTime.UtcNow;
            var added = false;
            lock (Gate)
            {
                queueWorldId = worldId;
                foreach (var itemId in itemIds)
                {
                    if (itemId == 0)
                        continue;

                    // 🔴 排除清單改過之後，照舊清單過濾出來的答案一律作廢重問。
                    //    不重問的話它會在快取裡放到 TTL 到期（最長 30 分鐘），
                    //    使用者把一個世界勾回來卻要等半小時才看得到變化。
                    if (Cache.TryGetValue(itemId, out var existing) &&
                        existing.ExclusionRevision == snapshot.Revision)
                    {
                        if (existing.State == LastSoldState.Loading)
                        {
                            // 背景已經排了、還沒送出的那幾件提到前面；已經送出的不動。
                            if (urgent)
                                Queue.Promote(itemId);
                            continue;
                        }

                        if (IsReusable(existing, now))
                            continue;
                    }

                    if (!Queue.Add(itemId, urgent))
                        continue;

                    // 一排進佇列就標成「查詢中」，畫面立刻分得出「還在問」與「問不到」。
                    Cache[itemId] = new ItemEntry
                    {
                        State = LastSoldState.Loading,
                        StampUtc = now,
                        ExclusionRevision = snapshot.Revision,
                    };
                    added = true;
                }
            }

            if (added)
                Kick();
        }

        private static void Kick()
        {
            if (Interlocked.CompareExchange(ref pumping, 1, 0) != 0)
                return;
            _ = Task.Run(PumpAsync);
        }

        private static async Task PumpAsync()
        {
            var token = cts?.Token ?? CancellationToken.None;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    uint worldId;
                    List<uint> batch;
                    var watch = false;
                    lock (Gate)
                    {
                        // 看盤查詢是使用者按了才排的，排在最近成交價後面：重掛每一格都在等那一條。
                        if (Queue.TakeBatch() is { } next)
                        {
                            worldId = queueWorldId;
                            batch = next;
                        }
                        else
                        {
                            var watchBatch = TakeWatchBatchLocked(out worldId);
                            if (watchBatch == null)
                                break;
                            batch = watchBatch;
                            watch = true;
                        }
                    }

                    try
                    {
                        var delay = DelayBeforeNextRequest();
                        if (delay > TimeSpan.Zero)
                            await Task.Delay(delay, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        if (watch)
                            MarkWatch(batch, worldId, LastSoldState.Failed);
                        else
                            Mark(worldId, batch, LastSoldState.Failed);
                        break;
                    }

                    // FetchAsync 自己吞掉所有例外，而且保證把 batch 裡的每一件都標上結果，
                    // 不然它們會永遠停在「查詢中」。
                    if (watch)
                        await FetchWatchAsync(worldId, batch, token).ConfigureAwait(false);
                    else
                        await FetchAsync(worldId, batch, token).ConfigureAwait(false);
                }
            }
            catch (Exception e)
            {
                Log.Information(e, "[Marketbuddy] 歷史賣出價：查詢迴圈意外結束。");
            }
            finally
            {
                Volatile.Write(ref pumping, 0);

                var again = false;
                lock (Gate)
                {
                    again = Queue.Count > 0 || WatchQueue.Count > 0;
                }

                if (again)
                    Kick();
            }
        }

        private static TimeSpan DelayBeforeNextRequest()
        {
            var now = DateTime.UtcNow;
            var wait = TimeSpan.Zero;

            var backoffUntil = new DateTime(Interlocked.Read(ref backoffUntilTicks), DateTimeKind.Utc);
            if (backoffUntil > now)
                wait = backoffUntil - now;

            var lastRequest = new DateTime(Interlocked.Read(ref lastRequestTicks), DateTimeKind.Utc);
            var gap = TimeSpan.FromMilliseconds(MinRequestGapMs) - (now - lastRequest);
            if (gap > wait)
                wait = gap;

            return wait;
        }

        /// <summary>🔴 保證不擲例外，而且 <paramref name="batch"/> 裡每一件都會被標上一個最終狀態。</summary>
        private static async Task FetchAsync(uint worldId, List<uint> batch, CancellationToken token)
        {
            var client = http;
            if (client == null)
            {
                Mark(worldId, batch, LastSoldState.Failed);
                return;
            }

            // 先問 TCToolbox 共用表（只讀表、不連網）：命中的不送 aggregated，整批命中就不送。
            var shared = PeekSharedTable(worldId, batch);
            var asked = shared == null ? batch : batch.Where(id => !shared.Served.Contains(id)).ToList();
            if (shared != null)
                Stats.PeekHit(shared.Served.Count, asked.Count == 0);
            var rule = historyRule;
            if (rule.Want || asked.Count > 0)
                Interlocked.Exchange(ref lastRequestTicks, DateTime.UtcNow.Ticks);
            Stats.Query(batch);

            // 🔴 整批只讀這一次 volatile：中途換快照會讓同一批裡的道具用不同版號過濾，
            //    而版號是寫進快取的，那會變成一批答案裡有些永遠被判成過期。
            var ex = exclusion;

            // 還沒寫進最終狀態的件；失敗時只標這些，已經從共用表寫好的不蓋掉。
            var pending = batch;

            try
            {
                var medians = rule.Want
                    ? await FetchRecentSalesAsync(client, worldId, batch, ex, rule, token).ConfigureAwait(false)
                    : null;
                var dc = rule.Want
                    ? await FetchDcListingsAsync(client, worldId, ItemsWithoutConsensus(batch, medians), ex, rule, token)
                        .ConfigureAwait(false)
                    : null;

                var unresolved = new HashSet<uint>();
                if (shared != null)
                {
                    StoreSharedHits(shared, worldId, ex, medians, dc, unresolved);
                    pending = batch.Where(id => !shared.Served.Contains(id) || shared.NotListed.Contains(id)).ToList();
                }

                if (asked.Count > 0)
                {
                    var url = "https://universalis.app/api/v2/aggregated/" + worldId + "/" +
                              string.Join(",", asked);
                    using var response = await SendWithRetryAsync(client, url, token).ConfigureAwait(false);
                    var fetchedAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                    // 404＝Universalis 不認得這個世界 id。那不是暫時的，重試沒有意義。
                    // 🔑 這是台服特有的形狀：遊戲的 World 表裡混著測試／退役世界，而 IsPublic 全是
                    //    false，分不出來——只有 Universalis 答得出哪些是活的。
                    if (response.StatusCode == HttpStatusCode.NotFound)
                    {
                        if (UnknownWorlds.TryAdd(worldId, 0))
                            Log.Information(
                                $"[Marketbuddy] 歷史賣出價：Universalis 不認得世界 id {worldId}，" +
                                "這一次遊戲期間不再向它查詢；重掛會照原本的市場比價進行。");
                        Mark(worldId, pending, LastSoldState.NoData);
                        Stats.Succeeded();
                        return;
                    }

                    // 400＝這一批的道具在 Universalis 的「可上市清單」裡一件都不存在。
                    // ⚠️ 但「aggregated 解不開」不等於「沒有市場資料」（例：染料 5730 在 v3 overview 有掛售也有成交）
                    //    ⇒ 這裡不直接判「沒有資料」，交給 v3 補查（見 ResolveWithOverviewAsync）。
                    if (response.StatusCode == HttpStatusCode.BadRequest)
                    {
                        unresolved.UnionWith(asked);
                        // TCToolbox 只採信單件的 400，多件的送了也不收。
                        if (asked.Count == 1)
                            hub?.Publish(worldId, asked.ToArray(), 400, null, fetchedAtMs);
                    }
                    else if (!response.IsSuccessStatusCode)
                    {
                        NoteFailure($"HTTP {(int)response.StatusCode}");
                        ReportHubFailure(response.StatusCode, null);
                        Mark(worldId, pending, LastSoldState.Failed);
                        Stats.Failed();
                        return;
                    }
                    else
                    {
                        var body = await ParseAggregatedAsync(response, asked, unresolved, worldId, ex, medians, dc, token)
                            .ConfigureAwait(false);
                        if (body != null)
                            hub?.Publish(worldId, asked.ToArray(), 200, body, fetchedAtMs);
                    }
                }

                HashSet<uint> recovered;
                try
                {
                    recovered = await ResolveWithOverviewAsync(worldId, unresolved, ex, medians, dc, token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (HttpRequestException e) when (IsResponseTooLarge(e))
                {
                    recovered = [];
                }
                catch (Exception e)
                {
                    // 🔴 補查失敗絕不能連累同一批裡已經查到的那幾件——它們早就寫進 Cache 了。
                    NoteOverviewFailure(e.Message);
                    recovered = [];
                }

                var stamp = DateTime.UtcNow;
                foreach (var itemId in unresolved)
                {
                    if (!recovered.Contains(itemId))
                        Store(worldId, itemId, WithHistory(new ItemEntry
                        {
                            State = LastSoldState.NoData,
                            StampUtc = stamp,
                            ExclusionRevision = ex.Revision,
                        }, itemId, medians, dc));
                }

                // 整批由共用表回答時沒有問過 Universalis：不拿來判它恢復了。
                if (asked.Count > 0)
                {
                    Volatile.Write(ref failureLogged, 0);
                    NoteHealthy();
                    LogFirstSuccess(pending.Count, unresolved.Count, recovered.Count);
                }

                Stats.Succeeded();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // 外掛卸載；不是錯誤。
                Mark(worldId, pending, LastSoldState.Failed);
            }
            catch (HttpRequestException e) when (IsResponseTooLarge(e))
            {
                // 不是連線問題：不退避、不算進「回應太慢」，只是這一批沒有答案。
                Mark(worldId, pending, LastSoldState.Failed);
                Stats.Failed();
            }
            catch (OperationCanceledException)
            {
                // 🔴 token 沒被取消卻擲取消＝HttpClient 自己的逾時（.NET 以 TaskCanceledException 回報）。
                //    那是 Universalis 太慢，要讓斷路器看得到，不能當成卸載默默吞掉。
                NoteFailure($"timeout {RequestTimeoutSeconds}s");
                ReportHubFailure(null, e: null, timedOut: true);
                Mark(worldId, pending, LastSoldState.Failed);
                Stats.Failed();
            }
            catch (Exception e)
            {
                // 🔑 這裡也是「回應根本不是 JSON」的落點：Universalis 在 Cloudflare 後面，
                //    服務出狀況時會吐 `error code: 520` 這種純文字錯誤頁。
                //    JsonException 是 Exception 的子類，所以會停在這裡：查詢迴圈不會被打死，
                //    這一批被標成「失敗」（暫時的），下一批照常。
                NoteFailure(e.Message);
                ReportHubFailure(null, e);
                Mark(worldId, pending, LastSoldState.Failed);
                Stats.Failed();
            }
        }

        /// <summary>
        /// 解析 aggregated 端點的 200 回應，把結果寫進 <see cref="Cache"/>，
        /// 並把「這個端點答不出來」的道具收進 <paramref name="unresolved"/>。
        /// </summary>
        /// <returns>原始本文（交給 TCToolbox 共用表）；本文是 JSON <c>null</c> 時回 null。</returns>
        private static async Task<string?> ParseAggregatedAsync(
            HttpResponseMessage response, List<uint> batch, HashSet<uint> unresolved,
            uint worldId, ExclusionSnapshot ex, Dictionary<uint, RecentSales>? medians,
            Dictionary<uint, DcListings>? dc, CancellationToken token)
        {
            var body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            var json = JsonSerializer.Deserialize<AggregatedResponse>(body, JsonOptions);

            if (json == null)
            {
                // 合法的 JSON `null`。當成「這一批都沒答案」交給補查，而不是整批算失敗。
                unresolved.UnionWith(batch);
                return null;
            }

            var now = DateTime.UtcNow;
            var handled = new HashSet<uint>();

            foreach (var result in json.results ?? [])
            {
                Store(worldId, result.itemId, BuildEntry(result, worldId, ex, medians, dc, now));
                handled.Add(result.itemId);
            }

            // failedItems ＝「這件不在 Universalis 的可上市清單裡」，不是「這件沒有市場資料」。
            unresolved.UnionWith(json.failedItems ?? []);

            // 回應裡完全沒提到、failedItems 也沒有的那幾件一併交給補查；
            // 不處理的話它們會永遠卡在「查詢中」。
            foreach (var itemId in batch)
            {
                if (!handled.Contains(itemId))
                    unresolved.Add(itemId);
            }

            return body;
        }

        /// <summary>aggregated 的一個 result 元素 → 快取條目（自己查到的與共用表命中的走同一條）。</summary>
        /// <param name="stampUtc">資料取得時間；30 分鐘的有效期限從這裡算起。</param>
        private static ItemEntry BuildEntry(ResultDto result, uint worldId, ExclusionSnapshot ex,
            Dictionary<uint, RecentSales>? medians, Dictionary<uint, DcListings>? dc, DateTime stampUtc)
        {
            var nq = Pick(result.nq, false, ex, worldId, out var nqExcluded);
            var hq = Pick(result.hq, true, ex, worldId, out var hqExcluded);
            var minWorldNq = PickMin(result.nq?.minListing?.world);
            var minWorldHq = PickMin(result.hq?.minListing?.world);
            var minDcNq = PickMin(result.nq?.minListing?.dc);
            var minDcHq = PickMin(result.hq?.minListing?.dc);

            // 🔑 「有答案」不等於「有成交紀錄」：只有掛售、從來沒賣出過的道具也算 Ready，
            // 否則最低價那兩欄會跟著「沒賣過」一起消失。哪一種資料缺席由各自的取值函式回報。
            // 🔑 「唯一的成交紀錄被排除掉」也算問到了答案（Ready）：
            //    標成 NoData 會讓畫面說出「這件從來沒賣過」——那是錯的，
            //    而且它會抹掉「把那個世界勾回來就有價了」這個唯一有用的提示。
            var anything = nq != null || hq != null ||
                           minWorldNq != null || minWorldHq != null ||
                           minDcNq != null || minDcHq != null ||
                           nqExcluded || hqExcluded;

            return WithHistory(new ItemEntry
            {
                State = anything ? LastSoldState.Ready : LastSoldState.NoData,
                Nq = nq,
                Hq = hq,
                MinWorldNq = minWorldNq,
                MinWorldHq = minWorldHq,
                MinDcNq = minDcNq,
                MinDcHq = minDcHq,
                ExcludedNq = nqExcluded,
                ExcludedHq = hqExcluded,
                ExclusionRevision = ex.Revision,
                StampUtc = stampUtc,
            }, result.itemId, medians, dc);
        }

        private static void Mark(uint worldId, IEnumerable<uint> itemIds, LastSoldState state)
        {
            var bucket = Shelf.For(worldId);
            if (bucket == null)
                return;
            var now = DateTime.UtcNow;
            var revision = exclusion.Revision;
            foreach (var itemId in itemIds)
                bucket[itemId] = new ItemEntry
                {
                    State = state,
                    StampUtc = now,
                    ExclusionRevision = revision,
                };
        }

        /// <summary>把答案寫進 <paramref name="worldId"/> 那一份；那個世界已經不留了就丟掉（下次去那裡會重問）。</summary>
        private static void Store(uint worldId, uint itemId, ItemEntry entry)
        {
            if (Shelf.For(worldId) is { } bucket)
                bucket[itemId] = entry;
        }

        /// <summary>這筆答案還不用重問：已經問完、而且還在各自狀態的有效時間內。</summary>
        private static bool IsReusable(ItemEntry entry, DateTime nowUtc)
        {
            if (entry.State == LastSoldState.Loading)
                return false;
            var ttlMinutes = entry.State switch
            {
                LastSoldState.Ready => FreshMinutes,
                LastSoldState.NoData => NoDataMinutes,
                _ => FailedMinutes,
            };
            return nowUtc - entry.StampUtc < TimeSpan.FromMinutes(ttlMinutes);
        }

        private static readonly LastSoldHealth Health = new();

        /// <summary>
        /// Universalis 剛逾時或失敗過、之後還沒成功過一次（2 分鐘內）。任何執行緒都可以讀。
        /// 為真時呼叫端不等還沒查到的道具（見 <see cref="LastSoldWaitPolicy"/>）；查詢本身照常排、照常送。
        /// </summary>
        internal static bool IsStruggling => Health.IsStruggling(DateTime.UtcNow);

        /// <summary>呼叫端等到上限還沒拿到答案。只記斷路器，不設退避：請求還在路上，不是失敗。</summary>
        internal static void NoteCallerTimeout(int waitedMs) => NoteTrouble($"waited {waitedMs} ms without an answer");

        private static void NoteTrouble(string reason)
        {
            if (!Health.NoteTrouble(DateTime.UtcNow))
                return;
            Log.Information(
                $"[Marketbuddy] 歷史賣出價：Universalis 回應太慢或失敗（{reason}）。" +
                $"接下來 {LastSoldHealth.WindowMs / 60000} 分鐘內還沒查到的道具不再等它，直接照原本的方式定價；" +
                "查詢照常在背景進行，成功一次就恢復等待。");
        }

        private static void NoteHealthy()
        {
            if (Health.NoteSuccess(DateTime.UtcNow))
                Log.Information("[Marketbuddy] 歷史賣出價：Universalis 恢復回應，重掛與上架恢復等待最近成交價。");
        }

        /// <summary>
        /// 記一次失敗並退避。
        /// 要使用者回報的診斷寫 <c>Information</c>；同一段連續失敗只寫第一行，避免洗版。
        /// </summary>
        private static void NoteFailure(string reason)
        {
            Interlocked.Exchange(ref backoffUntilTicks,
                DateTime.UtcNow.AddMilliseconds(FailureBackoffMs).Ticks);
            NoteTrouble(reason);

            if (Interlocked.Exchange(ref failureLogged, 1) != 0)
                return;

            Log.Information(
                $"[Marketbuddy] 歷史賣出價：向 Universalis 查詢失敗（{reason}）。" +
                "這只影響「以歷史最近賣出價重掛」這個定價方式，其他功能不受影響；" +
                "成功一次之後會再回報下一次失敗。");
        }

        private static volatile TcUniversalisHubClient? hub;

        /// <summary>
        /// 把「Universalis 不穩」交給 TCToolbox 共用（只讓其他插件的背景查詢延後；本插件的退避與斷路器不看它）。
        /// 只回報 429、5xx／408、逾時、連線失敗；其他狀態碼與解析錯誤不算 Universalis 不穩。
        /// </summary>
        private static void ReportHubFailure(HttpStatusCode? status, Exception? e, bool timedOut = false)
        {
            var outcome = status == HttpStatusCode.TooManyRequests ? TcUniversalisHubClient.OutcomeRateLimited
                : status is { } s && IsTransient(s) ? TcUniversalisHubClient.OutcomeTransient
                : timedOut || e is HttpRequestException { StatusCode: null } or System.IO.IOException ? TcUniversalisHubClient.OutcomeTransient
                : -1;
            if (outcome >= 0)
                hub?.Report(outcome, 0);
        }

        /// <summary>
        /// 值得再試一次的狀態：408／429 加上任何 5xx。其餘不是成功就是重試也治不好的客戶端錯誤。
        /// 📌 這條判準與 PriceInsight、Artisan 兩邊逐字相同（兩邊都叫 <c>IsTransient</c>）。
        /// </summary>
        private static bool IsTransient(HttpStatusCode status)
            => status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                or >= HttpStatusCode.InternalServerError;

        private static bool IsResponseTooLarge(HttpRequestException e)
            => e.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded;

        /// <summary>記錄用：只留路徑（不含查詢字串），太長截斷。</summary>
        private static string DescribeEndpoint(string url)
        {
            var path = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : url;
            return path.Length > 120 ? path[..120] + "..." : path;
        }

        /// <summary>
        /// 送一個 GET；遇到暫時性狀態就退一下再試一次（只重試一次）。
        /// 伺服器自己在 <c>Retry-After</c> 裡給建議時以它為準，夾在
        /// <see cref="MaxRetryAfterSeconds"/>；沒給就用 <see cref="TransientRetryDelayMs"/>。
        /// 🔴 回傳的 <see cref="HttpResponseMessage"/> 由呼叫端負責釋放。
        /// </summary>
        private static async Task<HttpResponseMessage> SendWithRetryAsync(
            HttpClient client, string url, CancellationToken token)
        {
            for (var attempt = 0; ; attempt++)
            {
                HttpResponseMessage response;
                Stats.Attempt(attempt);
                try
                {
                    response = await client.GetAsync(url, token).ConfigureAwait(false);
                }
                catch (HttpRequestException e) when (IsResponseTooLarge(e))
                {
                    // StatusCode 是 null：呼叫端各自先攔下這個例外，別讓它落進「連線失敗」的退避。
                    Log.Warning(
                        $"[Marketbuddy] Universalis 回應超過 {MaxResponseBytes / (1024 * 1024)} MB 上限" +
                        $"（{DescribeEndpoint(url)}），已放棄這次回應、不重試。");
                    throw;
                }

                if (attempt >= 1 || !IsTransient(response.StatusCode))
                    return response;

                var advised = response.Headers.RetryAfter?.Delta
                              ?? (response.Headers.RetryAfter?.Date is { } date
                                  ? date - DateTimeOffset.UtcNow
                                  : null);
                response.Dispose();

                var delay = advised is { } value && value > TimeSpan.Zero &&
                            value < TimeSpan.FromSeconds(MaxRetryAfterSeconds)
                    ? value
                    : TimeSpan.FromMilliseconds(TransientRetryDelayMs);
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// aggregated 端點答不出來的那幾件，改用 v3 <c>market/overview</c> 端點逐件補查。
        /// 回傳<b>真的補到資料</b>的道具 id（它們已經寫進 <see cref="Cache"/>）。
        /// 🔑 為什麼需要這條路：aggregated 端點會擋掉不在它「可上市清單」裡的道具，而台服有一批
        /// 道具（例如 5730 起的那批舊染料）就落在那個縫裡。
        /// 對這些道具，aggregated 回 <c>failedItems</c>／400，v3 卻答得出來。
        /// 沒有這條路，使用者看到的是「這件沒賣過」——而那是錯的。
        /// </summary>
        private static async Task<HashSet<uint>> ResolveWithOverviewAsync(
            uint worldId, IReadOnlyCollection<uint> itemIds, ExclusionSnapshot ex,
            Dictionary<uint, RecentSales>? medians, Dictionary<uint, DcListings>? dc, CancellationToken token)
        {
            var recovered = new HashSet<uint>();
            if (itemIds.Count == 0)
                return recovered;

            var client = http;
            if (client == null)
                return recovered;

            var worlds = await GetDataCenterWorldsAsync(client, worldId, token).ConfigureAwait(false);
            if (worlds.Length == 0)
                return recovered;

            var worldList = string.Join(",", worlds);

            foreach (var chunk in itemIds.Chunk(FallbackChunkSize))
            {
                var results = await Task.WhenAll(chunk.Select(async itemId =>
                {
                    try
                    {
                        var entry = await FetchOverviewAsync(client, worldList, worldId, itemId, ex, token)
                            .ConfigureAwait(false);
                        return (ItemId: itemId, Entry: entry);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (HttpRequestException e) when (IsResponseTooLarge(e))
                    {
                        return (ItemId: itemId, Entry: (ItemEntry?)null);
                    }
                    catch (Exception e)
                    {
                        // 一件補查失敗不能拖垮同一批的其他件；它會照原路被標成「沒有資料」。
                        NoteOverviewFailure(e.Message);
                        return (ItemId: itemId, Entry: (ItemEntry?)null);
                    }
                })).ConfigureAwait(false);

                foreach (var (itemId, entry) in results)
                {
                    if (entry == null)
                        continue;
                    Store(worldId, itemId, WithHistory(entry, itemId, medians, dc));
                    recovered.Add(itemId);
                }
            }

            // 補查也是打 Universalis，所以下一批仍然要等滿 MinRequestGapMs。
            Interlocked.Exchange(ref lastRequestTicks, DateTime.UtcNow.Ticks);
            return recovered;
        }

        private static async Task<ItemEntry?> FetchOverviewAsync(
            HttpClient client, string worldList, uint worldId, uint itemId,
            ExclusionSnapshot ex, CancellationToken token)
        {
            var url = "https://universalis.app/api/v3/market/overview/" + worldList + "/" + itemId;
            using var response = await SendWithRetryAsync(client, url, token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var overview = await JsonSerializer
                .DeserializeAsync<OverviewDto>(stream, JsonOptions, token)
                .ConfigureAwait(false);
            if (overview == null)
                return null;

            var entry = BuildFromOverview(overview, worldId, ex);
            if (entry != null)
                Volatile.Write(ref overviewFailureLogged, 0);
            return entry;
        }

        /// <summary>
        /// 目前世界所屬資料中心有哪些世界——直接<b>問 Universalis 自己</b>。
        /// 🔴 刻意<b>不</b>從遊戲的 <c>World</c> 資料表推：台服的資料表把測試世界與已退役世界
        /// 跟活的放在同一個資料中心底下，而每一個世界的 <c>IsPublic</c> 都是 false，
        /// 光看資料表分不出來。
        /// ⚠️ 只取<b>數字</b>，絕不用資料中心或世界的名字組 URL：名字組出來的路徑
        /// （<c>/api/v2/利維坦/…</c>）回 <b>404</b>，數字 id 才有資料。
        /// </summary>
        private static async Task<uint[]> GetDataCenterWorldsAsync(
            HttpClient client, uint worldId, CancellationToken token)
        {
            var cached = dcWorlds;
            if (cached != null && dcWorldsForWorld == worldId && DateTime.UtcNow < dcWorldsExpiryUtc)
                return cached;

            await DataCentersGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                cached = dcWorlds;
                if (cached != null && dcWorldsForWorld == worldId && DateTime.UtcNow < dcWorldsExpiryUtc)
                    return cached;

                using var response = await SendWithRetryAsync(
                    client, "https://universalis.app/api/v2/data-centers", token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return [];

                await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                var centers = await JsonSerializer
                    .DeserializeAsync<List<DataCenterDto>>(stream, JsonOptions, token)
                    .ConfigureAwait(false);

                var center = centers?.FirstOrDefault(c => c.worlds != null && c.worlds.Contains(worldId));
                var worlds = center?.worlds?.ToArray() ?? [];
                if (worlds.Length == 0)
                    return [];

                dcName = center?.name ?? string.Empty;
                dcWorlds = worlds;
                dcWorldsForWorld = worldId;
                dcWorldsExpiryUtc = DateTime.UtcNow.AddHours(DataCentersCacheHours);
                return worlds;
            }
            finally
            {
                DataCentersGate.Release();
            }
        }

        /// <summary>
        /// 把 v3 overview 的原始掛售／成交清單壓成與 aggregated 端點<b>同一個形狀</b>。
        /// ⚠️ v3 的掛售 <c>price</c> 是<b>含稅</b>的每單位價而且是浮點數，遊戲介面與 aggregated
        /// 端點用的則是<b>未稅整數價</b> ⇒ 一律從 <c>total</c>／<c>quantity</c> 還原。
        /// ⚠️ v3 每個世界最多回 20 筆成交，而且留下的是<b>最新</b>的 20 筆
        /// ⇒ 拿它取「最近一次成交」是安全的；拿它算平均價或成交速度<b>不安全</b>，
        /// 所以這裡一個都不算。
        /// </summary>
        private static ItemEntry? BuildFromOverview(OverviewDto overview, uint worldId,
            ExclusionSnapshot ex)
        {
            var listings = overview.listings ?? [];
            var sales = overview.sales ?? [];

            // 🔑 這條路手上有<b>原始</b>成交清單，所以過濾的結果是真的
            //    「排除清單以外的最近一次成交」，不是退一步的近似值。
            var nq = MostRecentSale(sales, false, ex, out var nqExcluded);
            var hq = MostRecentSale(sales, true, ex, out var hqExcluded);

            // 📌 最低掛售價刻意不過濾（理由寫在 TryGetMinPrices 上）。
            var minWorldNq = CheapestListing(listings, false, worldId);
            var minWorldHq = CheapestListing(listings, true, worldId);
            var minDcNq = CheapestListing(listings, false, null);
            var minDcHq = CheapestListing(listings, true, null);

            if (nq == null && hq == null && minWorldNq == null && minWorldHq == null &&
                minDcNq == null && minDcHq == null && !nqExcluded && !hqExcluded)
                return null;

            return new ItemEntry
            {
                State = LastSoldState.Ready,
                Nq = nq,
                Hq = hq,
                MinWorldNq = minWorldNq,
                MinWorldHq = minWorldHq,
                MinDcNq = minDcNq,
                MinDcHq = minDcHq,
                ExcludedNq = nqExcluded,
                ExcludedHq = hqExcluded,
                ExclusionRevision = ex.Revision,
                StampUtc = DateTime.UtcNow,
            };
        }

        /// <summary>
        /// 這個品質最近成交的那一筆；一筆都沒有就回 null，<b>絕不回 0</b>。
        /// 🔴 被排除的世界一筆都不看。這裡與 aggregated 那條路的差別是：這裡拿得到
        /// <b>原始</b>成交清單，所以挑出來的真的是「排除清單以外的最近一次成交」。
        /// </summary>
        /// <param name="excludedOnly">
        /// true＝這個品質有成交紀錄，但<b>每一筆</b>都落在被排除的世界上。
        /// </param>
        internal static LastSoldEntry? MostRecentSale(List<OverviewSaleDto> sales, bool hq,
            ExclusionSnapshot ex, out bool excludedOnly)
        {
            excludedOnly = false;
            OverviewSaleDto? best = null;
            var dropped = false;
            foreach (var sale in sales)
            {
                if (sale.hq != hq || sale.price is not > 0m)
                    continue;
                if (ex.IsExcluded(sale.world ?? 0u))
                {
                    dropped = true;
                    continue;
                }

                if (best == null || (sale.saleTime ?? 0L) > (best.saleTime ?? 0L))
                    best = sale;
            }

            if (best == null)
            {
                excludedOnly = dropped;
                return null;
            }

            var world = string.Empty;
            if (best.world is { } soldWorld && worldNames.TryGetValue(soldWorld, out var name))
                world = name;

            return new LastSoldEntry(
                (long)Math.Floor(best.price!.Value), ToUtc(best.saleTime), hq, world);
        }

        /// <summary>
        /// 這個品質最便宜的掛售；<paramref name="onlyWorld"/> 為 null＝整個資料中心。
        /// 沒有就回 null，<b>絕不回 0</b>。
        /// </summary>
        internal static MarketPricePoint? CheapestListing(
            List<OverviewListingDto> listings, bool hq, uint? onlyWorld)
        {
            var bestPrice = 0L;
            var bestWorld = 0u;
            foreach (var listing in listings)
            {
                if (listing.hq != hq)
                    continue;
                if (onlyWorld is { } wanted && listing.world != wanted)
                    continue;

                var price = UntaxedUnitPrice(listing);
                if (price <= 0L)
                    continue;
                if (bestPrice != 0L && price >= bestPrice)
                    continue;

                bestPrice = price;
                bestWorld = listing.world ?? 0u;
            }

            if (bestPrice == 0L)
                return null;

            var world = string.Empty;
            if (bestWorld != 0u && worldNames.TryGetValue(bestWorld, out var name))
                world = name;

            return new MarketPricePoint(bestPrice, world);
        }

        /// <summary>
        /// v3 掛售的<b>未稅</b>單價。
        /// <c>total</c> 是含稅總價（5% 市場稅）⇒ <c>total * 20 / (21 * quantity)</c> 還原；
        /// 全程整數運算，因為價格是錢。<c>total</c>／<c>quantity</c> 缺席時才退回含稅單價除以 1.05。
        /// </summary>
        internal static long UntaxedUnitPrice(OverviewListingDto listing)
        {
            var quantity = listing.quantity ?? 0;
            var total = listing.total ?? 0L;
            if (quantity > 0 && total > 0L)
                return total * 20L / (21L * quantity);

            var price = listing.price ?? 0m;
            return price > 0m ? (long)Math.Floor(price / 1.05m) : 0L;
        }

        /// <summary>
        /// 第一次查成功時報告一行，之後安靜。
        /// 🔑 這一行存在的理由：少了它，這個來源<b>只有失敗才寫 log</b>，成功路徑完全靜默
        /// ⇒「log 裡沒有訊息」同時代表「一切正常」與「一次都沒跑過」，兩者分不出來。
        /// </summary>
        private static void LogFirstSuccess(int asked, int unresolved, int recovered)
        {
            if (Interlocked.Exchange(ref successLogged, 1) != 0)
                return;

            Log.Information(
                $"[Marketbuddy] 歷史賣出價：Universalis 查詢正常運作。第一次成功查了 {asked} 件，" +
                $"其中 {asked - unresolved} 件由 aggregated 端點直接回答、" +
                $"{recovered} 件靠 v3 端點補查補回、{unresolved - recovered} 件確實沒有資料。" +
                "成功之後不再重複回報，只有失敗才會再寫一行。");
        }

        private static ItemEntry WithHistory(ItemEntry entry, uint itemId, Dictionary<uint, RecentSales>? medians,
            Dictionary<uint, DcListings>? dc)
        {
            if (medians != null && medians.TryGetValue(itemId, out var m))
                entry.Sales = m;
            if (dc != null && dc.TryGetValue(itemId, out var d))
                entry.Dc = d;
            return entry;
        }

        /// <summary>兩個品質的共識價沒有都算出來的那幾件（近期成交整批失敗時＝全部）：只有它們需要別的世界的掛單。</summary>
        private static List<uint> ItemsWithoutConsensus(List<uint> batch, Dictionary<uint, RecentSales>? medians)
        {
            if (medians == null)
                return batch;
            var result = new List<uint>();
            foreach (var itemId in batch)
            {
                if (!medians.TryGetValue(itemId, out var m) || !m.Nq.IsKnown || !m.Hq.IsKnown)
                    result.Add(itemId);
            }

            return result;
        }

        /// <summary>
        /// 一次 GET 問完這一批的近期成交（資料中心範圍；問不到資料中心名稱時退回本世界），算出每件的共識價（依品質、以及合併）。
        /// 🔴 不擲例外（取消除外）：失敗只代表這一批沒有共識價，異常價保護照舊走同業那一套、新上架沒有共識價退路。
        /// </summary>
        private static async Task<Dictionary<uint, RecentSales>?> FetchRecentSalesAsync(
            HttpClient client, uint worldId, List<uint> batch, ExclusionSnapshot ex, HistoryRule rule,
            CancellationToken outer)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(outer);
            budget.CancelAfter(TimeSpan.FromSeconds(MedianTimeoutSeconds));
            var token = budget.Token;
            try
            {
                await GetDataCenterWorldsAsync(client, worldId, token).ConfigureAwait(false);
                var name = dcWorldsForWorld == worldId ? dcName : string.Empty;
                var scope = name.Length > 0 ? Uri.EscapeDataString(name) : worldId.ToString();
                var url = "https://universalis.app/api/v2/history/" + scope + "/" + string.Join(",", batch) +
                          "?entriesWithin=" + rule.WindowDays * 86400 +
                          "&entriesToReturn=" + MedianEntriesPerItem;
                using var response = await SendWithRetryAsync(client, url, token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    NoteMedianFailure($"HTTP {(int)response.StatusCode}");
                    return null;
                }

                await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                var json = await JsonSerializer.DeserializeAsync<HistoryDto>(stream, JsonOptions, token)
                    .ConfigureAwait(false);
                if (json == null)
                    return null;

                var cutoff = DateTime.UtcNow.AddDays(-rule.WindowDays);
                var result = new Dictionary<uint, RecentSales>();
                if (json.items != null)
                {
                    foreach (var (key, item) in json.items)
                    {
                        if (uint.TryParse(key, out var itemId))
                            result[itemId] = ConsensusOf(item.entries, ex, cutoff, rule);
                    }
                }
                else if (json.itemID != 0)
                {
                    result[json.itemID] = ConsensusOf(json.entries, ex, cutoff, rule);
                }

                Volatile.Write(ref medianFailureLogged, 0);
                return result;
            }
            catch (OperationCanceledException) when (!outer.IsCancellationRequested)
            {
                // 自己的時間上限或 HttpClient 逾時：只是這一批沒有中位數，不能讓整批最近成交價跟著算失敗。
                NoteMedianFailure($"timeout {MedianTimeoutSeconds}s");
                return null;
            }
            catch (HttpRequestException e) when (IsResponseTooLarge(e))
            {
                return null;
            }
            catch (Exception e)
            {
                NoteMedianFailure(e.Message);
                return null;
            }
        }

        private static RecentSales ConsensusOf(List<HistoryEntryDto>? entries, ExclusionSnapshot ex, DateTime cutoffUtc,
            HistoryRule rule)
        {
            // 🔑 自己排一次由新到舊：共識價取的是「最新 N 筆」，不依賴 Universalis 的回傳順序。
            var usable = new List<(DateTime At, long Price, bool Hq)>();
            foreach (var e in entries ?? [])
            {
                if (e.pricePerUnit is not { } price || price <= 0 || ex.IsExcluded(e.worldID ?? 0u))
                    continue;
                var at = ToUtc(e.timestamp);
                if (at < cutoffUtc)
                    continue;
                usable.Add((at, price, e.hq));
            }

            usable.Sort((a, b) => b.At.CompareTo(a.At));
            var nq = new List<long>();
            var hq = new List<long>();
            var any = new List<long>();
            foreach (var (_, price, isHq) in usable)
            {
                (isHq ? hq : nq).Add(price);
                any.Add(price);
            }

            return new RecentSales(
                PriceConsensus.Compute(CollectionsMarshalSpan(nq), rule.Entries, rule.Ratio),
                PriceConsensus.Compute(CollectionsMarshalSpan(hq), rule.Entries, rule.Ratio),
                PriceConsensus.Compute(CollectionsMarshalSpan(any), rule.Entries, rule.Ratio));
        }

        private static ReadOnlySpan<long> CollectionsMarshalSpan(List<long> list)
            => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list);

        /// <summary>
        /// 一次 GET 問完這幾件在資料中心<b>現在</b>的掛單，只留別的世界、窗內有人看過、不在排除清單上的。
        /// 🔴 不擲例外（取消除外）：失敗只代表這幾件沒有「別的世界掛單」這條退路。
        /// 只問資料中心範圍：問不到資料中心名稱時不退回單一世界（那會是自己的板），掛售所在的世界不知道時也不問。
        /// </summary>
        private static async Task<Dictionary<uint, DcListings>?> FetchDcListingsAsync(
            HttpClient client, uint worldId, List<uint> items, ExclusionSnapshot ex, HistoryRule rule,
            CancellationToken outer)
        {
            if (items.Count == 0 || ex.SellingWorldId == 0)
                return null;

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(outer);
            budget.CancelAfter(TimeSpan.FromSeconds(MedianTimeoutSeconds));
            var token = budget.Token;
            try
            {
                await GetDataCenterWorldsAsync(client, worldId, token).ConfigureAwait(false);
                var name = dcWorldsForWorld == worldId ? dcName : string.Empty;
                if (name.Length == 0)
                    return null;

                var url = "https://universalis.app/api/v2/" + Uri.EscapeDataString(name) + "/" + string.Join(",", items) +
                          "?listings=" + DcListingsPerItem + "&entries=0&fields=" +
                          "items.listings.pricePerUnit,items.listings.hq,items.listings.worldID,items.listings.lastReviewTime," +
                          "listings.pricePerUnit,listings.hq,listings.worldID,listings.lastReviewTime";
                using var response = await SendWithRetryAsync(client, url, token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    NoteDcListingFailure($"HTTP {(int)response.StatusCode}");
                    return null;
                }

                await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                var json = await JsonSerializer.DeserializeAsync<CurrentlyShownDto>(stream, JsonOptions, token)
                    .ConfigureAwait(false);
                if (json == null)
                    return null;

                var cutoff = DateTime.UtcNow.AddDays(-rule.WindowDays);
                var result = new Dictionary<uint, DcListings>();
                if (json.items != null)
                {
                    foreach (var (key, item) in json.items)
                    {
                        if (uint.TryParse(key, out var itemId))
                            result[itemId] = DcListingsOf(item.listings, ex, cutoff);
                    }
                }
                else if (items.Count == 1)
                {
                    // 只問一件時回應沒有 items 這一層（而且 fields 篩掉了 itemID）。
                    result[items[0]] = DcListingsOf(json.listings, ex, cutoff);
                }

                Volatile.Write(ref dcListingFailureLogged, 0);
                return result;
            }
            catch (OperationCanceledException) when (!outer.IsCancellationRequested)
            {
                NoteDcListingFailure($"timeout {MedianTimeoutSeconds}s");
                return null;
            }
            catch (HttpRequestException e) when (IsResponseTooLarge(e))
            {
                return null;
            }
            catch (Exception e)
            {
                NoteDcListingFailure(e.Message);
                return null;
            }
        }

        private static DcListings DcListingsOf(List<CurrentlyShownListingDto>? listings, ExclusionSnapshot ex,
            DateTime cutoffUtc)
        {
            var nq = new List<(long Price, uint World)>();
            var hq = new List<(long Price, uint World)>();
            foreach (var l in listings ?? [])
            {
                var world = l.worldID ?? 0u;
                if (l.pricePerUnit is not { } price || price <= 0 || world == 0 || world == ex.SellingWorldId ||
                    ex.IsExcluded(world) || ToUtc(l.lastReviewTime) < cutoffUtc)
                    continue;
                (l.hq ? hq : nq).Add((price, world));
            }

            nq.Sort((a, b) => a.Price.CompareTo(b.Price));
            hq.Sort((a, b) => a.Price.CompareTo(b.Price));
            return new DcListings(
                nq.Select(x => x.Price).ToArray(), nq.Select(x => x.World).ToArray(),
                hq.Select(x => x.Price).ToArray(), hq.Select(x => x.World).ToArray());
        }

        private static void NoteDcListingFailure(string reason)
        {
            if (Interlocked.Exchange(ref dcListingFailureLogged, 1) != 0)
                return;

            Log.Information(
                $"[Marketbuddy] 別的世界掛單：向 Universalis 查詢失敗（{reason}）。" +
                "這一批道具新上架時沒有「別的世界最便宜掛單」這條退路，同業基準也不會排除特殊掛單；成功一次之後會再回報下一次失敗。");
        }

        private static void NoteMedianFailure(string reason)
        {
            if (Interlocked.Exchange(ref medianFailureLogged, 1) != 0)
                return;

            Log.Information(
                $"[Marketbuddy] 近期成交共識價：向 Universalis 查詢失敗（{reason}）。" +
                "這一批道具的異常價保護照舊用「下一位賣家」那一套判斷、新上架沒有共識價退路；成功一次之後會再回報下一次失敗。");
        }

        /// <summary>
        /// v3 補查失敗的告知。同一段連續失敗只寫第一行；補查成功一次就會重新武裝。
        /// 🔴 <b>不</b>連帶設整體退避：一件補不到不代表 Universalis 有問題。
        /// </summary>
        private static void NoteOverviewFailure(string reason)
        {
            if (Interlocked.Exchange(ref overviewFailureLogged, 1) != 0)
                return;

            Log.Information(
                $"[Marketbuddy] 歷史賣出價：aggregated 端點答不出來的道具改用 v3 補查時失敗（{reason}）。" +
                "這些道具會顯示成「沒有成交紀錄」，重掛照原本的市場比價進行；" +
                "補查成功一次之後會再回報下一次失敗。");
        }

        /// <summary>
        /// aggregated 端點回來的「最近一次成交」——這是實機上絕大多數道具真正走的那條路。
        /// </summary>
        /// <param name="queriedWorldId">這一次是拿哪個世界的 id 去問的（<c>world</c> 範圍就是它）。</param>
        /// <param name="excludedOnly">
        /// true＝這個品質<b>有</b>成交紀錄，但能用的那幾筆都落在被排除的世界上。
        /// 🔑 與「從來沒賣過」分開回報，否則畫面上兩件事長得一模一樣。
        /// </param>
        private static LastSoldEntry? Pick(AggregateDto? aggregate, bool hq,
            ExclusionSnapshot ex, uint queriedWorldId, out bool excludedOnly)
        {
            excludedOnly = false;
            var purchase = aggregate?.recentPurchase;
            if (purchase == null)
                return null;

            // 🔑 使用者要的是「整個資料中心」的成交，所以先取 dc；dc 沒有時才退回本世界
            // （dc 的範圍涵蓋本世界，所以這個退路只會多給資料，不會少給）。
            // 🔴 但排除清單上的世界一筆都不採用：拉姆（4034）已經停止營運，而一件道具
            //    只要「自它關閉之後在其他世界都沒賣出過」，重掛就會照拉姆留下的舊價定價。
            //    兩個範圍都沒有可用的成交時就回 null，呼叫端落回原本的市場比價。
            var dropped = false;
            var entry = UsablePurchase(purchase.dc, ex, 0u, ref dropped)
                        ?? UsablePurchase(purchase.world, ex, queriedWorldId, ref dropped);
            // 🔑 價格用模式比對取出來，不要寫 entry.price.Value：
            //    UsablePurchase 已經保證 price > 0，但那是跨方法的不變式，編譯器看不到
            //    ⇒ 寫 .Value 會留一個 CS8629，而那個警告指的正是「這裡看不出來」。
            if (entry?.price is not { } unitPrice)
            {
                excludedOnly = dropped;
                return null;
            }

            var world = string.Empty;
            if (entry.worldId is { } worldId && worldNames.TryGetValue(worldId, out var name))
                world = name;

            return new LastSoldEntry(unitPrice, ToUtc(entry.timestamp), hq, world);
        }

        /// <summary>
        /// 一筆 <c>recentPurchase</c> 能不能用：有價格，而且成交的世界不在排除清單上。
        /// ⚠️ <paramref name="fallbackWorldId"/> ＝「回應沒帶 <c>worldId</c> 時當成哪個世界」。
        /// <c>world</c> 範圍就是這次查詢的世界；<c>dc</c> 範圍<b>沒有</b>合理的替代值 ⇒ 傳 0，
        /// 而 0 一律當成「不知道」＝不排除。
        /// </summary>
        private static EntryDto? UsablePurchase(EntryDto? entry, ExclusionSnapshot ex,
            uint fallbackWorldId, ref bool dropped)
        {
            if (entry?.price is not > 0)
                return null;

            var worldId = entry.worldId ?? fallbackWorldId;
            if (worldId == 0)
            {
                NoteWorldlessDc(ex);
                return entry;
            }

            if (!ex.IsExcluded(worldId))
                return entry;

            dropped = true;
            return null;
        }

        private static int worldlessDcLogged;

        /// <summary>
        /// 成交紀錄沒有帶 <c>worldId</c> ⇒ 判斷不了它是不是來自被排除的世界。
        /// 只在排除清單非空時報告（清單空的時候這件事沒有後果），而且整個遊戲期間只報一次。
        /// </summary>
        private static void NoteWorldlessDc(ExclusionSnapshot ex)
        {
            if (ex.IsEmpty || Interlocked.Exchange(ref worldlessDcLogged, 1) != 0)
                return;

            Log.Information(
                "[Marketbuddy] 歷史賣出價：Universalis 回了一筆沒有帶 worldId 的成交紀錄，" +
                "所以確認不了它是不是來自被排除的世界——這一筆照用了。" +
                "如果重掛價看起來像來自已停止營運的世界，這一行就是原因。");
        }

        /// <summary>一個「最低掛售價」資料點；<b>沒有就回 null，絕不回 0</b>。</summary>
        private static MarketPricePoint? PickMin(EntryDto? entry)
        {
            if (entry?.price is not > 0)
                return null;

            var world = string.Empty;
            if (entry.worldId is { } worldId && worldNames.TryGetValue(worldId, out var name))
                world = name;

            return new MarketPricePoint(entry.price.Value, world);
        }

        /// <summary>
        /// Universalis 的時間戳是 Unix <b>毫秒</b>。這裡多一道防呆：小於 1e11 就當成秒
        /// ——兩種都解得出合理的日期，猜錯的代價是畫面上顯示一個離譜的年份，
        /// 而那是看得見的錯誤，不是靜默的。
        /// </summary>
        private static DateTime ToUtc(long? stamp)
        {
            if (stamp is not > 0)
                return DateTime.MinValue;

            try
            {
                return stamp.Value < 100_000_000_000L
                    ? DateTimeOffset.FromUnixTimeSeconds(stamp.Value).UtcDateTime
                    : DateTimeOffset.FromUnixTimeMilliseconds(stamp.Value).UtcDateTime;
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        // =====================================================================
        //  Universalis aggregated 端點的回應（只宣告我們真的會讀的欄位）
        // =====================================================================

        // ReSharper disable all
        private sealed class AggregatedResponse
        {
            public List<ResultDto>? results { get; set; }
            public List<uint>? failedItems { get; set; }
        }

        private sealed class ResultDto
        {
            public uint itemId { get; set; }
            public AggregateDto? nq { get; set; }
            public AggregateDto? hq { get; set; }
        }

        private sealed class AggregateDto
        {
            public ScopeDto? minListing { get; set; }
            public ScopeDto? recentPurchase { get; set; }
        }

        private sealed class ScopeDto
        {
            public EntryDto? world { get; set; }
            public EntryDto? dc { get; set; }
            public EntryDto? region { get; set; }
        }

        private sealed class EntryDto
        {
            public long? price { get; set; }
            public uint? worldId { get; set; }
            public long? timestamp { get; set; }
        }

        // =====================================================================
        //  Universalis v3 market/overview 端點的回應（同樣只宣告我們真的會讀的欄位）
        //  ⚠️ 每一個數值欄位都刻意可空：回應裡缺欄位時「靜默讀成 0」比擲例外更難查。
        // =====================================================================

        internal sealed class OverviewDto
        {
            public uint item { get; set; }
            public List<OverviewListingDto>? listings { get; set; }
            public List<OverviewSaleDto>? sales { get; set; }
        }

        internal sealed class OverviewListingDto
        {
            public uint? world { get; set; }

            /// <summary>⚠️ <b>含稅</b>每單位價，而且是<b>浮點數</b>（實測 260.4040404040404）。</summary>
            public decimal? price { get; set; }

            public int? quantity { get; set; }

            /// <summary>含稅總價（整數）。這才是還原未稅單價的來源。</summary>
            public long? total { get; set; }

            public bool hq { get; set; }
        }

        internal sealed class OverviewSaleDto
        {
            public uint? world { get; set; }
            public bool hq { get; set; }

            /// <summary>成交單價，<b>未稅</b>（實測與 aggregated 的 recentPurchase 逐字相同）。</summary>
            public decimal? price { get; set; }

            /// <summary>Unix <b>毫秒</b>。</summary>
            public long? saleTime { get; set; }
        }

        /// <summary>v2 history：多件時是 <c>items</c>，只問一件時是 <c>itemID</c>＋<c>entries</c>。</summary>
        internal sealed class HistoryDto
        {
            public uint itemID { get; set; }
            public List<HistoryEntryDto>? entries { get; set; }
            public Dictionary<string, HistoryDto>? items { get; set; }
        }

        internal sealed class HistoryEntryDto
        {
            public bool hq { get; set; }

            /// <summary>成交單價，未稅。</summary>
            public long? pricePerUnit { get; set; }

            /// <summary>Unix 秒（<see cref="ToUtc"/> 秒與毫秒都吃）。</summary>
            public long? timestamp { get; set; }

            public uint? worldID { get; set; }
        }

        /// <summary>v2 現在掛單：多件時是 <c>items</c>，只問一件時直接是 <c>listings</c>。</summary>
        internal sealed class CurrentlyShownDto
        {
            public List<CurrentlyShownListingDto>? listings { get; set; }
            public Dictionary<string, CurrentlyShownDto>? items { get; set; }
        }

        internal sealed class CurrentlyShownListingDto
        {
            /// <summary>未稅單價（實測 total＝pricePerUnit×quantity，稅另列在 tax）。</summary>
            public long? pricePerUnit { get; set; }

            public bool hq { get; set; }

            public uint? worldID { get; set; }

            /// <summary>Unix 秒：最後一次有人看過這筆掛單。</summary>
            public long? lastReviewTime { get; set; }
        }

        internal sealed class DataCenterDto
        {
            public string? name { get; set; }
            public string? region { get; set; }
            public List<uint>? worlds { get; set; }
        }
        // ReSharper restore all
    }
}
