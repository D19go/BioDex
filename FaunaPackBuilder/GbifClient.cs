using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace FaunaPackBuilder;

public sealed class GbifClient : IDisposable
{
    const string ApiRoot = "https://api.gbif.org/v1";
    readonly HttpClient client;
    readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web);

    // Limites por requisição. Sem eles, uma resposta travada do GBIF prendia a criação por minutos, sem log.
    static readonly TimeSpan JsonTimeout = TimeSpan.FromSeconds(90);
    static readonly TimeSpan ImageTimeout = TimeSpan.FromSeconds(45);
    const int JsonAttempts = 6;
    // O GBIF limita as requisições (429) e às vezes falha (5xx): espera e tenta de novo, sem tratar como página vazia.
    const int RateLimitAttempts = 8;

    public GbifClient()
    {
        client = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("FaunaPackBuilder/1.2 (Biodex)");
    }

    // Só registros CC0 ou CC BY (as licenças que o pack aceita). Evita descobrir espécies cujas fotos seriam todas descartadas.
    public bool OpenLicensesOnly { get; set; }

    // Aceita também registros de coleção (espécimes, material de museu) desde que a licença seja aberta.
    // Na descoberta entram todas as espécies; na busca de fotos, observações vêm primeiro e os registros de coleção
    // só completam espécies com poucas fotos (crânios e peles confundem a IA com animais vivos).
    public bool IncludeCollectionRecords { get; set; }

    // Abaixo deste número de fotos de observação, a espécie busca também registros de coleção.
    public const int MinObservationPhotosBeforeCollection = 8;

    // Descoberta ampla: lista as espécies com QUALQUER registro na área (mesmo sem foto ali, de qualquer tipo e licença),
    // para que um animal visto no estado possa ser identificado com fotos de outras regiões. Só fósseis ficam de fora.
    public bool DiscoverWithoutLocalPhotos { get; set; }

    // Etapas de busca de fotos: primeiro a área pedida (estado); se completar for ligado, o país todo e depois o mundo.
    public static IReadOnlyList<(string Country, string State)> SearchStages(string country, string state, bool completeOutside)
    {
        var stages = new List<(string, string)> { (country, state) };
        if (!completeOutside)
            return stages;

        if (!string.IsNullOrWhiteSpace(state))
            stages.Add((country, ""));
        stages.Add(("", ""));
        return stages;
    }

    public const string AnyLiveBasis = "&basisOfRecord=HUMAN_OBSERVATION&basisOfRecord=MACHINE_OBSERVATION&basisOfRecord=PRESERVED_SPECIMEN&basisOfRecord=LIVING_SPECIMEN&basisOfRecord=OCCURRENCE&basisOfRecord=MATERIAL_SAMPLE&basisOfRecord=MATERIAL_CITATION";

    public const string ObservationBasis = "&basisOfRecord=HUMAN_OBSERVATION&basisOfRecord=MACHINE_OBSERVATION";
    public const string CollectionBasis = "&basisOfRecord=PRESERVED_SPECIMEN&basisOfRecord=LIVING_SPECIMEN&basisOfRecord=OCCURRENCE&basisOfRecord=MATERIAL_SAMPLE";

    string LicenseFilter => OpenLicensesOnly ? "&license=CC0_1_0&license=CC_BY_4_0" : "";

    // Máximo de espécies que uma descoberta devolve (cobre qualquer classe de um estado).
    public const int MaxDiscoverySpecies = 3000;

    public async Task<List<GbifOccurrence>> SearchImagesAsync(
        string scientificName,
        string countryCode,
        string stateProvince,
        int maxPages,
        CancellationToken ct,
        Action<int, int>? pageProgress = null,
        long taxonKey = 0)
    {
        if (taxonKey <= 0 && string.IsNullOrWhiteSpace(scientificName))
            return new();

        var results = new List<GbifOccurrence>();
        var seenKeys = new HashSet<long>();

        await SearchPagesAsync(scientificName, countryCode, stateProvince, maxPages, ct, pageProgress, taxonKey, ObservationBasis, results, seenKeys);

        if (IncludeCollectionRecords && results.Count < MinObservationPhotosBeforeCollection)
            await SearchPagesAsync(scientificName, countryCode, stateProvince, maxPages, ct, pageProgress, taxonKey, CollectionBasis, results, seenKeys);

        return results;
    }

    // Registros da espécie na área só para ler as coordenadas: sem exigir foto, tipo de registro nem licença.
    public async Task<List<GbifOccurrence>> SearchCoordinatesAsync(
        string scientificName, string countryCode, string stateProvince, int maxPages, CancellationToken ct, long taxonKey = 0)
    {
        var results = new List<GbifOccurrence>();
        for (var page = 0; page < maxPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            var taxon = taxonKey > 0 ? $"?taxonKey={taxonKey}" : $"?scientificName={Uri.EscapeDataString(scientificName)}";
            var url = $"{ApiRoot}/occurrence/search" + taxon +
                      (string.IsNullOrWhiteSpace(countryCode) ? "" : $"&country={Uri.EscapeDataString(countryCode)}") +
                      (string.IsNullOrWhiteSpace(stateProvince) ? "" : $"&stateProvince={Uri.EscapeDataString(stateProvince)}") +
                      "&hasCoordinate=true&hasGeospatialIssue=false&occurrenceStatus=present" +
                      $"&limit=300&offset={page * 300}";
            var response = await GetJsonAsync<GbifSearchResponse>(url, ct);
            if (response is null || response.Results.Count == 0)
                break;

            results.AddRange(response.Results);
            if (response.Results.Count < 300)
                break;
        }

        return results;
    }

    async Task SearchPagesAsync(
        string scientificName,
        string countryCode,
        string stateProvince,
        int maxPages,
        CancellationToken ct,
        Action<int, int>? pageProgress,
        long taxonKey,
        string basisFilter,
        List<GbifOccurrence> results,
        HashSet<long> seenKeys)
    {
        const int pageSize = 300;
        var startCount = results.Count;

        for (var page = 0; page < maxPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            var offset = page * pageSize;
            // Pela chave da espécie evita homônimos e nomes ambíguos. Sem chave, usa o nome científico.
            var taxon = taxonKey > 0
                ? $"?taxonKey={taxonKey}"
                : $"?scientificName={Uri.EscapeDataString(scientificName)}";
            var url = $"{ApiRoot}/occurrence/search" +
                      taxon +
                      (string.IsNullOrWhiteSpace(countryCode) ? "" : $"&country={Uri.EscapeDataString(countryCode)}") +
                      (string.IsNullOrWhiteSpace(stateProvince) ? "" : $"&stateProvince={Uri.EscapeDataString(stateProvince)}") +
                      "&kingdom=Animalia" +
                      "&mediaType=StillImage" +
                      basisFilter +
                      "&occurrenceStatus=present" +
                      "&taxonRank=SPECIES" +
                      LicenseFilter +
                      $"&limit={pageSize}&offset={offset}";

            var result = await GetJsonAsync<GbifSearchResponse>(url, ct);
            if (result is null || result.Results.Count == 0)
                break;

            foreach (var occurrence in result.Results)
            {
                if (occurrence.Key > 0 && seenKeys.Add(occurrence.Key))
                    results.Add(occurrence);
            }

            pageProgress?.Invoke(page + 1, maxPages);

            if (result.Results.Count < pageSize || results.Count - startCount >= 6000)
                break;
        }
    }

    public async Task<List<SpeciesInput>> DiscoverSpeciesAsync(
        string countryCode,
        string stateProvince,
        int maximumSpecies,
        int minimumOccurrences,
        int maxPages,
        CancellationToken ct,
        Action<string>? log = null,
        long classKey = 0,
        IReadOnlyList<long>? classKeys = null)
    {
        // Várias classes (ex.: répteis = lagartos/cobras, tartarugas e crocodilianos) entram juntas no mesmo filtro.
        var classes = new List<long>();
        if (classKeys is not null) classes.AddRange(classKeys.Where(k => k > 0));
        if (classKey > 0 && !classes.Contains(classKey)) classes.Add(classKey);
        var classFilter = string.Concat(classes.Select(k => $"&classKey={k}"));
        var classLabel = classes.Count == 0 ? "0" : string.Join("+", classes);

        maximumSpecies = Math.Clamp(maximumSpecies, 1, MaxDiscoverySpecies);
        minimumOccurrences = Math.Clamp(minimumOccurrences, 1, 1000);
        // Até 300 páginas de 300 ocorrências: o GBIF limita offset + limit a 100 mil.
        maxPages = Math.Clamp(maxPages, 1, 300);

        // Não dependemos de facets aqui. A API do GBIF pode responder a uma
        // busca válida sem devolver a faceta speciesKey, então descobrimos
        // as espécies diretamente nos resultados paginados.
        const int pageSize = 300;
        var counts = new Dictionary<long, int>();
        var lastPage = 0;
        var areaFilter =
            $"country={Uri.EscapeDataString(countryCode)}" +
            (string.IsNullOrWhiteSpace(stateProvince) ? "" : $"&stateProvince={Uri.EscapeDataString(stateProvince)}") +
            "&kingdom=Animalia" +
            classFilter +
            (DiscoverWithoutLocalPhotos ? "" : "&mediaType=StillImage") +
            (DiscoverWithoutLocalPhotos ? AnyLiveBasis : IncludeCollectionRecords ? "" : ObservationBasis) +
            "&occurrenceStatus=present" +
            "&taxonRank=SPECIES" +
            (DiscoverWithoutLocalPhotos ? "" : LicenseFilter);

        // Caminho principal: uma única consulta de faceta devolve TODAS as espécies da área com a contagem de registros.
        // (Paginar as ocorrências só enxergava uma amostra das primeiras 30 mil.)
        try
        {
            var facetUrl = $"{ApiRoot}/occurrence/search?{areaFilter}&limit=0&facet=speciesKey&facetLimit={MaxDiscoverySpecies}&facetMincount={minimumOccurrences}";
            var facet = await GetJsonAsync<GbifSearchResponse>(facetUrl, ct);
            foreach (var item in facet?.Facets.FirstOrDefault()?.Counts ?? new List<GbifFacetCount>())
            {
                if (long.TryParse(item.Name, out var speciesKey) && speciesKey > 0)
                    counts[speciesKey] = item.Count;
            }
            log?.Invoke($"  GBIF: {counts.Count} espécies com imagem (classe {classLabel}, estado '{stateProvince}').");
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            log?.Invoke($"  Faceta do GBIF indisponível ({ex.Message}); descobrindo por páginas.");
            counts.Clear();
        }

        // A mesma configuração de páginas da interface controla a descoberta.
        // Cada página pode trazer até 300 ocorrências.
        var discoveryPages = maxPages;

        // Plano B (ou área sem espécies na faceta): pagina as ocorrências.
        var paginate = counts.Count == 0;
        for (var page = 0; paginate && page < discoveryPages; page++)
        {
            ct.ThrowIfCancellationRequested();
            lastPage = page + 1;
            var offset = page * pageSize;
            var url = $"{ApiRoot}/occurrence/search?{areaFilter}&limit={pageSize}&offset={offset}";

            GbifSearchResponse? search;
            try
            {
                search = await GetJsonAsync<GbifSearchResponse>(url, ct);
            }
            catch (TimeoutException) when (counts.Count > 0)
            {
                // Páginas profundas do GBIF podem travar. Com espécies já encontradas, seguimos com elas em vez de perder a classe.
                log?.Invoke($"  GBIF não respondeu na página {lastPage}; a descoberta segue com as {counts.Count} espécies já encontradas.");
                break;
            }

            if (page == 0)
            {
                log?.Invoke($"  GBIF: {search?.Count ?? 0} ocorrências no total para esta consulta (classe {classLabel}, estado '{stateProvince}').");
                if ((search?.Count ?? 0) == 0)
                {
                    // Nada para este estado: lista os nomes de estado que o GBIF tem no país, para revelar grafias diferentes.
                    var names = await GetStateProvincesAsync(countryCode, ct);
                    var known = names.Count == 0 ? "nenhum" : string.Join("; ", names.Take(15));
                    throw new NoSpeciesFoundException(
                        $"Nenhuma ocorrência no GBIF para a classe {classLabel} em '{stateProvince}' (país {countryCode}). " +
                        $"Estados com registros no país: {known}.");
                }
            }
            if (search is null || search.Results.Count == 0)
                break;

            foreach (var occurrence in search.Results)
            {
                if (occurrence.SpeciesKey is not > 0)
                    continue;

                counts.TryGetValue(occurrence.SpeciesKey.Value, out var count);
                counts[occurrence.SpeciesKey.Value] = count + 1;
            }

            var eligible = counts.Count(x => x.Value >= minimumOccurrences);
            log?.Invoke($"  descoberta GBIF: página {lastPage}/{discoveryPages} • {eligible} espécies candidatas");

            if (eligible >= maximumSpecies || search.Results.Count < pageSize)
                break;
        }

        var selected = counts
            .Where(x => x.Value >= minimumOccurrences)
            .OrderByDescending(x => x.Value)
            .Take(maximumSpecies)
            .ToList();

        if (selected.Count == 0)
            throw new NoSpeciesFoundException(
                $"Nenhuma espécie com pelo menos {minimumOccurrences} ocorrência(s) com imagem no GBIF para a classe {classLabel} em '{stateProvince}' (país {countryCode}).");

        log?.Invoke($"GBIF encontrou {selected.Count} espécies candidatas na área consultada.");

        var rarityByKey = RarityByKey(selected);

        var output = new List<SpeciesInput>();
        foreach (var item in selected)
        {
            ct.ThrowIfCancellationRequested();
            var key = item.Key;

            var taxon = await GetJsonAsync<GbifTaxonResponse>($"{ApiRoot}/species/{key}", ct);
            if (taxon is null)
                continue;

            if (!string.Equals(taxon.Kingdom, "Animalia", StringComparison.OrdinalIgnoreCase))
            {
                log?.Invoke($"  ignorado GBIF {key}: reino não é Animalia ({taxon.Kingdom ?? "desconhecido"}).");
                continue;
            }

            if (!string.Equals(taxon.Rank, "SPECIES", StringComparison.OrdinalIgnoreCase))
            {
                log?.Invoke($"  ignorado GBIF {key}: rank não é SPECIES ({taxon.Rank ?? "desconhecido"}).");
                continue;
            }

            var scientific = taxon.CanonicalName ?? taxon.ScientificName;
            if (string.IsNullOrWhiteSpace(scientific))
                continue;

            var common = await GetBestVernacularNameAsync(key, ct);
            output.Add(new SpeciesInput
            {
                Id = $"gbif-{key}",
                GbifTaxonKey = key,
                ScientificName = scientific.Trim(),
                CommonName = string.IsNullOrWhiteSpace(common) ? scientific.Trim() : common.Trim(),
                Group = GroupFor(taxon.Phylum, taxon.Class),
                Rarity = rarityByKey.GetValueOrDefault(key, 10)
            });

            log?.Invoke($"  catálogo: {output.Count}/{maximumSpecies} — {output[^1].CommonName} ({scientific}) — {item.Value} ocorrências");
            if (output.Count >= maximumSpecies)
                break;
        }

        return output;
    }

    // Grupo do catálogo, pelo filo e pela classe do GBIF. Vazio quando não há como classificar.
    public static string GroupFor(string? phylum, string? className)
    {
        if (string.IsNullOrWhiteSpace(phylum))
            return "";

        if (!string.Equals(phylum, "Chordata", StringComparison.OrdinalIgnoreCase))
        {
            return (className ?? "").ToLowerInvariant() switch
            {
                "insecta" => "Insetos",
                "arachnida" => "Aracnídeos",
                _ => "Invertebrados"
            };
        }

        return (className ?? "").ToLowerInvariant() switch
        {
            "mammalia" => "Mamíferos",
            "aves" => "Aves",
            // No GBIF, "Reptilia" é sinônimo sem registros; os répteis estão nestas três classes.
            "reptilia" or "squamata" or "testudines" or "crocodylia" or "sphenodontia" => "Répteis",
            "amphibia" => "Anfíbios",
            "actinopterygii" or "chondrichthyes" or "sarcopterygii" or "cephalaspidomorphi" or "myxini" => "Peixes",
            _ => ""
        };
    }

    // Raridade de 5 a 20: quanto menos ocorrências na área consultada, maior a nota.
    static Dictionary<long, int> RarityByKey(IReadOnlyList<KeyValuePair<long, int>> selected)
    {
        var ordered = selected.OrderBy(item => item.Value).ToList();
        var count = ordered.Count;
        var result = new Dictionary<long, int>();
        for (var index = 0; index < count; index++)
            result[ordered[index].Key] = count <= 1 ? 12 : 20 - (int)Math.Round(15.0 * index / (count - 1));
        return result;
    }

    // Estados/províncias com registros no país, do mais ao menos frequente. Usa a faceta stateProvince do GBIF.
    // Devolve vazio se o país não tiver registros ou se o código não for de duas letras.
    public async Task<List<string>> GetStateProvincesAsync(string country, CancellationToken ct = default)
    {
        var code = (country ?? "").Trim().ToUpperInvariant();
        if (code.Length != 2 || !code.All(char.IsLetter))
            return new List<string>();

        var url = $"{ApiRoot}/occurrence/search?country={code}&limit=0&facet=stateProvince&facetLimit=300&facetMincount=1";
        var result = await GetJsonAsync<GbifFacetResponse>(url, ct);
        var counts = result?.Facets.FirstOrDefault()?.Counts ?? new List<GbifFacetCount>();
        return counts
            .Where(c => !string.IsNullOrWhiteSpace(c.Name))
            .OrderByDescending(c => c.Count)
            .Select(c => c.Name!.Trim())
            .ToList();
    }

    public async Task<byte[]> DownloadImageAsync(
        GbifOccurrence occurrence,
        GbifMedia media,
        CancellationToken ct)
    {
        if (occurrence.Key <= 0 || string.IsNullOrWhiteSpace(media.Identifier))
            throw new InvalidOperationException("Registro GBIF sem ID ou identificador de mídia.");

        var hash = Convert.ToHexString(
            MD5.HashData(Encoding.UTF8.GetBytes(media.Identifier))).ToLowerInvariant();
        var url = $"{ApiRoot}/image/cache/800x/occurrence/{occurrence.Key}/media/{hash}";
        // O cache de imagens do GBIF limita (429) quando há muitas execuções juntas: espera e tenta de novo antes de desistir.
        for (var attempt = 1; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ImageTimeout);
            try
            {
                using var response = await client.GetAsync(url, timeout.Token);
                if (attempt < 5 && (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500))
                {
                    var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(3 * Math.Pow(2, attempt - 1));
                    await Task.Delay(wait > TimeSpan.FromSeconds(60) ? TimeSpan.FromSeconds(60) : wait, ct);
                    continue;
                }

                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsByteArrayAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (attempt < 3)
                    continue;

                // Só o limite de tempo cancelou: vira erro comum, para o chamador pular esta imagem.
                throw new TimeoutException($"o GBIF não entregou a imagem em {ImageTimeout.TotalSeconds:0} s");
            }
        }
    }

    async Task<string?> GetBestVernacularNameAsync(long key, CancellationToken ct)
    {
        try
        {
            var data = await GetJsonAsync<GbifVernacularResponse>(
                $"{ApiRoot}/species/{key}/vernacularNames?limit=200", ct);

            return PickVernacularName(data?.Results);
        }
        catch
        {
            return null;
        }
    }

    // Ordem: português (BR) e, na falta dele, nome em língua indígena, que fica no original.
    // Nenhum outro idioma entra: sem nome nesses dois grupos, o catálogo usa o nome científico.
    // Os códigos indígenas são os mais prováveis no GBIF; ajuste pelos nomes que aparecerem.
    static readonly string[] IndigenousLanguageCodes = { "gn", "grn", "gug", "tup", "tpn", "yrl", "kgp" };

    public static string? PickVernacularName(IEnumerable<GbifVernacularName>? names)
    {
        if (names is null)
            return null;

        var list = names.Where(x => !string.IsNullOrWhiteSpace(x.VernacularName)).ToList();

        // Dentro do mesmo grupo, o nome marcado como preferido pelo GBIF vem primeiro.
        static string? First(IEnumerable<GbifVernacularName> source, Func<string, bool> language) =>
            source.Where(x => language(x.Language ?? ""))
                  .OrderByDescending(x => x.Preferred == true)
                  .Select(x => x.VernacularName!.Trim())
                  .FirstOrDefault();

        return First(list, IsPortuguese) ?? First(list, IsIndigenous);
    }

    static bool IsPortuguese(string language) =>
        language.Equals("por", StringComparison.OrdinalIgnoreCase) ||
        language.Equals("pt", StringComparison.OrdinalIgnoreCase) ||
        language.StartsWith("pt-", StringComparison.OrdinalIgnoreCase) ||
        language.StartsWith("pt_", StringComparison.OrdinalIgnoreCase);

    static bool IsIndigenous(string language) =>
        IndigenousLanguageCodes.Any(code => language.Equals(code, StringComparison.OrdinalIgnoreCase));

    // Chaves de classe conhecidas, usadas só se a consulta à API falhar.
    static readonly Dictionary<string, long> KnownClassKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Aves"] = 212,
        ["Mammalia"] = 359,
        ["Reptilia"] = 358,
        ["Squamata"] = 11592253,
        ["Testudines"] = 11418114,
        ["Crocodylia"] = 11493978,
        ["Amphibia"] = 131,
        ["Actinopterygii"] = 204,
        ["Insecta"] = 216,
        ["Arachnida"] = 367
    };

    // Répteis no GBIF: a chave de "Reptilia" (358) não tem registros; eles ficam em Squamata, Testudines e Crocodylia.
    static readonly long[] ReptileClassKeys = { 11592253, 11418114, 11493978 };

    // Chaves de classe a filtrar: uma para a maioria das classes, três para répteis.
    public async Task<long[]> ResolveClassKeysAsync(string className, CancellationToken ct = default)
    {
        if (string.Equals(className, "Reptilia", StringComparison.OrdinalIgnoreCase))
            return ReptileClassKeys;
        return new[] { await ResolveClassKeyAsync(className, ct) };
    }

    // Chave da classe no GBIF. Confirma o nome pela API antes de usar; sem resposta válida, usa a chave conhecida.
    public async Task<long> ResolveClassKeyAsync(string className, CancellationToken ct = default)
    {
        var url = $"{ApiRoot}/species/match?rank=CLASS&kingdom=Animalia&strict=true&name={Uri.EscapeDataString(className)}";
        try
        {
            var match = await GetJsonAsync<GbifSpeciesMatchResponse>(url, ct);
            if (match is not null
                && match.UsageKey > 0
                && string.Equals(match.Rank, "CLASS", StringComparison.OrdinalIgnoreCase)
                && string.Equals(match.CanonicalName, className, StringComparison.OrdinalIgnoreCase))
                return match.UsageKey;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Cai no fallback abaixo.
        }

        if (KnownClassKeys.TryGetValue(className, out var known))
            return known;

        throw new InvalidOperationException($"Classe '{className}' não encontrada no GBIF.");
    }

    async Task<T?> GetJsonAsync<T>(string url, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await GetJsonOnceAsync<T>(url, ct);
            }
            catch (TimeoutException) when (attempt < JsonAttempts)
            {
                var pause = TimeSpan.FromSeconds(Math.Min(60, 5 * attempt));
                Log?.Invoke($"  GBIF sem resposta (tentativa {attempt}/{JsonAttempts}); nova tentativa em {pause.TotalSeconds:0} s...");
                await Task.Delay(pause, ct);
            }
            catch (HttpRequestException ex) when (IsRetryableStatus(ex.StatusCode) && attempt < RateLimitAttempts)
            {
                var wait = TimeSpan.FromSeconds(Math.Min(180, 20 * attempt));
                Log?.Invoke($"  GBIF respondeu {(int?)ex.StatusCode}; nova tentativa {attempt + 1}/{RateLimitAttempts} em {wait.TotalSeconds:0} s...");
                await Task.Delay(wait, ct);
            }
        }
    }

    static bool IsRetryableStatus(HttpStatusCode? status) =>
        status is HttpStatusCode.TooManyRequests || (int?)status >= 500;

    async Task<T?> GetJsonOnceAsync<T>(string url, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(JsonTimeout);
        try
        {
            using var response = await client.GetAsync(url, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return default;
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            return await JsonSerializer.DeserializeAsync<T>(stream, json, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"o GBIF não respondeu em {JsonTimeout.TotalSeconds:0} s");
        }
    }

    public Action<string>? Log { get; set; }

    public void Dispose() => client.Dispose();
}

// Área sem espécies no GBIF para a classe pedida. Não é falha de rede: a execução termina com status "vazio".
public sealed class NoSpeciesFoundException : InvalidOperationException
{
    public NoSpeciesFoundException(string message) : base(message) { }
}
