using FaunaLens.Services;
using Xunit;

namespace FaunaLens.Tests;

public sealed class HistoryLogTests : IDisposable
{
    readonly string directory = Path.Combine(Path.GetTempPath(), "faunalens-history-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(directory, true); } catch { /* limpeza best-effort */ }
    }

    [Fact]
    public void EmptyHistoryHasNoEntriesAndZeroPoints()
    {
        var log = new HistoryLog(directory);
        Assert.Empty(log.Load());
        Assert.Equal(0, log.TotalPoints());
    }

    [Fact]
    public void EntriesComeBackNewestFirstWithTheirPoints()
    {
        var log = new HistoryLog(directory);
        log.Add("Capivara", "Hydrochoerus hydrochaeris", 30, new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc), "a.jpg");
        log.Add("Tucano", "Ramphastos toco", 45, new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc), null);

        var entries = new HistoryLog(directory).Load();
        Assert.Equal(new[] { "Tucano", "Capivara" }, entries.Select(e => e.CommonName));
        Assert.Equal("a.jpg", entries[1].Photo);
        Assert.Null(entries[0].Photo);
        Assert.Equal(75, log.TotalPoints());
    }

    [Fact]
    public void OldestEntriesAndTheirPhotosAreDroppedAboveTheLimit()
    {
        var log = new HistoryLog(directory);
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(log.PhotoPath("old.jpg"), new byte[10]);
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        log.Add("Antigo", "Vetus", 1, start, "old.jpg");

        for (var i = 1; i <= HistoryLog.MaxEntries; i++)
            log.Add($"Animal {i}", "Genus species", 1, start.AddMinutes(i), null);

        var entries = log.Load();
        Assert.Equal(HistoryLog.MaxEntries, entries.Count);
        Assert.DoesNotContain(entries, e => e.CommonName == "Antigo");
        Assert.False(File.Exists(log.PhotoPath("old.jpg")));
    }

    [Fact]
    public void CorruptedIndexIsTreatedAsEmpty()
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "history.json"), "{não é json");
        Assert.Empty(new HistoryLog(directory).Load());
    }
}
