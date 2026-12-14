using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FaunaLens.Services;

public sealed record PackTrimResult(int RemovedImages, long FreedBytes)
{
    public static readonly PackTrimResult None = new(0, 0);
}

// Reduz um pack para no máximo N imagens por espécie. Sem dependências do Android, para os testes poderem compilar.
//
// Regra de seleção (determinística): ficam as N primeiras referências de cada espécie, na ordem do species.json.
// Nada é sorteado: importar o mesmo pack duas vezes dá sempre o mesmo resultado.
//
// As fotos removidas não somem do cálculo da espécie: o vetor de cada uma é somado ao vetor "só de embedding" da
// espécie (formato 3) e o species.json passa a registrar quantas foram e de quais registros do GBIF vieram. Assim a
// média da espécie continua a mesma de antes do corte, só as imagens deixam de ocupar armazenamento.
//
// Só age em pack íntegro (manifest, species.json e embeddings.bin consistentes entre si). Se algo estiver
// inválido, não mexe em nada e deixa o leitor (FaunaPackReader) relatar o erro de sempre.
public static class FaunaPackTrimmer
{
    const string Magic = "FLPK";
    // Cabeçalho do embeddings.bin: "FLPK", versão, espécies, referências por espécie, dimensão.
    const int HeaderBytes = 4 + sizeof(int) * 4;
    const int ReferencesPerSpeciesOffset = 12;

    static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // Caminho relativo normalizado, como o leitor e o zip o enxergam.
    public static string NormalizeRelative(string file) => (file ?? "").Replace('\\', '/').TrimStart('/');

    // Arquivos de imagem que passam do limite, segundo o species.json (caminhos relativos normalizados).
    public static HashSet<string> FindExcessFiles(JsonArray species, int limit)
    {
        var excess = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in species.OfType<JsonObject>())
        {
            if (Get(entry, "References") is not JsonArray references)
                continue;

            for (var i = limit; i < references.Count; i++)
            {
                var file = FileOf(references[i]);
                if (file.Length > 0)
                    excess.Add(file);
            }
        }

