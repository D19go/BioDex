using FaunaLens.Services;
using FaunaPackBuilder;
using Xunit;

namespace FaunaLens.Tests;

public sealed class PackMergeTraitsTests : IDisposable
{
    readonly string workDirectory = Path.Combine(Path.GetTempPath(), "faunalens-merge-" + Guid.NewGuid().ToString("N"));

    public PackMergeTraitsTests() => Directory.CreateDirectory(workDirectory);

    public void Dispose()
    {
        try { Directory.Delete(workDirectory, true); } catch { /* limpeza best-effort */ }
    }

    static float[] Unit(int hot)
    {
        var vector = new float[512];
        vector[hot] = 1f;
        return vector;
    }

    string MakePack(string name, string idPrefix, int speciesCount, int storedImages, int extraSamples, int hotBase)
    {
        var temp = Path.Combine(workDirectory, "work-" + name);
        var species = new List<PackSpecies>();
        for (var s = 0; s < speciesCount; s++)
        {
            var info = new SpeciesInput { Id = $"{idPrefix}-{s}", CommonName = $"{name} {s}", ScientificName = $"Genus {name}{s}", GbifTaxonKey = s + 1, Height = "10 cm de altura" };
            var item = new PackSpecies { Species = info };
            var folder = Path.Combine(temp, "references", info.Id);
            Directory.CreateDirectory(folder);
            for (var r = 1; r <= storedImages; r++)
            {
                File.WriteAllBytes(Path.Combine(folder, $"{r}.jpg"), new byte[6000]);
                item.References.Add(new ReferenceImageInfo { Index = r, File = $"images/{info.Id}/{r}.jpg", GbifId = r, License = "CC0" });
                item.Embeddings.Add(Unit(hotBase + s));
            }
            for (var e = 0; e < extraSamples; e++)
                item.AddExtra(Unit(200 + s), 1000 + e);
            species.Add(item);
        }

        var path = Path.Combine(workDirectory, name + ".faunapack");
        PackWriter.Write(path, name, species, temp);
        return path;
    }

    [Fact]
    public async Task MergedPackKeepsEverySpeciesImageAndExtraSamples()
    {
        var birds = MakePack("Aves", "gbif-a", 2, 3, 4, 0);
        var frogs = MakePack("Anfibios", "gbif-f", 3, 2, 0, 50);
        var output = Path.Combine(workDirectory, "unido.faunapack");

        var count = PackMerger.Merge(new[] { birds, frogs }, output, "São Paulo");
        Assert.Equal(5, count);

        var installed = await new FaunaPackReader().InstallAsync(output, Path.Combine(workDirectory, "installed"));
        Assert.Equal("São Paulo", installed.Manifest.PackName);
        Assert.Equal(5, installed.Entries.Count);
        Assert.Equal(3, installed.Manifest.ReferencesPerSpecies);

        var first = installed.Entries[0];
        Assert.Equal("gbif-a-0", first.Species.Id);
        Assert.Equal(3 + 4, first.Species.ReferenceCount);
        Assert.Equal("gbif-f-2", installed.Entries[4].Species.Id);
        Assert.Equal(2, installed.Entries[4].Species.ReferenceCount);
        Assert.All(installed.Entries, e => Assert.Equal(512, e.Species.Embedding.Length));
    }

    [Fact]
    public void RepeatedSpeciesIsKeptOnlyOnce()
    {
        var one = MakePack("A", "gbif-x", 2, 1, 0, 0);
        var two = MakePack("B", "gbif-x", 2, 1, 0, 10);
        var output = Path.Combine(workDirectory, "unico.faunapack");

        Assert.Equal(2, PackMerger.Merge(new[] { one, two }, output, "Teste"));
    }

    [Theory]
    [InlineData(0.85, "850 g")]
    [InlineData(1.25, "1,3 kg")]
    [InlineData(48, "48 kg")]
    [InlineData(2500, "2,5 t")]
    public void MassIsFormattedInPortuguese(double kg, string expected) =>
        Assert.Equal(expected, WikidataTraits.FormatMass(kg));

    [Theory]
    [InlineData(0.004, "4 mm")]
    [InlineData(0.08, "8 cm")]
    [InlineData(0.6, "60 cm")]
    [InlineData(1.8, "1,8 m")]
    public void LengthIsFormattedInPortuguese(double meters, string expected) =>
        Assert.Equal(expected, WikidataTraits.FormatLength(meters));

    [Fact]
    public void SizeJoinsTheAvailableMeasures()
    {
        Assert.Equal("", WikidataTraits.FormatSize(new WikidataTraits.Measures(null, null, null, null)));
        Assert.Equal(
            "35 cm de comprimento • 70 cm de envergadura",
            WikidataTraits.FormatSize(new WikidataTraits.Measures(0.5, null, 0.35, 0.7)));
    }
}
