using System.IO.Compression;
using System.Text.Json;

namespace FaunaPackBuilder;

// Descobre o bioma brasileiro (IBGE, escala 1:250.000 simplificada) de um ponto e resume os biomas de uma espécie
// a partir das coordenadas das suas observações. O arquivo biomas.json.gz vem embutido no programa.
public static class BiomeLocator
{
    sealed class Polygon
    {
        public double[][][] Rings = Array.Empty<double[][]>(); // [0] = contorno, demais = buracos
        public double MinX, MinY, MaxX, MaxY;
    }

    sealed class Biome
    {
        public string Name = "";
        public List<Polygon> Polygons = new();
    }

    static readonly Lazy<List<Biome>> Biomes = new(Load);

    static List<Biome> Load()
    {
        var assembly = typeof(BiomeLocator).Assembly;
        using var resource = assembly.GetManifestResourceStream("biomas.json.gz")
            ?? throw new InvalidOperationException("biomas.json.gz não está embutido neste programa.");
        using var gzip = new GZipStream(resource, CompressionMode.Decompress);
        using var document = JsonDocument.Parse(gzip);

        var biomes = new List<Biome>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var biome = new Biome { Name = item.GetProperty("nome").GetString() ?? "" };
            foreach (var polygonJson in item.GetProperty("poligonos").EnumerateArray())
            {
                var rings = polygonJson.EnumerateArray()
                    .Select(ring => ring.EnumerateArray()
                        .Select(point => new[] { point[0].GetDouble(), point[1].GetDouble() })
                        .ToArray())
                    .ToArray();
                if (rings.Length == 0 || rings[0].Length < 4)
                    continue;

                var polygon = new Polygon { Rings = rings };
                polygon.MinX = rings[0].Min(p => p[0]);
                polygon.MaxX = rings[0].Max(p => p[0]);
                polygon.MinY = rings[0].Min(p => p[1]);
                polygon.MaxY = rings[0].Max(p => p[1]);
                biome.Polygons.Add(polygon);
            }

            biomes.Add(biome);
        }

        return biomes;
    }

    // Nome do bioma que contém o ponto, ou null (mar, fora do Brasil ou na borda simplificada).
    public static string? BiomeAt(double latitude, double longitude)
    {
        foreach (var biome in Biomes.Value)
        {
            foreach (var polygon in biome.Polygons)
            {
                if (longitude < polygon.MinX || longitude > polygon.MaxX || latitude < polygon.MinY || latitude > polygon.MaxY)
                    continue;
                if (!InRing(polygon.Rings[0], longitude, latitude))
                    continue;

                var inHole = false;
                for (var i = 1; i < polygon.Rings.Length && !inHole; i++)
                    inHole = InRing(polygon.Rings[i], longitude, latitude);
                if (!inHole)
                    return biome.Name;
            }
        }

        return null;
    }

    // Biomas onde a espécie foi observada, do mais frequente ao menos frequente.
    // Entram os que têm ao menos 10% dos pontos localizados (e no mínimo 2 pontos); o mais frequente sempre entra.
    // Sem nenhum ponto dentro de um bioma, devolve vazio.
    public static string Describe(IEnumerable<(double Latitude, double Longitude)> points)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var located = 0;
        foreach (var (latitude, longitude) in points)
        {
            var biome = BiomeAt(latitude, longitude);
            if (biome is null)
                continue;

            located++;
            counts[biome] = counts.GetValueOrDefault(biome) + 1;
        }

        if (located == 0)
            return "";

        var minimum = Math.Max(2, (int)Math.Ceiling(located * 0.10));
        var chosen = counts
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Select((pair, index) => (pair, index))
            .Where(x => x.index == 0 || x.pair.Value >= minimum)
            .Select(x => x.pair.Key);

        return string.Join(", ", chosen);
    }

    static bool InRing(double[][] ring, double x, double y)
    {
        var inside = false;
        for (var i = 0; i < ring.Length - 1; i++)
        {
            var (x1, y1) = (ring[i][0], ring[i][1]);
            var (x2, y2) = (ring[i + 1][0], ring[i + 1][1]);
            if ((y1 > y) != (y2 > y) && x < (x2 - x1) * (y - y1) / (y2 - y1) + x1)
                inside = !inside;
        }

        return inside;
    }
}
