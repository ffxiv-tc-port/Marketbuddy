using System;
using System.Threading;
using System.Threading.Tasks;

namespace Marketbuddy.Common
{
    // 本檔契約：不引用 Dalamud（離線探針直接編它）。

    /// <summary>
    /// 整份重寫式紀錄檔的存檔迴圈：擁有者持有自己的鎖改內容時 <see cref="Revision"/>++，出鎖後呼叫 <see cref="Kick"/>。
    /// 存檔在執行緒池上、同時只有一個；寫完那一代之前又有新改動就再寫一次。
    /// 🔴 <see cref="Revision"/>／<see cref="SavedRevision"/> 只在持有建構時給的鎖時碰（讀也一樣）。
    /// </summary>
    internal sealed class CsvRevisionSaver<TSnapshot>
    {
        private readonly object gate;
        private readonly Func<TSnapshot> snapshotLocked;
        private readonly Action<TSnapshot> write;
        private readonly Action<Exception> reportFailure;

        /// <summary>單一飛行閘：0＝沒有存檔工作在跑，1＝有。</summary>
        private int saving;

        /// <summary>每改一次 +1；與 <see cref="SavedRevision"/> 不同＝還有東西沒落地。</summary>
        internal long Revision;

        internal long SavedRevision;

        /// <param name="gate">擁有者的鎖；<paramref name="snapshotLocked"/> 在鎖內被呼叫，只能拷貝、不做 I/O。</param>
        /// <param name="write">在執行緒池、鎖外呼叫；失敗照常擲出。</param>
        /// <param name="reportFailure">寫入擲例外時呼叫（只報一次由擁有者自己管）。</param>
        internal CsvRevisionSaver(object gate, Func<TSnapshot> snapshotLocked, Action<TSnapshot> write,
            Action<Exception> reportFailure)
        {
            this.gate = gate;
            this.snapshotLocked = snapshotLocked;
            this.write = write;
            this.reportFailure = reportFailure;
        }

        internal void Kick()
        {
            if (Interlocked.CompareExchange(ref saving, 1, 0) != 0)
                return;
            Task.Run(SaveLoop);
        }

        private void SaveLoop()
        {
            try
            {
                while (true)
                {
                    TSnapshot batch;
                    long at;
                    lock (gate)
                    {
                        if (Revision == SavedRevision)
                            break;
                        at = Revision;
                        batch = snapshotLocked();
                    }

                    write(batch);

                    lock (gate)
                    {
                        SavedRevision = at;
                    }
                }
            }
            catch (Exception e)
            {
                reportFailure(e);

                // 放棄這一代、不重試：寫不進去的原因（檔案被開著、目錄唯讀）不會馬上消失，
                // finally 的「還有新東西就再踢一次」會變成燒 CPU 的死迴圈；下一次改動自然會再寫。
                lock (gate)
                {
                    SavedRevision = Revision;
                }
            }
            finally
            {
                Volatile.Write(ref saving, 0);

                bool again;
                lock (gate)
                {
                    again = Revision != SavedRevision;
                }

                if (again)
                    Kick();
            }
        }
    }
}
