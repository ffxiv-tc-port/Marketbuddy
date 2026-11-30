using System;
using Dalamud.Plugin.Ipc;
using Lumina.Excel.Sheets;
using static Marketbuddy.Common.Dalamud;

namespace Marketbuddy
{
    /// <summary>
    /// 給別的插件打開行情查詢視窗的端點 <c>Marketbuddy.MarketLookup.Open</c>：<c>Func&lt;uint, bool&gt;</c>，參數是道具 id
    /// （HQ／收藏品的位移會先拿掉）。名字與型別是對外契約；要改型別就開新名字。
    /// 回 true＝這件可上市場、視窗下一幀會打開並選好它；false＝id 是 0、查無此道具或不能上市場。
    /// 任何執行緒都可呼叫，不擲例外給呼叫端；只開視窗，視窗本身不送市場查詢也不連網。
    /// </summary>
    internal sealed class MarketLookupIpc : IDisposable
    {
        internal const string IpcName = "Marketbuddy.MarketLookup.Open";

        private readonly MarketLookupWindow window;
        private readonly ICallGateProvider<uint, bool> provider;

        internal MarketLookupIpc(MarketLookupWindow window)
        {
            this.window = window;
            provider = PluginInterface.GetIpcProvider<uint, bool>(IpcName);
            provider.RegisterFunc(Open);
        }

        public void Dispose() => provider.UnregisterFunc();

        private bool Open(uint itemId)
        {
            try
            {
                var id = BatchDelist.ToBaseItemId(itemId);
                var sheet = DataManager.GetExcelSheet<Item>();
                if (id == 0 || sheet == null || !sheet.TryGetRow(id, out var row)
                    || row.ItemSearchCategory.RowId == 0 || row.IsUntradable)
                    return false;

                window.RequestOpen(id);
                return true;
            }
            catch (Exception e)
            {
                Log.Information(e, $"[行情查詢] {IpcName}（{itemId}）處理失敗，這次不開視窗。");
                return false;
            }
        }
    }
}
