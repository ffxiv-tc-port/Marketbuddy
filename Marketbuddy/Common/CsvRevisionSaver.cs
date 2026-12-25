using System;
using System.Threading;
using System.Threading.Tasks;

namespace Marketbuddy.Common
{
    // 本檔契約：不引用 Dalamud（離線探針直接編它）。

    /// <summary>
    /// 整份重寫式紀錄檔的讀檔與存檔：擁有者持有自己的鎖改內容時 <see cref="Revision"/>++，出鎖後呼叫 <see cref="Kick"/>。
    /// 存檔在執行緒池上、同時只有一個；寫完那一代之前又有新改動就再寫一次。
    /// 🔴 <see cref="Loaded"/> 之前 <see cref="Kick"/> 不存檔：還沒讀到就整份重寫＝拿空的蓋掉原檔。
    /// 🔴 <see cref="Revision"/>／<see cref="SavedRevision"/> 只在持有建構時給的鎖時碰（讀也一樣）。
    /// </summary>
    internal sealed class CsvRevisionSaver<TSnapshot>
    {
        private readonly object gate;
        private readonly Func<TSnapshot> snapshotLocked;
        private readonly Action<TSnapshot> write;
        private readonly string title;
        private readonly string fileName;
        private readonly string writeFailureNote;
        private readonly Action<Exception, string> logFailure;
        private readonly Action<string> logInfo;

        private int loadStarted;
        private int loadFailures;
        private int readFailureLogged;
        private int writeFailureLogged;
        private volatile bool loaded;

        /// <summary>單一飛行閘：0＝沒有存檔工作在跑，1＝有。</summary>
        private int saving;

        /// <summary>每改一次 +1；與 <see cref="SavedRevision"/> 不同＝還有東西沒落地。</summary>
        internal long Revision;

        internal long SavedRevision;

        /// <param name="gate">擁有者的鎖；<paramref name="snapshotLocked"/> 在鎖內被呼叫，只能拷貝、不做 I/O。</param>
        /// <param name="write">在執行緒池、鎖外呼叫；失敗照常擲出。</param>
        /// <param name="title">log 裡的紀錄名稱。</param>
        /// <param name="writeFailureNote">寫入失敗時補的那句後果（含句尾標點，可空）。</param>
        /// <param name="logFailure">讀取、寫入失敗各最多呼叫一次。</param>
        internal CsvRevisionSaver(object gate, Func<TSnapshot> snapshotLocked, Action<TSnapshot> write,
            string title, string fileName, string writeFailureNote,
            Action<Exception, string> logFailure, Action<string> logInfo)
        {
            this.gate = gate;
            this.snapshotLocked = snapshotLocked;
            this.write = write;
            this.title = title;
            this.fileName = fileName;
            this.writeFailureNote = writeFailureNote;
            this.logFailure = logFailure;
            this.logInfo = logInfo;
        }

        /// <summary>檔案讀完、也併進記憶體了沒。</summary>
        internal bool Loaded => loaded;

        /// <summary>讀過而且失敗、還沒讀到（重讀照排）；畫面用它分辨「讀取中」與「讀不到」。</summary>
        internal bool ReadFailing => !loaded && Volatile.Read(ref loadFailures) > 0;

        /// <summary>
        /// 第一次呼叫時在執行緒池上讀檔，之後是 no-op。讀不到就隔一段時間再讀（<see cref="CsvLoadRetry"/>）。
        /// </summary>
        /// <param name="read">鎖外讀檔，讀不動照常擲出；回傳的動作在鎖內把讀到的併進去（讀檔前就記下的比較新，不可蓋掉）。</param>
        /// <returns>第一次讀檔的工作（測試等它用）。</returns>
        internal Task BeginLoad(Func<Action> read)
            => Interlocked.CompareExchange(ref loadStarted, 1, 0) != 0
                ? Task.CompletedTask
                : StartLoad(read);

        // 閉包刻意不放在 BeginLoad：它每幀被呼叫，捕獲參數的閉包會在方法入口就配置。
        private Task StartLoad(Func<Action> read) => Task.Run(() => LoadCore(read));

        private void LoadCore(Func<Action> read)
        {
            Action mergeLocked;
            try
            {
                mergeLocked = read();
            }
            catch (Exception e)
            {
                if (Interlocked.Exchange(ref readFailureLogged, 1) == 0)
                    logFailure(e, $"[Marketbuddy] {title}讀取失敗（{fileName}）：讀到之前這份紀錄不使用、也不覆寫這個檔，" +
                                  "會每隔一段時間重讀；本工作階段不再重複回報。");
                CsvLoadRetry.Schedule(Interlocked.Increment(ref loadFailures), () => LoadCore(read));
                return;
            }

            bool dirty;
            lock (gate)
            {
                // 讀檔前就記下的那幾筆要寫回去；純讀檔不必重寫。
                dirty = Revision != SavedRevision;
                mergeLocked();
                Revision++;
                if (!dirty)
                    SavedRevision = Revision;
                loaded = true;
            }

            if (Volatile.Read(ref loadFailures) > 0)
                logInfo($"[Marketbuddy] {title}（{fileName}）重讀成功。");
            if (dirty)
                Kick();
        }

        internal void Kick()
        {
            if (!loaded)
                return;
            if (Interlocked.CompareExchange(ref saving, 1, 0) != 0)
                return;
            Task.Run(SaveLoop);
        }

        private void SaveLoop()
        {
            long at = 0;
            try
            {
                while (true)
                {
                    TSnapshot batch;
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
                if (Interlocked.Exchange(ref writeFailureLogged, 1) == 0)
                    logFailure(e, $"[Marketbuddy] {title}寫入失敗（{fileName}）；{writeFailureNote}本工作階段不再重複回報。");

                // 只放棄寫失敗的這一代、不重試它：寫不進去的原因（檔案被開著、目錄唯讀）不會馬上消失。
                // 寫的期間又有新改動時，由 finally 再寫一次，不會因為這次失敗就漏掉。
                lock (gate)
                {
                    SavedRevision = at;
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
