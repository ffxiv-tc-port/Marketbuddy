using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.Gui.Dtr;
using Marketbuddy.Common;
using static Marketbuddy.Common.Dalamud;

namespace Marketbuddy
{
    /// <summary>
    /// 巡檢區網連線的插件側：照設定開關主機／連線端、把網路收到的東西排回 framework 執行緒、
    /// 把收到的觀測用<b>本地</b>清單換成本地記錄列、在伺服器資訊欄顯示狀態。
    /// <para>🔴 網路只會帶來四種巡檢指令（開始一輪、暫停、繼續、停止）、清單、狀態與觀測；沒有任何路徑會觸發
    /// 上架、改價、下架、賣商店、重掛或多角色輪。遠端開始一律是主機上有人按了按鈕，到了這台還要過同意與遊戲狀態閘門。</para>
    /// <para>🔴 <see cref="gate"/> 內只碰欄位：不做 I/O、不寫 log、不呼叫別的插件。遊戲狀態只在 <see cref="Pump"/>（framework 執行緒）碰。</para>
    /// </summary>
    internal sealed class SurveyLink : ISurveyLinkHostEndpoint, ISurveyLinkClientEndpoint, IDisposable
    {
        private const string LogTag = "[巡檢連線]";
        private static readonly TimeSpan FrameworkCallTimeout = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan MergeInterval = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan DigestInterval = TimeSpan.FromMinutes(5);

        /// <summary>找不到這台自己的掛售清單之後，這麼久之內的合併直接跳過（不讀清單、不寫 log）。</summary>
        private static readonly TimeSpan NoListBackoff = TimeSpan.FromMinutes(5);

        /// <summary>合併用的掛售清單在檔案沒變時最久沿用多久。</summary>
        private static readonly TimeSpan MergeListMaxAge = TimeSpan.FromMinutes(10);

        private const int MaxMergeBatch = 50_000;

        /// <summary>一次確認收下這麼多筆以上＝斷線後的補傳，照常立刻寫一行；比這少的進彙總。</summary>
        private const int BackfillLogThreshold = 100;

        private readonly PriceSurvey survey;
        private readonly MarketGuiEventHandler gui;
        private readonly SurveyObservationLog observations;
        private readonly SurveyRoundProgress progress;
        private readonly SurveyLinkDigest digest;
        private readonly ConcurrentQueue<Action> frameworkQueue = new();
        private readonly object gate = new();

        // 只給每 30 秒一次的合併用；使用者按按鈕的推清單與巡檢照舊每次讀檔。
        private readonly FileSnapshotCache<PriceSurveyItemList> mergeList =
            new(PriceSurveyItemSource.TryFromInventoryToolsCsv, MergeListMaxAge);

        // ---- gate 內 ----
        private readonly List<MarketObservation> pendingMerge = [];
        private readonly List<SurveyWorldRow> pendingHostWorlds = [];
        private readonly Dictionary<uint, SurveyWorldRow> outgoingWorlds = new();
        private (string KeyId, byte[] Key)? hostKey;
        private (string KeyId, byte[] Key)? clientKey;

        private SurveyLinkHost? host;
        private SurveyLinkClient? client;
        // 上一次照哪一組設定開的（每幀比對，不組字串）。
        private int hostPortInUse = -1;
        private string hostBindInUse = string.Empty;
        private bool keysLoaded;
        private KeyLoadOutcome hostKeyAnnounced;
        private KeyLoadOutcome clientKeyAnnounced;
        private bool clientOn;
        private string clientAddressInUse = string.Empty;
        private int clientPortInUse = -1;
        private string clientKeyIdInUse = string.Empty;
        private volatile ClientStatus status = ClientStatus.Empty;
        private Func<uint, bool>? knownItem;
        private Func<uint, bool>? knownWorld;
        private DateTime nextStatusAt = DateTime.MinValue;
        private DateTime nextMergeAt = DateTime.MinValue;
        private DateTime noListUntil = DateTime.MinValue;
        private int merging;
        private int disposed;
        private IDtrBarEntry? dtr;
        private string dtrText = string.Empty;
        private int dataSerial;

        internal SurveyLink(PriceSurvey survey, MarketGuiEventHandler gui)
        {
            this.survey = survey;
            this.gui = gui;
            observations = new SurveyObservationLog(PluginInterface.ConfigDirectory.FullName, m => Log.Information($"{LogTag} {m}"));
            progress = new SurveyRoundProgress(PluginInterface.ConfigDirectory.FullName, m => Log.Information($"{LogTag} {m}"));
            digest = new SurveyLinkDigest(DigestInterval, m => Log.Information($"{LogTag} {m}"), DateTime.UtcNow);
            frameworkCalls = new FrameworkCallGate(frameworkQueue.Enqueue, FrameworkCallTimeout);
            _ = progress.BeginLoad();
        }

        private readonly FrameworkCallGate frameworkCalls;

        /// <summary>代掃與全市場掃描的世界進度（存檔）。</summary>
        internal SurveyRoundProgress Progress => progress;

        internal SurveyObservationLog Observations => observations;

        /// <summary>觀測索引讀完了（全市場掃描排清單前要等它）。</summary>
        internal bool ObservationsLoaded => observations.IsLoaded;

        /// <summary>開始讀觀測記錄檔（全市場掃描不必開連線也要用）。</summary>
        internal void EnsureObservationsLoaded() => _ = observations.BeginLoad();

