using System.Numerics;
using Dalamud.Bindings.ImGui;
using GatheringLogHelper.Services;
using FA = Dalamud.Interface.FontAwesomeIcon;

namespace GatheringLogHelper.UI;

internal sealed partial class MainWindow
{
    private enum CleanupStep { Closed, Loading, Review, Warning, Confirmed, Running, Finished }
    private CleanupStep cleanupStep;
    private CleanupReview? cleanupReview;
    private string? cleanupIssue;

    private void ResetCleanup()
    {
        cleanupStep = CleanupStep.Closed;
        cleanupReview = null;
        cleanupIssue = null;
    }

    // Draw only queues clicks. Both the preview and its one-time confirmation
    // must be checked against live inventory on the framework thread.
    private void ProcessCleanup(Preferences profile, ulong cid)
    {
        if (!MainVisible || run.Active || cid != run.Character || !ReferenceEquals(profile, permissionProfile))
            ResetCleanup();
        if (cleanupStep == CleanupStep.Closed)
        {
            run.CancelCleanup();
            return;
        }
        if (cleanupStep == CleanupStep.Loading)
        {
            cleanupReview = run.ReviewCleanup(profile);
            cleanupStep = CleanupStep.Review;
        }
        else if (cleanupStep == CleanupStep.Confirmed && cleanupReview != null)
        {
            cleanupIssue = run.StartCleanup(cleanupReview, profile);
            cleanupStep = cleanupIssue == null ? CleanupStep.Running : CleanupStep.Finished;
        }
        else if (cleanupStep == CleanupStep.Running && !run.CleaningPreview)
            cleanupStep = CleanupStep.Finished;
    }

    private void CleanupButton(Vector2 at)
    {
        const string title = "清理预览";
        const string popup = title + "###glh-cleanup-preview";
        var size = V(112, 36);
        ImGui.SetCursorScreenPos(at);
        if (ImGui.InvisibleButton("##cleanup-preview", size) && StartRequested == null &&
            EquipRequested == null && run.Equipping == null && !run.CleaningPreview)
        {
            cleanupStep = CleanupStep.Loading;
            ImGui.OpenPopup(popup);
        }
        DrawList.AddRectFilled(at, at + size, Col(ImGui.IsItemHovered() ? Border : Hover), 4 * U);
        Glyph(at + V(18, 18), FA.BoxOpen, Muted, 15);
        Label(at + V(34, 9), title, Text);
        Tip("查看本次采集的清理计划");
        if (!ImGui.BeginPopupModal(popup, ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings))
        {
            if (cleanupStep != CleanupStep.Closed) ResetCleanup();
            return;
        }
        try
        {
            bool escape = ImGui.IsKeyPressed(ImGuiKey.Escape);
            if (cleanupStep == CleanupStep.Closed || escape && cleanupStep != CleanupStep.Warning)
            {
                ResetCleanup();
                ImGui.CloseCurrentPopup();
                return;
            }
            const float width = 510;
            ImGui.Dummy(V(width, 0));
            if (cleanupReview is not { } plan)
            {
                ImGui.TextColored(Muted, "正在核对背包…");
                return;
            }
            if (plan.Lines.Count == 0)
            {
                ImGui.TextUnformatted(plan.Notice ?? "暂无可清理的新增物品。");
                if (plan.Notice == null) ImGui.TextColored(Muted, "选择「仅预览」并完成采集后，可在这里核对清单。");
            }
            else
            {
                ImGui.TextUnformatted($"本次采集  ·  {plan.Lines.Count} 组，共 {plan.Quantity} 件");
                if (ImGui.BeginChild("##cleanup-list", V(width, Math.Clamp(plan.Lines.Count * 36, 68, 250))))
                {
                    ImGui.PushTextWrapPos(0);
                    foreach (var line in plan.Lines) ImGui.TextUnformatted(line);
                    ImGui.PopTextWrapPos();
                }
                ImGui.EndChild();
            }

            if (cleanupStep == CleanupStep.Warning)
            {
                ImGui.TextColored(Bad, "你会永远失去列表内的物品（真的永远）。");
                // Keep confirmation outside the original button's hit box, even on a double click.
                ImGui.PushStyleColor(ImGuiCol.Button, Rgb(0xa32c24));
                ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Rgb(0xc43b31));
                if (Button("确认清理", false, 120 * U) && !escape) cleanupStep = CleanupStep.Confirmed;
                ImGui.PopStyleColor(2);
                ImGui.SameLine();
                if (Button("取消", false, 130 * U) || escape) cleanupStep = CleanupStep.Review;
                return;
            }
            bool running = cleanupStep is CleanupStep.Confirmed or CleanupStep.Running;
            if (running || cleanupStep == CleanupStep.Finished)
            {
                ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + width * U);
                ImGui.TextUnformatted(cleanupIssue ?? (cleanupStep == CleanupStep.Confirmed ? "正在核对背包…" : run.Cleanup));
                ImGui.PopTextWrapPos();
            }
            if (Button(running ? "停止清理" : "关闭", false, 120 * U))
            {
                ResetCleanup();
                ImGui.CloseCurrentPopup();
            }
            if (cleanupStep == CleanupStep.Review && plan.Lines.Count > 0)
            {
                ImGui.SameLine();
                if (Button("一键清理", true, 130 * U)) cleanupStep = CleanupStep.Warning;
            }
        }
        finally { ImGui.EndPopup(); }
    }
}
