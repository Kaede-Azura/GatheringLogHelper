using GatheringLogHelper.Services;
using static GatheringLogHelper.Services.DiscardMode;
using static GatheringLogHelper.Services.RunController;

namespace GatheringLogHelper.Tests;

internal static class SinglePointOutcomeTests
{
    internal static void Run()
    {
        int checks = 0;
        void Check(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException($"Single point result: {reason}");
            checks++;
        }

        Check(TestPassed(Full, Full, 2, 2, 0, true, false), "verified yield completely discarded");
        Check(!TestPassed(Full, Full, 0, 0, 0, true, false), "no yield");
        Check(!TestPassed(Full, Full, 2, 1, 0, true, false), "partial discard");
        Check(!TestPassed(Full, Full, 2, 0, 2, true, false), "protected items");
        Check(!TestPassed(Full, Full, 2, 2, 1, true, false), "inconsistent protected count");
        Check(!TestPassed(Full, Full, 2, 2, 0, false, false), "unverified receipt");
        Check(!TestPassed(Full, Full, 2, 2, 0, true, true), "failed or timed-out cleanup");
        Check(!TestPassed(Full, Preview, 2, 0, 0, true, false), "downgraded to preview");
        Check(TestPassed(Preview, Preview, 2, 0, 2, true, false), "verified preview needs no discard");
        Check(!TestPassed(Preview, Preview, 0, 0, 0, true, false), "empty preview");
        Check(!TestPassed(Preview, Preview, 2, 0, 0, false, false), "unconfirmed preview");
        Check(!TestPassed(Preview, Preview, 2, 1, 0, true, false), "unexpected removal in preview");
        Console.WriteLine($"PASS: {checks} single-point outcome checks.");
    }
}