        /// <summary>這個世界每件道具的觀測摘要（兩台合起來）。執行緒池上呼叫；還沒讀完時是空的。</summary>
        internal Dictionary<uint, ItemBrief> WorldBrief(uint worldId)
            => observations.IsLoaded ? observations.WorldBrief(worldId) : new Dictionary<uint, ItemBrief>();

        /// <summary>
        /// 唯讀查詢（給行情查詢視窗、定價補位用）：(世界, 道具) 最近一次問到答案的那筆，含成交摘要。
        /// 任何執行緒；記錄檔還沒讀完時回 false。
        /// </summary>
        internal bool TryGetLatestObservation(uint worldId, uint itemId, out MarketObservation latest)
        {
            latest = default;
            return observations.IsLoaded && observations.TryGetLatest(worldId, itemId, out latest);
        }

        /// <summary>唯讀查詢：這件道具在每個世界最近一次問到答案的那筆。任何執行緒。</summary>
        internal List<MarketObservation> LatestObservationsForItem(uint itemId)
            => observations.IsLoaded ? observations.LatestForItem(itemId) : [];

        /// <summary>伺服器資訊欄左鍵要做的事（打開巡檢視窗）；插件建好 UI 之後掛上。</summary>
        internal Action? OpenWindow { get; set; }

        private Configuration conf => Configuration.GetOrLoad();

        internal SurveyLinkHost? Host => host;
        internal SurveyLinkClient? Client => client;
        internal int OutboxCount => observations.IsLoaded ? observations.OutboxCount : -1;
        internal string HostStartError { get; private set; } = string.Empty;
        internal IReadOnlyList<string> LocalAddresses { get; private set; } = [];

        /// <summary>每併入一批就 +1；巡檢視窗拿它當「記錄檔變了，重讀」的訊號。</summary>
        internal int DataSerial => Volatile.Read(ref dataSerial);

        /// <summary>上一次合併的結果（畫面用）。</summary>
        internal string MergeStatus { get; private set; } = string.Empty;

        /// <summary>這台開著連線（任一方向）。觀測只在這時記錄，沒用這個功能的人不會多一個檔。</summary>
        internal bool Active => conf.SurveyLinkHostEnabled || conf.SurveyLinkClientEnabled;

        // =====================================================================
        //  framework 執行緒
        // =====================================================================

        /// <summary>每幀由 <see cref="PriceSurvey"/> 的幀時鐘呼叫。</summary>
        internal void Pump()
        {
            if (Volatile.Read(ref disposed) != 0)
                return;

            if (!keysLoaded)
            {
                keysLoaded = true;
                LoadKeys(conf);
            }

            ReconcileRoles();
            while (frameworkQueue.TryDequeue(out var action))
            {
                try
                {
                    action();
                }
                catch (Exception e)
                {
                    Log.Information(e, $"{LogTag} 排回 framework 執行緒的工作擲例外。");
                }
            }

            var now = DateTime.UtcNow;
            if (now >= nextStatusAt)
            {
                nextStatusAt = now.AddSeconds(1);
                var outbox = observations.IsLoaded ? observations.OutboxCount : 0;
                if (client != null)
                    status = survey.BuildLinkStatus(outbox);
                UpdateDtr();
                digest.Tick(now, outbox);
            }

            ApplyHostWorlds();
            KickMerge(now);
            AnnounceHelperHalt();
            AnnounceHelperInterrupted();
        }

        private readonly HelperInterruptWatch interruptWatch = new();
        private SurveyLinkHost? interruptWatchHost;

        /// <summary>
        /// 另一台在主機交辦的一輪途中斷線、重連後那一輪已經不在：主機聊天欄提示一次。
        /// 🔴 只提示，絕不自動重送開始（市場自動化禁止事件驅動的自動接手）。
        /// </summary>
        private void AnnounceHelperInterrupted()
        {
            var h = host;
            if (h == null)
                return;
            if (!ReferenceEquals(h, interruptWatchHost))
            {
                interruptWatchHost = h;
                interruptWatch.Reset();
            }

            var serial = h.ConnectionSerial;
            var world = interruptWatch.Observe(serial, h.IsConnected, h.LatestStatus);
            if (world == null)
                return;
            var shown = world.Length > 0 ? world : "?";
            Log.Information($"{LogTag} 另一台在主機交辦的一輪途中斷線，重連後那一輪已經不在（世界={shown}）；只提示，不自動重送開始。");
            ChatGui.Print("[Marketbuddy] " +
                          "The other computer's round was interrupted on ?? (it disconnected, and the round was gone when it came back). To carry on, press start again here."
                              .Loc(shown));
        }

        /// <summary>已經在聊天欄說過的那一則遠端開始／繼續的指令編號。</summary>
        private int announcedHaltCommandId;

