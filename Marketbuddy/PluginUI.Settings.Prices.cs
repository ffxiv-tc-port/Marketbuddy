using System;
using Dalamud.Bindings.ImGui;
using Marketbuddy.Common;
using static Marketbuddy.Common.ImGuiEx;

namespace Marketbuddy
{
    internal partial class PluginUI
    {
        /// <summary>
        /// 「比價視窗」：市場比價視窗那一套互動——查詢卡住時自動重試、自動開窗、
        /// 修飾鍵、點一個價格要做什麼，以及那些動作共用的降價幅度。
        /// </summary>
        private void DrawPriceSettingsTab()
        {
            if (ImGui.Checkbox("Auto-retry a market search that looks throttled/stuck".Loc(), ref conf.AutoRequeryOnThrottle))
                conf.Save();
            HelpMarker(
                "Applies to any market price list window - the market board search and the retainer sell \"compare prices\" popup alike. No packets, hooks or memory edits: if the server keeps rejecting the query, this simply gives up after a few tries and the window is left as-is."
                    .Loc());

            ImGui.Spacing();
            if (ImGui.Checkbox("Open current prices list when adjusting a price".Loc(), ref conf.AutoOpenComparePrices))
                conf.Save();

            DrawNestIndicator(1);
            if (ImGui.Checkbox(
                    DrawText.Loc("Holding SHIFT ??", conf.AutoOpenComparePrices
                        ? "prevents the above".Loc()
                        : "does the above".Loc()),
                    ref conf.HoldShiftToStop))
                conf.Save();


            ImGui.Spacing();
            if (ImGui.Checkbox(DrawText.Concat("Hold CTRL to paste and confirm a price".Loc(), "###mbHoldCtrlToPaste"),
                    ref conf.HoldCtrlToPaste))
                conf.Save();
            FullLabelTip("Holding CTRL pastes a price from the clipboard and confirms it".Loc());
            HelpMarker("Holding CTRL pastes a price from the clipboard and confirms it".Loc());
            DrawCtrlPasteGuardSettings();

            ImGui.Spacing();
            if (ImGui.Checkbox("Open price history together with current prices list".Loc(), ref conf.AutoOpenHistory))
                conf.Save();


            DrawNestIndicator(1);
            if (ImGui.Checkbox(
                    DrawText.Loc("Holding ALT ??", conf.AutoOpenHistory ? "prevents the above".Loc() : "does the above".Loc()),
                    ref conf.HoldAltHistoryHandling))
                conf.Save();

            ImGui.Spacing();
            ImGui.SetNextItemWidth(FontPx(45));
            if (conf.UndercutUsePercent)
            {
                if (ImGui.InputInt("##percundercut", ref conf.UndercutPercent, 0))
                    UndercutPriceChanged();
            }
            else
            {
                if (ImGui.InputInt("##gilundercut", ref conf.UndercutPrice, 0))
                    UndercutPriceChanged();
            }
            ImGui.SameLine();
            ImGui.SetNextItemWidth(FontPx(55));
            DrawUndercutTypeSelector();
            ImGui.SameLine();
            ImGui.TextUnformatted("undercut over the selected price".Loc());

            DrawPriceRoundingSettings();

            DrawNestIndicator(1);
            var undercutText = GetUndercutText();
            if (ImGui.Checkbox(
                    DrawText.Concat(DrawText.Loc("Click a price: copy it minus ??", undercutText), "###mbSaveToClipboard"),
                    ref conf.SaveToClipboard))
                conf.Save();
            var copyFull = DrawText.Loc("Clicking a price copies that price with a ?? undercut to the clipboard", undercutText);
            FullLabelTip(copyFull);
            HelpMarker(copyFull);

            DrawNestIndicator(1);
            if (ImGui.Checkbox(
                    DrawText.Concat(DrawText.Loc("Click a price: set yours to it minus ??", undercutText), "###mbAutoInputNewPrice"),
                    ref conf.AutoInputNewPrice))
            {
                if (!conf.AutoInputNewPrice)
                    conf.AutoConfirmNewPrice = false;
                conf.Save();
            }

            var setFull = DrawText.Loc("Clicking a price sets your price as that price with a ?? undercut", undercutText);
            FullLabelTip(setFull);
            HelpMarker(setFull);

            DrawNestIndicator(2);
            // 推／彈只看推入當下存的區域變數。
            var autoInputOn = conf.AutoInputNewPrice;
            if (!autoInputOn) PushStyleDisabled();
            if (ImGui.Checkbox(
                    DrawText.Concat("Then close the list and confirm".Loc(), "###mbAutoConfirmNewPrice"),
                    ref conf.AutoConfirmNewPrice))
            {
                if (!conf.AutoInputNewPrice)
                    conf.AutoConfirmNewPrice = false;
                conf.Save();
            }

            FullLabelTip("Closes the price list and confirms the new price after selecting it from the list".Loc());
            HelpMarker("Closes the price list and confirms the new price after selecting it from the list".Loc());
            if (!autoInputOn) PopStyleDisabled();
        }

