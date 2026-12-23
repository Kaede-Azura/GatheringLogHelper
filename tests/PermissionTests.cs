using GatheringLogHelper.Services;
using Newtonsoft.Json;

namespace GatheringLogHelper.Tests;

internal static class PermissionTests
{
    internal static void Run()
    {
        int count = 0;
        void Check(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException($"Cleanup permissions: {reason}");
            ++count;
        }
        static T Reload<T>(T value) => JsonConvert.DeserializeObject<T>(JsonConvert.SerializeObject(value))!;

        var config = new Configuration();
        var p = config.For(1);
        Check(p.DiscardForRun() == DiscardMode.Preview &&
            JsonConvert.DeserializeObject<Preferences>("{}")!.DiscardForRun() == DiscardMode.Preview,
            "new and legacy profiles default to preview");
        p.SelectDiscardMode(DiscardMode.Safe);
        p.SelectDiscardMode(DiscardMode.Full);
        Check(!p.SafeDiscardAuthorized && p.DiscardForRun() == DiscardMode.Preview, "confirmation required");

        p.SelectDiscardMode(DiscardMode.Safe, confirmed: true);
        Check(p.SafeDiscardAuthorized && p.DiscardForRun() == DiscardMode.Safe, "explicit safe grant");
        p.ResetTemporaryPermission();
        p.Protected.Add(42);
        p.ResetTemporaryPermission();
        p.Protected.Remove(42);
        p.ResetTemporaryPermission();
        Check(p.DiscardForRun() == DiscardMode.Safe, "window resets and protection edits preserve safe mode");
        Check(p.DiscardForRun(oneNode: true) == DiscardMode.Preview, "a test never inherits a saved safe grant");
        p.ResetTemporaryPermission();
        Check(p.DiscardForRun() == DiscardMode.Safe, "test does not consume safe permission");
        config = Reload(config);
        p = config.For(1);
        Check(p.DiscardForRun() == DiscardMode.Safe && config.For(2).DiscardForRun() == DiscardMode.Preview,
            "reload restores the grant only for the authorizing character");

        foreach (var choice in new[] { DiscardMode.Preview, DiscardMode.Off, DiscardMode.Full })
        {
            p.SelectDiscardMode(DiscardMode.Safe, confirmed: true);
            p.SelectDiscardMode(choice, confirmed: true);
            Check(!p.SafeDiscardAuthorized && p.DiscardForRun() == choice &&
                Reload(p).DiscardForRun() == DiscardMode.Preview, $"switch to {choice} revokes saved permission");
        }
        p.SelectDiscardMode(DiscardMode.Full, confirmed: true);
        Check(p.DiscardForRun(oneNode: true) == DiscardMode.Preview, "a test never inherits the next full grant");
        p.ResetTemporaryPermission();
        Check(p.DiscardForRun() == DiscardMode.Preview, "full permission is one-shot");
        Console.WriteLine($"PASS: {count} cleanup permission checks.");
    }
}
