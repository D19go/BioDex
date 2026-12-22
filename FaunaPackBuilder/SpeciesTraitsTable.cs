using System.Globalization;
using System.IO.Compression;

namespace FaunaPackBuilder;

// Massa, comprimento e tipo de dieta por espécie, vindos de bases abertas (EltonTraits, PanTHERIA, Amniote, AmphiBIO,
// ReptTraits). A tabela embutida é gerada por .github/scripts/gerar_tracos.py. Só completa campos que estão vazios.
public sealed record SpeciesTrait(double? MassG, double? LengthMm, string Diet, bool IsMaximum);

public static class SpeciesTraitsTable
{
    static readonly Lazy<IReadOnlyDictionary<string, SpeciesTrait>> Embedded = new(LoadEmbedded);

    static IReadOnlyDictionary<string, SpeciesTrait> LoadEmbedded()
    {
        var assembly = typeof(SpeciesTraitsTable).Assembly;
        using var resource = assembly.GetManifestResourceStream("tracos.tsv.gz");
        return resource is null ? new Dictionary<string, SpeciesTrait>() : Load(resource);
    }

    // Lê o TSV compactado: name, group, mass_g, length_mm, diet, max.
    public static IReadOnlyDictionary<string, SpeciesTrait> Load(Stream gzipped)
    {
        var table = new Dictionary<string, SpeciesTrait>(StringComparer.OrdinalIgnoreCase);
        using var gzip = new GZipStream(gzipped, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip);
        reader.ReadLine(); // cabeçalho
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var parts = line.Split('\t');
            if (parts.Length < 6 || parts[0].Length == 0)
                continue;

            table[parts[0]] = new SpeciesTrait(Number(parts[2]), Number(parts[3]), parts[4], parts[5] == "1");
        }

        return table;
    }

    static double? Number(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : null;

    // Completa massa, comprimento e dieta que ainda estão vazios. Devolve quantas espécies receberam algo.
    public static int Fill(IEnumerable<SpeciesInput> species, Action<string>? log = null, IReadOnlyDictionary<string, SpeciesTrait>? table = null)
    {
        table ??= Embedded.Value;
        var touched = 0;
        foreach (var item in species)
        {
            var changed = false;
            if (table.TryGetValue(item.ScientificName.Trim(), out var trait))
            {
                if (item.Weight.Length == 0 && trait.MassG is double grams)
                {
                    item.Weight = (trait.IsMaximum ? "até " : "") + WikidataTraits.FormatMass(grams / 1000);
                    changed = true;
                }

                if (item.Height.Length == 0 && trait.LengthMm is double millimetres)
                {
                    item.Height = (trait.IsMaximum ? "até " : "") + WikidataTraits.FormatSize(new WikidataTraits.Measures(null, null, millimetres / 1000, null));
                    changed = true;
                }

                if (item.Diet.Length == 0 && trait.Diet.Length > 0)
                {
                    item.Diet = trait.Diet;
                    changed = true;
                }
            }

            // Anfíbios adultos são predadores de invertebrados: vale para quem não está na base.
            if (item.Diet.Length == 0 && item.Group == "Anfíbios")
            {
                item.Diet = "Carnívoro (invertebrados)";
                changed = true;
            }

            if (changed)
                touched++;
        }

        log?.Invoke($"Massa, comprimento e dieta (bases abertas): {touched} de {species.Count()} espécies completadas.");
        return touched;
    }
}
