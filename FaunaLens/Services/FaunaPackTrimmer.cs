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

        var manifestReferences = int.TryParse(Get(manifest, "ReferencesPerSpecies")?.ToString(), out var parsed) ? parsed : limit;
        var newReferences = Math.Min(Math.Max(manifestReferences, 1), limit);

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
                while (references.Count > limit)
                    references.RemoveAt(references.Count - 1);
            }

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

    // Copia para o novo embeddings.bin só os vetores que ficam. Falso se o arquivo não bate com o species.json.
    static bool TryWriteEmbeddings(string source, string target, IReadOnlyList<int> counts, int limit, int newReferences)
    {
        using var input = File.OpenRead(source);
        var header = new byte[HeaderBytes];
        if (input.Read(header, 0, HeaderBytes) != HeaderBytes)
            return false;

        if (System.Text.Encoding.ASCII.GetString(header, 0, 4) != Magic)
            return false;

        var speciesCount = BitConverter.ToInt32(header, 8);
        var dimension = BitConverter.ToInt32(header, 16);
        if (speciesCount != counts.Count || dimension < 1 || dimension > 4096)
            return false;

        long total = 0;
        foreach (var count in counts)
            total += count;

        var vectorBytes = dimension * (long)sizeof(float);
        if (input.Length != HeaderBytes + total * vectorBytes)
            return false;

        BitConverter.TryWriteBytes(header.AsSpan(ReferencesPerSpeciesOffset, sizeof(int)), newReferences);

        using var output = File.Create(target);
        output.Write(header, 0, HeaderBytes);

        var buffer = new byte[64 * 1024];
        long prefix = 0;
        foreach (var count in counts)
        {
            var keep = Math.Min(count, limit);
            input.Position = HeaderBytes + prefix * vectorBytes;
            CopyExactly(input, output, keep * vectorBytes, buffer);
            prefix += count;
        }

        return true;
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