        /// <summary>
        /// 主機按了開始、對方也照做了，之後對方那一輪停下來（含一開始就沒得掃）：在主機聊天欄說一次原因。
        /// 只看對方照做之後才拍的狀態，免得拿上一輪的停止原因冒充這一輪的。
        /// 刻意不含「繼續」：對方續跑不一定重新武裝、不會清掉暫停時留下的原因。
        /// </summary>
        private void AnnounceHelperHalt()
        {
            var h = host;
            if (h?.LastCommandResult is not { Ok: true } result || result.Id == announcedHaltCommandId ||
                result.Kind is not (RemoteCommandKind.Start or RemoteCommandKind.FullStart))
                return;
            var seq = h.StatusSeq;
            if (seq <= result.StatusSeq || h.LatestStatus is not { } s || s.RemoteControlled || s.Halt.Length == 0)
                return;
            announcedHaltCommandId = result.Id;
            Log.Information($"{LogTag} 另一台這一輪停了（遠端指令 #{result.Id}）：{s.Halt}；狀態 {s.TourStep}/{s.TourMax} 個世界，世界={s.WorldName}。");
            ChatGui.Print("[Marketbuddy] " + "The other computer stopped: ??".Loc(s.Halt));
        }

        /// <summary>設定（開關、埠、位址、金鑰）變了就重開對應的那一側。</summary>
        private void ReconcileRoles()
        {
            var c = conf;
            var wantHostPort = c.SurveyLinkHostEnabled ? c.SurveyLinkPort : -1;
            if (wantHostPort != hostPortInUse
                || (wantHostPort > 0 && !string.Equals(c.SurveyLinkHostBindAddress, hostBindInUse, StringComparison.Ordinal)))
            {
                hostPortInUse = wantHostPort;
                hostBindInUse = c.SurveyLinkHostBindAddress;
                host?.Dispose();
                host = null;
                HostStartError = string.Empty;
                if (wantHostPort > 0)
                    StartHost(c);
            }

            var wantClient = c.SurveyLinkClientEnabled;
            if (wantClient != clientOn
                || (wantClient && (c.SurveyLinkPort != clientPortInUse
                                   || !string.Equals(c.SurveyLinkHostAddress, clientAddressInUse, StringComparison.Ordinal)
                                   || !string.Equals(c.SurveyLinkClientKeyId, clientKeyIdInUse, StringComparison.Ordinal))))
            {
                clientOn = wantClient;
                clientPortInUse = c.SurveyLinkPort;
                clientAddressInUse = c.SurveyLinkHostAddress;
                clientKeyIdInUse = c.SurveyLinkClientKeyId;
                frameworkCalls.FailPending("closing");
                client?.Dispose();
                client = null;
                if (wantClient)
                    StartClient(c);
            }
        }

        private void EnsureCommon(Configuration c)
        {
            knownItem ??= PriceSurveyItemSourceHelpers.KnownItem();
            knownWorld ??= PriceSurveyItemSourceHelpers.KnownWorld();
            _ = observations.BeginLoad();
            LoadKeys(c);
        }

        private static string KeyPath(bool asHost)
            => System.IO.Path.Combine(PluginInterface.ConfigDirectory.FullName,
                asHost ? SurveyLinkKeyStore.HostFileName : SurveyLinkKeyStore.ClientFileName);

        /// <summary>
        /// 兩個角色的配對金鑰從加密檔讀進記憶體；設定檔裡還有明文就搬過去，搬成功才把那一欄清掉。
        /// 搬不過去照舊用明文、讀不到就當沒配對，兩種都在聊天欄說一次。只在 framework 執行緒呼叫（小檔＋DPAPI，只在開連線時跑）。
        /// </summary>
        private void LoadKeys(Configuration c)
        {
            var asHost = SurveyLinkKeyStore.Load(KeyPath(true), c.SurveyLinkHostKeyId, c.SurveyLinkHostKey, out var hostOutcome, out var hostError);
            var asClient = SurveyLinkKeyStore.Load(KeyPath(false), c.SurveyLinkClientKeyId, c.SurveyLinkClientKey, out var clientOutcome, out var clientError);
            lock (gate)
            {
                hostKey = asHost;
                clientKey = asClient;
            }

            var save = false;
            if (hostOutcome == KeyLoadOutcome.Migrated)
            {
                c.SurveyLinkHostKey = string.Empty;
                save = true;
            }

            if (clientOutcome == KeyLoadOutcome.Migrated)
            {
                c.SurveyLinkClientKey = string.Empty;
                save = true;
            }

            if (save)
                c.Save();
            hostKeyAnnounced = AnnounceKeyLoad("host", hostOutcome, hostError, hostKeyAnnounced);
            clientKeyAnnounced = AnnounceKeyLoad("client", clientOutcome, clientError, clientKeyAnnounced);
        }

        private static KeyLoadOutcome AnnounceKeyLoad(string role, KeyLoadOutcome outcome, string error, KeyLoadOutcome announced)
        {
            switch (outcome)
            {
                case KeyLoadOutcome.Migrated:
                    Log.Information($"{LogTag} 配對金鑰（{role}）已從設定檔搬進加密檔，設定檔裡的那一欄已清掉。");
                    return announced;
                case KeyLoadOutcome.MigrationFailed when announced != outcome:
                    Log.Information($"{LogTag} 配對金鑰（{role}）寫不進加密檔（{error}），照舊留在設定檔裡。");
                    ChatGui.PrintError("[Marketbuddy] " +
                                       "The two-computer link key could not be moved into its encrypted file (??), so it stays in the settings file as before. The link still works; the move is tried again next time."
                                           .Loc(error));
                    return outcome;
                case KeyLoadOutcome.Lost when announced != outcome:
                    Log.Information($"{LogTag} 配對金鑰（{role}）讀不到（{error}），當成沒有配對。");
                    ChatGui.PrintError("[Marketbuddy] " +
                                       "The two-computer link key could not be read (??) - for example after changing Windows user or copying the settings to another computer. Pair the two computers again."
                                           .Loc(error));
                    return outcome;
                default:
                    return announced;
            }
        }

