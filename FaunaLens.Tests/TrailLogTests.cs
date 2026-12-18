using FaunaLens.Services;
using Xunit;

namespace FaunaLens.Tests;

public sealed class TrailLogTests : IDisposable
{
    readonly string directory = Path.Combine(Path.GetTempPath(), "faunalens-trail-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(directory, true); } catch { /* limpeza best-effort */ }
    }

    static readonly DateTime T0 = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void SightingsWithoutAnActiveTrailAreIgnored()
    {
        var store = new TrailStore(directory);
        Assert.False(store.IsActive);
        Assert.Null(store.AddSighting("Capivara", "Hydrochoerus hydrochaeris", 30, T0));
        Assert.Null(store.Finish(T0));
    }

    [Fact]
    public void TrailKeepsSightingsAndSurvivesReopeningTheApp()
    {
        var store = new TrailStore(directory);
        store.Start(T0);
        store.AddSighting("Capivara", "Hydrochoerus hydrochaeris", 30, T0.AddMinutes(5));
        store.AddSighting("Capivara", "Hydrochoerus hydrochaeris", 8, T0.AddMinutes(9));
        store.AddSighting("Tucano", "Ramphastos toco", 45, T0.AddMinutes(20));

        var reopened = new TrailStore(directory).Current;
        Assert.NotNull(reopened);
        Assert.Equal(3, reopened!.Sightings.Count);
        Assert.Equal(2, reopened.DistinctSpecies);
        Assert.Equal(83, reopened.TotalPoints);
    }

    [Fact]
    public void StartingAgainKeepsTheTrailInProgress()
    {
        var store = new TrailStore(directory);
        store.Start(T0);
        store.AddSighting("Tucano", "Ramphastos toco", 45, T0.AddMinutes(1));

        var again = store.Start(T0.AddHours(2));
        Assert.Equal(T0, again.StartedUtc);
        Assert.Single(again.Sightings);
    }

    [Fact]
    public void FinishingMovesTheTrailToTheLastOne()
    {
        var store = new TrailStore(directory);
        store.Start(T0);
        store.AddSighting("Tucano", "Ramphastos toco", 45, T0.AddMinutes(1));

        var finished = store.Finish(T0.AddMinutes(30));
        Assert.NotNull(finished);
        Assert.False(store.IsActive);
        Assert.Equal(T0.AddMinutes(30), store.Last!.EndedUtc);
        Assert.Equal(45, store.Last.TotalPoints);
    }

    [Fact]
    public void ReportListsEverySightingWithTotals()
    {
        var trail = new Trail { StartedUtc = T0, EndedUtc = T0.AddMinutes(75) };
        trail.Sightings.Add(new TrailSighting("Capivara", "Hydrochoerus hydrochaeris", 30, T0.AddMinutes(5)));
        trail.Sightings.Add(new TrailSighting("", "Ramphastos toco", 45, T0.AddMinutes(20)));

        var text = TrailReport.Format(trail, T0.AddHours(3));
        Assert.Contains("Relatório da trilha", text);
        Assert.Contains("Duração: 1 h 15 min", text);
        Assert.Contains("Avistamentos: 2 (2 espécies diferentes)", text);
        Assert.Contains("Pontos ganhos: 75", text);
        Assert.Contains("1. Capivara", text);
        Assert.Contains("+30 pts", text);
        Assert.Contains("2. Ramphastos toco", text);
    }

    [Fact]
    public void ReportOfAnEmptyTrailSaysSo()
    {
        var trail = new Trail { StartedUtc = T0, EndedUtc = T0.AddMinutes(10) };
        var text = TrailReport.Format(trail, T0.AddMinutes(10));
        Assert.Contains("Duração: 10 min", text);
        Assert.Contains("Nenhum animal identificado nesta trilha.", text);
    }
}
