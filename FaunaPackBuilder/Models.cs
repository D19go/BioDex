using System.Text.Json.Serialization;

namespace FaunaPackBuilder;

public sealed class SpeciesInput
{
    public string Id { get; set; } = "";
    public string CommonName { get; set; } = "";
    public string ScientificName { get; set; } = "";
    public string Height { get; set; } = "";
    public string Weight { get; set; } = "";
    public string Diet { get; set; } = "";
    public string Habitat { get; set; } = "";
    public string Curiosities { get; set; } = "";

    // Biomas onde a espécie foi observada (ex.: "Mata Atlântica, Cerrado"). Null = ainda não calculado; "" = sem coordenadas.
    public string? Biomes { get; set; }
    public long GbifTaxonKey { get; set; }

    // Dados do documento de pontuação. Zero = ainda não curado.
    public string Group { get; set; } = "";
    public int Rarity { get; set; }
    public int Difficulty { get; set; }
    public int Size { get; set; }
    public int Conservation { get; set; }
}

public sealed class GbifSearchResponse
{
    [JsonPropertyName("results")]
    public List<GbifOccurrence> Results { get; set; } = new();

    [JsonPropertyName("count")]
    public int Count { get; set; }

    [JsonPropertyName("facets")]
    public List<GbifFacet> Facets { get; set; } = new();
}

public sealed class GbifFacet
{
    [JsonPropertyName("field")]
    public string? Field { get; set; }

    [JsonPropertyName("counts")]
    public List<GbifFacetCount> Counts { get; set; } = new();
}

public sealed class GbifFacetCount
{
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("count")]
    public int Count { get; set; }
}

public sealed class GbifTaxonResponse
{
    [JsonPropertyName("key")]
    public long Key { get; set; }

    [JsonPropertyName("scientificName")]
    public string? ScientificName { get; set; }

    [JsonPropertyName("canonicalName")]
    public string? CanonicalName { get; set; }

    [JsonPropertyName("rank")]
    public string? Rank { get; set; }

    [JsonPropertyName("phylum")]
    public string? Phylum { get; set; }

    [JsonPropertyName("class")]
    public string? Class { get; set; }

    [JsonPropertyName("kingdom")]
    public string? Kingdom { get; set; }
}

public sealed class GbifVernacularResponse
{
    [JsonPropertyName("results")]
    public List<GbifVernacularName> Results { get; set; } = new();
}

public sealed class GbifVernacularName
{
    [JsonPropertyName("vernacularName")]
    public string? VernacularName { get; set; }

    [JsonPropertyName("language")]
    public string? Language { get; set; }

    [JsonPropertyName("preferred")]
    public bool? Preferred { get; set; }
}

public sealed class GbifOccurrence
{
    [JsonPropertyName("key")]
    public long Key { get; set; }

    [JsonPropertyName("scientificName")]
    public string? ScientificName { get; set; }

    [JsonPropertyName("species")]
    public string? Species { get; set; }

    [JsonPropertyName("speciesKey")]
    public long? SpeciesKey { get; set; }

    [JsonPropertyName("datasetName")]
    public string? DatasetName { get; set; }

    [JsonPropertyName("decimalLatitude")]
    public double? DecimalLatitude { get; set; }

    [JsonPropertyName("decimalLongitude")]
    public double? DecimalLongitude { get; set; }

    [JsonPropertyName("publisher")]
    public string? Publisher { get; set; }

    [JsonPropertyName("rightsHolder")]
    public string? RightsHolder { get; set; }

    [JsonPropertyName("references")]
    public string? References { get; set; }

    [JsonPropertyName("media")]
    public List<GbifMedia> Media { get; set; } = new();
}

public sealed class GbifMedia
{
    [JsonPropertyName("identifier")]
    public string? Identifier { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("format")]
    public string? Format { get; set; }

    [JsonPropertyName("license")]
    public string? License { get; set; }

