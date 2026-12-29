using GatheringLogHelper.Core;

namespace GatheringLogHelper.Tests;

internal static class HomeWorldReturnTests
{
    internal static void Run()
    {
        const uint home = 10, guest = 11;
        var trip = new HomeWorldReturn(home, 0);
        int checks = 0;
        void Expect(long now, HomeWorldStep expected, uint current = guest, bool? busy = false,
            bool ready = true, uint dc = 1, bool grouped = false, uint origin = home)
        {
            var actual = trip.Observe(now, origin, current, 1, dc, grouped, busy, ready);
            if (actual != expected || (expected == HomeWorldStep.Stop) != (trip.Error != null))
                throw new Exception($"Home world at {now} ms: expected {expected}, got {actual}, {trip.Error}");
            checks++;
        }

        Expect(0, HomeWorldStep.Wait, ready: false);
        Expect(100, HomeWorldStep.Request);
        Expect(200, HomeWorldStep.Wait); // request is not visible in the queue yet
        Expect(500, HomeWorldStep.Wait, busy: true);
        Expect(6000, HomeWorldStep.Wait, current: 0, ready: false);
        Expect(9000, HomeWorldStep.Wait, current: home, busy: true);
        Expect(11000, HomeWorldStep.Wait, current: home, ready: false);
        Expect(12000, HomeWorldStep.Wait, current: home);
        trip.Interrupt();
        Expect(13000, HomeWorldStep.Wait, current: home);
        Expect(13599, HomeWorldStep.Wait, current: home);
        Expect(13600, HomeWorldStep.Arrived, current: home);

        // A long pause cannot consume the request deadline or prove stable arrival.
        trip = new(home, 0);
        Expect(0, HomeWorldStep.Request);
        Expect(1000, HomeWorldStep.Wait, current: home);
        trip.Resume(240_000);
        Expect(241_000, HomeWorldStep.Wait, current: home);
        Expect(241_599, HomeWorldStep.Wait, current: home);
        Expect(241_600, HomeWorldStep.Arrived, current: home);

        // Resume must not re-submit the request or reuse the previous idle sample.
        trip = new(home, 0);
        Expect(0, HomeWorldStep.Request);
        Expect(500, HomeWorldStep.Wait);
        trip.Resume(10_000);
        Expect(10_500, HomeWorldStep.Wait);
        Expect(15_499, HomeWorldStep.Wait);
        Expect(15_500, HomeWorldStep.Stop);

        // Pauses extend the active-time limits without granting a fresh timeout.
        trip = new(home, 0);
        Expect(9000, HomeWorldStep.Wait, ready: false);
        trip.Resume(20_000);
        Expect(29_999, HomeWorldStep.Wait, ready: false);
        Expect(30_000, HomeWorldStep.Stop, ready: false);
        trip = new(home, 0);
        Expect(0, HomeWorldStep.Request);
        trip.Resume(20_000);
        Expect(120_000, HomeWorldStep.Wait, busy: true);
        trip.Resume(30_000);
        Expect(229_999, HomeWorldStep.Wait, busy: true);
        Expect(230_000, HomeWorldStep.Stop, busy: true);

        trip = new(home, 0);
        Expect(0, HomeWorldStep.Request);
        Expect(500, HomeWorldStep.Wait);
        Expect(5499, HomeWorldStep.Wait);
        Expect(5500, HomeWorldStep.Stop);
        Expect(5600, HomeWorldStep.Stop, current: home);
        trip = new(home, 0);
        Expect(0, HomeWorldStep.Request);
        Expect(179999, HomeWorldStep.Wait, busy: true);
        Expect(180000, HomeWorldStep.Stop, busy: true);
        trip = new(home, 0);
        Expect(0, HomeWorldStep.Request);
        Expect(500, HomeWorldStep.Stop, busy: null);
        trip = new(home, 0);
        Expect(0, HomeWorldStep.Stop, grouped: true);
        trip = new(home, 0);
        Expect(0, HomeWorldStep.Stop, dc: 2);
        trip = new(home, 0);
        Expect(0, HomeWorldStep.Stop, origin: 42);
        trip = new(home, 0);
        Expect(0, HomeWorldStep.Stop, busy: true);
        trip = new(home, 0);
        Expect(0, HomeWorldStep.Stop, busy: null);
        trip = new(home, 0);
        Expect(0, HomeWorldStep.Wait, dc: 0);
        Expect(10000, HomeWorldStep.Stop, dc: 0);
        trip = new(home, 0);
        Expect(0, HomeWorldStep.Wait, current: home);
        Expect(600, HomeWorldStep.Arrived, current: home);
        if (trip.Submitted) throw new Exception("Already home must not send another transfer");
        Console.WriteLine($"PASS: {checks} home world return and arrival checks.");
    }
}
