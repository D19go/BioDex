using Xunit;
using FaunaLens.Services;

namespace FaunaLens.Tests;

public class PackPreviewCatalogTests
{
    const string Releases = """
    [
      { "tag_name": "ultima-versao", "name": "BioDex", "draft": false, "prerelease": false, "assets": [
          { "name": "BioDex-debug.apk", "browser_download_url": "https://x/apk", "size": 5 } ] },
      { "tag_name": "packs-2", "name": "FaunaPacks Paraná (100%)", "draft": false, "prerelease": false, "assets": [
          { "name": "Aves-Parana-.faunapack", "browser_download_url": "https://x/aves", "size": 1000 } ] },
      { "tag_name": "packs-3", "name": "FaunaPacks São Paulo (100%)", "draft": false, "prerelease": false, "assets": [
          { "name": "Aves-Sao-Paulo-.faunapack", "browser_download_url": "https://x/sp-aves", "size": 2000 },
          { "name": "Mammalia-Sao-Paulo-.faunapack", "browser_download_url": "https://x/sp-mam", "size": 500 },
          { "name": "notas.txt", "browser_download_url": "https://x/notas", "size": 1 } ] },
      { "tag_name": "packs-1", "name": "FaunaPacks São Paulo (1%)", "draft": false, "prerelease": false, "assets": [
          { "name": "Aves-Sao-Paulo-.faunapack", "browser_download_url": "https://x/old", "size": 10 } ] }
    ]
    """;

    [Fact]
    public void FindsTheNewestReleaseOfTheRegionIgnoringAccentsAndOtherFiles()
    {
        var offer = PackPreviewCatalog.FindForRegion(Releases, "sao paulo");

        Assert.NotNull(offer);
        Assert.Equal("packs-3", offer!.Tag);
        Assert.Equal(2, offer.Assets.Count);
        Assert.Equal(2500, offer.TotalBytes);
    }

    [Fact]
    public void ReturnsNullWhenTheRegionHasNoPreview()
    {
        Assert.Null(PackPreviewCatalog.FindForRegion(Releases, "Acre"));
        Assert.Null(PackPreviewCatalog.FindForRegion("[]", "São Paulo"));
        Assert.Null(PackPreviewCatalog.FindForRegion("{}", "São Paulo"));
    }

    [Fact]
    public void ListsOneOfferPerRegionNewestFirstInAlphabeticalOrder()
    {
        var offers = PackPreviewCatalog.ListRegions(Releases);

        Assert.Equal(new[] { "Paraná", "São Paulo" }, offers.Select(offer => offer.Region).ToArray());
        Assert.Equal("packs-3", offers.Single(offer => offer.Region == "São Paulo").Tag);
    }

    [Fact]
    public void ListRegionsSkipsReleasesWithoutPacksAndInvalidJson()
    {
        const string json = """
        [
          { "tag_name": "packs-9", "name": "FaunaPacks Bahia (100%)", "assets": [ { "name": "notas.txt", "browser_download_url": "https://x/n", "size": 1 } ] },
          { "tag_name": "packs-8", "name": "FaunaPacks Bahia (50%)", "assets": [ { "name": "Aves-Bahia-.faunapack", "browser_download_url": "https://x/b", "size": 7 } ] },
          { "tag_name": "packs-7", "name": "FaunaPacks Acre (100%)", "draft": true, "assets": [ { "name": "Aves-Acre-.faunapack", "browser_download_url": "https://x/a", "size": 7 } ] }
        ]
        """;

        var offers = PackPreviewCatalog.ListRegions(json);

        Assert.Single(offers);
        Assert.Equal("packs-8", offers[0].Tag);
        Assert.Empty(PackPreviewCatalog.ListRegions("{}"));
        Assert.Empty(PackPreviewCatalog.ListRegions(""));
    }

    [Theory]
    [InlineData("FaunaPacks São Paulo (100%)", "São Paulo")]
    [InlineData("FaunaPacks Brasil (5%)", "Brasil")]
    [InlineData("FaunaPacks Rio Grande do Sul", "Rio Grande do Sul")]
    public void ReadsTheRegionFromTheTitle(string title, string expected) =>
        Assert.Equal(expected, PackPreviewCatalog.RegionOf(title));
}
