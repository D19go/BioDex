using System.Security.Cryptography;
using System.Text.Json;
using FaunaPackBuilder;

namespace FaunaPackCli;

// Gera um FaunaPack de uma classe de animais de um estado (ou país), sem interface.
// Retomável: o progresso fica na pasta de trabalho. Se o tempo acabar, sai com código 3 e o
// workflow continua em outra execução a partir do mesmo progresso.
//
// Uso: dotnet run --project FaunaPackCli -c Release -- --class Aves --state "Paraná" --percent 10 --images 50 \
//        --model m.onnx --output out/pack.faunapack --work work
//
// Códigos de saída: 0 completo (pack gravado), 1 erro, 3 incompleto (continuar), 4 sem progresso (parar).
internal static class Program
{
    // Fotos usadas no embedding (até 50); só as primeiras 5 ficam guardadas no pack (PackLimits).
    const int MaxImagesPerSpecies = PackLimits.MaxImagesPerSpecies;
    const int DefaultImagesPerSpecies = 20;
    const int ExitComplete = 0;
    const int ExitError = 1;
    const int ExitIncomplete = 3;
    const int ExitStalled = 4;
    // A área/classe não tem espécies no GBIF: não é erro, e não impede os outros packs.
    const int ExitEmpty = 5;

    // Tempo máximo de cada execução, abaixo do limite de 6 h do GitHub Actions.
    static readonly TimeSpan RunBudget = TimeSpan.FromHours(5.25);

    static int Main(string[] args)
    {
        try
        {
            return RunAsync(args).GetAwaiter().GetResult();
        }
        catch (HttpRequestException ex) when (IsGbifBusy(ex))
        {
            // GBIF limitando ou fora do ar depois de várias tentativas: não é falha do pack, o progresso fica salvo e o workflow continua depois.
            Console.Error.WriteLine($"GBIF ocupado ({(int?)ex.StatusCode}); o progresso fica salvo e a execução continua depois.");
            return ExitIncomplete;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Erro: {ex.Message}");
            return ExitError;
        }
    }

    static bool IsGbifBusy(HttpRequestException ex) =>
        ex.StatusCode is System.Net.HttpStatusCode.TooManyRequests || (int?)ex.StatusCode >= 500;