        private void StartHost(Configuration c)
        {
            EnsureCommon(c);
            if (!SurveyShare.TryParseBindAddress(c.SurveyLinkHostBindAddress, out var bind))
            {
                HostStartError = "The chosen network address is not a private IPv4 address of this home network.".Loc();
                Log.Information($"{LogTag} 只綁指定網卡的位址不是私有 IPv4，主機沒有開。");
                return;
            }

            var h = new SurveyLinkHost(this);
            // 先掛上再 listen：第一條連線可能在 Start 回來之前就進來，那時端點要已經知道自己是主機。
            host = h;
            try
            {
                h.Start(c.SurveyLinkPort, bind);
                Task.Run(() =>
                {
                    try
                    {
                        LocalAddresses = FindLocalAddresses();
                    }
                    catch
                    {
                        LocalAddresses = [];
                    }
                });
            }
            catch (Exception e)
            {
                host = null;
                h.Dispose();
                HostStartError = e switch
                {
                    SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse } => "That port is already in use by another program.".Loc(),
                    SocketException { SocketErrorCode: SocketError.AddressNotAvailable } =>
                        "The chosen network address is not on this computer right now (adapter off or address changed). Pick another one, or All network adapters.".Loc(),
                    _ => e.GetType().Name,
                };
                Log.Information($"{LogTag} 無法 listen 埠 {c.SurveyLinkPort}：{e.GetType().Name}。");
            }
        }

        private void StartClient(Configuration c)
        {
            EnsureCommon(c);
            if (!SurveyShare.TryParseEndpoint(c.SurveyLinkHostAddress, c.SurveyLinkPort, out var endpoint)
                || !SurveyShare.IsPrivateAddress(endpoint.Address))
                return;
            client = new SurveyLinkClient(this, endpoint);
            client.Start();
        }

        private int addressRefreshRunning;
        private DateTime nextAddressRefresh = DateTime.MinValue;

        /// <summary>設定畫面要列這台的區網位址時呼叫（framework 執行緒）：最多每 10 秒在執行緒池上重查一次。</summary>
        internal void RefreshLocalAddresses()
        {
            var now = DateTime.UtcNow;
            if (now < nextAddressRefresh || Interlocked.CompareExchange(ref addressRefreshRunning, 1, 0) != 0)
                return;
            nextAddressRefresh = now.AddSeconds(10);
            Task.Run(() =>
            {
                try
                {
                    LocalAddresses = FindLocalAddresses();
                }
                catch
                {
                    LocalAddresses = [];
                }
                finally
                {
                    Volatile.Write(ref addressRefreshRunning, 0);
                }
            });
        }

