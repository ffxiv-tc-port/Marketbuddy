using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Interface;
using Dalamud.Interface.Colors;
using Dalamud.Bindings.ImGui;
using TcUiKit;
using static Marketbuddy.Common.ImGuiEx;

namespace Marketbuddy
{
    internal partial class PluginUI
    {
        /// <summary>設定視窗左側的分類（英文原文＝loc 鍵）；順序＝畫面順序，索引對應 <see cref="DrawSettingsPage"/>。</summary>
        private static readonly string[] SettingsPages =
        [
            "Price list window",
            "Listing",
            "Relist pricing",
            "Price safeguards",
            "All retainers & multi-character",
            "Delisting",
            "Clear-out",
            "Panels",
            "Survey & diagnostics",
        ];

        /// <summary>目前選的分類。刻意不存檔：只是「看到哪一頁」，不是設定。</summary>
        private int settingsPage;

        /// <summary>
        /// 設定視窗：左側分類清單＋右側可捲動的內容。
        /// 🔴 IPC 鎖的告示刻意留在**分類之外的最上面**：那是「整個外掛已經停擺」的狀態，
        /// 藏進任何一個分類都等於要使用者先猜對分類才知道自己被鎖住了。
        /// </summary>
        public void DrawSettingsWindow()
        {
            if (!SettingsVisible) return;

            // 視窗 id 換過：舊 id 存的是自動撐高的尺寸，可能比螢幕還高。
            // 字級基準：使用者的放大多半設在字型上，乘 GlobalScale 對那種設定沒有作用。
            var scale = FontPx(1f);
            var minSize = new Vector2(560f, 320f) * scale;
            ImGui.SetNextWindowSize(new Vector2(900f, 600f) * scale, ImGuiCond.FirstUseEver);
            ImGui.SetNextWindowSizeConstraints(minSize, Vector2.Max(minSize, ImGui.GetMainViewport().WorkSize));
            if (!ImGui.Begin("Marketbuddy config".Loc() + "###MarketbuddyConfigV2", ref _settingsVisible,
                    ImGuiWindowFlags.NoCollapse))
            {
                ImGui.End();
                return;
            }

            DrawIpcLockNotice();
            DrawShowAllDescriptionsToggle();

            var navWidth = 0f;
            foreach (var page in SettingsPages)
                navWidth = Math.Max(navWidth, ImGui.CalcTextSize(page.Loc()).X);
            navWidth += ImGui.GetStyle().WindowPadding.X * 2 + ImGui.GetStyle().FramePadding.X * 2;

            ImGui.BeginChild("##mbsettingsnav", new Vector2(navWidth, 0f), true);
            for (var i = 0; i < SettingsPages.Length; i++)
            {
                ImGui.PushID(i);
                if (ImGui.Selectable(SettingsPages[i].Loc(), settingsPage == i))
                    settingsPage = i;
                ImGui.PopID();
            }

            ImGui.EndChild();

            ImGui.SameLine();
            ImGui.BeginChild("##mbsettingspage", Vector2.Zero, false, ImGuiWindowFlags.HorizontalScrollbar);
            DrawSettingsPage(Math.Clamp(settingsPage, 0, SettingsPages.Length - 1));
            ImGui.EndChild();

            ImGui.End();
        }

        private void DrawSettingsPage(int page)
        {
            ImGui.TextUnformatted(SettingsPages[page].Loc());
            ImGui.Separator();
            ImGui.Spacing();
            helpInline = true;
            helpShowAll = conf.ShowAllDescriptions;
            try
            {
                switch (page)
                {
                    case 0: DrawPriceSettingsTab(); break;
                    case 1: DrawListingSettingsPage(); break;
                    case 2: DrawRelistPricingPage(); break;
                    case 3: DrawPriceSafeguardsPage(); break;
                    case 4: DrawTourSettingsPage(); break;
                    case 5: DrawDelistSettingsTab(); break;
                    case 6: DrawClearOutTab(); break;
                    case 7: DrawPanelSettingsTab(); break;
                    case 8: DrawSurveyAndDiagnosticsPage(); break;
                }
            }
            finally
            {
                helpInline = false;
                helpShowAll = false;
            }
        }

        // 只在設定頁內為真：面板的「選項」彈出框共用同一批 HelpMarker，那裡會自動撐寬，照舊只給滑鼠提示。
        private static bool helpInline;
        private static bool helpShowAll;

        // 單段展開只存記憶體（鍵＝說明全文，同一段字在兩處會一起展開）；要常駐展開用「顯示全部說明」。
        private static readonly HashSet<string> ExpandedHelp = new(StringComparer.Ordinal);

