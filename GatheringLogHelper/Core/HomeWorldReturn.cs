namespace GatheringLogHelper.Core;

internal enum HomeWorldStep { Wait, Request, Arrived, Stop }

// One request per run. The Lifestream action only queues travel, so an idle
// IPC channel is not confirmation that the character changed worlds.
internal sealed class HomeWorldReturn(uint destination, long started)
{
    private long? idleSince, readySince;
    internal bool Submitted { get; private set; }
    internal string? Error { get; private set; }

    internal void Interrupt() => idleSince = readySince = null;

    internal void Resume(long pausedMilliseconds)
    {
        // Lifestream may have progressed while paused. Keep the request, recheck arrival.
        started += Math.Max(0, pausedMilliseconds);
        Interrupt();
    }

    internal HomeWorldStep Observe(long now, uint home, uint current, uint homeDc, uint currentDc,
        bool grouped, bool? busy, bool ready)
    {
        HomeWorldStep Stop(string reason)
        {
            Error = reason;
            return HomeWorldStep.Stop;
        }

        if (Error != null) return HomeWorldStep.Stop;
        if (destination == 0 || home != 0 && home != destination)
            return Stop("无法确认角色的原始服务器，采集已停止。");
        if (now - started >= 180_000)
            return Stop("等待回服超时，采集已停止。请检查 Lifestream。");
        if (home == 0 || current == 0 || homeDc == 0 || currentDc == 0)
        {
            Interrupt();
            return now - started < 10_000 || Submitted ? HomeWorldStep.Wait :
                Stop("未能读取原服或当前服务器，请稍后重试。");
        }
        if (homeDc != currentDc)
            return Stop("当前不在原服所在大区，请手动返回原服后再开始采集。");
        if (busy == null)
            return Stop("Lifestream 不可用，请手动回服或关闭「采集前返回原服」。");

        if (!Submitted && current != home)
        {
            if (grouped) return Stop("组队期间无法自动回服，请手动回服或关闭「采集前返回原服」。");
            if (busy.Value) return Stop("Lifestream 正在执行其他任务，请稍后再开始采集。");
            if (!ready) return now - started < 10_000 ? HomeWorldStep.Wait :
                Stop("角色暂时无法回服，请在空闲时重新开始采集。");
            Submitted = true;
            return HomeWorldStep.Request;
        }

        if (busy.Value || !ready)
        {
            Interrupt();
            return HomeWorldStep.Wait;
        }
        if (current != home)
        {
            readySince = null;
            idleSince ??= now;
            return now - idleSince < 5000 ? HomeWorldStep.Wait :
                Stop("Lifestream 已空闲，但角色仍在其他服务器，采集已停止。");
        }
        idleSince = null;
        readySince ??= now;
        return now - readySince >= 600 ? HomeWorldStep.Arrived : HomeWorldStep.Wait;
    }
}