        /// <summary>這台的區網 IPv4（只列私有位址），給使用者抄到另一台。執行緒池上呼叫。</summary>
        private static List<string> FindLocalAddresses()
        {
            var result = new List<string>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                foreach (var address in nic.GetIPProperties().UnicastAddresses)
                {
                    var ip = address.Address;
                    if (ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip)
                        && SurveyShare.IsPrivateAddress(ip))
                        result.Add(ip.ToString());
                }
            }

            return result;
        }

        /// <summary>收到的世界進度（主機那側）：等世界進度檔讀完再併，較舊的不蓋較新的。</summary>
        private void ApplyHostWorlds()
        {
            if (!PriceSurveyWorldLog.Loaded)
                return;
            List<SurveyWorldRow> worlds;
            lock (gate)
            {
                if (pendingHostWorlds.Count == 0)
                    return;
                worlds = new List<SurveyWorldRow>(pendingHostWorlds);
                pendingHostWorlds.Clear();
            }

            var merged = 0;
            foreach (var world in worlds)
            {
                if (PriceSurveyWorldLog.MergeNewer(world))
                    merged++;
            }

            if (merged > 0)
            {
                Interlocked.Increment(ref dataSerial);
                Log.Information($"{LogTag} 併入另一台代掃的世界進度 {merged}/{worlds.Count} 個。");
            }
        }

        /// <summary>
        /// 把收到的（與這台代掃的）觀測換成本地記錄列。清單用<b>跟掃描完全相同的來源優先序</b>，
        /// 所以「我方價」與「最低價是不是我的」一律是這台自己的視角。
        /// </summary>
        private void KickMerge(DateTime now)
        {
            if (now < nextMergeAt || Volatile.Read(ref merging) != 0)
                return;
            List<MarketObservation> batch;
            lock (gate)
            {
                if (pendingMerge.Count == 0)
                    return;
                // 剛確認過這台沒有自己的掛售清單：這一段時間的觀測只留在觀測記錄檔，不讀清單、不寫 log。
                if (now < noListUntil)
                {
                    pendingMerge.Clear();
                    return;
                }

                var take = Math.Min(pendingMerge.Count, MaxMergeBatch);
                batch = pendingMerge.GetRange(0, take);
                pendingMerge.RemoveRange(0, take);
            }

            nextMergeAt = now + MergeInterval;
            var c = conf;
            var live = c.PriceSurveyAllCharacters
                ? null
                : PriceSurveyItemSource.TryFromSellList(gui) ?? PriceSurveyItemSource.TryFromAllaganTools();
            var csvPath = live == null ? PriceSurveyItemSource.InventoryToolsCsvPath() : null;
            if (live == null && csvPath == null)
            {
                NoteNoList(now);
                return;
            }

            Interlocked.Exchange(ref merging, 1);
            StartMerge(batch, live, csvPath);
        }

        // 獨立成方法：lambda 捕獲的區域變數若留在 KickMerge，閉包會在 KickMerge 入口每幀配置一次。
        private void StartMerge(List<MarketObservation> batch, PriceSurveyItemList? live, string? csvPath)
        {
            Task.Run(() =>
            {
                try
                {
                    var list = live ?? mergeList.Get(csvPath);
                    if (list == null || list.Items.Count == 0)
                    {
                        NoteNoList(DateTime.UtcNow);
                        return;
                    }

                    var mine = new Dictionary<uint, List<(bool, long)>>();
                    foreach (var item in list.Items)
                    {
                        if (!mine.TryGetValue(item.ItemId, out var entries))
                            mine[item.ItemId] = entries = [];
                        entries.Add((item.Hq, item.OurPrice));
                    }

                    var rows = SurveyShare.ToRows(batch, mine, list.OwnRetainerIds);
                    foreach (var row in rows)
                        PriceSurveyLog.Append(row);
                    if (rows.Count > 0)
                        Interlocked.Increment(ref dataSerial);
                    MergeStatus = "Merged ?? shared price(s) into ?? row(s) of your own list.".Loc(batch.Count, rows.Count);
                    digest.NoteMerged(batch.Count, rows.Count);
                }
                catch (Exception e)
                {
                    Log.Information($"{LogTag} 合併失敗：{e.GetType().Name}。");
                }
                finally
                {
                    Volatile.Write(ref merging, 0);
                }
            });
        }

        /// <summary>沒有自己的掛售清單：這段時間跳過合併。只更新畫面文字，不寫 log。任何執行緒。</summary>
        private void NoteNoList(DateTime nowUtc)
        {
            MergeStatus = "Shared prices were kept, but none of them is an item you are selling right now.".Loc();
            lock (gate)
            {
                noListUntil = nowUtc + NoListBackoff;
                pendingMerge.Clear();
            }
        }

        // =====================================================================
        //  巡檢引擎呼叫進來的（framework 執行緒）
        // =====================================================================

        /// <summary>
        /// 這台查完一件。開著連線、或這一件是全市場掃描的才記：記錄檔＋待送。代掃與全市場的那一件另外排進合併，換成這台自己視角的列。
        /// </summary>
        internal void NoteObservation(MarketObservation obs, bool proxy, bool fullMarket)
        {
            if (!Active && !fullMarket)
                return;
            digest.NoteLocal(obs.Verdict);
            _ = observations.BeginLoad();
            observations.RecordLocal(obs);
            if (!proxy)
                return;
            lock (gate)
            {
                pendingMerge.Add(obs);
            }
        }

        /// <summary>代掃的一個世界收場：進度排進下一批送給主機（斷線時留著，連上再送）。</summary>
        internal void NoteProxyWorld(SurveyWorldRow row)
        {
            lock (gate)
            {
                outgoingWorlds[row.WorldId] = row;
            }
        }

        /// <summary>代掃挑世界時，看兩邊合起來（這台的紀錄＋主機的觀測）在保留時間內問過哪些道具。執行緒池上呼叫。</summary>
        internal HashSet<uint> AnsweredSince(uint worldId, DateTime cutoffUtc)
            => observations.IsLoaded ? observations.AnsweredSince(worldId, cutoffUtc) : [];

        // =====================================================================
        //  主機畫面上的按鈕（framework／繪製執行緒）
        // =====================================================================

        /// <summary>
        /// 推清單（必要時接著送「開始一輪」）。🔴 只由主機畫面上使用者按的按鈕呼叫。
        /// 清單用跟掃描完全相同的來源優先序在這裡建；記錄檔那一條在執行緒池上讀。
        /// </summary>
        internal void PushList(bool thenStart) => frameworkQueue.Enqueue(() => PushListCore(thenStart));

        /// <summary>framework 執行緒：出售品視窗與 AllaganTools 只能在這裡讀。</summary>
        private void PushListCore(bool thenStart)
        {
            var h = host;
            if (h is not { IsConnected: true })
                return;
            var c = conf;
            var live = c.PriceSurveyAllCharacters
                ? null
                : PriceSurveyItemSource.TryFromSellList(gui) ?? PriceSurveyItemSource.TryFromAllaganTools();
            var csvPath = live == null ? PriceSurveyItemSource.InventoryToolsCsvPath() : null;
            var excluded = new HashSet<uint>(c.PriceSurveyExcludedWorlds);
            var hostWorlds = new List<SurveyWorldRow>();
            foreach (var (worldId, _) in survey.DataCentreWorlds)
            {
                if (PriceSurveyWorldLog.TryGet(worldId, out var row))
                    hostWorlds.Add(row with { ContentId = 0 });
            }

            LastPushStatus = "Building the list...".Loc();
            Task.Run(() =>
            {
                try
                {
                    var list = live ?? PriceSurveyItemSource.TryFromInventoryToolsCsv(csvPath);
                    if (list == null || list.Items.Count == 0)
                    {
                        LastPushStatus = "No listed items found (needs InventoryTools/AllaganTools, or open a retainer's sell list first).".Loc();
                        return;
                    }

                    var items = new List<SharedListItem>(list.Items.Count);
                    foreach (var item in list.Items)
                        items.Add(new SharedListItem(item.ItemId, item.Hq));
                    var now = DateTime.UtcNow;
                    var shared = new SharedList
                    {
                        ListId = SurveyShare.NewListId(now, Random.Shared.Next()),
                        ExportedUtc = now,
                        SourceKey = list.SourceKey,
                        Items = items,
                        ExcludedWorlds = excluded,
                        HostWorlds = hostWorlds,
                    };
                    if (!h.SendList(shared))
                    {
                        LastPushStatus = "Not connected.".Loc();
                        return;
                    }

                    LastPushedListId = shared.ListId;
                    LastPushStatus = "Sent a list of ?? item(s).".Loc(items.Count);
                    Log.Information(
                        $"{LogTag} 推送清單 {shared.ListId}：{items.Count} 件（來源={list.SourceKey}），" +
                        $"排除世界 {excluded.Count} 個，附主機世界進度 {hostWorlds.Count} 個。");
                    if (thenStart)
                        h.SendCommand(RemoteCommandKind.Start, shared.ListId, []);
                }
                catch (Exception e)
                {
                    LastPushStatus = e.GetType().Name;
                    Log.Information($"{LogTag} 推送清單失敗：{e.GetType().Name}。");
                }
            });
        }

        internal string LastPushStatus { get; private set; } = string.Empty;
        internal string LastPushedListId { get; private set; } = string.Empty;

        /// <summary>🔴 只由主機畫面上使用者按的按鈕呼叫。</summary>
        internal void SendCommand(RemoteCommandKind kind) => host?.SendCommand(kind, LastPushedListId, []);

        /// <summary>
        /// 全艦隊急停的遠端那一半：另一台在跑主機交辦的巡檢（或連著但還沒收到狀態）就送「停止」。
        /// 停止是唯一會因急停送出的指令；送不出去在聊天欄說一次。只在框架執行緒呼叫。
        /// </summary>
        /// <returns>true＝停止已送出。</returns>
        internal bool StopHelperForEmergency(string reason)
        {
            var h = host;
            if (h == null)
                return false;
            var status = h.LatestStatus;
            if (!SurveyShare.ShouldSendEmergencyStop(h.IsConnected, status?.RemoteControlled, out var unreachable))
            {
                if (unreachable)
                    AnnounceEmergencyStopNotSent();
                return false;
            }

            var id = h.SendCommand(RemoteCommandKind.Stop, LastPushedListId, []);
            if (id < 0)
            {
                AnnounceEmergencyStopNotSent();
                return false;
            }

            Log.Information($"{LogTag} 急停（{reason}）：已送停止給另一台（指令 #{id}）。");
            return true;
        }

        private static void AnnounceEmergencyStopNotSent()
        {
            Log.Information($"{LogTag} 急停：另一台最後的狀態是在跑主機交辦的巡檢，但沒連著，停止送不出去。");
            ChatGui.PrintError("[Marketbuddy] " +
                               "Emergency stop could not reach the other computer (not connected); its last status said it was surveying for this computer. Stop it on that computer."
                                   .Loc());
        }

        /// <summary>主機畫面：請另一台跑一輪全市場掃描（不帶清單，那台用自己的道具表）。🔴 只由使用者按的按鈕呼叫。</summary>
        internal void SendFullMarketStart()
        {
            var id = host?.SendCommand(RemoteCommandKind.FullStart, string.Empty, []) ?? -1;
            if (id == -2)
                LastPushStatus = "The other computer runs an older Marketbuddy that cannot do a full market scan.".Loc();
        }

        /// <summary>主機畫面：撤銷配對。</summary>
        internal void Revoke() => host?.Revoke();

        /// <summary>代掃那台的畫面：清掉這台記得的配對。</summary>
        internal void ForgetPairing()
        {
            lock (gate)
            {
                clientKey = null;
            }

            var c = conf;
            c.SurveyLinkClientKeyId = string.Empty;
            c.SurveyLinkClientKey = string.Empty;
            c.Save();
            SurveyLinkKeyStore.Delete(KeyPath(false));
            Log.Information($"{LogTag} 這台忘記了和主機的配對。");
        }

        // =====================================================================
        //  端點（網路那側呼叫；任何執行緒）
        // =====================================================================

        void ISurveyLinkEndpoint.Log(string message) => Log.Information($"{LogTag} {message}");

        Func<uint, bool>? ISurveyLinkEndpoint.KnownItem => knownItem ?? (static _ => false);
        Func<uint, bool>? ISurveyLinkEndpoint.KnownWorld => knownWorld ?? (static _ => false);

        (string KeyId, byte[] Key)? ISurveyLinkEndpoint.PairedKey()
        {
            lock (gate)
            {
                // 兩個角色不會同時開（設定頁互斥），各自讀自己那一份。
                return host != null ? hostKey : clientKey;
            }
        }

        void ISurveyLinkEndpoint.SavePairedKey(string keyId, byte[] key)
        {
            var copy = (byte[])key.Clone();
            var asHost = host != null;
            lock (gate)
            {
                if (asHost)
                    hostKey = (keyId, copy);
                else
                    clientKey = (keyId, copy);
            }

            // 加密檔在呼叫端的執行緒（網路那側）寫；寫不進去就退回舊做法（明文放設定檔）並在聊天欄說明。
            var storeError = string.Empty;
            try
            {
                SurveyLinkKeyStore.Write(KeyPath(asHost), keyId, copy);
            }
            catch (Exception e)
            {
                storeError = e.GetType().Name;
            }

            var plainFallback = storeError.Length > 0 ? Convert.ToBase64String(copy) : string.Empty;
            frameworkQueue.Enqueue(() =>
            {
                var c = conf;
                if (asHost)
                {
                    c.SurveyLinkHostKeyId = keyId;
                    c.SurveyLinkHostKey = plainFallback;
                }
                else
                {
                    c.SurveyLinkClientKeyId = keyId;
                    c.SurveyLinkClientKey = plainFallback;
                    // 金鑰代號是連線端設定鍵的一部分；先記下新值，免得下一幀把剛配對好的連線拆掉重來。
                    clientKeyIdInUse = keyId;
                }

                c.Save();
                if (storeError.Length > 0)
                {
                    Log.Information($"{LogTag} 新的配對金鑰寫不進加密檔（{storeError}），改存在設定檔裡。");
                    ChatGui.PrintError("[Marketbuddy] " +
                                       "The new two-computer link key could not be saved to its encrypted file (??), so it was saved in the settings file instead. The link works as usual."
                                           .Loc(storeError));
                }
            });
        }

        void ISurveyLinkHostEndpoint.ClearPairedKey()
        {
            lock (gate)
            {
                hostKey = null;
            }

            frameworkQueue.Enqueue(() =>
            {
                var c = conf;
                c.SurveyLinkHostKeyId = string.Empty;
                c.SurveyLinkHostKey = string.Empty;
                c.Save();
                SurveyLinkKeyStore.Delete(KeyPath(true));
            });
        }

        private readonly string versionMismatchWhy = "different version - update both".Loc();

        string ISurveyLinkHostEndpoint.VersionMismatchWhy => versionMismatchWhy;

        /// <summary>主機這邊中止的最近一次配對（畫面用；null＝沒有）。</summary>
        internal (string Text, DateTime AtUtc)? LastPairRefusal { get; private set; }

        private DateTime lastPairRefusalChatUtc = DateTime.MinValue;

        void ISurveyLinkHostEndpoint.PairingRefused(string address, string code)
        {
            frameworkQueue.Enqueue(() =>
            {
                var text = code == "version"
                    ? "?? tried to pair with a different Marketbuddy version: update Marketbuddy on both computers to the same version, then pair again."
                        .Loc(address)
                    : "Pairing with ?? was stopped: what it revealed did not match what it committed to first (someone may be in between). Try pairing again."
                        .Loc(address);
                var now = DateTime.UtcNow;
                LastPairRefusal = (text, now);
                if (now - lastPairRefusalChatUtc < TimeSpan.FromSeconds(30))
                    return;
                lastPairRefusalChatUtc = now;
                ChatGui.PrintError("[Marketbuddy] " + text);
            });
        }

        OutgoingBatch? ISurveyLinkEndpoint.TakeOutgoing(int max)
        {
            if (!observations.IsLoaded)
                return null;
            var peek = observations.PeekOutbox(max);
            List<SurveyWorldRow> worlds;
            lock (gate)
            {
                worlds = client != null ? new List<SurveyWorldRow>(outgoingWorlds.Values) : [];
            }

            if (peek.Count == 0 && worlds.Count == 0)
                return null;
            var rows = new List<MarketObservation>(peek.Count);
            foreach (var (_, obs) in peek)
                rows.Add(obs);
            return new OutgoingBatch(peek.Count > 0 ? peek[^1].Seq : 0, rows, worlds);
        }

        void ISurveyLinkEndpoint.Acked(OutgoingBatch batch)
        {
            if (batch.Rows.Count > 0)
                observations.Ack(batch.UpToSeq);
            lock (gate)
            {
                foreach (var world in batch.Worlds)
                {
                    if (outgoingWorlds.TryGetValue(world.WorldId, out var now) && now == world)
                        outgoingWorlds.Remove(world.WorldId);
                }
            }

            digest.NoteSent(batch.Rows.Count);
            if (batch.Rows.Count >= BackfillLogThreshold || batch.Worlds.Count > 0)
                Log.Information($"{LogTag} 補傳完成：{batch.Rows.Count} 筆觀測、{batch.Worlds.Count} 個世界進度，還排著 {observations.OutboxCount} 筆。");
        }

        int? ISurveyLinkEndpoint.Receive(IReadOnlyList<MarketObservation> rows, IReadOnlyList<SurveyWorldRow> worlds)
        {
            if (!observations.IsLoaded)
            {
                _ = observations.BeginLoad();
                return null;
            }

            var accepted = new List<MarketObservation>();
            foreach (var row in rows)
            {
                if (observations.AcceptRemote(row) == SurveyObservationLog.Intake.Accepted)
                    accepted.Add(row);
            }

            var asHost = host != null;
            lock (gate)
            {
                pendingMerge.AddRange(accepted);
                if (asHost)
                    pendingHostWorlds.AddRange(worlds);
            }

            digest.NoteReceived(rows.Count, accepted.Count);
            if (worlds.Count > 0 || rows.Count >= BackfillLogThreshold)
                Log.Information(
                    $"{LogTag} 收到 {rows.Count} 筆觀測（新 {accepted.Count} 筆、重複 {rows.Count - accepted.Count} 筆）" +
                    $"{(worlds.Count > 0 ? $"、{worlds.Count} 個世界進度" : string.Empty)}。");
            return accepted.Count;
        }

        ClientStatus ISurveyLinkClientEndpoint.CurrentStatus() => status;

        Task<string?> ISurveyLinkClientEndpoint.HandleList(SharedList list)
            => OnFramework(() => survey.ApplyRemoteList(list));

        Task<string?> ISurveyLinkClientEndpoint.HandleCommand(RemoteCommand command)
            => OnFramework(() => survey.ExecuteRemote(command));

        /// <summary>排回 framework 執行緒做，並等它回答（有上限：遊戲卡住時回「逾時」而不是一直掛著）。</summary>
        private Task<string?> OnFramework(Func<string?> work) => frameworkCalls.Call(work);

        // =====================================================================
        //  伺服器資訊欄（視窗關著也看得到有沒有在跑、有沒有斷線）
        // =====================================================================

        private void UpdateDtr()
        {
            var text = string.Empty;
            var tooltip = string.Empty;
            var h = host;
            if (h != null && (h.IsConnected || conf.SurveyLinkHostKeyId.Length > 0))
            {
                var s = h.LatestStatus;
                if (!h.IsConnected)
                    text = "Survey: helper not connected".Loc();
                else if (s is { RemoteControlled: true, Mode: "full" })
                    text = "Full market: world ?? / ??, ?? / ?? item(s)".Loc(Math.Max(1, s.FullWorld), Math.Max(s.FullWorld, s.FullWorlds),
                        s.Processed, s.Total);
                else if (s is { RemoteControlled: true })
                    text = s.TourMax > 0
                        ? "Survey: helper world ?? / ??".Loc(Math.Max(1, s.TourStep), s.TourMax)
                        : "Survey: helper scanning".Loc();
                else if (s is { Halt.Length: > 0 })
                    text = "Survey: helper stopped".Loc();
                else
                    text = "Survey: helper idle".Loc();
                tooltip = s == null
                    ? "Click to open the price survey window.".Loc()
                    : $"{(s.WorldName.Length > 0 ? s.WorldName : "?")}  {s.Processed} / {s.Total}\n" +
                      $"{(s.TourStatus.Length > 0 ? s.TourStatus : s.StatusText)}\n" +
                      (s.Halt.Length > 0 && !s.RemoteControlled ? s.Halt + "\n" : string.Empty) +
                      "Click to open the price survey window.".Loc();
            }
            else if (survey.IsFullMarketActive || (client != null && survey.IsRemoteControlled))
            {
                text = survey.IsFullMarketActive
                    ? survey.IsRemoteControlled
                        ? "Full market scan run by the host".Loc()
                        : "Survey: full market scan".Loc()
                    : "Survey: run by the host".Loc();
                tooltip = (survey.TourStatus.Length > 0 ? survey.TourStatus : survey.StatusText) + "\n" +
                          "Click to open the price survey window.".Loc();
            }

            if (text.Length == 0)
            {
                if (dtr != null)
                    dtr.Shown = false;
                return;
            }

            if (dtr == null)
            {
                dtr = DtrBar.Get("Marketbuddy survey link");
                dtr.OnClick = _ => OpenWindow?.Invoke();
            }

            dtr.Shown = true;
            if (text != dtrText)
            {
                dtrText = text;
                dtr.Text = text;
            }

            dtr.Tooltip = tooltip;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;
            try
            {
                digest.Tick(DateTime.UtcNow, observations.IsLoaded ? observations.OutboxCount : 0, force: true);
            }
            catch
            {
                // 只是診斷。
            }

            try
            {
                host?.Dispose();
            }
            catch
            {
                // 收尾失敗不擋卸載。
            }

            try
            {
                frameworkCalls.FailPending("closing");
                client?.Dispose();
            }
            catch
            {
                // 收尾失敗不擋卸載。
            }

            host = null;
            client = null;
            try
            {
                dtr?.Remove();
            }
            catch
            {
                // 收尾失敗不擋卸載。
            }

            dtr = null;
            while (frameworkQueue.TryDequeue(out _))
            {
            }
        }
    }

    /// <summary>道具／世界表的存在判斷式。只在 framework 執行緒取表；判斷式可帶去執行緒池用。</summary>
    internal static class PriceSurveyItemSourceHelpers
    {
        internal static Func<uint, bool> KnownItem()
        {
            var sheet = DataManager.GetExcelSheet<Lumina.Excel.Sheets.Item>();
            return id => sheet.TryGetRow(id, out _);
        }

        /// <summary>
        /// 全市場掃描的道具清單：ItemSearchCategory&gt;0 且可交易，依 id 排序。表在這裡（framework 執行緒）取，
        /// 回傳的委派可以帶去執行緒池列舉。
        /// </summary>
        internal static Func<List<uint>> MarketableItemsBuilder()
        {
            var sheet = DataManager.GetExcelSheet<Lumina.Excel.Sheets.Item>();
            return () =>
            {
                var result = new List<uint>();
                foreach (var row in sheet)
                {
                    if (row.ItemSearchCategory.RowId > 0 && !row.IsUntradable)
                        result.Add(row.RowId);
                }

                result.Sort();
                return result;
            };
        }

        internal static Func<uint, bool> KnownWorld()
        {
            var sheet = DataManager.GetExcelSheet<Lumina.Excel.Sheets.World>();
            return id => sheet.TryGetRow(id, out _);
        }
    }
}
