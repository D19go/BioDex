using System.Globalization;
using System.Net;
using System.Text.Json;

namespace FaunaPackBuilder;

// Tamanho e peso das espécies, vindos do Wikidata (pela chave do GBIF, propriedade P846).
// Só a geração do pack usa isto: o app é offline e lê os valores já gravados no pack.
public static class WikidataTraits
{
    const string Endpoint = "https://query.wikidata.org/sparql";
    const int BatchSize = 80;

    // Propriedades do Wikidata: massa, altura, comprimento e envergadura.
    const string Mass = "P2067", Height = "P2048", Length = "P2043", Wingspan = "P2050";

    // Unidades do Wikidata convertidas para quilogramas e metros.
    static readonly Dictionary<string, double> MassUnits = new()
    {
        ["Q11570"] = 1, ["Q41803"] = 0.001, ["Q191118"] = 1000, ["Q100995"] = 0.45359237, ["Q48013"] = 0.028349523
    };

    static readonly Dictionary<string, double> LengthUnits = new()
    {
        ["Q11573"] = 1, ["Q174728"] = 0.01, ["Q174789"] = 0.001, ["Q828224"] = 1000, ["Q218593"] = 0.0254, ["Q3710"] = 0.3048
    };

    public sealed record Measures(double? MassKg, double? HeightM, double? LengthM, double? WingspanM);

    public static async Task FillAsync(IReadOnlyList<SpeciesInput> species, Action<string>? log, CancellationToken ct)
    {
        var pending = species.Where(x => x.GbifTaxonKey > 0 && (x.Height.Length == 0 || x.Weight.Length == 0)).ToList();
        if (pending.Count == 0)
            return;

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(100) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("FaunaPackBuilder/1.3 (Biodex; https://github.com/D19go/BioDex)");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/sparql-results+json");

        var found = 0;
        for (var start = 0; start < pending.Count; start += BatchSize)
        {
            ct.ThrowIfCancellationRequested();
            var batch = pending.Skip(start).Take(BatchSize).ToList();
            try
            {
                var keys = batch.Select(x => x.GbifTaxonKey).ToList();
                var mass = await QueryAsync(http, Mass, keys, ct);
                var height = await QueryAsync(http, Height, keys, ct);
                var length = await QueryAsync(http, Length, keys, ct);
                var wingspan = await QueryAsync(http, Wingspan, keys, ct);

                foreach (var item in batch)
                {
                    var measures = new Measures(
                        Median(mass, item.GbifTaxonKey, MassUnits),
                        Median(height, item.GbifTaxonKey, LengthUnits),
                        Median(length, item.GbifTaxonKey, LengthUnits),
                        Median(wingspan, item.GbifTaxonKey, LengthUnits));

                    if (item.Height.Length == 0)
                        item.Height = FormatSize(measures);
                    if (item.Weight.Length == 0 && measures.MassKg is double kg)
                        item.Weight = FormatMass(kg);
                    if (item.Height.Length > 0 || item.Weight.Length > 0)
                        found++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Sem o Wikidata o pack sai igual, só sem a ficha de tamanho e peso.
                log?.Invoke($"  Wikidata indisponível para este lote ({ex.Message}); seguindo sem tamanho e peso dele.");
            }
        }

        log?.Invoke($"Wikidata: tamanho ou peso encontrado para {found} de {pending.Count} espécies.");
    }

    sealed record Row(long Key, string Amount, string Unit);

    static async Task<Dictionary<long, List<Row>>> QueryAsync(HttpClient http, string property, List<long> keys, CancellationToken ct)
    {
        var values = string.Join(" ", keys.Select(k => $"\"{k}\""));
        var query =
            $"SELECT ?g ?amount ?unit WHERE {{ VALUES ?g {{ {values} }} ?item wdt:P846 ?g . " +
            $"?item p:{property}/psv:{property} ?v . ?v wikibase:quantityAmount ?amount ; wikibase:quantityUnit ?unit . }}";

        for (var attempt = 1; ; attempt++)
        {
            using var content = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("query", query) });
            using var response = await http.PostAsync(Endpoint, content, ct);
            if ((response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500) && attempt < 5)
            {
                await Task.Delay(TimeSpan.FromSeconds(10 * attempt), ct);
                continue;
            }

            response.EnsureSuccessStatusCode();
            var text = await response.Content.ReadAsStringAsync(ct);
            return ParseRows(text);
        }
    }

    static Dictionary<long, List<Row>> ParseRows(string json)
    {
        var result = new Dictionary<long, List<Row>>();
        using var doc = JsonDocument.Parse(json);
        foreach (var binding in doc.RootElement.GetProperty("results").GetProperty("bindings").EnumerateArray())
        {
            var key = binding.GetProperty("g").GetProperty("value").GetString();
            var amount = binding.GetProperty("amount").GetProperty("value").GetString();
            var unit = binding.GetProperty("unit").GetProperty("value").GetString();
            if (!long.TryParse(key, out var gbif) || amount is null || unit is null)
                continue;

            var id = unit[(unit.LastIndexOf('/') + 1)..];
            if (!result.TryGetValue(gbif, out var list))
                result[gbif] = list = new List<Row>();
            list.Add(new Row(gbif, amount, id));
        }

        return result;
    }

    // Mediana dos valores (em unidade-base): resiste a registros fora do padrão, como macho e fêmea ou filhote.
    static double? Median(Dictionary<long, List<Row>> rows, long key, Dictionary<string, double> units)
    {
        if (!rows.TryGetValue(key, out var list))
            return null;

        var values = new List<double>();
        foreach (var row in list)
        {
            if (units.TryGetValue(row.Unit, out var factor)
                && double.TryParse(row.Amount, NumberStyles.Float, CultureInfo.InvariantCulture, out var amount)
                && amount > 0)
                values.Add(amount * factor);
        }

        if (values.Count == 0)
            return null;

        values.Sort();
        var mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2;
    }

    // Ex.: "30 cm de altura • 1,2 m de comprimento". Vazio quando não há medida.
    public static string FormatSize(Measures m)
    {
        var parts = new List<string>();
        if (m.HeightM is double h) parts.Add($"{FormatLength(h)} de altura");
        if (m.LengthM is double l) parts.Add($"{FormatLength(l)} de comprimento");
        if (m.WingspanM is double w) parts.Add($"{FormatLength(w)} de envergadura");
        return string.Join(" • ", parts);
    }

    static readonly CultureInfo Br = new("pt-BR");

    public static string FormatLength(double meters)
    {
        if (meters < 0.01) return $"{Math.Round(meters * 1000, 0).ToString(Br)} mm";
        if (meters < 1) return $"{Number(meters * 100)} cm";
        return $"{Number(meters)} m";
    }

    public static string FormatMass(double kg)
    {
        if (kg < 1) return $"{Math.Round(kg * 1000).ToString(Br)} g";
        if (kg >= 1000) return $"{Number(kg / 1000)} t";
        return $"{Number(kg)} kg";
    }

    // Uma casa decimal abaixo de 10, inteiro a partir de 10 (vírgula decimal).
    static string Number(double value) =>
        value < 10
            ? Math.Round(value, 1, MidpointRounding.AwayFromZero).ToString("0.#", Br)
            : Math.Round(value, MidpointRounding.AwayFromZero).ToString("0", Br);
}
