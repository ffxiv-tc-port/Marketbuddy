using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace Marketbuddy
{
    // 本檔契約：不引用 Dalamud（離線測試直接編它）；不做 I/O、不寫 log。

    /// <summary>
    /// 依世界分開存的快取：目前世界一份（<see cref="Current"/>），離開過的世界各留一份，
    /// 最多留 <see cref="MaxRetained"/> 份（最久沒回去的先丟）。每次換世界，所有留著的份都先篩掉 <c>keep</c> 不收的項目，空了就整份丟。
    /// 執行緒：<see cref="Switch"/>／<see cref="Clear"/> 只在同一條執行緒上呼叫；<see cref="Current"/>／<see cref="For"/> 任何執行緒都可以。
    /// </summary>
    internal sealed class WorldCacheShelf<TValue> where TValue : class
    {
        private readonly object gate = new();
        private readonly Dictionary<uint, (ConcurrentDictionary<uint, TValue> Bucket, long LeftAt)> retained = new();
        private long leaveCounter;
        private volatile ConcurrentDictionary<uint, TValue> current = new();
        private uint currentWorld;

        internal WorldCacheShelf(int maxRetained) => MaxRetained = Math.Max(0, maxRetained);

        /// <summary>除了目前世界之外最多留幾個世界的份。</summary>
        internal int MaxRetained { get; }

        /// <summary>目前世界那一份；換世界時整個換掉（不是清空），所以讀的人拿到的永遠是某一個世界完整的一份。</summary>
        internal ConcurrentDictionary<uint, TValue> Current => current;

        internal uint CurrentWorld
        {
            get
            {
                lock (gate)
                    return currentWorld;
            }
        }

        /// <summary>留著的世界數（不含目前世界）。</summary>
        internal int RetainedCount
        {
            get
            {
                lock (gate)
                    return retained.Count;
            }
        }

        /// <summary>
        /// 換到 <paramref name="world"/>：目前那份收起來，那個世界有留著的就拿回來，否則從空的開始。
        /// 回 false＝本來就在這個世界，什麼都沒動。
        /// </summary>
        internal bool Switch(uint world, Func<TValue, bool> keep)
        {
            lock (gate)
            {
                if (world == currentWorld)
                    return false;

                var leaving = current;
                if (currentWorld != 0)
                    retained[currentWorld] = (leaving, ++leaveCounter);

                PruneLocked(keep);

                current = retained.Remove(world, out var back) ? back.Bucket : new ConcurrentDictionary<uint, TValue>();
                currentWorld = world;

                while (retained.Count > MaxRetained)
                    EvictOldestLocked();
                return true;
            }
        }

        /// <summary>這個世界那一份；目前世界回 <see cref="Current"/>，沒留著（從沒來過或被丟掉了）回 null。</summary>
        internal ConcurrentDictionary<uint, TValue>? For(uint world)
        {
            lock (gate)
            {
                if (world == currentWorld)
                    return current;
                return retained.TryGetValue(world, out var r) ? r.Bucket : null;
            }
        }

        /// <summary>所有世界的份一起丟掉（目前世界那份原地清空）。</summary>
        internal void Clear()
        {
            lock (gate)
            {
                retained.Clear();
                current.Clear();
            }
        }

        private void PruneLocked(Func<TValue, bool> keep)
        {
            List<uint>? empty = null;
            foreach (var (world, r) in retained)
            {
                foreach (var kv in r.Bucket)
                {
                    if (!keep(kv.Value))
                        r.Bucket.TryRemove(kv);
                }

                if (r.Bucket.IsEmpty)
                    (empty ??= []).Add(world);
            }

            if (empty == null)
                return;
            foreach (var world in empty)
                retained.Remove(world);
        }

        private void EvictOldestLocked()
        {
            var oldest = 0u;
            var oldestAt = long.MaxValue;
            foreach (var (world, r) in retained)
            {
                if (r.LeftAt < oldestAt)
                {
                    oldestAt = r.LeftAt;
                    oldest = world;
                }
            }

            retained.Remove(oldest);
        }
    }

    /// <summary>
    /// 同一份設定、同一個版號、同一個掛售世界拍出來的快照只拍一次，換回來時拿回同一個實例。
    /// 設定實例或版號一變，之前拍的全部作廢（版號只增不減，舊的再也對不上）。
    /// </summary>
    internal sealed class SnapshotBook<T> where T : class
    {
        private readonly Dictionary<uint, T> bySellingWorld = new();
        private object? owner;
        private int revision;

        internal bool TryGet(object owner, int revision, uint sellingWorld, out T snapshot)
        {
            if (!ReferenceEquals(this.owner, owner) || this.revision != revision)
            {
                snapshot = null!;
                return false;
            }

            return bySellingWorld.TryGetValue(sellingWorld, out snapshot!);
        }

        internal void Add(object owner, int revision, uint sellingWorld, T snapshot)
        {
            if (!ReferenceEquals(this.owner, owner) || this.revision != revision)
            {
                bySellingWorld.Clear();
                this.owner = owner;
                this.revision = revision;
            }

            bySellingWorld[sellingWorld] = snapshot;
        }
    }
}
