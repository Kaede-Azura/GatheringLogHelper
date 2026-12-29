using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using GatheringLogHelper.Integration;
using GatheringLogHelper.Services;
using GatheringLogHelper.UI;

namespace GatheringLogHelper;

// Only deliberately authored messages may cross from the plugin into the player UI.
internal sealed class PluginMessageException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException) { }

public sealed class Plugin : IDalamudPlugin
{
    internal const string Command = "/glh";
    internal const string Title = "Gathering Log Helper";
    private readonly IDalamudPluginInterface pi;
    private readonly ICommandManager commands;
    private readonly IFramework framework;
    private readonly IPlayerState player;
    private readonly IPluginLog log;
    private readonly IChatGui chat;
    private readonly Configuration config;
    private readonly RunController run;
    private readonly MainWindow ui;
    private string? stop, stopDetail;
    private long retryAt;
    private ulong lastCharacter;

    public Plugin(IDalamudPluginInterface pi, ICommandManager commands, IFramework framework, IClientState client,
        IPlayerState player, IObjectTable objects, ITargetManager targets, IGameGui gui, ICondition conditions,
        IDataManager data, IUnlockState unlocks, IPluginLog log, ITextureProvider textures, ISeStringEvaluator strings,
        IChatGui chat, IPartyList party)
    {
        this.pi = pi; this.commands = commands; this.framework = framework;
        this.player = player; this.log = log; this.chat = chat;
        config = pi.GetPluginConfig() as Configuration ?? new();
        var inventory = new InventoryService(client, player, conditions, framework, data, gui, strings, unlocks);
        run = new RunController(client, player, conditions, data, unlocks, objects, targets, log,
            new GatheringLogService(data), new AchievementService(data, unlocks), new GatherBuddyBridge(pi),
            new GatheringWindowAdapter(gui, conditions, data, objects, player), inventory, new DiscardService(inventory),
            new EquipmentInspector(data, player, framework), new RepairWindow(gui), party);
        ui = new MainWindow(run, () => pi.SavePluginConfig(config), textures, pi, gui);
        if (!commands.AddHandler(Command, new CommandInfo(OnCommand) { HelpMessage = MainWindow.CommandHelp }))
            throw new InvalidOperationException($"命令 {Command} 已被其他插件占用，无法使用。请停用冲突插件后重试。");
        run.AttachLog(new DiagnosticLog(Path.Combine(pi.ConfigDirectory.FullName, "GLH.log")));
        framework.Update += Update;
        pi.UiBuilder.Draw += Draw;
        pi.UiBuilder.OpenMainUi += Open;
        pi.UiBuilder.OpenConfigUi += OpenSettings;
    }

    private void Open() => ui.Open();
    private void OpenSettings() => ui.Open(true);
    private void OnCommand(string command, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "stop": stop = "已手动停止。"; break;
            case "pause": ui.PauseRequested = true; break;
            case "resume": ui.ResumeRequested = true; break;
            case "mini": ui.Minimize(); break;
            case "settings": OpenSettings(); break;
            case "guide": if (!run.Active) ui.OpenGuide(); else Open(); break;
            case "scan": run.Invalidate(); Open(); break;
            case "status" when run.Diagnostics is { } file:
                var summary = run.WriteStatus();
                chat.Print($"[{Title}] {summary} · " + (file.Error ?? "诊断已加入日志队列"));
                break;
            default: ui.Toggle(); break;
        }
    }

    private void Update(IFramework _)
    {
        try
        {
            ulong cid = run.Ready ? player.ContentId : 0;
            if (lastCharacter != cid)
            {
                ui.ResetCharacter();
                lastCharacter = cid;
            }
            if (stop != null || ui.StopRequested)
            {
                var reason = stop ?? "已手动停止。";
                stop = null;
                ui.Reset(keepGuide: run.OneNode);
                run.Stop(reason, stopDetail == null ? EventKind.Normal : EventKind.Issue, stopDetail);
                stopDetail = null;
                return;
            }
            if (Environment.TickCount64 < retryAt) return;
            var profile = cid == 0 ? null : config.For(cid);
            if (ui.PauseRequested || ui.ResumeRequested)
            {
                var pause = ui.PauseRequested;
                ui.PauseRequested = ui.ResumeRequested = false;
                if (run.Active)
                {
                    if (pause) run.RequestPause();
                    else run.Resume();
                }
            }
            if (ui.EquipRequested is { } gear)
            {
                ui.EquipRequested = null;
                if (profile != null && !run.Active && run.Character == cid) run.Equip(gear);
            }
            if (profile != null) ui.StartPending(profile, cid);
            run.Tick(ui.Visible, ui.MainVisible, profile, ui.GuideNavigation);
            if (profile?.LegacyCordialGp != null && (ui.Visible || run.Active) && run.Character == cid &&
                run.ConvertCordial(profile)) pi.SavePluginConfig(config);
        }
        catch (Exception ex)
        {
            ui.Reset(keepGuide: true);
            log.Error(ex, "GatheringLogHelper stopped");
            run.Diagnostics?.Write($"[异常] 更新 · {ex.GetType().Name} · {ex.InnerException?.GetType().Name}");
            run.Stop(ex is PluginMessageException ? ex.Message :
                "插件运行出错，已停止。请查看调试日志后重新开始。", detail: ex.ToString());
            retryAt = Environment.TickCount64 + 3000;
            Open();
        }
    }

    private void Draw()
    {
        if (!ui.Visible) return;
        try { ui.Draw(lastCharacter != 0 && lastCharacter == run.Character ? config.For(lastCharacter) : null); }
        catch (Exception ex)
        {
            log.Error(ex, "GLH draw failed");
            run.Diagnostics?.Write($"[异常] 界面 · {ex.GetType().Name}");
            ui.Visible = false;
            stop = "窗口显示出错，已停止。详细原因已写入调试日志，可关闭窗口后重新打开。";
            stopDetail = ex.ToString();
        }
    }

    public void Dispose()
    {
        commands.RemoveHandler(Command);
        framework.Update -= Update;
        pi.UiBuilder.Draw -= Draw;
        pi.UiBuilder.OpenMainUi -= Open;
        pi.UiBuilder.OpenConfigUi -= OpenSettings;
        try { run.Stop("已卸载。", EventKind.Normal); }
        finally { run.Diagnostics?.Dispose(); }
    }
}
