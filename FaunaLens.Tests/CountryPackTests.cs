using System.Text.Json;
using FaunaLens.Services;
using FaunaPackBuilder;
using Xunit;

namespace FaunaLens.Tests;

public sealed class CountryPackTests
{
    [Fact]
    public void CountryDefaultsToBrazilAndIsUppercased()
    {
        var blank = new PackBuildOptions { Country = "  " }.Normalized();
        var lower = new PackBuildOptions { Country = " ar " }.Normalized();

        Assert.Equal("BR", blank.Country);
        Assert.Equal("AR", lower.Country);
    }

    [Fact]
    public void FacetResponseReadsStateNamesAndCounts()
    {
        const string json = """
            {"facets":[{"field":"STATE_PROVINCE","counts":[
                {"name":"Buenos Aires","count":120},
                {"name":"Córdoba","count":30}
            ]}]}
            """;

        var response = JsonSerializer.Deserialize<GbifFacetResponse>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        Assert.NotNull(response);
        var counts = response!.Facets[0].Counts;
        Assert.Equal(new[] { "Buenos Aires", "Córdoba" }, counts.Select(c => c.Name).ToArray());
        Assert.Equal(120, counts[0].Count);
    }
}
