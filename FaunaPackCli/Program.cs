using System.Security.Cryptography;
using FaunaPackBuilder;

namespace FaunaPackCli;

// Gera um FaunaPack de uma classe de animais de um estado (ou país), sem interface.
// Uso: dotnet run --project FaunaPackCli -c Release -- --class Aves --state "Paraná" --model m.onnx --output out/pack.faunapack
internal static class Program
{
    // Tempo máximo de execução do job, abaixo do limite de 6 h do GitHub Actions. Passado o prazo, grava o que já tem.
    static readonly TimeSpan RunBudget = TimeSpan.FromHours(5.25);

    static int Main(string[] args)
    {
        try
        {
            return RunAsync(args).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Erro: {ex.Message}");
            return 1;
        }
    }

    static async Task<int> RunAsync(string[] args)
    {
        var values = ParseArgs(args);
        var country = Get(values, "country", "BR").ToUpperInvariant();
        var state = Get(values, "state", "");
        var scientificClass = Required(values, "class");
        var modelPath = Required(values, "model");
        var outputPath = Required(values, "output");
        var maxSpecies = GetInt(values, "max-species", 300);
        var imagesPerSpecies = Math.Clamp(GetInt(values, "images", 2), 1, 50);
        var searchPages = Math.Clamp(GetInt(values, "pages", 10), 1, 30);
        var minOccurrences = Math.Max(1, GetInt(values, "min-occurrences", 1));
        var packName = Get(values, "name", $"{(state.Length == 0 ? country : state)} - {scientificClass}");
        var work = Get(values, "work", "work");

        if (country.Length != 2)
            throw new ArgumentException("O país precisa ter duas letras (ex.: BR).");
        if (!File.Exists(modelPath))
            throw new FileNotFoundException("Modelo BioCLIP não encontrado.", modelPath);

        var deadline = DateTime.UtcNow + RunBudget;
        Log($"Pack: {packName} | país {country} | estado '{state}' | classe {scientificClass} | até {maxSpecies} espécies, {imagesPerSpecies} imagens cada");

        using var gbif = new GbifClient { Log = Log };
        using var encoder = new ImageEncoder(modelPath);

        var catalog = await gbif.DiscoverSpeciesAsync(
            country, state, maxSpecies, minOccurrences, searchPages, CancellationToken.None, Log, scientificClass);
        Log($"Espécies candidatas: {catalog.Count}");

        var packs = new List<PackSpecies>();
        foreach (var species in catalog)
        {
            if (DateTime.UtcNow > deadline)
            {
                Log("Prazo do job atingido: gravando o que já foi processado.");
                break;
            }

            var pack = await CollectAsync(gbif, encoder, species, country, state, searchPages, imagesPerSpecies, work);
            if (pack.References.Count > 0)
                packs.Add(pack);
            else
                Log($"  sem imagens liberadas: {species.ScientificName}");
        }

        if (packs.Count == 0)
            throw new InvalidOperationException("Nenhuma espécie com imagem liberada para este pedido.");

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        PackWriter.Write(
            outputPath,
            packName,
            packs,
            work,
            null,
            new PackBuildSettings
            {
                Country = country,
                StateProvince = state,
                MaxSpecies = maxSpecies,
                SearchPages = searchPages,
                AllowBySa = false,
                ImagesPerSpecies = imagesPerSpecies
            });

        var megabytes = new FileInfo(outputPath).Length / 1024d / 1024d;
        Log($"Pack gravado: {outputPath} | {packs.Count} espécies | {megabytes:0.0} MB");
        return 0;
    }

    static async Task<PackSpecies> CollectAsync(
        GbifClient gbif,
        ImageEncoder encoder,
        SpeciesInput species,
        string country,
        string state,
        int searchPages,
        int imagesPerSpecies,
        string work)
    {
        var result = new PackSpecies { Species = species };
        var folder = Path.Combine(work, "references", species.Id);
        Directory.CreateDirectory(folder);

        var candidates = await gbif.SearchImagesAsync(
            species.ScientificName, country, state, searchPages, CancellationToken.None, null, species.GbifTaxonKey);

        var usedMedia = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var occurrence in candidates)
        {
            foreach (var media in occurrence.Media)
            {
                if (result.References.Count >= imagesPerSpecies)
                    return result;
                if (!GbifLicense.IsAllowed(media.License, allowBySa: false))
                    continue;
                if (string.IsNullOrWhiteSpace(media.Identifier))
                    continue;
                if (!usedMedia.Add(media.Identifier))
                    continue;

                try
                {
                    var raw = await gbif.DownloadImageAsync(occurrence, media, CancellationToken.None);
                    if (raw.Length < 5_000)
                        continue;

                    var thumbnail = ImageEncoder.MakeThumbnail(raw);
                    if (thumbnail.Length < 5_000)
                        continue;

                    var hash = Convert.ToHexString(SHA256.HashData(thumbnail));
                    if (!usedHashes.Add(hash))
                        continue;

                    var index = result.References.Count + 1;
                    await File.WriteAllBytesAsync(Path.Combine(folder, $"{index}.jpg"), thumbnail);

                    var vector = encoder.Encode(thumbnail);
                    if (vector.Length != 512)
                        throw new InvalidOperationException($"Embedding inesperado: {vector.Length} dimensões.");

                    result.Embeddings.Add(vector);
                    result.References.Add(new ReferenceImageInfo
                    {
                        Index = index,
                        File = $"images/{species.Id}/{index}.jpg",
                        GbifId = occurrence.Key,
                        SourceUrl = media.Identifier,
                        OccurrenceUrl = $"https://www.gbif.org/occurrence/{occurrence.Key}",
                        License = media.License,
                        Creator = media.Creator ?? occurrence.RightsHolder,
                        RightsHolder = media.RightsHolder ?? occurrence.RightsHolder,
                        Dataset = occurrence.DatasetName
                    });

                    Log($"  {species.CommonName}: imagem {index}/{imagesPerSpecies} (GBIF {occurrence.Key}, {media.License})");
                }
                catch (Exception ex)
                {
                    Log($"  imagem ignorada: {ex.Message}");
                }
            }
        }

        return result;
    }

    static Dictionary<string, string> ParseArgs(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"Argumento inesperado: {args[i]}");
            if (i + 1 >= args.Length)
                throw new ArgumentException($"Falta o valor de {args[i]}.");
            values[args[i][2..]] = args[++i];
        }

        return values;
    }

    static string Get(Dictionary<string, string> values, string key, string fallback) =>
        values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : fallback;

    static string Required(Dictionary<string, string> values, string key) =>
        values.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : throw new ArgumentException($"Falta --{key}.");

    static int GetInt(Dictionary<string, string> values, string key, int fallback) =>
        values.TryGetValue(key, out var value) && int.TryParse(value, out var number) ? number : fallback;

    static void Log(string message) => Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss}] {message}");
}
