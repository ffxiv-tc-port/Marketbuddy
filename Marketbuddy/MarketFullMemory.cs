using System;
using System.Collections.Generic;

namespace Marketbuddy
{
    // 本檔只有純資料與純函式：不讀遊戲記憶體、不碰 Dalamud，離線測試直接編這個檔。

    /// <summary>
    /// 批次上架當場從市場容器數到「已滿」的記憶，只放記憶體（插件重載就清空、不寫檔）。
    /// 滿格那一刻出售清單通常已經關了，觀察者記不到快照；沒有這份記憶，下一趟背包上架巡迴會再去白跑一次。
    /// 契約與快照相同：之後的賣出看不到，只會多算、不會少算。同一名僱員之後任何一次確認過的出售清單讀取
    /// （時刻不早於記下時刻）都取代它，即使內容跟基準線一樣、基準線沒有換。
    /// 呼叫點都在 framework 執行緒上，仍上鎖：失敗形式是字典本身壞掉，不是拿到舊值。
    /// </summary>
    internal static class MarketFullMemory
    {
        internal readonly record struct Entry(int Listed, DateTime AtUtc);

        private static readonly Dictionary<ulong, Entry> Entries = new();

        private static readonly object Gate = new();

        /// <summary>記下這名僱員此刻已滿（<paramref name="listed"/> 是當場數到的已佔格數）。</summary>
        internal static void Note(ulong retainerId, int listed, DateTime atUtc)
        {
            if (retainerId == 0)
                return;
            lock (Gate)
            {
                Entries[retainerId] = new Entry(listed, atUtc);
            }
        }

        /// <summary>出售清單確認過一次讀取：時刻不早於記下時刻的就拿掉那筆記憶。回 true＝有拿掉。</summary>
        internal static bool TrySupersede(ulong retainerId, DateTime observedAtUtc, out Entry removed)
        {
            lock (Gate)
            {
                if (Entries.TryGetValue(retainerId, out removed) && removed.AtUtc <= observedAtUtc)
                {
                    Entries.Remove(retainerId);
                    return true;
                }
            }

            removed = default;
            return false;
        }

        /// <summary>
        /// 把記憶併進快照值：快照比記憶新就用快照；記憶比較新（或沒有快照）時取兩者較大的格數、時刻用記憶的。
        /// 回 true＝結果用到了記憶。
        /// </summary>
        internal static bool Apply(ulong retainerId, ref int? listed, ref DateTime? recordedAtUtc)
        {
            Entry entry;
            lock (Gate)
            {
                if (!Entries.TryGetValue(retainerId, out entry))
                    return false;
            }

            if (listed is not null && recordedAtUtc is { } snapshotAt && snapshotAt >= entry.AtUtc)
                return false;
            listed = Math.Max(listed ?? 0, entry.Listed);
            recordedAtUtc = entry.AtUtc;
            return true;
        }

        internal static void Clear()
        {
            lock (Gate)
            {
                Entries.Clear();
            }
        }
    }
}
