using FaunaPackBuilder;
using Xunit;

namespace FaunaLens.Tests;

public class GbifSearchStagesTests
{
    [Fact]
    public void WithoutCompletingOnlyTheStateIsSearched()
    {
        var stages = GbifClient.SearchStages("BR", "São Paulo", completeOutside: false);

        Assert.Equal(new[] { ("BR", "São Paulo") }, stages);
    }

    [Fact]
    public void CompletingSearchesTheStateThenTheCountryThenTheWorld()
    {
        var stages = GbifClient.SearchStages("BR", "São Paulo", completeOutside: true);

        Assert.Equal(new[] { ("BR", "São Paulo"), ("BR", ""), ("", "") }, stages);
    }

    [Fact]
    public void WithoutStateTheCountryStageIsNotRepeated()
    {
        var stages = GbifClient.SearchStages("BR", "", completeOutside: true);

        Assert.Equal(new[] { ("BR", ""), ("", "") }, stages);
    }

    [Fact]
    public void FossilRecordsAreNeverAccepted()
    {
        Assert.DoesNotContain("FOSSIL", GbifClient.AnyLiveBasis);
        Assert.DoesNotContain("FOSSIL", GbifClient.CollectionBasis);
    }

    [Theory]
    [InlineData("Arthropoda", "Insecta", "Insetos")]
    [InlineData("Arthropoda", "Arachnida", "Aracnídeos")]
    [InlineData("Arthropoda", "Malacostraca", "Invertebrados")]
    [InlineData("Chordata", "Aves", "Aves")]
    [InlineData("Chordata", "Squamata", "Répteis")]
    [InlineData("", "Insecta", "")]
    public void CatalogGroupSeparatesInsectsAndArachnids(string phylum, string className, string group) =>
        Assert.Equal(group, GbifClient.GroupFor(phylum, className));
}
