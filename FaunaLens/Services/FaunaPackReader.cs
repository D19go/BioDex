using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FaunaLens.Models;

namespace FaunaLens.Services;

public sealed class FaunaPackReader
{
    const string Magic = "FLPK";

    // 1: todas as espécies têm a mesma quantidade de imagens. 2: cada espécie tem a sua (pack parcial ou ampliado).
    const int MaxFormatVersion = 2;
    const int ExpectedDimension = 512;
    const long MaxExtractedBytes = 512L * 1024 * 1024;
    const int MaxSpecies = 5000;
    const int MaxReferencesPerSpecies = 200;

    static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public async Task<FaunaPackData> InstallAsync(string sourcePath, string destinationDirectory, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(sourcePath)) throw new FileNotFoundException("FaunaPack não encontrado.", sourcePath);
        Directory.CreateDirectory(destinationDirectory);
        var temporaryDirectory = destinationDirectory + ".installing";
        if (Directory.Exists(temporaryDirectory)) Directory.Delete(temporaryDirectory, true);
        Directory.CreateDirectory(temporaryDirectory);

        try
        {
            await Task.Run(() =>
            {
                // Imagens além do limite nem chegam a ser gravadas; depois, species.json, embeddings.bin e manifest
                // são ajustados para as imagens que ficaram.
                ExtractAndValidate(sourcePath, temporaryDirectory, PackGrowthPolicy.MaxImagesPerSpecies, cancellationToken);
                FaunaPackTrimmer.Trim(temporaryDirectory, PackGrowthPolicy.MaxImagesPerSpecies);
            }, cancellationToken);
            var manifest = await ReadJsonAsync<FaunaPackManifest>(Path.Combine(temporaryDirectory, "manifest.json"), cancellationToken);
            ValidateManifest(manifest);
            var finalDirectory = Path.Combine(destinationDirectory, SanitizePackId(manifest.PackId));
            if (Directory.Exists(finalDirectory)) Directory.Delete(finalDirectory, true);
            Directory.Move(temporaryDirectory, finalDirectory);
            return await LoadInstalledAsync(finalDirectory, cancellationToken);
        }
        catch
        {
            if (Directory.Exists(temporaryDirectory)) Directory.Delete(temporaryDirectory, true);
            throw;
        }
    }

    public async Task<FaunaPackData> LoadInstalledAsync(string packDirectory, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(packDirectory)) throw new DirectoryNotFoundException("Pasta do FaunaPack não encontrada.");
        var manifest = await ReadJsonAsync<FaunaPackManifest>(Path.Combine(packDirectory, "manifest.json"), cancellationToken);
        ValidateManifest(manifest);
        var entries = await ReadJsonAsync<List<FaunaPackSpeciesEntry>>(Path.Combine(packDirectory, "species.json"), cancellationToken)
            ?? throw new InvalidDataException("species.json está vazio ou inválido.");

        if (entries.Count == 0) throw new InvalidDataException("O FaunaPack não possui espécies.");

        // Pacotes gerados por versões antigas do Builder não gravavam a contagem no manifesto.
        if (manifest.SpeciesCount == 0) manifest.SpeciesCount = entries.Count;
        if (manifest.SpeciesCount < 1 || manifest.SpeciesCount > MaxSpecies) throw new InvalidDataException("A quantidade de espécies do pack não é suportada.");
        if (entries.Count != manifest.SpeciesCount) throw new InvalidDataException("A quantidade de espécies não coincide com o manifesto.");

        foreach (var entry in entries)
        {
            if (entry.Species is null || string.IsNullOrWhiteSpace(entry.Species.Id))
                throw new InvalidDataException("Uma espécie do FaunaPack possui ID inválido.");
            if (entry.References.Count < 1 || entry.References.Count > MaxReferencesPerSpecies)
                throw new InvalidDataException($"A espécie '{entry.Species.CommonName}' tem {entry.References.Count} imagens; o limite é de 1 a {MaxReferencesPerSpecies}.");
            if (manifest.FormatVersion == 1 && entry.References.Count != manifest.ReferencesPerSpecies)
                throw new InvalidDataException($"A espécie '{entry.Species.CommonName}' possui {entry.References.Count} referências; o manifesto informa {manifest.ReferencesPerSpecies}.");

            foreach (var reference in entry.References)
            {
                if (string.IsNullOrWhiteSpace(reference.File)) throw new InvalidDataException("Uma referência não possui arquivo.");
                var relative = reference.File.Replace('\\', '/').TrimStart('/');
                if (relative.Contains("../", StringComparison.Ordinal) || relative.Equals("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
                    throw new InvalidDataException("O FaunaPack contém uma referência de arquivo inválida.");
                var imagePath = Path.GetFullPath(Path.Combine(packDirectory, relative));
                var root = Path.GetFullPath(packDirectory) + Path.DirectorySeparatorChar;
                if (!imagePath.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(imagePath))
                    throw new InvalidDataException($"Imagem de referência não encontrada: {reference.File}");
            }
        }

        var counts = entries.Select(entry => entry.References.Count).ToList();
        var embeddingPath = Path.Combine(packDirectory, manifest.EmbeddingFile);
        var referencesPerSpecies = manifest.ReferencesPerSpecies;

        // Só a média de cada espécie fica na memória. O vetor de cada imagem não é guardado: a identificação
        // só usa a média, e guardar todos custava RAM proporcional à quantidade de imagens do pack.
        // A leitura roda em segundo plano, mesmo que quem chamou esteja na thread de interface.
        var means = await Task.Run(() =>
        {
            var sums = counts.Select(_ => new float[ExpectedDimension]).ToArray();
            ForEachVector(embeddingPath, counts, referencesPerSpecies, cancellationToken, (speciesIndex, vector) =>
            {
                var sum = sums[speciesIndex];
                var count = counts[speciesIndex];
                for (var i = 0; i < ExpectedDimension; i++) sum[i] += vector[i] / count;
            });
            foreach (var sum in sums) Normalize(sum);
            return sums;
        }, cancellationToken);

        for (var i = 0; i < entries.Count; i++)
        {
            entries[i].Species.Embedding = means[i];
            entries[i].Species.ReferenceCount = counts[i];
            entries[i].Species.ImagePaths = entries[i].References
                .Select(reference => Path.Combine(packDirectory, reference.File))
                .Where(File.Exists)
                .ToList();
        }

        return new FaunaPackData(manifest, entries, packDirectory);
    }

    // Leitura para a tela de propriedades: mostra o que o pack tem, mesmo que faltem imagens ou embeddings.
    // Não valida as imagens nem o embedding.bin; espécies sem imagem aparecem com zero imagens.
    public async Task<FaunaPackData> LoadForInspectionAsync(string packDirectory, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(packDirectory)) throw new DirectoryNotFoundException("Pasta do FaunaPack não encontrada.");
        var manifest = await ReadJsonAsync<FaunaPackManifest>(Path.Combine(packDirectory, "manifest.json"), cancellationToken);
        var entries = await ReadJsonAsync<List<FaunaPackSpeciesEntry>>(Path.Combine(packDirectory, "species.json"), cancellationToken)
            ?? new List<FaunaPackSpeciesEntry>();

        if (manifest.SpeciesCount == 0) manifest.SpeciesCount = entries.Count;

        var root = Path.GetFullPath(packDirectory) + Path.DirectorySeparatorChar;
        foreach (var entry in entries)
        {
            entry.Species.ImagePaths = entry.References
                .Where(reference => !string.IsNullOrWhiteSpace(reference.File))
                .Select(reference => Path.GetFullPath(Path.Combine(packDirectory, reference.File.Replace('\\', '/').TrimStart('/'))))
                .Where(path => path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(path))
                .ToList();
        }

        return new FaunaPackData(manifest, entries, packDirectory);
    }

    // Vetor de cada imagem (já normalizado), na ordem de species.json. Permite ampliar um pack
    // reaproveitando os embeddings que ele já tem, sem recalculá-los.
    public async Task<List<List<float[]>>> ReadReferenceEmbeddingsAsync(FaunaPackData data, CancellationToken cancellationToken = default)
    {
        var counts = data.Entries.Select(entry => entry.References.Count).ToList();
        var path = Path.Combine(data.DirectoryPath, data.Manifest.EmbeddingFile);
        var referencesPerSpecies = data.Manifest.ReferencesPerSpecies;
        return await Task.Run(() =>
        {
            var output = counts.Select(count => new List<float[]>(count)).ToList();
            ForEachVector(path, counts, referencesPerSpecies, cancellationToken,
                (speciesIndex, vector) => output[speciesIndex].Add((float[])vector.Clone()));
            return output;
        }, cancellationToken);
    }

    // Imagens que passam do limite por espécie, segundo o species.json do zip. Vazio se o arquivo não puder ser lido:
    // aí a validação normal do pack reporta o problema.
    static HashSet<string> FindExcessImages(ZipArchive archive, int limit)
    {
        var entry = archive.Entries.FirstOrDefault(item =>
            string.Equals(FaunaPackTrimmer.NormalizeRelative(item.FullName), "species.json", StringComparison.OrdinalIgnoreCase));
        if (entry is null || entry.Length > 64L * 1024 * 1024)
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var stream = entry.Open();
            return JsonNode.Parse(stream) is JsonArray species
                ? FaunaPackTrimmer.FindExcessFiles(species, limit)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    static void ExtractAndValidate(string sourcePath, string destinationDirectory, int imageLimit, CancellationToken cancellationToken)
    {
        using var archive = ZipFile.OpenRead(sourcePath);
        var excess = FindExcessImages(archive, imageLimit);
        long extractedBytes = 0;
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(entry.FullName)) continue;
            var relative = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (relative.Contains("../", StringComparison.Ordinal) || relative.Equals("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
                throw new InvalidDataException("O FaunaPack contém um caminho de arquivo inválido.");
            if (excess.Contains(relative)) continue;
            if (entry.Length > MaxExtractedBytes || extractedBytes > MaxExtractedBytes - entry.Length)
                throw new InvalidDataException("O FaunaPack excede o limite de armazenamento permitido.");
            var target = Path.GetFullPath(Path.Combine(destinationDirectory, relative));
            var root = Path.GetFullPath(destinationDirectory) + Path.DirectorySeparatorChar;
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("O FaunaPack contém um caminho fora da pasta de instalação.");
            if (string.IsNullOrEmpty(entry.Name)) { Directory.CreateDirectory(target); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = entry.Open();
            using var output = File.Create(target);
            input.CopyTo(output);
            extractedBytes += entry.Length;
        }
    }

    static async Task<T> ReadJsonAsync<T>(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) throw new InvalidDataException($"Arquivo obrigatório não encontrado: {Path.GetFileName(path)}.");
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken)
            ?? throw new InvalidDataException($"Arquivo JSON inválido: {Path.GetFileName(path)}.");
    }

    // Percorre os vetores do embeddings.bin, já normalizados, na ordem do species.json. counts[i] é a quantidade
    // de imagens da espécie i. O mesmo array é reaproveitado a cada chamada: quem precisar guardar o vetor deve copiá-lo.
    // Lê em blocos (um vetor por leitura) em vez de float por float, e não mantém o arquivo inteiro na memória.
    static void ForEachVector(string path, IReadOnlyList<int> counts, int referencesPerSpecies, CancellationToken cancellationToken, Action<int, float[]> onVector)
    {
        if (!File.Exists(path)) throw new InvalidDataException("embeddings.bin não encontrado.");

        long expectedVectors = 0;
        foreach (var count in counts) expectedVectors = checked(expectedVectors + count);
        var expectedBytes = checked(4L + sizeof(int) * 4L + expectedVectors * ExpectedDimension * sizeof(float));
        var actualBytes = new FileInfo(path).Length;
        if (actualBytes != expectedBytes) throw new InvalidDataException($"embeddings.bin possui tamanho incompatível. Esperado: {expectedBytes} bytes; recebido: {actualBytes}.");

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        var header = new byte[4 + sizeof(int) * 4];
        stream.ReadExactly(header, 0, header.Length);
        var magic = Encoding.ASCII.GetString(header, 0, 4);
        var version = BitConverter.ToInt32(header, 4);
        var fileSpeciesCount = BitConverter.ToInt32(header, 8);
        var fileReferences = BitConverter.ToInt32(header, 12);
        var fileDimension = BitConverter.ToInt32(header, 16);
        if (magic != Magic) throw new InvalidDataException("embeddings.bin não é um FaunaPack válido.");
        if (version is < 1 or > MaxFormatVersion) throw new InvalidDataException($"Versão de FaunaPack não suportada: {version}.");
        if (fileSpeciesCount != counts.Count) throw new InvalidDataException("A quantidade de espécies não coincide com species.json.");
        if (fileReferences != referencesPerSpecies) throw new InvalidDataException("A quantidade de referências não coincide com o manifesto.");
        if (fileDimension != ExpectedDimension) throw new InvalidDataException("A dimensão dos embeddings não é compatível com BioCLIP v1.");

        var bytes = new byte[ExpectedDimension * sizeof(float)];
        var vector = new float[ExpectedDimension];
        for (var speciesIndex = 0; speciesIndex < counts.Count; speciesIndex++)
        {
            for (var referenceIndex = 0; referenceIndex < counts[speciesIndex]; referenceIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                stream.ReadExactly(bytes, 0, bytes.Length);
                Buffer.BlockCopy(bytes, 0, vector, 0, bytes.Length);
                Normalize(vector);
                onVector(speciesIndex, vector);
            }
        }
    }

    static void ValidateManifest(FaunaPackManifest manifest)
    {
        if (manifest.FormatVersion is < 1 or > MaxFormatVersion) throw new InvalidDataException($"Versão de FaunaPack não suportada: {manifest.FormatVersion}.");
        if (manifest.EmbeddingDimension != ExpectedDimension) throw new InvalidDataException("O FaunaPack não usa embeddings BioCLIP v1 de 512 dimensões.");
        if (manifest.ReferencesPerSpecies < 1 || manifest.ReferencesPerSpecies > MaxReferencesPerSpecies) throw new InvalidDataException("A quantidade de referências por espécie não é suportada.");
        if (!string.Equals(manifest.EmbeddingFile, "embeddings.bin", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Arquivo de embeddings não suportado pelo formato atual.");
        if (!string.Equals(manifest.ImageFolder, "images", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Pasta de imagens não suportada pelo formato atual.");
        if (!manifest.EmbeddingModel.Contains("BioCLIP", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("O modelo de embeddings do pack não é compatível com este Biodex.");
    }

    static string SanitizePackId(string value)
    {
        var chars = value.Where(char.IsLetterOrDigit).ToArray();
        if (chars.Length == 0) throw new InvalidDataException("PackId inválido.");
        return new string(chars);
    }

    static void Normalize(float[] vector)
    {
        double sum = 0;
        foreach (var value in vector) sum += value * value;
        var norm = Math.Sqrt(sum);
        if (norm == 0) return;
        for (var i = 0; i < vector.Length; i++) vector[i] = (float)(vector[i] / norm);
    }
}
