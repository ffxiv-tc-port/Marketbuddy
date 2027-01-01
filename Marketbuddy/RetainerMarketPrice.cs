using System;
using System.Runtime.CompilerServices;
using FFXIVClientStructs.FFXIV.Client.Game;
using static Marketbuddy.Common.Dalamud;

namespace Marketbuddy
{
    /// <summary>
    /// 原生 Get／SetRetainerMarketPrice 的唯一入口。
    /// 🔴 原生端只做有號的上界比較、沒有下界：負格號會讀寫市場價陣列前面的記憶體，Set 還會送出一筆改價指令
    /// ⇒ 格號不在 0～19 一律不呼叫原生。🔴 只從 framework 執行緒呼叫。
    /// </summary>
    internal static unsafe class RetainerMarketPrice
    {
        /// <summary>原生改價函式接受的格數上限（市場容器的格數不會超過它）。</summary>
        public const int SlotCount = 20;

        public static bool IsValidSlot(int slot) => (uint)slot < SlotCount;

        /// <summary>回 false＝格號不合法或沒有 InventoryManager，<paramref name="price"/> 為 0。</summary>
        public static bool TryGet(InventoryManager* inventoryManager, int slot, out ulong price,
            [CallerMemberName] string caller = "")
        {
            price = 0;
            if (inventoryManager == null || !CheckSlot(slot, caller, "讀價"))
                return false;
            price = inventoryManager->GetRetainerMarketPrice((short)slot);
            return true;
        }

        /// <summary>回 false＝格號不合法或沒有 InventoryManager，什麼都沒送。</summary>
        public static bool TrySet(InventoryManager* inventoryManager, int slot, uint price,
            [CallerMemberName] string caller = "")
        {
            if (inventoryManager == null || !CheckSlot(slot, caller, "改價"))
                return false;
            inventoryManager->SetRetainerMarketPrice((short)slot, price);
            return true;
        }

        /// <summary>
        /// 「這一格是不是服裝模特出售」的遊戲函式：陣列每格一位元組，緊接在單價陣列後面、與單價同一筆封包寫入。
        /// 0＝一般掛單，1＝服裝模特出售，2＝服裝模特展示（不賣）。遊戲只在 0 時給「修改價格」。
        /// </summary>
        private const string MannequinStateSig = "66 83 FA 14 7C 03 32 C0 C3 48 0F BF C2 80 BC 08 ?? ?? ?? ?? 01 0F 94 C0 C3";

        /// <summary>上面那條特徵碼裡位移欄位的位置。</summary>
        private const int MannequinStateDispAt = 16;

        /// <summary>-1＝找不到（判斷停用，每一格都當一般掛單）。</summary>
        private static readonly Lazy<int> MannequinStateOffset = new(ResolveMannequinStateOffset);

        /// <summary>這一格放在服裝模特上（出售或展示）⇒ 遊戲介面不給改價，要到模特旁邊才能改。</summary>
        public static bool IsOnMannequin(InventoryManager* inventoryManager, int slot)
        {
            if (inventoryManager == null || !IsValidSlot(slot))
                return false;
            var offset = MannequinStateOffset.Value;
            return offset > 0 && *((byte*)inventoryManager + offset + slot) is 1 or 2;
        }

        private static int ResolveMannequinStateOffset()
        {
            if (SigScanner.TryScanText(MannequinStateSig, out var address))
            {
                var offset = *(int*)(address + MannequinStateDispAt);
                if (offset > 0 && offset + SlotCount <= sizeof(InventoryManager))
                    return offset;
            }

            Log.Information("[Marketbuddy] 找不到服裝模特狀態的位置：重掛與下架分不出服裝模特上的道具");
            return -1;
        }

        /// <summary>格號合法回 true；不合法寫一行 Information 並回 false。</summary>
        internal static bool CheckSlot(int slot, string caller, string what)
        {
            if (IsValidSlot(slot))
                return true;
            Log.Information($"[Marketbuddy] 市場格號 {slot} 不在 0～{SlotCount - 1}，{caller} 的{what}沒有呼叫原生函式");
            return false;
        }
    }
}