        /// <summary>設定視窗頂端靠右的「顯示全部說明」。</summary>
        private void DrawShowAllDescriptionsToggle()
        {
            var label = "Show all descriptions".Loc();
            var width = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemInnerSpacing.X + ImGui.CalcTextSize(label).X;
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0f, ImGui.GetContentRegionAvail().X - width));
            if (ImGui.Checkbox(label + "##mbshowallhelp", ref conf.ShowAllDescriptions))
                conf.Save();
            if (ImGui.IsItemHovered())
                WrappedTooltip(
                    "Ticked: every description in this window is shown in full under its setting.\nUnticked: hover the info icon to read it, or click it to keep that one open until the game is restarted.\nThis option is saved."
                        .Loc());
        }

        /// <summary>
        /// 列尾的說明圖示（TC UI kit 外觀）：長說明收進滑鼠提示，<paramref name="more"/> 另起一段。放不下就換到下一行。
        /// 設定頁內點一下會在下一行展開全文；勾「顯示全部說明」時不畫圖示、直接展開。
        /// </summary>
        private static void HelpMarker(string text, string? more = null)
        {
            if (helpInline && helpShowAll)
            {
                InlineHelpText(text, more, true);
                return;
            }

            SameLineIfFits(InfoIconWidth());
            var hovered = TcUi.InfoMarker(sameLine: false, clickable: helpInline);
            var open = helpInline && ExpandedHelp.Contains(text);
            HelpToggleInteraction(hovered, text, more, open);
            if (open)
                InlineHelpText(text, more, true);
        }

        /// <summary>
        /// 獨占一行的固定說明：平常收成「說明圖示＋說明」，滑鼠移上看全文、點一下展開；勾「顯示全部說明」時直接畫全文。
        /// 只給設定頁內用（彈出框裡照舊用 <see cref="HelpMarker"/>）。
        /// </summary>
        private static void HelpLine(string text)
        {
            if (helpShowAll)
            {
                InlineHelpText(text, null, false);
                return;
            }

            var open = ExpandedHelp.Contains(text);
            var hovered = TcUi.InfoMarker(sameLine: false, clickable: true);
            ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
            ImGui.TextDisabled(open ? "Hide help".Loc() : "Help".Loc());
            hovered |= TcUi.Hovered();
            HelpToggleInteraction(hovered, text, null, open);
            if (open)
                InlineHelpText(text, null, true);
        }

        /// <summary>說明圖示在目前字級下的寬度（給「放得下才接同一行」用）。</summary>
        private static float InfoIconWidth()
        {
            ImGui.PushFont(UiBuilder.IconFont);
            var width = ImGui.CalcTextSize(FontAwesomeIcon.InfoCircle.ToIconString()).X;
            ImGui.PopFont();
            return width;
        }

        /// <summary>剛畫好的說明圖示的滑鼠互動：收起時給提示；設定頁內點一下切換展開。停用區段裡也要有反應。</summary>
        private static void HelpToggleInteraction(bool hovered, string text, string? more, bool open)
        {
            if (!hovered)
                return;
            if (!open)
                WrappedTooltip(text, more);
            if (!helpInline)
                return;
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            // 停用區段裡 IsItemClicked 恆為假，所以自己判點擊。
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Left) && !ExpandedHelp.Remove(text))
                ExpandedHelp.Add(text);
        }

        /// <summary>展開的說明：灰字、在可用寬度內換行；停用（或淡化）區段裡也全亮。</summary>
        private static void InlineHelpText(string text, string? more, bool indent)
        {
            var indentWidth = indent ? FontPx(26) : 0f;
            if (indent) ImGui.Indent(indentWidth);
            ImGui.PushStyleVar(ImGuiStyleVar.Alpha, 1f);
            ImGui.PushStyleColor(ImGuiCol.Text, ImGuiColors.DalamudGrey);
            ImGui.TextWrapped(text);
            if (more != null)
                ImGui.TextWrapped(more);
            ImGui.PopStyleColor();
            ImGui.PopStyleVar();
            if (indent) ImGui.Unindent(indentWidth);
        }

        /// <summary>會自動換行的滑鼠提示（TC UI kit：全亮、35 個字高換行）。</summary>
        private static void WrappedTooltip(string text, string? more = null)
        {
            using var tip = TcUi.BeginTooltip();
            ImGui.TextUnformatted(text);
            if (more != null)
            {
                ImGui.Spacing();
                ImGui.TextUnformatted(more);
            }
        }

        /// <summary>
        /// 縮短過的勾選框標籤或列上警示：滑鼠指著看原本的完整句子（勾選框的完整句子另放在說明圖示的第一段，
        /// 勾「顯示全部說明」時也看得到）。
        /// </summary>
        private static void FullLabelTip(string fullLabel)
        {
            if (TcUi.Hovered())
                WrappedTooltip(fullLabel);
        }

        /// <summary>
        /// 別的外掛透過 IPC 送來的停止鎖。
        /// 🔴 畫在分類**上面**：這是「整個外掛已經停擺」的狀態，不能藏進某一個分類。
        /// </summary>
        private void DrawIpcLockNotice()
        {
            // 🔴 先拍快照再判空：直接讀 Count 之後又列舉集合，中間可能被 IPC 執行緒插入。
            var locks = IPCManager.SnapshotLocks();
            if (locks.Length == 0)
                return;

            ImGui.PushStyleColor(ImGuiCol.Text, ImGuiColors.DalamudRed);
            ImGui.TextWrapped(
                "Lock commands has been received from these plugins and Marketbuddy operation is fully halted:"
                    .Loc());
            ImGui.TextUnformatted($"{string.Join("\n", locks)}");
            if (ImGui.Button("Release locks".Loc()))
            {
                IPCManager.ClearLocks();
            }

            ImGui.PopStyleColor();
        }
    }
}