    static async Task<int> RunAsync(string[] args)
    {
        // Subcomando: une vários packs em um só. Uso: merge --name "São Paulo" --output saida.faunapack a.faunapack b.faunapack
        if (args.Length > 0 && args[0].Equals("merge", StringComparison.OrdinalIgnoreCase))
            return RunMerge(args.Skip(1).ToArray());

        var values = ParseArgs(args);
        var country = Get(values, "country", "BR").ToUpperInvariant();
        var state = Get(values, "state", "");
        var scientificClass = Required(values, "class");
        var modelPath = Required(values, "model");
        var outputPath = Required(values, "output");
        // Até 50 fotos por espécie entram no embedding; só as 5 primeiras válidas (ordem fixa) ficam salvas no pack.
        var requestedImages = GetInt(values, "images", DefaultImagesPerSpecies);
        var imagesPerSpecies = Math.Clamp(requestedImages, 1, MaxImagesPerSpecies);
        if (imagesPerSpecies != requestedImages)
            Log($"Imagens por espécie ajustado de {requestedImages} para {imagesPerSpecies} (limite {MaxImagesPerSpecies}).");
        var searchPages = Math.Clamp(GetInt(values, "pages", 10), 1, 30);
        // Descoberta: até 300 páginas de 300 ocorrências (padrão 100 = 30 mil ocorrências).
        var discoveryPages = Math.Clamp(GetInt(values, "discovery-pages", 100), 1, 300);
        // Registros mínimos da espécie no estado para entrar no pack (1 a 5).
        var minOccurrences = Math.Clamp(GetInt(values, "min-occurrences", 1), 1, 5);
        var percent = GetOptionalInt(values, "percent");
        var maxSpecies = GetInt(values, "max-species", 300);
        // Nome no formato "Grupo - Estado" (ou país, quando não há estado).
        var packName = Get(values, "name", $"{scientificClass} - {(state.Length == 0 ? country : state)}");
        var work = Get(values, "work", "work");

        if (country.Length != 2)
            throw new ArgumentException("O país precisa ter duas letras (ex.: BR).");
        if (!File.Exists(modelPath))
            throw new FileNotFoundException("Modelo BioCLIP não encontrado.", modelPath);

        var deadline = DateTime.UtcNow + RunBudget;
        var speciesDir = Path.Combine(work, "species");
        var catalogPath = Path.Combine(work, "catalog.json");
        Directory.CreateDirectory(speciesDir);

        // --any-record sim: aceita também registros de coleção (espécimes), sempre dentro das licenças CC0 / CC BY.
        var anyRecord = string.Equals(Get(values, "any-record", "nao"), "sim", StringComparison.OrdinalIgnoreCase);
        // --complete-outside sim: espécies com qualquer registro no estado (mesmo sem foto ali) e fotos completadas
        // com registros do país e do mundo (mesma espécie, licenças CC0 / CC BY). As fotos do estado vêm primeiro.
        var completeOutside = string.Equals(Get(values, "complete-outside", "nao"), "sim", StringComparison.OrdinalIgnoreCase);
        using var gbif = new GbifClient
        {
            Log = Log, OpenLicensesOnly = true, IncludeCollectionRecords = anyRecord, DiscoverWithoutLocalPhotos = completeOutside
        };
        using var encoder = new ImageEncoder(modelPath);

        // Filtro de qualidade das fotos (CLIP genérico + frases): ligado quando os dois arquivos são informados.
        // --only "Espécie A,Espécie B": limita a geração a essas espécies (só para testes do filtro).
        var filterModel = Get(values, "filter-model", "");
        var filterTexts = Get(values, "filter-texts", "");
        PhotoFilter? photoFilter = null;
        if (filterModel.Length > 0 || filterTexts.Length > 0)
        {
            if (!File.Exists(filterModel) || !File.Exists(filterTexts))
                throw new FileNotFoundException("O filtro de imagens precisa de --filter-model e --filter-texts existentes.");
            photoFilter = new PhotoFilter(new ImageEncoder(filterModel), ClipTexts.Parse(File.ReadAllText(filterTexts)));
            Log("Filtro de imagens ligado: só animal vivo, visível e em primeiro plano.");
        }

        var only = Get(values, "only", "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Filtro pela chave da classe no GBIF: evita que as classes tragam as mesmas espécies.
        var classKeys = await gbif.ResolveClassKeysAsync(scientificClass);
        Log($"Classe {scientificClass}: chave(s) GBIF {string.Join(", ", classKeys)}.");

        // Lista de espécies: fixada na primeira execução e reaproveitada nas seguintes.
        CatalogState catalog;
        if (File.Exists(catalogPath))
        {
            catalog = JsonSerializer.Deserialize<CatalogState>(File.ReadAllText(catalogPath))
                ?? throw new InvalidOperationException("catalog.json inválido.");
            Log($"Lista de espécies restaurada: {catalog.Species.Count} espécies.");
        }
        else
        {
            try
            {
                catalog = await BuildCatalogAsync(gbif, country, state, classKeys, percent, maxSpecies, discoveryPages, minOccurrences);
            }
            catch (NoSpeciesFoundException ex)
            {
                Log($"Sem registros: {ex.Message}");
                return ExitEmpty;
            }
            // Tamanho e peso (Wikidata) entram no catálogo salvo; falha de rede não derruba a geração.
            await WikidataTraits.FillAsync(catalog.Species, Log, CancellationToken.None);
            // Massa, comprimento e dieta das bases abertas completam o que a Wikidata não tinha.
            SpeciesTraitsTable.Fill(catalog.Species, Log);
            catalog.Country = country;
            catalog.State = state;
            catalog.ScientificClass = scientificClass;
            File.WriteAllText(catalogPath, JsonSerializer.Serialize(catalog));
        }

        if (only.Count > 0)
        {
            catalog.Species = catalog.Species.Where(species => only.Contains(species.ScientificName)).ToList();
            Log($"Limitado a {catalog.Species.Count} espécies (--only).");
        }

        Log($"Pack: {packName} | {catalog.Species.Count} espécies | até {imagesPerSpecies} imagens cada");

        // Packs feitos sob limite do GBIF (429) podem ter espécies salvas sem nenhuma imagem: refaz essas.
        if (string.Equals(Get(values, "retry-empty", "nao"), "sim", StringComparison.OrdinalIgnoreCase))
        {
            var reopened = 0;
            foreach (var species in catalog.Species)
            {
                var file = SpeciesFile(speciesDir, species);
                if (!File.Exists(file))
                    continue;

                var saved = LoadSpecies(speciesDir, species);
                if (saved.References.Count == 0 && saved.ExtraSamples == 0)
                {
                    File.Delete(file);
                    reopened++;
                }
            }

            Log($"Espécies sem imagens reabertas para nova tentativa: {reopened}.");
        }

        var biomesComplete = await FillMissingBiomesAsync(gbif, catalog.Species, speciesDir, country, state, searchPages, deadline, completeOutside);

        var pending = catalog.Species.Where(species => !File.Exists(SpeciesFile(speciesDir, species))).ToList();
        Log($"Progresso: {catalog.Species.Count - pending.Count}/{catalog.Species.Count} espécies; faltam {pending.Count}.");

        var newlyDone = 0;
        var gbifBusy = false;
        foreach (var species in pending)
        {
            if (DateTime.UtcNow > deadline)
            {
                Log("Tempo desta execução acabou: o progresso fica salvo para continuar.");
                break;
            }

            PackSpecies pack;
            try
            {
                pack = await CollectAsync(gbif, encoder, species, country, state, searchPages, imagesPerSpecies, work, completeOutside, photoFilter);
            }
            catch (HttpRequestException ex) when (IsGbifBusy(ex))
            {
                // As espécies já prontas ficam salvas; esta e as próximas são refeitas na continuação.
                Log($"GBIF ocupado ({(int?)ex.StatusCode}) em {species.ScientificName}: pausa; o progresso fica salvo para continuar.");
                gbifBusy = true;
                break;
            }

            SaveSpecies(speciesDir, pack);
            newlyDone++;
            if (pack.References.Count == 0)
                Log($"  sem imagens liberadas: {species.ScientificName}");
        }

        var remaining = catalog.Species.Count(species => !File.Exists(SpeciesFile(speciesDir, species)));
        if (!biomesComplete && remaining == 0)
        {
            // Faltam biomas de espécies já prontas (GBIF ocupado): continua depois, antes de fechar o pack.
            Log("Biomas ainda incompletos: o progresso fica salvo para continuar.");
            return ExitIncomplete;
        }

        if (remaining > 0)
        {
            Log($"Parcial: {catalog.Species.Count - remaining}/{catalog.Species.Count} espécies processadas.");
            return newlyDone == 0 && !gbifBusy ? ExitStalled : ExitIncomplete;
        }

        var packs = catalog.Species
            .Select(species => LoadSpecies(speciesDir, species))
            .Where(pack => pack.References.Count > 0)
            .ToList();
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
                MaxSpecies = catalog.Species.Count,
                SearchPages = searchPages,
                AllowBySa = false,
                ImagesPerSpecies = imagesPerSpecies
            });