        /// <summary>CTRL 貼上自動確認前的市價比對（<see cref="CtrlPasteGuard"/>）；CTRL 貼上關著時整段淡化。</summary>
        private void DrawCtrlPasteGuardSettings()
        {
            // 推／彈只看這兩個區域變數：中間的勾選框同一幀改得到設定欄位。
            var pasteOn = conf.HoldCtrlToPaste;
            if (!pasteOn) PushStyleDisabled();
            DrawNestIndicator(1);
            var rowX = ImGui.GetCursorPosX();
            if (ImGui.Checkbox(DrawText.Concat("Only confirm a pasted price within".Loc(), "##mbctrlguard"),
                    ref conf.CtrlPasteGuardEnabled))
                conf.Save();

            var guardOn = conf.CtrlPasteGuardEnabled;
            var ratioLabel = DrawText.Concat("x of the current lowest listing".Loc(), "##mbctrlguardratio");
            SameLineOrBelow(rowX, LabeledItemWidth(45, ratioLabel));
            if (!guardOn) PushStyleDisabled();
            ImGui.SetNextItemWidth(FontPx(45));
            if (ImGui.InputFloat(ratioLabel, ref conf.CtrlPasteGuardRatio, 0f, 0f, "%.1f"))
            {
                conf.CtrlPasteGuardRatio = CtrlPasteGuard.ClampRatio(conf.CtrlPasteGuardRatio);
                conf.Save();
            }

            if (!guardOn) PopStyleDisabled();
            if (!pasteOn) PopStyleDisabled();
            HelpMarker(DrawText.Loc(
                "A price left on the clipboard can belong to a different item. Before confirming a pasted price, it is compared with the cheapest listing of the same quality that this computer has received for the item in the last ?? minutes (your own and other sellers' listings; nothing is looked up for this). If it is more than this many times above or below that price, if there is no such listing, or if the item cannot be told from its name, the price is filled in but not confirmed: the sell window stays open and the chat says why. Default 2x: in the minutes between copying and pasting, the cheapest listing rarely halves or doubles, while a price copied from another item usually differs by more than that. Allowed range ??-??.",
                (minutes: CtrlPasteGuard.ReferenceMaxAgeSeconds / 60, CtrlPasteGuard.MinRatio, CtrlPasteGuard.MaxRatio),
                static (t, v) => t.Loc(v.minutes, v.MinRatio.ToString("0.0"), v.MaxRatio.ToString("0"))));
        }

        /// <summary>
        /// 降價的尾數捨去：比價列表點價、重掛引擎、「即時掛單」面板與待處理清單都吃這一組
        /// （規則本體見 <see cref="RelistPricing.RoundDownToMultiple"/>）。
        /// </summary>
        private void DrawPriceRoundingSettings()
        {
            DrawNestIndicator(1);
            var roundRowX = ImGui.GetCursorPosX();
            if (ImGui.Checkbox(DrawText.Concat("Round the undercut price down to a multiple of".Loc(), "##mbroundenable"),
                    ref conf.EnablePriceRounding))
                conf.Save();

            // 推／彈只看這個區域變數：上面的勾選框同一幀改得到設定欄位。
            var roundingOn = conf.EnablePriceRounding;
            var roundLabel = DrawText.Concat("gil (1 = no rounding)".Loc(), "##mbroundmultiple");
            SameLineOrBelow(roundRowX, LabeledItemWidth(90, roundLabel));
            if (!roundingOn) PushStyleDisabled();
            ImGui.SetNextItemWidth(FontPx(90));
            if (ImGui.InputInt(roundLabel, ref conf.PriceRoundingMultiple, 0))
            {
                conf.PriceRoundingMultiple = Math.Clamp(conf.PriceRoundingMultiple, 1, Configuration.MAX_PRICE);
                conf.Save();
            }
            if (!roundingOn) PopStyleDisabled();
            HelpMarker(
                "Every price worked out from the cheapest listing - clicking a price in the current prices list, \"Relist this retainer\", \"Relist all retainers\", and the figures in the live listings panel and the pending list - is lowered to a multiple of this number: with 100, 12,345 becomes 12,300. It only ever goes down. If that would take it below 1 gil or below your \"delist items whose target price is below\" minimum, that price is left unrounded. With an undercut of 0, a lowest price already on a multiple is matched, not undercut. Prices taken from the most recent sale are not affected."
                    .Loc());
        }
    }
}