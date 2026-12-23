using System.IO.Compression;
using System.Text.Json;

namespace GatheringLogHelper.Integration;

internal static class ListExport
{
    // GBR 7.5.0.3 AutoGatherList.Config uses this spelling of PrefferedLocations.
    public static string Encode(IEnumerable<uint> items)
    {
        var ids = items.Where(id => id > 0).Distinct().ToArray();
        var config = new
        {
            ItemIds = ids, Quantities = ids.ToDictionary(id => id, _ => 1u),
            PrefferedLocations = new Dictionary<uint, uint>(),
            EnabledItems = ids.ToDictionary(id => id, _ => true),
            Name = "GLH · 采集笔记", Description = "缺失条目 · 每项数量为 1",
            FolderPath = "", Order = 0, Enabled = false, Fallback = false, RemoveCompletedItems = true
        };
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.WriteByte(6);
            JsonSerializer.Serialize(gzip, config);
        }
        return Convert.ToBase64String(buffer.ToArray());
    }
}
