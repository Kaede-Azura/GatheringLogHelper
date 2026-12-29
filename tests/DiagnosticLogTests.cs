using System.Globalization;
using System.IO.Compression;
using System.Text;
using GatheringLogHelper.Services;

namespace GatheringLogHelper.Tests;

internal static class DiagnosticLogTests
{
    private sealed class ManualClock(DateTimeOffset now) : TimeProvider, ITimer
    {
        internal DateTimeOffset Now = now;
        internal Action? Tick;
        public override DateTimeOffset GetUtcNow() => Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime <= TimeSpan.Zero || period <= TimeSpan.Zero) throw new InvalidOperationException("Expected periodic cleanup.");
            Tick = () => callback(state);
            return this;
        }
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() => Tick = null;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    internal static void Run()
    {
        int checks = 0;
        void Check(bool ok, string reason)
        {
            if (!ok) throw new InvalidOperationException($"Diagnostic log: {reason}");
            ++checks;
        }

        static string AwaitExport(Task<string> task) =>
            task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();

        static bool ExportFailed(Task<string> task)
        {
            try { AwaitExport(task); return false; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException) { return true; }
        }

        static Dictionary<string, string> ReadArchive(string file)
        {
            using var archive = ZipFile.OpenRead(file);
            return archive.Entries.ToDictionary(entry => entry.FullName, entry =>
            {
                using var reader = new StreamReader(entry.Open());
                return reader.ReadToEnd();
            });
        }

        var temp = Directory.CreateTempSubdirectory("GLH-log-");
        try
        {
            string path = Path.Combine(temp.FullName, "logs", "test.log");
            var log = new DiagnosticLog(path);
            using (log)
            {
                log.Write("状态\r\n伪造\r行\n尾\u0085甲\u2028乙\u2029丙");
                Check(SpinWait.SpinUntil(() =>
                {
                    try { return File.ReadAllText(path).EndsWith("丙\n", StringComparison.Ordinal); }
                    catch (IOException) { return false; } // The writer may still own the first append.
                }, 5000), "status is readable before disposal");
                Check(log.Path == path && log.Error == null, "new log directory and path");
                var bytes = File.ReadAllBytes(path);
                var text = new UTF8Encoding(false, true).GetString(bytes);
                Check(text[0] == '[' && DateTime.TryParseExact(text[1..24], "yyyy-MM-dd HH:mm:ss.fff",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out _) &&
                    text[24..] == "] 状态 伪造 行 尾 甲 乙 丙\n", "UTF-8 without BOM, millisecond timestamp and a single line");
                File.WriteAllText(Path.Combine(temp.FullName, "logs", "unrelated.txt"), "private");
                for (int i = 0; i < 99; i++) log.Write($"queued {i}");
                var first = log.ExportAsync();
                log.Write("queued 99");
                var second = log.ExportAsync();
                var firstPath = AwaitExport(first);
                var secondPath = AwaitExport(second);
                Check(firstPath != secondPath && Path.IsPathFullyQualified(firstPath) &&
                    Path.GetDirectoryName(firstPath) == Path.Combine(temp.FullName, "logs", "exports") &&
                    Path.GetExtension(firstPath) == ".zip", "unique, absolute archive paths next to the log");
                var firstFiles = ReadArchive(firstPath);
                var secondFiles = ReadArchive(secondPath);
                Check(firstFiles.Count == 1 && firstFiles["GLH.log"].EndsWith("queued 98\n", StringComparison.Ordinal) &&
                    secondFiles.Count == 1 && secondFiles["GLH.log"] == File.ReadAllText(path) &&
                    secondFiles["GLH.log"].EndsWith("queued 99\n", StringComparison.Ordinal),
                    "each archive ends at its queue position and contains only the current log before rotation");
            }
            log.Dispose();
            log.Write("too late");
            Check(ExportFailed(log.ExportAsync()), "export after shutdown fails promptly");
            var lines = File.ReadAllLines(path);
            Check(lines.Length == 101 && lines.Skip(1).Select((s, i) => s[26..] == $"queued {i}").All(x => x),
                "drain in order, repeated disposal and no writes afterwards");
            using (var reopened = new DiagnosticLog(path)) reopened.Write("new session");
            Check(File.ReadAllLines(path).Length == 102, "append on reload");

            // Header, one three-byte character and LF occupy exactly 30 UTF-8 bytes.
            string rolling = Path.Combine(temp.FullName, "rolling.log");
            Task<string> rotated;
            using (var rotating = new DiagnosticLog(rolling, 60))
            {
                foreach (char c in "甲乙丙丁戊己") rotating.Write(c.ToString());
                rotated = rotating.ExportAsync();
            }
            var files = ReadArchive(AwaitExport(rotated));
            Check(files.Count == 2 && files["GLH.log"] == File.ReadAllText(rolling) &&
                files["GLH.log.old"] == File.ReadAllText(rolling + ".old"), "drain pending export with the latest rotation on disposal");
            Check(File.ReadAllLines(rolling).Select(s => s[26..]).SequenceEqual(["戊", "己"]) &&
                File.ReadAllLines(rolling + ".old").Select(s => s[26..]).SequenceEqual(["丙", "丁"]) &&
                Directory.GetFiles(temp.FullName, "rolling*").Length == 2, "rotate by bytes and replace only the prior backup");

            string clipped = Path.Combine(temp.FullName, "limit.log");
            using (var small = new DiagnosticLog(clipped, 40)) small.Write(new string('中', 5000));
            var shortLine = File.ReadAllBytes(clipped);
            Check(shortLine.Length <= 40 && new UTF8Encoding(false, true).GetString(shortLine)[26..] == "中中中…\n",
                "truncate on a valid UTF-8 boundary");

            var bad = new DiagnosticLog(Path.Combine(path, "impossible.log"));
            using (bad)
            {
                bad.Write("cannot create a directory over a file");
                Check(ExportFailed(bad.ExportAsync()), "failed appends prevent exporting stale logs");
            }
            Check(!string.IsNullOrEmpty(bad.Error) && !bad.Error.Contains(temp.Name) &&
                File.ReadAllLines(path).Length == 102, "I/O failures expose no local path and leave other files intact");

            using var retry = new DiagnosticLog(rolling);
            using (File.Open(rolling + ".old", FileMode.Open, FileAccess.Read, FileShare.None))
                Check(ExportFailed(retry.ExportAsync()), "unreadable backup fails the export");
            Check(Directory.GetFiles(Path.Combine(temp.FullName, "exports")).SequenceEqual([rotated.Result]),
                "no partial archive or overwrite after a read failure");
            Check(ReadArchive(AwaitExport(retry.ExportAsync())).Count == 2, "export recovers after unlocking the backup");

            var blocked = temp.CreateSubdirectory("blocked");
            var obstacle = Path.Combine(blocked.FullName, "exports");
            File.WriteAllText(obstacle, "keep");
            using var unwritable = new DiagnosticLog(Path.Combine(blocked.FullName, "GLH.log"));
            unwritable.Write("status");
            Check(ExportFailed(unwritable.ExportAsync()) && File.ReadAllText(obstacle) == "keep" &&
                unwritable.Error == null, "export write failure preserves existing files and independent log status");

            var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            var clock = new ManualClock(now);
            string current = Path.Combine(temp.CreateSubdirectory("age").FullName, "GLH.log");
            string backup = current + ".old";
            void Age(string file, int hours)
            {
                File.WriteAllText(file, "existing log");
                File.SetLastWriteTimeUtc(file, now.AddHours(-hours).UtcDateTime);
            }

            Age(current, 72);
            Age(backup, 25);
            Age(current + ".unrelated.old", 72);
            using (new DiagnosticLog(current, clock: clock)) { }
            Check(!File.Exists(backup) && File.Exists(current) && File.Exists(current + ".unrelated.old"),
                "startup removes only the expired .old file");

            Age(backup, 24);
            using (var idle = new DiagnosticLog(current, clock: clock))
            {
                var saved = AwaitExport(idle.ExportAsync());
                Check(ReadArchive(saved).Count == 2, "exactly 24 hours is still retained");
                File.SetLastWriteTimeUtc(saved, now.AddDays(-2).UtcDateTime);
                clock.Now = now.AddSeconds(1);
                clock.Tick!();
                Check(SpinWait.SpinUntil(() => !File.Exists(backup), 5000) &&
                    File.Exists(saved) && File.Exists(current), "idle cleanup leaves the current log and exported ZIP alone");
                Age(backup, 25);
                Check(ReadArchive(AwaitExport(idle.ExportAsync())).Count == 1 && !File.Exists(backup),
                    "export also removes expired backups between timer ticks");
            }
            Check(clock.Tick == null, "shutdown disposes the cleanup timer");

            using (var stale = new DiagnosticLog(current, 32, clock)) stale.Write("new");
            Check(!File.Exists(backup) && File.ReadAllText(current).EndsWith("new\n", StringComparison.Ordinal),
                "rotation immediately discards a stale former current log");

            Age(backup, 25);
            File.SetAttributes(backup, FileAttributes.ReadOnly);
            try
            {
                using var locked = new DiagnosticLog(current, clock: clock);
                locked.Write("still recording");
                var export = ReadArchive(AwaitExport(locked.ExportAsync()));
                Check(locked.Error == null && export.Count == 1 && export["GLH.log"].EndsWith("still recording\n", StringComparison.Ordinal),
                    "cleanup failure does not block logging or export an expired backup");
            }
            finally { if (File.Exists(backup)) File.SetAttributes(backup, FileAttributes.Normal); }
        }
        finally { temp.Delete(recursive: true); }
        Console.WriteLine($"PASS: {checks} diagnostic log checks.");
    }
}
