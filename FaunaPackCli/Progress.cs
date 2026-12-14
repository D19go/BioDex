using FaunaPackBuilder;

namespace FaunaPackCli;

// Lista de espécies fixada na primeira execução. As execuções seguintes usam esta mesma lista.
public sealed class CatalogState
{
    public string Country { get; set; } = "";
    public string State { get; set; } = "";
    public string ScientificClass { get; set; } = "";
    public int? Percent { get; set; }
    public int Target { get; set; }
    public List<SpeciesInput> Species { get; set; } = new();
}

// Uma espécie já processada. Os embeddings ficam em base64 (float32 little-endian) para o JSON ficar pequeno.
public sealed class SpeciesRecord
{
    public SpeciesInput Species { get; set; } = new();
    public List<ReferenceImageInfo> References { get; set; } = new();
    public List<string> Embeddings { get; set; } = new();

    // Fotos usadas só no embedding (sem arquivo no pack): quantidade, soma dos vetores (base64) e registros do GBIF.
    public int ExtraSamples { get; set; }
    public string? ExtraSum { get; set; }
    public List<long> ExtraGbifIds { get; set; } = new();
}
