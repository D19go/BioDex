using FaunaLens.Services;
using Xunit;

namespace FaunaLens.Tests;

public class PackGroupsTests
{
    static IReadOnlySet<string> Ids(params string[] ids) => new HashSet<string>(ids);

    [Theory]
    [InlineData("Aves-Sao-Paulo.faunapack", "Aves")]
    [InlineData("Mammalia-Sao-Paulo.faunapack", "Mamíferos")]
    [InlineData("Reptilia-Sao-Paulo.faunapack", "Répteis")]
    [InlineData("Amphibia-Sao-Paulo.faunapack", "Anfíbios")]
    [InlineData("Insecta-Sao-Paulo.faunapack", "Insetos")]
    [InlineData("Arachnida-Sao-Paulo.faunapack", "Aracnídeos")]
    [InlineData("FaunaPack-Sao-Paulo.faunapack", "Todos")]
    public void AssetNameGivesTheGroup(string name, string group) =>
        Assert.Equal(group, PackGroups.OfAssetName(name));

    [Fact]
    public void PackNameGivesGroupAndRegion()
    {
        Assert.Equal(("Aves", "São Paulo"), PackGroups.OfPackName("Aves - São Paulo"));
        Assert.Equal(("Todos", "São Paulo"), PackGroups.OfPackName("São Paulo"));
    }

    [Fact]
    public void CompletePackRemovesTheGroupPackItContains()
    {
        var aves = ("a", "Aves - SP", Ids("1", "2"));
        var mamiferos = ("m", "Mammalia - SP", Ids("3"));
        var todos = ("t", "SP", Ids("1", "2", "3", "4"));

        var redundant = PackGroups.RedundantPackIds(todos, new[] { aves, mamiferos });

        Assert.Equal(new[] { "a", "m" }, redundant.OrderBy(x => x));
    }

    [Fact]
    public void GroupPackIsRedundantWhenTheCompleteOneIsInstalled()
    {
        var todos = ("t", "SP", Ids("1", "2", "3"));
        var aves = ("a", "Aves - SP", Ids("1", "2"));

        Assert.Equal(new[] { "a" }, PackGroups.RedundantPackIds(aves, new[] { todos }));
    }

    [Fact]
    public void GroupsWithoutOverlapAreKept()
    {
        var aves = ("a", "Aves - SP", Ids("1"));
        var mamiferos = ("m", "Mammalia - SP", Ids("2"));

        Assert.Empty(PackGroups.RedundantPackIds(mamiferos, new[] { aves }));
    }

    [Fact]
    public void OfferListsGroupsWithRealSizesAndHidesInstalledOnes()
    {
        var offer = new PackPreviewOffer("packs-1", "FaunaPacks SP (100%)", new[]
        {
            new PackPreviewAsset("FaunaPack-SP.faunapack", "https://x/t", 300),
            new PackPreviewAsset("Aves-SP.faunapack", "https://x/a", 80),
            new PackPreviewAsset("Mammalia-SP.faunapack", "https://x/m", 160),
        });

        var all = offer.GroupOptions();
        Assert.Equal(new[] { "Todos", "Aves", "Mamíferos" }, all.Select(o => o.Title));
        Assert.Equal(80, all[1].TotalBytes);

        var withoutBirds = offer.GroupOptions(new HashSet<string> { "Aves" });
        Assert.Equal(new[] { "Todos", "Mamíferos" }, withoutBirds.Select(o => o.Title));

        Assert.Empty(offer.GroupOptions(new HashSet<string> { "Todos" }));
    }

    [Fact]
    public void InsectsAndArachnidsAreOfferedApartFromTheCompletePack()
    {
        var offer = new PackPreviewOffer("packs-1", "FaunaPacks SP (100%)", new[]
        {
            new PackPreviewAsset("FaunaPack-SP.faunapack", "https://x/t", 300),
            new PackPreviewAsset("Aves-SP.faunapack", "https://x/a", 80),
            new PackPreviewAsset("Insecta-SP.faunapack", "https://x/i", 900),
            new PackPreviewAsset("Arachnida-SP.faunapack", "https://x/r", 40),
        });

        Assert.Equal(new[] { "Todos", "Aves", "Insetos", "Aracnídeos" }, offer.GroupOptions().Select(o => o.Title));
        Assert.Equal(300, offer.GroupOptions()[0].TotalBytes);

        // Com o pack completo instalado, ainda dá para baixar os grupos que ele não inclui.
        var withComplete = offer.GroupOptions(new HashSet<string> { "Todos" });
        Assert.Equal(new[] { "Insetos", "Aracnídeos" }, withComplete.Select(o => o.Title));

        var withInsects = offer.GroupOptions(new HashSet<string> { "Todos", "Insetos" });
        Assert.Equal(new[] { "Aracnídeos" }, withInsects.Select(o => o.Title));
    }

    [Fact]
    public void LegacyReleaseWithoutCompletePackBuildsTodosFromVertebratesOnly()
    {
        var offer = new PackPreviewOffer("packs-1", "FaunaPacks SP (100%)", new[]
        {
            new PackPreviewAsset("Aves-SP.faunapack", "https://x/a", 80),
            new PackPreviewAsset("Mammalia-SP.faunapack", "https://x/m", 160),
            new PackPreviewAsset("Insecta-SP.faunapack", "https://x/i", 900),
        });

        var todos = offer.GroupOptions().First(o => o.Title == "Todos");
        Assert.Equal(new[] { "Aves-SP.faunapack", "Mammalia-SP.faunapack" }, todos.Assets.Select(a => a.Name));
    }

    [Fact]
    public void LabelNamesTheCompletePackAsVertebrates()
    {
        Assert.Equal("TODOS (vertebrados)", PackGroups.Label("Todos"));
        Assert.Equal("INSETOS", PackGroups.Label("Insetos"));
    }

    [Fact]
    public void InsectPackDoesNotMakeTheCompletePackRedundant()
    {
        var todos = ("t", "SP", Ids("1", "2"));
        var insetos = ("i", "Insecta - SP", Ids("10", "11"));

        Assert.Empty(PackGroups.RedundantPackIds(todos, new[] { insetos }));
        Assert.Empty(PackGroups.RedundantPackIds(insetos, new[] { todos }));
    }
}
