using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Encodings.Web;

namespace FaunaPackBuilder;

// Junta vários .faunapack (por exemplo, um por classe) em um só, no formato 3.
// Espécie repetida em mais de um pack: vale a primeira. Os vetores são copiados sem recalcular nada.
public static class PackMerger
{
    static readonly JsonSerializerOptions ReadOptions = new(JsonSerializerDefaults.Web);

    static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    const int Dimension = 512;

    sealed class Entry
    {
        public SpeciesInput Species { get; set; } = new();
        public List<ReferenceImageInfo> References { get; set; } = new();
        public int ExtraSamples { get; set; }
        public List<long>? ExtraGbifIds { get; set; }
    }

    public static int Merge(IReadOnlyList<string> inputs, string outputPath, string packName)
    {
        if (inputs.Count == 0)
            throw new ArgumentException("Nenhum pack para unir.");

        var species = new List<Entry>();
        var vectors = new List<float[][]>();     // por espécie: guardadas + 1 vetor somado
        var images = new List<(string Pack, string Path)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var input in inputs)
        {
            using var zip = ZipFile.OpenRead(input);
            var entries = ReadJson<List<Entry>>(zip, "species.json");
            var manifest = ReadJson<PackManifest>(zip, "manifest.json");
            var embeddings = zip.GetEntry("embeddings.bin") ?? throw new InvalidDataException($"{input}: sem embeddings.bin.");

            using var stream = embeddings.Open();
            using var reader = new BinaryReader(stream);
            if (Encoding.ASCII.GetString(reader.ReadBytes(4)) != "FLPK")
                throw new InvalidDataException($"{input}: embeddings.bin inválido.");
            var version = reader.ReadInt32();
            var count = reader.ReadInt32();
            reader.ReadInt32(); // referências por espécie (cada espécie traz a sua contagem no species.json)
            var dimension = reader.ReadInt32();
            if (dimension != Dimension || count != entries.Count)
                throw new InvalidDataException($"{input}: cabeçalho não confere com o species.json.");

            foreach (var entry in entries)
            {
                var stored = entry.References.Count;
                var block = new float[stored + 1][];
                for (var i = 0; i <= stored; i++)
                {
                    // Formatos 1 e 2 não têm o vetor somado: entra zerado.
                    block[i] = i < stored || version == 3 ? ReadVector(reader) : new float[Dimension];
                }

                if (!seen.Add(entry.Species.Id))
                    continue;

                species.Add(entry);
                vectors.Add(block);
                foreach (var reference in entry.References)
                    images.Add((input, reference.File));
            }
        }

        var maxStored = species.Max(x => x.References.Count);
        var manifestOut = new PackManifest
        {
            FormatVersion = 3,
            PackId = Slug(packName),
            PackName = packName,
            CreatedUtc = DateTime.UtcNow.ToString("O"),
            ReferencesPerSpecies = maxStored,
            SpeciesCount = species.Count
        };

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputPath))!);
        if (File.Exists(outputPath)) File.Delete(outputPath);

        using (var output = ZipFile.Open(outputPath, ZipArchiveMode.Create))
        {
            WriteText(output, "manifest.json", JsonSerializer.Serialize(manifestOut, WriteOptions));
            WriteText(output, "species.json", JsonSerializer.Serialize(species, WriteOptions));

            var bin = output.CreateEntry("embeddings.bin", CompressionLevel.Optimal);
            using (var stream = bin.Open())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(Encoding.ASCII.GetBytes("FLPK"));
                writer.Write(3);
                writer.Write(species.Count);
                writer.Write(maxStored);
                writer.Write(Dimension);
                foreach (var block in vectors)
                    foreach (var vector in block)
                        foreach (var value in vector)
                            writer.Write(value);
            }

            foreach (var group in images.GroupBy(x => x.Pack))
            {
                using var source = ZipFile.OpenRead(group.Key);
                foreach (var (_, path) in group)
                {
                    var entry = source.GetEntry(path) ?? throw new InvalidDataException($"{group.Key}: falta {path}.");
                    var target = output.CreateEntry(path, CompressionLevel.NoCompression);
                    using var from = entry.Open();
                    using var to = target.Open();
                    from.CopyTo(to);
                }
            }
        }

        return species.Count;
    }

    static float[] ReadVector(BinaryReader reader)
    {
        var vector = new float[Dimension];
        for (var i = 0; i < Dimension; i++) vector[i] = reader.ReadSingle();
        return vector;
    }

    static T ReadJson<T>(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name) ?? throw new InvalidDataException($"Pack sem {name}.");
        using var stream = entry.Open();
        return JsonSerializer.Deserialize<T>(stream, ReadOptions) ?? throw new InvalidDataException($"{name} inválido.");
    }

    static void WriteText(ZipArchive zip, string name, string text)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(text);
    }

    static string Slug(string value)
    {
        var chars = value.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray();
        return new string(chars).Trim('-');
    }
}