        var megabytes = new FileInfo(outputPath).Length / 1024d / 1024d;
        Log($"Pack gravado: {outputPath} | {packs.Count} espécies | {megabytes:0.0} MB");
        return ExitComplete;
    }

    // Por percentual: descobre todas as espécies da classe, ordenadas por registros, e pega a porcentagem do topo.
    static async Task<CatalogState> BuildCatalogAsync(
        GbifClient gbif,
        string country,
        string state,
        long[] classKeys,
        int? percent,
        int maxSpecies,
        int discoveryPages,
        int minOccurrences)
    {
        if (percent is int share)
        {
            if (share < 1 || share > 100)
                throw new ArgumentException("--percent precisa estar entre 1 e 100.");

            var candidates = await gbif.DiscoverSpeciesAsync(
                country, state, GbifClient.MaxDiscoverySpecies, minOccurrences, discoveryPages, CancellationToken.None, Log, 0, classKeys);
            var target = Math.Max(1, (int)Math.Ceiling(candidates.Count * share / 100.0));
            Log($"Descoberta: {candidates.Count} espécies; {share}% = {target}.");
            return new CatalogState { Percent = share, Target = target, Species = candidates.Take(target).ToList() };
        }

        var species = await gbif.DiscoverSpeciesAsync(
            country, state, maxSpecies, minOccurrences, discoveryPages, CancellationToken.None, Log, 0, classKeys);
        return new CatalogState { Target = species.Count, Species = species };
    }

    // Biomas pelas coordenadas das fotos locais; sem elas (espécie que só tem fotos de fora), usa as coordenadas
    // de qualquer registro da espécie no estado, sem exigir foto nem licença (coordenada é só um fato).
    static async Task<string> BiomesWithFallbackAsync(
        GbifClient gbif, SpeciesInput species, IReadOnlyList<GbifOccurrence> localCandidates, string country, string state, bool completeOutside)
    {
        var biomes = BiomesOf(localCandidates);
        if (biomes.Length > 0 || !completeOutside)
            return biomes;

        var records = await gbif.SearchCoordinatesAsync(species.ScientificName, country, state, 3, CancellationToken.None, species.GbifTaxonKey);
        return BiomesOf(records);
    }

    static string BiomesOf(IEnumerable<GbifOccurrence> occurrences) =>
        BiomeLocator.Describe(occurrences
            .Where(o => o.DecimalLatitude is not null && o.DecimalLongitude is not null)
            .Select(o => (o.DecimalLatitude!.Value, o.DecimalLongitude!.Value)));

    // Packs antigos (salvos antes dos biomas): calcula só os biomas, sem baixar imagem nenhuma.
    static async Task<bool> FillMissingBiomesAsync(
        GbifClient gbif, IReadOnlyList<SpeciesInput> catalog, string speciesDir, string country, string state, int searchPages, DateTime deadline, bool completeOutside)
    {
        var filled = 0;
        foreach (var species in catalog)
        {
            if (DateTime.UtcNow > deadline)
                break;
            if (!File.Exists(SpeciesFile(speciesDir, species)))
                continue;

            var saved = LoadSpecies(speciesDir, species);
            if (saved.Species.Biomes is not null || saved.References.Count == 0)
                continue;

            try
            {
                var candidates = await gbif.SearchImagesAsync(
                    species.ScientificName, country, state, Math.Min(searchPages, 5), CancellationToken.None, null, species.GbifTaxonKey);
                saved.Species.Biomes = await BiomesWithFallbackAsync(gbif, species, candidates, country, state, completeOutside);
                SaveSpecies(speciesDir, saved);
                filled++;
            }
            catch (HttpRequestException ex) when (IsGbifBusy(ex))
            {
                Log($"GBIF ocupado ({(int?)ex.StatusCode}) ao calcular biomas: o restante fica para a próxima execução.");
                return false;
            }
        }

        if (filled > 0)
            Log($"Biomas calculados para {filled} espécies já prontas.");
        return true;
    }

    static async Task<PackSpecies> CollectAsync(
        GbifClient gbif,
        ImageEncoder encoder,
        SpeciesInput species,
        string country,
        string state,
        int searchPages,
        int imagesPerSpecies,
        string work,
        bool completeOutside = false,
        PhotoFilter? filter = null)
    {
        var result = new PackSpecies { Species = species };
        // Com o filtro ligado, as fotos ficam em memória até o fim; depois se escolhem as melhores.
        var held = new List<HeldPhoto>();
        var acceptedCandidates = new List<ImageCandidate>();
        var rejectedBy = new Dictionary<string, int>();
        var attempts = 0;
        var maxAttempts = imagesPerSpecies * 2;
        var done = false;
        bool Enough() => filter is null
            ? result.SampleCount >= imagesPerSpecies
            : attempts >= maxAttempts || acceptedCandidates.Count(item => item.Good >= filter.Texts.MinGood) >= imagesPerSpecies;
        var folder = Path.Combine(work, "references", species.Id);
        Directory.CreateDirectory(folder);

        var stages = GbifClient.SearchStages(country, state, completeOutside);
        var candidates = await gbif.SearchImagesAsync(
            species.ScientificName, stages[0].Country, stages[0].State, searchPages, CancellationToken.None, null, species.GbifTaxonKey);

        // Biomas pelas coordenadas das observações (com o polígono oficial do IBGE).
        species.Biomes = await BiomesWithFallbackAsync(gbif, species, candidates, country, state, completeOutside);

        var usedMedia = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var transientFailures = 0;

        for (var stage = 0; stage < stages.Count; stage++)
        {
            if (stage > 0)
            {
                if (Enough())
                    break;
                Log($"  {species.CommonName}: {(filter is null ? result.SampleCount : acceptedCandidates.Count)}/{imagesPerSpecies} fotos; completando com registros de {(stages[stage].State.Length > 0 ? stages[stage].State : stages[stage].Country.Length > 0 ? "todo o país" : "todo o mundo")}.");
                candidates = await gbif.SearchImagesAsync(
                    species.ScientificName, stages[stage].Country, stages[stage].State, searchPages, CancellationToken.None, null, species.GbifTaxonKey);
            }

            foreach (var occurrence in candidates)
            {
                foreach (var media in occurrence.Media)
                {
                    if (Enough())
                    {
                        done = true;
                        break;
                    }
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

                        var vector = encoder.Encode(thumbnail);
                        if (vector.Length != 512)
                            throw new InvalidOperationException($"Embedding inesperado: {vector.Length} dimensões.");

                        if (filter is not null)
                        {
                            attempts++;
                            var verdict = ImageFilter.Classify(filter.Texts, filter.Encoder.Encode(thumbnail));
                            var reason = verdict.Rejected
                                ? verdict.Reason
                                : ImageFilter.IsTooDark(filter.Texts, ImageEncoder.MeanLuminance(thumbnail)) ? "escura" : "";
                            if (reason.Length > 0)
                            {
                                rejectedBy[reason] = rejectedBy.GetValueOrDefault(reason) + 1;
                                continue;
                            }

                            held.Add(new HeldPhoto(thumbnail, vector, occurrence, media));
                            acceptedCandidates.Add(new ImageCandidate(held.Count - 1, vector, verdict.Good, occurrence.Key, media.Creator ?? occurrence.RightsHolder ?? ""));
                            continue;
                        }

                        // Depois das fotos guardadas, só o vetor é aproveitado; o arquivo nem é gravado.
                        if (result.References.Count >= PackLimits.MaxStoredImagesPerSpecies)
                        {
                            result.AddExtra(vector, occurrence.Key);
                            Log($"  {species.CommonName}: imagem {result.SampleCount}/{imagesPerSpecies} só no embedding (GBIF {occurrence.Key})");
                            continue;
                        }

                        var index = result.References.Count + 1;
                        await File.WriteAllBytesAsync(Path.Combine(folder, $"{index}.jpg"), thumbnail);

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

                        Log($"  {species.CommonName}: imagem {result.SampleCount}/{imagesPerSpecies} (GBIF {occurrence.Key}, {media.License})");
                    }
                    catch (Exception ex)
                    {
                        if (ex is TimeoutException || (ex is HttpRequestException http && IsGbifBusy(http)))
                            transientFailures++;
                        Log($"  imagem ignorada: {ex.Message}");
                    }
                }

                if (done)
                    break;
            }

            if (done)
                break;
        }

        if (filter is not null)
            FinishFiltered(result, species, filter, held, acceptedCandidates, rejectedBy, imagesPerSpecies, folder);

        // Nenhuma imagem porque o GBIF bloqueou os downloads: não grava a espécie como vazia, tenta de novo na continuação.
        if (result.SampleCount == 0 && transientFailures > 0)
            throw new HttpRequestException("downloads de imagem bloqueados pelo GBIF", null, System.Net.HttpStatusCode.TooManyRequests);

        return result;
    }

    sealed record PhotoFilter(ImageEncoder Encoder, ClipTexts Texts);

    sealed record HeldPhoto(byte[] Thumbnail, float[] Vector, GbifOccurrence Occurrence, GbifMedia Media);

    // Escolhe, entre as fotos aceitas, as que entram no vetor da espécie e as que ficam guardadas no pack.
    static void FinishFiltered(
        PackSpecies result,
        SpeciesInput species,
        PhotoFilter filter,
        List<HeldPhoto> held,
        List<ImageCandidate> accepted,
        Dictionary<string, int> rejectedBy,
        int imagesPerSpecies,
        string folder)
    {
        var kept = ImageFilter.Keep(filter.Texts, accepted, imagesPerSpecies);
        var references = ImageFilter.PickReferences(kept, PackLimits.MaxStoredImagesPerSpecies);

        foreach (var candidate in references)
        {
            var photo = held[candidate.Id];
            var index = result.References.Count + 1;
            File.WriteAllBytes(Path.Combine(folder, $"{index}.jpg"), photo.Thumbnail);
            result.Embeddings.Add(photo.Vector);
            result.References.Add(new ReferenceImageInfo
            {
                Index = index,
                File = $"images/{species.Id}/{index}.jpg",
                GbifId = photo.Occurrence.Key,
                SourceUrl = photo.Media.Identifier,
                OccurrenceUrl = $"https://www.gbif.org/occurrence/{photo.Occurrence.Key}",
                License = photo.Media.License,
                Creator = photo.Media.Creator ?? photo.Occurrence.RightsHolder,
                RightsHolder = photo.Media.RightsHolder ?? photo.Occurrence.RightsHolder,
                Dataset = photo.Occurrence.DatasetName
            });
        }

        var storedIds = references.Select(item => item.Id).ToHashSet();
        foreach (var candidate in kept.Where(item => !storedIds.Contains(item.Id)))
            result.AddExtra(candidate.Vector, held[candidate.Id].Occurrence.Key);

        var reasons = rejectedBy.Count == 0 ? "nenhuma" : string.Join(", ", rejectedBy.OrderBy(item => item.Key).Select(item => $"{item.Key}={item.Value}"));
        Log($"  {species.CommonName}: filtro de imagens | aceitas {accepted.Count}, no vetor {kept.Count}, guardadas {references.Count} | recusadas: {reasons}");
    }

    static int RunMerge(string[] args)
    {
        string? name = null, output = null;
        var inputs = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] == "--name" && i + 1 < args.Length) name = args[++i];
            else if (args[i] == "--output" && i + 1 < args.Length) output = args[++i];
            else inputs.Add(args[i]);
        }

        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(output))
            throw new ArgumentException("Uso: merge --name <nome> --output <arquivo> <pack>...");

        var count = PackMerger.Merge(inputs, output, name);
        var megabytes = new FileInfo(output).Length / 1024d / 1024d;
        Log($"Pack unificado: {output} | {inputs.Count} packs | {count} espécies | {megabytes:0.0} MB");
        return ExitComplete;
    }

    static string SpeciesFile(string speciesDir, SpeciesInput species) => Path.Combine(speciesDir, species.Id + ".json");

    static void SaveSpecies(string speciesDir, PackSpecies pack)
    {
        var record = new SpeciesRecord
        {
            Species = pack.Species,
            References = pack.References,
            Embeddings = pack.Embeddings.Select(ToBase64).ToList(),
            ExtraSamples = pack.ExtraSamples,
            ExtraSum = pack.ExtraSum is null ? null : ToBase64(pack.ExtraSum),
            ExtraGbifIds = pack.ExtraGbifIds
        };

        var path = SpeciesFile(speciesDir, pack.Species);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(record));
        File.Move(temporary, path, true);
    }

    static PackSpecies LoadSpecies(string speciesDir, SpeciesInput species)
    {
        var record = JsonSerializer.Deserialize<SpeciesRecord>(File.ReadAllText(SpeciesFile(speciesDir, species)))
            ?? throw new InvalidOperationException($"Progresso inválido: {species.Id}");

        return new PackSpecies
        {
            Species = record.Species,
            References = record.References,
            Embeddings = record.Embeddings.Select(FromBase64).ToList(),
            ExtraSamples = record.ExtraSamples,
            ExtraSum = record.ExtraSum is null ? null : FromBase64(record.ExtraSum),
            ExtraGbifIds = record.ExtraGbifIds
        };
    }

    static string ToBase64(float[] vector)
    {
        var bytes = new byte[vector.Length * sizeof(float)];
        Buffer.BlockCopy(vector, 0, bytes, 0, bytes.Length);
        return Convert.ToBase64String(bytes);
    }

    static float[] FromBase64(string encoded)
    {
        var bytes = Convert.FromBase64String(encoded);
        var vector = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, vector, 0, bytes.Length);
        return vector;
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

    static int? GetOptionalInt(Dictionary<string, string> values, string key) =>
        values.TryGetValue(key, out var value) && int.TryParse(value, out var number) ? number : null;

    static void Log(string message) => Console.WriteLine($"[{DateTime.UtcNow:HH:mm:ss}] {message}");
}
