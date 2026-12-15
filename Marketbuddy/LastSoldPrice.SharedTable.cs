using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Marketbuddy
{
    internal static partial class LastSoldPriceSource
    {
        private static volatile TcUniversalisHubPeek? sharedTable;

        /// <summary>共用表命中：results 裡的件（附資料取得時間）與 aggregated 已知解不開的件；<see cref="Served"/>＝兩者合併。</summary>
        private sealed record SharedHits(
            List<(ResultDto Result, DateTime StampUtc)> Results, IReadOnlySet<uint> NotListed, HashSet<uint> Served);

        /// <summary>
        /// 先問 TCToolbox 共用表（<see cref="TcUniversalisHubPeek"/>）：同一個世界、同一個 aggregated 端點的原始回應，
        /// 照 30 分鐘規則還夠新的才算命中。只讀表、不連網、不擲例外；開關關著、讀不到或沒命中回 null。
        /// </summary>
        /// <remarks>只從查詢迴圈（執行緒池）呼叫；設定只讀已載入的那一份，不在這條執行緒上讀檔。</remarks>
        private static SharedHits? PeekSharedTable(uint worldId, List<uint> batch)
        {
            if (sharedTable is not { } peek || Configuration.Loaded?.UseTcToolboxSharedPrices != true)
                return null;

            var hits = peek.Peek(worldId, batch, Math.Min(FreshMinutes, NoDataMinutes) * 60_000L, out var failed);
            if (failed)
                Stats.PeekFailed();
            if (hits == null || hits.Count == 0)
                return null;

            try
            {
                var results = new List<(ResultDto Result, DateTime StampUtc)>();
                var served = new HashSet<uint>(hits.NotListed);
                if (hits.FetchedAtMs.Count > 0)
                {
                    var json = JsonSerializer.Deserialize<AggregatedResponse>(hits.Body, JsonOptions);
                    foreach (var result in json?.results ?? [])
                    {
                        if (!hits.FetchedAtMs.TryGetValue(result.itemId, out var at) || !served.Add(result.itemId))
                            continue;
                        // 戳記不晚於現在：提供端容許取得時間比現在晚一點，那段不能算進有效期限。
                        results.Add((result, DateTimeOffset.FromUnixTimeMilliseconds(Math.Min(at, hits.NowMs)).UtcDateTime));
                    }
                }

                return served.Count == 0 ? null : new SharedHits(results, hits.NotListed, served);
            }
            catch (Exception)
            {
                // 表裡的元素轉不過來就整批照舊自己查；只計數，不逐次記錄。
                Stats.PeekFailed();
                return null;
            }
        }

        /// <summary>命中件寫進快取（戳記＝資料取得時間）；aggregated 解不開的件交給 v3 補查。</summary>
        private static void StoreSharedHits(SharedHits shared, uint worldId, ExclusionSnapshot ex,
            Dictionary<uint, RecentSales>? medians, Dictionary<uint, DcListings>? dc, HashSet<uint> unresolved)
        {
            foreach (var (result, stampUtc) in shared.Results)
                Store(worldId, result.itemId, BuildEntry(result, worldId, ex, medians, dc, stampUtc));
            unresolved.UnionWith(shared.NotListed);
        }
    }
}