    [JsonPropertyName("creator")]
    public string? Creator { get; set; }

    [JsonPropertyName("rightsHolder")]
    public string? RightsHolder { get; set; }

    [JsonPropertyName("references")]
    public string? References { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }
}

public sealed class ReferenceImageInfo
{
    public int Index { get; set; }
    public string File { get; set; } = "";
    public long GbifId { get; set; }
    public string SourceUrl { get; set; } = "";
    public string OccurrenceUrl { get; set; } = "";
    public string? License { get; set; }
    public string? Creator { get; set; }
    public string? RightsHolder { get; set; }
    public string? Dataset { get; set; }
}

// Limites de imagens por espécie. Duas coisas diferentes:
// - guardadas: as fotos que vão dentro do pack e ficam no armazenamento do aparelho;
// - usadas no embedding: quantas fotos entram no cálculo do vetor da espécie (as além das guardadas são
//   processadas e descartadas, só o vetor delas fica somado ao pack).
public static class PackLimits
{
    public const int MaxStoredImagesPerSpecies = 5;
    public const int MaxImagesPerSpecies = 75;
}

public sealed class PackSpecies
{
    public SpeciesInput Species { get; set; } = new();
    public List<ReferenceImageInfo> References { get; set; } = new();
    public List<float[]> Embeddings { get; set; } = new();

    // Fotos usadas só no embedding, sem arquivo no pack. ExtraSum é a soma dos vetores delas (cada um normalizado).
    // ExtraGbifIds lista os registros do GBIF dessas fotos, para uma ampliação futura não repetir a mesma foto.
    public int ExtraSamples { get; set; }
    public float[]? ExtraSum { get; set; }
    public List<long> ExtraGbifIds { get; set; } = new();

    // Todas as fotos que contam para o embedding da espécie (guardadas + só embedding).
    public int SampleCount => References.Count + ExtraSamples;

    public void AddExtra(float[] vector, long gbifId)
    {
        ExtraSum ??= new float[vector.Length];
        for (var i = 0; i < vector.Length && i < ExtraSum.Length; i++)
            ExtraSum[i] += vector[i];

        ExtraSamples++;
        ExtraGbifIds.Add(gbifId);
    }
}

public sealed class PackManifest
{
    public int FormatVersion { get; set; } = 1;
    public string PackId { get; set; } = "";
    public string PackName { get; set; } = "";
    public string CreatedUtc { get; set; } = "";
    public string EmbeddingModel { get; set; } = "BioCLIP-v1-image-encoder";
    public int EmbeddingDimension { get; set; } = 512;
    public int ReferencesPerSpecies { get; set; } = 2;
    public int SpeciesCount { get; set; }
    public string EmbeddingFile { get; set; } = "embeddings.bin";
    public string ImageFolder { get; set; } = "images";
    public string Source { get; set; } = "GBIF occurrence search API";

    // Como o pack foi criado: permite refazê-lo com as mesmas opções (por exemplo, com mais imagens).
    public PackBuildSettings? BuildSettings { get; set; }
}

public sealed class PackBuildSettings
{
    public string Country { get; set; } = "BR";
    public string StateProvince { get; set; } = "";
    public int MaxSpecies { get; set; }
    public int SearchPages { get; set; }
    public bool AllowBySa { get; set; }
    public int ImagesPerSpecies { get; set; }
}

// Facetas da busca do GBIF: usada para listar os estados/províncias de um país.
public sealed class GbifFacetResponse
{
    [JsonPropertyName("facets")]
    public List<GbifFacet> Facets { get; set; } = new();
}

// Resposta de species/match: usado para descobrir a chave de uma classe pelo nome.
public sealed class GbifSpeciesMatchResponse
{
    [JsonPropertyName("usageKey")]
    public long UsageKey { get; set; }

    [JsonPropertyName("rank")]
    public string? Rank { get; set; }

    [JsonPropertyName("canonicalName")]
    public string? CanonicalName { get; set; }
}
