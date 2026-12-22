using System.IO.Compression;
using System.Text;
using FaunaPackBuilder;
using Xunit;

namespace FaunaLens.Tests;

public class SpeciesTraitsTableTests
{
    static MemoryStream Table(string tsv)
    {
        var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
            gzip.Write(Encoding.UTF8.GetBytes(tsv));
        buffer.Position = 0;
        return buffer;
    }

    static IReadOnlyDictionary<string, SpeciesTrait> Sample() => SpeciesTraitsTable.Load(Table(
        "name\tgroup\tmass_g\tlength_mm\tdiet\tmax\n" +
        "panthera onca\tM\t100000\t1331.6\tCarnívoro (vertebrados)\t0\n" +
        "bothrops jararaca\tR\t2046\t1600\tCarnívoro\t1\n"));

    [Fact]
    public void FillsWeightLengthAndDiet()
    {
        var species = new SpeciesInput { ScientificName = "Panthera onca", Group = "Mamíferos" };

        var touched = SpeciesTraitsTable.Fill(new[] { species }, null, Sample());

        Assert.Equal(1, touched);
        Assert.Equal("100 kg", species.Weight);
        Assert.Equal("1,3 m de comprimento", species.Height);
        Assert.Equal("Carnívoro (vertebrados)", species.Diet);
    }

    [Fact]
    public void MaximumValuesAreMarkedWithAte()
    {
        var species = new SpeciesInput { ScientificName = "Bothrops jararaca", Group = "Répteis" };

        SpeciesTraitsTable.Fill(new[] { species }, null, Sample());

        Assert.Equal("até 2 kg", species.Weight);
        Assert.Equal("até 1,6 m de comprimento", species.Height);
    }

    [Fact]
    public void ExistingValuesAreNeverOverwritten()
    {
        var species = new SpeciesInput
        {
            ScientificName = "Panthera onca", Weight = "90 kg", Height = "70 cm de altura", Diet = "Carnívoro"
        };

        var touched = SpeciesTraitsTable.Fill(new[] { species }, null, Sample());

        Assert.Equal(0, touched);
        Assert.Equal("90 kg", species.Weight);
        Assert.Equal("70 cm de altura", species.Height);
        Assert.Equal("Carnívoro", species.Diet);
    }

    [Fact]
    public void AmphibiansWithoutDataAreCarnivorous()
    {
        var species = new SpeciesInput { ScientificName = "Especie desconhecida", Group = "Anfíbios" };

        SpeciesTraitsTable.Fill(new[] { species }, null, Sample());

        Assert.Equal("Carnívoro (invertebrados)", species.Diet);
    }

    [Fact]
    public void UnknownSpeciesOtherThanAmphibiansStayEmpty()
    {
        var species = new SpeciesInput { ScientificName = "Especie desconhecida", Group = "Aves" };

        Assert.Equal(0, SpeciesTraitsTable.Fill(new[] { species }, null, Sample()));
        Assert.Equal("", species.Diet);
    }

    [Fact]
    public void EmbeddedTableHasTheJaguar()
    {
        var species = new SpeciesInput { ScientificName = "Panthera onca", Group = "Mamíferos" };

        SpeciesTraitsTable.Fill(new[] { species });

        Assert.NotEqual("", species.Weight);
        Assert.StartsWith("Carnívoro", species.Diet);
    }
}
