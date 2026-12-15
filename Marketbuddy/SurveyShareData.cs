using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Marketbuddy
{
    // 本檔契約：不引用 Dalamud（離線測試直接編它）。
    // 兩台之間共享的單位是「市場觀測」（某世界某道具一次查價的事實）。我方價（OurPrice）與
    // 「最低價是不是我的」（LowestIsOurs）是單邊視角，不上線；收到的一方用自己的清單與僱員在本地算。

    /// <summary>某個世界某件道具一次查價的結果。價格 -1＝沒有掛單或不知道；賣家僱員 0＝不知道。</summary>
    /// <param name="Sales">同一次查詢回來的成交紀錄摘要；舊檔、舊對端、快取命中都是「不知道」（<see cref="SaleSummary.Known"/>＝false）。</param>
    internal readonly record struct MarketObservation(
        DateTime AtUtc,
        uint WorldId,
        string WorldName,
        uint ItemId,
        long LowestNq,
        ulong LowestNqRetainer,
        long LowestHq,
        ulong LowestHqRetainer,
        int ListingCount,
        string Source,
        int GateIntervalMs,
        string Verdict,
        SaleSummary Sales = default)
    {
        /// <summary>這一次真的問到答案（有人賣或確認沒人賣）。</summary>
        public bool Answered => Verdict is "ok" or "empty";

        /// <summary>問到答案、沒人在賣，而且這一頁成交紀錄確認是空的（成交不知道時是 false）。</summary>
        public bool NothingAtAll => Verdict == "empty" && Sales.Known && Sales.PageCount == 0;
    }

    /// <summary>
    /// 市場查詢附帶的成交紀錄（遊戲一頁最多 20 筆，由新到舊）的摘要。
    /// <para>🔑 <see cref="Known"/>＝false 時其餘欄位一律無意義（＝不知道，不是 0）。價格 -1／時間 MinValue＝這一頁沒有那個品質的成交。</para>
    /// </summary>
    internal readonly record struct SaleSummary(
        bool Known,
        long LastNq,
        DateTime LastNqUtc,
        long LastHq,
        DateTime LastHqUtc,
        int RecentCount,
        int PageCount)
    {
        internal const int RecentDays = 7;
        internal const int MaxPageCount = 100;

        internal static SaleSummary FromPage(IEnumerable<(long UnitPrice, bool Hq, DateTime AtUtc)> sales, DateTime nowUtc)
        {
            long lastNq = -1, lastHq = -1;
            DateTime nqAt = DateTime.MinValue, hqAt = DateTime.MinValue;
            int recent = 0, page = 0;
            var cutoff = nowUtc.AddDays(-RecentDays);
            foreach (var (price, hq, at) in sales)
            {
                if (page >= MaxPageCount)
                    break;
                page++;
                if (at >= cutoff)
                    recent++;
                if (hq && at > hqAt)
                {
                    hqAt = at;
                    lastHq = price;
                }
                else if (!hq && at > nqAt)
                {
                    nqAt = at;
                    lastNq = price;
                }
            }

            return new SaleSummary(true, lastNq, nqAt, lastHq, hqAt, recent, page);
        }
    }

    /// <summary>主機推給另一台的清單裡的一件。</summary>
    internal readonly record struct SharedListItem(uint ItemId, bool Hq);

    /// <summary>主機推過去的清單（已驗證）。</summary>
    internal sealed class SharedList
    {
        public required string ListId;
        public required DateTime ExportedUtc;
        public required string SourceKey;
        public required List<SharedListItem> Items;

        /// <summary>主機的排除世界；代掃時與這台自己的排除清單取聯集。</summary>
        public required HashSet<uint> ExcludedWorlds;

        /// <summary>主機那份世界進度（給「去資料最舊的世界」看兩邊合起來的新舊）。ContentId 一律 0。</summary>
        public required List<SurveyWorldRow> HostWorlds;
    }

    internal static class SurveyShare
    {
        /// <summary>＝<c>Configuration.MAX_PRICE</c>（本檔不引用設定類別）。</summary>
        internal const long MaxPrice = 999_999_999;

        /// <summary>
        /// 一份清單最多幾件。🔑 留給「全伺服器掃描」：台服可上市場的道具約 1.6 萬件，
        /// 清單分批傳（<see cref="ListChunkItems"/>），總量不卡在單則封包上限。
        /// </summary>
        internal const int MaxListItems = 60_000;

        internal const int ListChunkItems = 5_000;
        internal const int MaxObservationBatch = 2_000;
        internal const int MaxWorldsPerMessage = 64;
        internal const int MaxIdLength = 48;
        internal const int MaxWorldNameLength = 64;
        internal const int MaxListingCount = 10_000;
        internal const int MaxGateIntervalMs = 600_000;
        internal const int MaxPlannedTotal = 1_000_000;
        internal const int MaxReasonLength = 300;

        private static readonly DateTime EarliestPlausibleUtc = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>同一件道具在同一個世界、同一秒的觀測＝同一筆。</summary>
        internal static DateTime TruncateToSecond(DateTime utc)
            => new(utc.Ticks - (utc.Ticks % TimeSpan.TicksPerSecond), DateTimeKind.Utc);

        /// <summary>
        /// 一筆觀測換成「我方」記錄列：用<b>本地</b>的清單價與<b>本地</b>的僱員判斷最低價是不是自己的。
        /// 規則逐字照巡檢原本的寫法：最低價不知道、或不知道我方有哪些僱員時寫 -1，不寫 0。
        /// </summary>
        internal static PriceSurveyRow ToRow(MarketObservation o, bool hq, long ourPrice, IReadOnlySet<ulong> ownRetainers)
        {
            var lowest = hq ? o.LowestHq : o.LowestNq;
            var lowestRetainer = hq ? o.LowestHqRetainer : o.LowestNqRetainer;
            var lowestIsOurs = lowest < 0 || ownRetainers.Count == 0
                ? -1
                : ownRetainers.Contains(lowestRetainer) ? 1 : 0;
            return new PriceSurveyRow(o.AtUtc, o.WorldId, o.WorldName, o.ItemId, hq, ourPrice,
                o.LowestNq, o.LowestHq, lowestIsOurs, o.ListingCount, o.Source, o.GateIntervalMs, o.Verdict);
        }

        /// <summary>
        /// 一批觀測換成本地記錄列：只有本地清單上有的 (道具, 品質) 才產生列——
        /// 沒在賣的東西寫進 price_survey.csv 只會多出一堆「我方價不知道」的幽靈列。
        /// </summary>
        internal static List<PriceSurveyRow> ToRows(IEnumerable<MarketObservation> observations,
            IReadOnlyDictionary<uint, List<(bool Hq, long OurPrice)>> localList, IReadOnlySet<ulong> ownRetainers)
        {
            var rows = new List<PriceSurveyRow>();
            foreach (var o in observations)
            {
                if (!localList.TryGetValue(o.ItemId, out var mine))
                    continue;
                foreach (var (hq, ourPrice) in mine)
                    rows.Add(ToRow(o, hq, ourPrice, ownRetainers));
            }

            return rows;
        }

        // =====================================================================
        //  不受信任輸入的驗證
        // =====================================================================

        /// <returns>null＝通過；否則是拒收原因代碼。</returns>
        internal static string? Validate(in MarketObservation o, Func<uint, bool>? isKnownItem,
            Func<uint, bool>? isKnownWorld, DateTime nowUtc)
        {
            if (o.AtUtc < EarliestPlausibleUtc || o.AtUtc > nowUtc.AddDays(1))
                return "bad-time";
            if (o.WorldId == 0 || (isKnownWorld != null && !isKnownWorld(o.WorldId)))
                return "unknown-world";
            if (!IsPlainName(o.WorldName))
                return "bad-name";
            if (o.ItemId == 0 || (isKnownItem != null && !isKnownItem(o.ItemId)))
                return "unknown-item";
            if (!IsPrice(o.LowestNq) || !IsPrice(o.LowestHq))
                return "bad-price";
            if (o.ListingCount < -1 || o.ListingCount > MaxListingCount)
                return "bad-count";
            if (o.Source is not ("live" or "cache"))
                return "bad-source";
            if (o.GateIntervalMs < 0 || o.GateIntervalMs > MaxGateIntervalMs)
                return "bad-gate";
            if (o.Verdict is not ("ok" or "empty" or "refused" or "timeout"))
                return "bad-verdict";
            return Validate(o.Sales, nowUtc);
        }

        /// <summary>
        /// 另一台送來的時間最多可以比這台的時鐘快多少。🔑 只套在網路收進來的資料：未來時間會一直壓過真的新資料；
        /// 讀自己的檔仍用 <see cref="Validate(in MarketObservation, Func{uint,bool}?, Func{uint,bool}?, DateTime)"/> 的一天，免得時鐘調過之後丟掉自己的舊列。
        /// </summary>
        internal static TimeSpan MaxIncomingClockAhead => TimeSpan.FromMinutes(5);

        /// <returns>null＝通過；"future-time"＝比這台的時鐘快太多。</returns>
        internal static string? IncomingClockCheck(DateTime atUtc, DateTime nowUtc)
            => atUtc > nowUtc + MaxIncomingClockAhead ? "future-time" : null;

        /// <summary>收到的成交摘要裡有比這台時鐘快太多的時間＝整份當不知道。</summary>
        internal static bool SalesFromTheFuture(in SaleSummary s, DateTime nowUtc)
            => s.Known && (IncomingClockCheck(s.LastNqUtc, nowUtc) != null || IncomingClockCheck(s.LastHqUtc, nowUtc) != null);

        /// <returns>null＝通過；否則是拒收原因代碼。不知道的摘要一律通過（內容不會被讀）。</returns>
        internal static string? Validate(in SaleSummary s, DateTime nowUtc)
        {
            if (!s.Known)
                return null;
            if (!IsPrice(s.LastNq) || !IsPrice(s.LastHq) || s.LastNq == 0 || s.LastHq == 0)
                return "bad-sales";
            if (!IsSaleTime(s.LastNqUtc, s.LastNq, nowUtc) || !IsSaleTime(s.LastHqUtc, s.LastHq, nowUtc))
                return "bad-sales";
            if (s.PageCount < 0 || s.PageCount > SaleSummary.MaxPageCount || s.RecentCount < 0 || s.RecentCount > s.PageCount)
                return "bad-sales";
            return null;
        }

        private static bool IsSaleTime(DateTime at, long price, DateTime nowUtc)
            => price < 0
                ? at == DateTime.MinValue
                : at >= new DateTime(2013, 1, 1, 0, 0, 0, DateTimeKind.Utc) && at <= nowUtc.AddDays(1);

        /// <returns>null＝通過；否則是拒收原因代碼。</returns>
        internal static string? Validate(in SurveyWorldRow w, Func<uint, bool>? isKnownWorld, DateTime nowUtc)
        {
            if (w.AtUtc < EarliestPlausibleUtc || w.AtUtc > nowUtc.AddDays(1))
                return "bad-time";
            if (w.WorldId == 0 || (isKnownWorld != null && !isKnownWorld(w.WorldId)))
                return "unknown-world";
            if (!IsPlainName(w.WorldName))
                return "bad-name";
            if (w.PlannedTotal < 0 || w.PlannedTotal > MaxPlannedTotal || w.Surveyed < 0 || w.Surveyed > w.PlannedTotal)
                return "bad-progress";
            return null;
        }

        internal static bool IsPrice(long price) => price >= -1 && price <= MaxPrice;

        internal static bool IsPlainName(string? s)
        {
            if (s == null || s.Length > MaxWorldNameLength)
                return false;
            foreach (var c in s)
            {
                if (char.IsControl(c))
                    return false;
            }

            return true;
        }

        /// <summary>收到的原因文字只拿來顯示：夾長度、去掉控制字元。</summary>
        internal static string CleanText(string? s)
        {
            if (string.IsNullOrEmpty(s))
                return string.Empty;
            var chars = new List<char>(Math.Min(s.Length, MaxReasonLength));
            foreach (var c in s)
            {
                if (chars.Count >= MaxReasonLength)
                    break;
                chars.Add(char.IsControl(c) ? ' ' : c);
            }

            return new string(chars.ToArray());
        }

        // =====================================================================
        //  識別碼與位址
        // =====================================================================

        internal static string NewListId(DateTime utc, int random)
            => utc.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + "-" +
               (random & 0xFFFF).ToString("x4", CultureInfo.InvariantCulture);

        /// <summary>代號只准英數、連字號、底線（會進 log 與狀態列）。</summary>
        internal static bool IsSafeId(string? id)
        {
            if (string.IsNullOrEmpty(id) || id.Length > MaxIdLength)
                return false;
            foreach (var c in id)
            {
                if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '-' or '_'))
                    return false;
            }

            return true;
        }

        internal static string NormaliseSourceKey(string? key)
            => key is "csv" or "allagantools" or "sell-list" ? key : "imported";

        /// <summary>
        /// 只收私有位址：RFC1918（10/8、172.16/12、192.168/16）與本機迴路（127/8、::1）。
        /// IPv4 對應的 IPv6 位址先還原再判。
        /// </summary>
        internal static bool IsPrivateAddress(IPAddress? address)
        {
            if (address == null)
                return false;
            if (address.IsIPv4MappedToIPv6)
                address = address.MapToIPv4();
            if (IPAddress.IsLoopback(address))
                return true;
            if (address.AddressFamily != AddressFamily.InterNetwork)
                return false;
            var b = address.GetAddressBytes();
            return b[0] == 10
                   || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                   || (b[0] == 192 && b[1] == 168);
        }

        /// <summary>解析「IPv4[:埠]」。不接受主機名稱：插件不做名稱解析。</summary>
        internal static bool TryParseEndpoint(string? text, int defaultPort, out IPEndPoint endpoint)
        {
            endpoint = null!;
            var s = text?.Trim() ?? string.Empty;
            if (s.Length == 0)
                return false;
            var port = defaultPort;
            var colon = s.LastIndexOf(':');
            if (colon > 0)
            {
                if (!int.TryParse(s[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port)
                    || port is < 1 or > 65535)
                    return false;
                s = s[..colon];
            }

            if (!IPAddress.TryParse(s, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
                return false;
            endpoint = new IPEndPoint(address, port);
            return true;
        }

        // =====================================================================
        //  遠端開始的閘門（純判斷；遊戲狀態由呼叫端讀好帶進來）
        // =====================================================================

        /// <summary>
        /// 主機要求「開始一輪」時，這台能不能接。回 null＝可以；否則是要傳回主機畫面的原因。
        /// 順序就是優先序：使用者沒同意永遠排第一。
        /// </summary>
        internal static string? RemoteStartBlock(bool consent, bool listMatches, string? busyReason,
            string? alreadyRunningReason, string? canArmReason, string? canStartReason)
        {
            if (!consent)
                return "consent";
            if (!listMatches)
                return "list";
            if (!string.IsNullOrEmpty(busyReason))
                return busyReason;
            if (!string.IsNullOrEmpty(alreadyRunningReason))
                return alreadyRunningReason;
            if (!string.IsNullOrEmpty(canArmReason))
                return canArmReason;
            if (!string.IsNullOrEmpty(canStartReason))
                return canStartReason;
            return null;
        }

        /// <summary>
        /// 「只綁指定網卡」的設定值：空字串＝所有網卡（<paramref name="bind"/> null，原行為）；
        /// 否則要是私有 IPv4，不是就回 false（呼叫端不開主機，不退回所有網卡）。
        /// </summary>
        internal static bool TryParseBindAddress(string? value, out IPAddress? bind)
        {
            bind = null;
            if (string.IsNullOrWhiteSpace(value))
                return true;
            if (!IPAddress.TryParse(value.Trim(), out var address) || address.AddressFamily != AddressFamily.InterNetwork
                || !IsPrivateAddress(address))
                return false;
            bind = address;
            return true;
        }

        /// <summary>
        /// 主機收到全艦隊急停時要不要送「停止」給另一台。<paramref name="remoteControlled"/>＝最後一份狀態裡的旗標，null＝還沒收到狀態。
        /// 連著：狀態說沒在跑主機交辦的就不送（對方會回「沒有在跑」），其餘都送。
        /// 沒連著：最後狀態說在跑＝<paramref name="unreachable"/>，呼叫端要說明送不出去。
        /// </summary>
        internal static bool ShouldSendEmergencyStop(bool connected, bool? remoteControlled, out bool unreachable)
        {
            unreachable = !connected && remoteControlled == true;
            return connected && remoteControlled != false;
        }

        /// <summary>
        /// 遠端開始一輪之前：這台能掃的世界（站的世界＋可前往的，去掉不可掃的）是不是全都在保留時數內整份掃過這份清單。
        /// 是＝回那些世界與距今幾小時（拒絕原因用）；否則 null。「整份掃過」的判準與代掃挑下一個世界相同。
        /// 🔑 不知道就不拒：保留時數 0、可前往清單是空的、任一能掃的世界沒有整份掃過的紀錄，都回 null。
        /// </summary>
        internal static List<(string Name, double HoursAgo)>? RemoteListAllFresh(
            uint currentWorldId, string currentWorldName, IReadOnlyList<(uint WorldId, string Name)> travelTargets,
            Func<uint, bool> offLimits, Func<uint, SurveyWorldRow?> progress, int skipHours, DateTime nowUtc)
        {
            if (skipHours <= 0 || currentWorldId == 0 || travelTargets.Count == 0)
                return null;
            var window = TimeSpan.FromHours(skipHours);
            var fresh = new List<(string, double)>();
            for (var i = -1; i < travelTargets.Count; i++)
            {
                var (id, name) = i < 0 ? (currentWorldId, currentWorldName) : travelTargets[i];
                if (offLimits(id))
                    continue;
                if (progress(id) is not { Completed: true } row || nowUtc - row.AtUtc >= window)
                    return null;
                fresh.Add((name, Math.Max(0, (nowUtc - row.AtUtc).TotalHours)));
            }

            return fresh.Count > 0 ? fresh : null;
        }
    }

    /// <summary>
    /// 代掃那台的「本機停過」門閂：這台按過暫停、停止、解除武裝或收到 Marketbuddy.StopAll 之後，
    /// 主機遠端的開始與繼續一律拒絕，直到這台的使用者親手按開始、繼續、武裝，或重新勾選允許遠端控制。
    /// 🔴 只會讓遠端更難啟動；暫停與停止照收。單執行緒（framework／繪製）呼叫，不加鎖。
    /// </summary>
    internal sealed class LocalHaltLatch
    {
        /// <summary>null＝沒有門閂；否則是設門閂的那個原因（已在地化）。</summary>
        internal string? Reason { get; private set; }

        /// <summary>同一個門閂期間只回報一次（聊天欄與 log）。</summary>
        internal bool Announced { get; set; }

        internal void Set(string reason)
        {
            Reason = reason;
            Announced = false;
        }

        internal void ClearByLocalUser()
        {
            Reason = null;
            Announced = false;
        }

        internal bool Blocks(RemoteCommandKind kind)
            => Reason != null && kind is RemoteCommandKind.Start or RemoteCommandKind.FullStart or RemoteCommandKind.Resume;
    }

    /// <summary>
    /// 主機側：另一台在主機交辦的一輪（代掃或全市場）途中斷線，重連後那一輪已經不在，就回一次那個世界名（提示用）。
    /// 🔴 只回文字、不碰連線：市場自動化禁止事件驅動的自動接手，要接續一律由使用者再按開始。
    /// 單執行緒（framework）呼叫，不加鎖。
    /// </summary>
    internal sealed class HelperInterruptWatch
    {
        private long seenConnection = -1;
        private bool running;
        private string runningWorld = string.Empty;
        private bool pending;
        private string pendingWorld = string.Empty;

        /// <param name="connection">連線序號（每條新連線不同）。</param>
        /// <param name="status">這條連線收到的最新狀態；新連線還沒送狀態時為 null。</param>
        /// <returns>要提示的世界名（空字串＝不知道）；null＝這一格沒事。</returns>
        internal string? Observe(long connection, bool connected, ClientStatus? status)
        {
            if (connection != seenConnection)
            {
                seenConnection = connection;
                MarkInterrupted();
            }

            if (!connected)
            {
                MarkInterrupted();
                return null;
            }

            if (status == null)
                return null;

            if (pending)
            {
                pending = false;
                // 停下時帶了原因＝那一輪是自己收場的（交給「另一台停了」那則），不是斷線弄丟的。
                if (!status.RemoteControlled && status.Halt.Length == 0)
                {
                    running = false;
                    return pendingWorld;
                }
            }

            running = status.RemoteControlled;
            if (running)
                runningWorld = status.WorldName;
            return null;
        }

        /// <summary>換了一個主機物件（關掉再開）：舊的連線序號不再有意義，從頭看。</summary>
        internal void Reset()
        {
            seenConnection = -1;
            running = false;
            pending = false;
        }

        private void MarkInterrupted()
        {
            if (!running)
                return;
            running = false;
            pending = true;
            pendingWorld = runningWorld;
        }
    }
}
