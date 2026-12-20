using FaunaPackBuilder;
using Xunit;

namespace FaunaLens.Tests;

public class BiomeLocatorTests
{
    [Theory]
    [InlineData(-23.55, -46.63, "Mata Atlântica")]   // São Paulo
    [InlineData(-15.80, -47.90, "Cerrado")]          // Brasília
    [InlineData(-3.10, -60.00, "Amazônia")]          // Manaus
    [InlineData(-9.40, -40.50, "Caatinga")]          // Petrolina
    [InlineData(-19.00, -57.65, "Pantanal")]         // Corumbá
    [InlineData(-31.30, -54.10, "Pampa")]            // Bagé
    public void FindsTheBiomeOfKnownPlaces(double latitude, double longitude, string expected) =>
        Assert.Equal(expected, BiomeLocator.BiomeAt(latitude, longitude));

    [Fact]
    public void PointsOutsideBrazilHaveNoBiome()
    {
        Assert.Null(BiomeLocator.BiomeAt(48.85, 2.35));     // Paris
        Assert.Null(BiomeLocator.BiomeAt(-25.0, -20.0));    // Atlântico
    }

    [Fact]
    public void SpeciesBiomesAreOrderedByFrequencyAndIgnoreRareOnes()
    {
        var points = new List<(double, double)>();
        for (var i = 0; i < 20; i++) points.Add((-23.55, -46.63));  // Mata Atlântica
        for (var i = 0; i < 6; i++) points.Add((-15.80, -47.90));   // Cerrado (≥10%)
        points.Add((-3.10, -60.00));                                // Amazônia: 1 ponto, fica de fora

        Assert.Equal("Mata Atlântica, Cerrado", BiomeLocator.Describe(points));
    }

    [Fact]
    public void ASinglePointStillGivesItsBiomeAndNoPointsGiveEmpty()
    {
        Assert.Equal("Cerrado", BiomeLocator.Describe(new[] { (-15.80, -47.90) }));
        Assert.Equal("", BiomeLocator.Describe(new[] { (48.85, 2.35) }));
        Assert.Equal("", BiomeLocator.Describe(Array.Empty<(double, double)>()));
    }
}
