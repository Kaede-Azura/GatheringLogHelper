using System.IO.Compression;
using System.Text;
using System.Threading.Channels;

namespace GatheringLogHelper.Services;

internal sealed class DiagnosticLog : IDisposable
{
    private readonly record struct Entry(DateTime Time = default, string? Message = null, TaskCompletionSource<string>? Export = null);

    // Keep the newest events (including a manual status request) if the disk stalls.
    private readonly Channel<Entry> queue = Channel.CreateBounded<Entry>(new BoundedChannelOptions(256)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.DropOldest
    }, dropped => dropped.Export?.TrySetException(new IOException("日志队列已满，请稍后重试。")));
    private readonly Task writer;
    private readonly TimeProvider clock;
    private readonly ITimer cleanup;
    private readonly long limit;
    private volatile string? error;
    internal string Path { get; }
    internal string? Error => error;

    internal DiagnosticLog(string path, long maxBytes = 2 * 1024 * 1024, TimeProvider? clock = null)
    {
        Path = path;
        limit = Math.Max(32, maxBytes); // Leave room for a full timestamp and truncation marker.
        this.clock = clock ?? TimeProvider.System;
        // A timer only signals the writer. It never races an export or rotation on disk.
        var interval = TimeSpan.FromMinutes(5);
        cleanup = this.clock.CreateTimer(_ => queue.Writer.TryWrite(default), null, interval, interval);
        writer = Task.Run(Drain);
    }

    internal void Write(string message)
    {
        if (message.Length > 4096)
            message = message[..(char.IsHighSurrogate(message[4095]) ? 4095 : 4096)] + "…";
        queue.Writer.TryWrite(new(clock.GetLocalNow().DateTime, message));
    }

    internal Task<string> ExportAsync()
    {
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.Writer.TryWrite(new(Export: completion)))
            completion.TrySetException(new ObjectDisposedException(nameof(DiagnosticLog)));
        return completion.Task;
    }

    // Do not export an expired backup even if it is still locked by a reader.
    private bool PruneExpiredBackup()
    {
        bool expired = false;
        try
        {
            var backup = new FileInfo(Path + ".old");
            expired = backup.Exists && backup.LastWriteTimeUtc < clock.GetUtcNow().UtcDateTime.AddHours(-24);
            if (expired) backup.Delete();
        }
        catch (Exception) { } // Cleanup is best effort. A later tick retries without interrupting logging.
        return expired;
    }

    private string CreateArchive()
    {
        bool expired = PruneExpiredBackup();
        if (error is { } failure) throw new IOException(failure);
        var directory = new FileInfo(Path).Directory!.CreateSubdirectory("exports");
        var name = FormattableString.Invariant($"GLH-{clock.GetLocalNow():yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.zip");
        var destination = System.IO.Path.Combine(directory.FullName, name);
        var temp = destination + ".tmp";
        var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
            using (var archive = new ZipArchive(output, ZipArchiveMode.Create))
            {
                archive.CreateEntryFromFile(Path, "GLH.log", CompressionLevel.Fastest);
                if (!expired)
                {
                    try { archive.CreateEntryFromFile(Path + ".old", "GLH.log.old", CompressionLevel.Fastest); }
                    catch (FileNotFoundException) { } // No rotation yet. Other read errors must reach the caller.
                }
            }
            File.Move(temp, destination);
            return destination;
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    private async Task Drain()
    {
        PruneExpiredBackup();
        await foreach (var (time, message, export) in queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            // The same consumer appends, rotates and exports, so the archive ends at this request.
            if (export != null)
            {
                try { export.SetResult(CreateArchive()); }
                catch (Exception ex) { export.SetException(ex); }
                continue;
            }
            if (message == null)
            {
                PruneExpiredBackup();
                continue;
            }
            try
            {
                string line = FormattableString.Invariant($"[{time:yyyy-MM-dd HH:mm:ss.fff}] {message.ReplaceLineEndings(" ")}\n");
                var bytes = Encoding.UTF8.GetBytes(line);
                int count = bytes.Length;
                if (count > limit)
                {
                    ReadOnlySpan<byte> suffix = "…\n"u8;
                    int end = (int)limit - suffix.Length;
                    // Back up to a UTF-8 character boundary before replacing the tail.
                    while ((bytes[end] & 0xC0) == 0x80) --end;
                    suffix.CopyTo(bytes.AsSpan(end));
                    count = end + suffix.Length;
                }

                var file = new FileInfo(Path);
                if (file.Exists && file.Length > limit - count)
                {
                    File.Move(Path, Path + ".old", overwrite: true);
                    PruneExpiredBackup(); // Moving preserves the original last-write timestamp.
                }
                else if (!file.Exists)
                    file.Directory?.Create();
                // Close after each event so readers and plugin reloads can open the log immediately.
                File.AppendAllBytes(Path, bytes.AsSpan(0, count));
                error = null;
            }
            catch (UnauthorizedAccessException) { error = "没有权限写入诊断日志。"; }
            catch (Exception) { error = "诊断日志写入失败，请检查目录、文件占用和磁盘空间。"; }
        }
    }

    public void Dispose()
    {
        cleanup.Dispose();
        queue.Writer.TryComplete();
        writer.GetAwaiter().GetResult();
    }
}
