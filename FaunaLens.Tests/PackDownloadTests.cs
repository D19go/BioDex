using FaunaLens.Services;
using Xunit;

namespace FaunaLens.Tests;

public class PackDownloadTests : IDisposable
{
    readonly string directory = Path.Combine(Path.GetTempPath(), "pack-download-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(directory, true); } catch { /* temporário */ }
    }

    [Fact]
    public void StateSurvivesSavingAndLoading()
    {
        var path = Path.Combine(directory, "state.json");
        PackDownloadStateStore.Save(path, new PackDownloadState
        {
            Status = "running",
            Region = "São Paulo",
            Assets = { new PackDownloadAsset { Name = "Aves-SP.faunapack", Url = "https://x/a", Size = 80 } }
        });

        var loaded = PackDownloadStateStore.Load(path);

        Assert.Equal("São Paulo", loaded.Region);
        Assert.Single(loaded.Assets);
        Assert.Equal(80, loaded.Assets[0].Size);
    }

    [Fact]
    public void CurrentRegionFlagDefaultsToTrueAndSurvivesSaving()
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "flag.json");
        File.WriteAllText(path, "{\"Status\":\"running\",\"Region\":\"Bahia\"}");
        Assert.True(PackDownloadStateStore.Load(path).SetAsCurrentRegion);

        PackDownloadStateStore.Save(path, new PackDownloadState { Status = "queued", Region = "Bahia", SetAsCurrentRegion = false });
        Assert.False(PackDownloadStateStore.Load(path).SetAsCurrentRegion);
    }

    [Fact]
    public void MissingFileGivesAnIdleState()
    {
        var loaded = PackDownloadStateStore.Load(Path.Combine(directory, "nao-existe.json"));

        Assert.Equal("idle", loaded.Status);
        Assert.False(loaded.IsRunning);
    }

    [Fact]
    public void RecentHeartbeatMeansActiveAndOldOneMeansNeedsResume()
    {
        var now = DateTime.UtcNow;
        var state = new PackDownloadState
        {
            Status = "running",
            Assets = { new PackDownloadAsset { Name = "x", Url = "u", Size = 1 } },
            UpdatedUtc = now.AddSeconds(-10)
        };

        Assert.True(state.IsActive(now));
        Assert.False(state.NeedsResume(now));

        state.UpdatedUtc = now.AddMinutes(-5);

        Assert.False(state.IsActive(now));
        Assert.True(state.NeedsResume(now));
    }

    [Fact]
    public void FinishedDownloadNeverNeedsResume()
    {
        var state = new PackDownloadState
        {
            Status = "completed",
            Assets = { new PackDownloadAsset { Name = "x", Url = "u", Size = 1 } },
            UpdatedUtc = DateTime.UtcNow.AddHours(-1),
            Acknowledged = false
        };

        Assert.False(state.NeedsResume(DateTime.UtcNow));
        Assert.True(state.HasResultToShow);
    }

    [Fact]
    public void OverallPercentCountsFinishedFilesAndTheCurrentOne()
    {
        var sizes = new long[] { 100, 300 };

        Assert.Equal(0, PackDownloadState.OverallPercent(sizes, 0, 0));
        Assert.Equal(12, PackDownloadState.OverallPercent(sizes, 0, 50));
        Assert.Equal(25, PackDownloadState.OverallPercent(sizes, 1, 0));
        Assert.Equal(100, PackDownloadState.OverallPercent(sizes, 1, 300));
        Assert.Equal(0, PackDownloadState.OverallPercent(Array.Empty<long>(), 0, 10));
    }

    [Fact]
    public void PartialFileNameIsStablePerUrl()
    {
        var first = PackDownloadState.PartialFileName("https://x/a.faunapack");

        Assert.Equal(first, PackDownloadState.PartialFileName("https://x/a.faunapack"));
        Assert.NotEqual(first, PackDownloadState.PartialFileName("https://x/b.faunapack"));
        Assert.EndsWith(".part", first);
    }
}