        return excess;
    }

    public static PackTrimResult Trim(string packDirectory, int limit)
    {
        if (limit < 1)
            throw new ArgumentOutOfRangeException(nameof(limit));

        var manifestPath = Path.Combine(packDirectory, "manifest.json");
        var speciesPath = Path.Combine(packDirectory, "species.json");
        if (!File.Exists(manifestPath) || !File.Exists(speciesPath))
            return PackTrimResult.None;

        JsonObject? manifest;
        JsonArray? species;
        try
        {
            manifest = JsonNode.Parse(File.ReadAllText(manifestPath)) as JsonObject;
            species = JsonNode.Parse(File.ReadAllText(speciesPath)) as JsonArray;
        }
        catch (JsonException)
        {
            return PackTrimResult.None;
        }

        if (manifest is null || species is null)
            return PackTrimResult.None;

        var counts = new List<int>(species.Count);
        foreach (var node in species)
        {
            if (node is not JsonObject entry || Get(entry, "References") is not JsonArray references)
                return PackTrimResult.None;
            counts.Add(references.Count);
        }

        if (counts.All(count => count <= limit))
            return PackTrimResult.None;

        var embeddingName = Path.GetFileName(Get(manifest, "EmbeddingFile")?.ToString() ?? "embeddings.bin");
        var embeddingsPath = Path.Combine(packDirectory, embeddingName);
        if (!File.Exists(embeddingsPath))
            return PackTrimResult.None;

        // Alguma espécie passa do limite, então a maior quantidade que fica é exatamente o limite.
        var newReferences = limit;

        var embeddingsTemp = embeddingsPath + ".trim";
        var speciesTemp = speciesPath + ".trim";
        var manifestTemp = manifestPath + ".trim";

        try
        {
            if (!TryWriteEmbeddings(embeddingsPath, embeddingsTemp, counts, limit, newReferences))
                return PackTrimResult.None;

            var excess = FindExcessFiles(species, limit);
            foreach (var entry in species.OfType<JsonObject>())
            {
                var references = (JsonArray)Get(entry, "References")!;
                if (references.Count <= limit)
                    continue;

                var removedIds = new List<long>();
                while (references.Count > limit)
                {
                    if (references[references.Count - 1] is JsonObject removed
                        && long.TryParse(Get(removed, "GbifId")?.ToString(), out var gbifId) && gbifId > 0)
                        removedIds.Insert(0, gbifId);
                    var removedCount = (int.TryParse(Get(entry, "ExtraSamples")?.ToString(), out var previous) ? previous : 0) + 1;
                    Set(entry, "ExtraSamples", JsonValue.Create(removedCount));
                    references.RemoveAt(references.Count - 1);
                }

                var ids = Get(entry, "ExtraGbifIds") as JsonArray ?? new JsonArray();
                foreach (var id in removedIds)
                    ids.Add(JsonValue.Create(id));
                Set(entry, "ExtraGbifIds", ids);
            }

            Set(manifest, "FormatVersion", JsonValue.Create(3));
            Set(manifest, "ReferencesPerSpecies", JsonValue.Create(newReferences));
            File.WriteAllText(speciesTemp, species.ToJsonString(WriteOptions));
            File.WriteAllText(manifestTemp, manifest.ToJsonString(WriteOptions));

            // Troca rápida dos três arquivos. Um corte no meio deixa o pack inconsistente e o leitor o recusa
            // (tamanho do embeddings.bin diferente do species.json), em vez de usar dados trocados.
            File.Move(embeddingsTemp, embeddingsPath, true);
            File.Move(speciesTemp, speciesPath, true);
            File.Move(manifestTemp, manifestPath, true);

            return DeleteFiles(packDirectory, excess);
        }
        finally
        {
            TryDelete(embeddingsTemp);
            TryDelete(speciesTemp);
            TryDelete(manifestTemp);
        }
    }

    // Monta o novo embeddings.bin (formato 3): para cada espécie, os vetores que ficam e um vetor somado com os das fotos
    // removidas (mais o somado que o pack já tivesse). Falso se o arquivo não bate com o species.json.
    static bool TryWriteEmbeddings(string source, string target, IReadOnlyList<int> counts, int limit, int newReferences)
    {
        using var input = File.OpenRead(source);
        var header = new byte[HeaderBytes];
        if (input.Read(header, 0, HeaderBytes) != HeaderBytes)
            return false;

        if (System.Text.Encoding.ASCII.GetString(header, 0, 4) != Magic)
            return false;

        var version = BitConverter.ToInt32(header, 4);
        var speciesCount = BitConverter.ToInt32(header, 8);
        var dimension = BitConverter.ToInt32(header, 16);
        if (version is < 1 or > 3 || speciesCount != counts.Count || dimension < 1 || dimension > 4096)
            return false;

        // No formato 3 cada espécie já traz um vetor somado depois dos vetores das fotos.
        var inputAggregate = version == 3 ? 1 : 0;
        long total = 0;
        foreach (var count in counts)
            total += count + inputAggregate;

        var vectorBytes = dimension * (long)sizeof(float);
        if (input.Length != HeaderBytes + total * vectorBytes)
            return false;

        BitConverter.TryWriteBytes(header.AsSpan(4, sizeof(int)), 3);
        BitConverter.TryWriteBytes(header.AsSpan(ReferencesPerSpeciesOffset, sizeof(int)), newReferences);

        using var output = File.Create(target);
        output.Write(header, 0, HeaderBytes);

        var buffer = new byte[64 * 1024];
        var raw = new byte[vectorBytes];
        var vector = new float[dimension];
        long prefix = 0;
        foreach (var count in counts)
        {
            var keep = Math.Min(count, limit);
            input.Position = HeaderBytes + prefix * vectorBytes;
            CopyExactly(input, output, keep * vectorBytes, buffer);

            var sum = new float[dimension];
            if (inputAggregate == 1)
            {
                input.Position = HeaderBytes + (prefix + count) * vectorBytes;
                ReadVector(input, raw, vector);
                Array.Copy(vector, sum, dimension);
            }

            input.Position = HeaderBytes + (prefix + keep) * vectorBytes;
            for (var i = keep; i < count; i++)
            {
                ReadVector(input, raw, vector);
                var norm = 0.0;
                foreach (var value in vector)
                    norm += value * value;
                norm = Math.Sqrt(norm);
                if (norm == 0)
                    continue;
                for (var d = 0; d < dimension; d++)
                    sum[d] += (float)(vector[d] / norm);
            }

            Buffer.BlockCopy(sum, 0, raw, 0, raw.Length);
            output.Write(raw, 0, raw.Length);
            prefix += count + inputAggregate;
        }

        return true;
    }

    static void ReadVector(Stream input, byte[] raw, float[] vector)
    {
        input.ReadExactly(raw, 0, raw.Length);
        Buffer.BlockCopy(raw, 0, vector, 0, raw.Length);
    }

    static void CopyExactly(Stream input, Stream output, long length, byte[] buffer)
    {
        while (length > 0)
        {
            var read = input.Read(buffer, 0, (int)Math.Min(buffer.Length, length));
            if (read <= 0)
                throw new EndOfStreamException("embeddings.bin terminou antes do esperado.");
            output.Write(buffer, 0, read);
            length -= read;
        }
    }

    // Apaga as imagens excedentes (só dentro da pasta do pack) e as pastas que ficarem vazias.
    static PackTrimResult DeleteFiles(string packDirectory, HashSet<string> files)
    {
        var root = Path.GetFullPath(packDirectory) + Path.DirectorySeparatorChar;
        var removed = 0;
        long freed = 0;
        var folders = new HashSet<string>();

        foreach (var file in files)
        {
            if (file.Contains("../", StringComparison.Ordinal) || Path.IsPathRooted(file))
                continue;

            var path = Path.GetFullPath(Path.Combine(packDirectory, file.Replace('/', Path.DirectorySeparatorChar)));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                continue;

            try
            {
                var length = new FileInfo(path).Length;
                File.Delete(path);
                removed++;
                freed += length;
                folders.Add(Path.GetDirectoryName(path)!);
            }
            catch
            {
                // Um arquivo preso não impede o resto; ele sai na próxima verificação.
            }
        }

        foreach (var folder in folders)
        {
            try
            {
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                    Directory.Delete(folder);
            }
            catch
            {
                // Pasta vazia que sobra não faz mal.
            }
        }

        return new PackTrimResult(removed, freed);
    }

    static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Temporário que sobra é apagado na próxima vez.
        }
    }

    static string FileOf(JsonNode? reference) =>
        reference is JsonObject obj ? NormalizeRelative(Get(obj, "File")?.ToString() ?? "") : "";

    // Propriedade sem diferenciar maiúsculas, como o leitor (PropertyNameCaseInsensitive).
    static JsonNode? Get(JsonObject obj, string name)
    {
        foreach (var property in obj)
            if (string.Equals(property.Key, name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        return null;
    }

    static void Set(JsonObject obj, string name, JsonNode value)
    {
        var key = obj.Select(property => property.Key)
            .FirstOrDefault(existing => string.Equals(existing, name, StringComparison.OrdinalIgnoreCase)) ?? name;
        obj[key] = value;
    }
}
