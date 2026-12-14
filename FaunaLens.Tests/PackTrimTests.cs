using System.IO.Compression;
using FaunaLens.Services;
using FaunaPackBuilder;
using Xunit;

namespace FaunaLens.Tests;

// Limite de imagens por animal: o pack é reduzido na importação (e nos packs já instalados) de forma
// determinística, sem deixar arquivos excedentes e com species.json, embeddings.bin e manifest coerentes.
public sealed class PackTrimTests : IDisposable
{
    const int Limit = PackGrowthPolicy.MaxStoredImagesPerSpecies;
    readonly string directory = Path.Combine(Path.GetTempPath(), "faunalens-trim-" + Guid.NewGuid().ToString("N"));

    public PackTrimTests() => Directory.CreateDirectory(directory);

    public void Dispose()
    {
        try { Directory.Delete(directory, true); } catch { /* limpeza best-effort */ }
    }

    static float[] RandomUnitVector(Random random)
    {
        var vector = new float[512];
        for (var i = 0; i < vector.Length; i++) vector[i] = (float)(random.NextDouble() * 2 - 1);
        var norm = Math.Sqrt(vector.Sum(x => (double)x * x));
        for (var i = 0; i < vector.Length; i++) vector[i] = (float)(vector[i] / norm);
        return vector;
    }

    static PackSpecies Species(string id, int images, Random random, string work)
    {
        var item = new PackSpecies
        {
            Species = new SpeciesInput { Id = id, CommonName = "Nome " + id, ScientificName = "Genus " + id, GbifTaxonKey = 1 }
        };

        var folder = Path.Combine(work, "references", id);
        Directory.CreateDirectory(folder);
        for (var r = 1; r <= images; r++)
        {
            File.WriteAllBytes(Path.Combine(folder, $"{r}.jpg"), new byte[6000 + r]);
            item.References.Add(new ReferenceImageInfo
            {
                Index = r,
                File = $"images/{id}/{r}.jpg",
                GbifId = r,
                SourceUrl = $"https://example.org/{id}/{r}.jpg",
                License = "CC0"
            });
            item.Embeddings.Add(RandomUnitVector(random));
        }

        return item;
    }

    // Pack no formato antigo: várias imagens por espécie, escrito pelo mesmo código que gera os packs.
    string WriteBigPack(string name, int imagesPerSpecies, out List<PackSpecies> species)
    {
        var work = Path.Combine(directory, "work-" + name);
        var random = new Random(21);
        species = new List<PackSpecies> { Species("a", imagesPerSpecies, random, work), Species("b", imagesPerSpecies, random, work) };
        var path = Path.Combine(directory, name + ".faunapack");
        PackWriter.Write(path, name, species, work, name + "20261213");
        return path;
    }

    static int ImageFiles(string packDirectory) =>
        Directory.Exists(Path.Combine(packDirectory, "images"))
            ? Directory.GetFiles(Path.Combine(packDirectory, "images"), "*.jpg", SearchOption.AllDirectories).Length
            : 0;

    static float[] MeanOf(IEnumerable<float[]> vectors)
    {
        var list = vectors.ToList();
        var mean = new float[512];
        foreach (var vector in list)
            for (var i = 0; i < 512; i++) mean[i] += vector[i] / list.Count;
        var norm = (float)Math.Sqrt(mean.Sum(x => x * x));
        for (var i = 0; i < 512; i++) mean[i] /= norm;
        return mean;
    }

    static float Cosine(float[] a, float[] b) => a.Zip(b).Sum(pair => pair.First * pair.Second);

    [Fact]
    public async Task ImportKeepsTheFirstFiveImagesOfEachSpecies()
    {
        var path = WriteBigPack("grande", 12, out var original);

        var pack = await new FaunaPackReader().InstallAsync(path, Path.Combine(directory, "installed"));

        Assert.Equal(Limit, pack.Manifest.ReferencesPerSpecies);
        Assert.All(pack.Entries, entry => Assert.Equal(Limit, entry.References.Count));
        // Ficam as primeiras na ordem do pack, sem sorteio.
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, pack.Entries[0].References.Select(reference => reference.Index).ToArray());
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, pack.Entries[1].References.Select(reference => reference.Index).ToArray());

        // Nenhuma imagem excedente fica no aparelho: nem a extração chegou a gravá-las.
        Assert.Equal(Limit * 2, ImageFiles(pack.DirectoryPath));
        Assert.False(File.Exists(Path.Combine(pack.DirectoryPath, "images", "a", "6.jpg")));
        Assert.All(pack.Entries.SelectMany(entry => entry.Species.ImagePaths), image => Assert.True(File.Exists(image)));

        // embeddings.bin: cabeçalho de 20 bytes + por espécie 5 vetores das fotos guardadas e 1 vetor somado das removidas.
        var embeddings = new FileInfo(Path.Combine(pack.DirectoryPath, "embeddings.bin"));
        Assert.Equal(20L + 2 * (Limit + 1) * 512 * sizeof(float), embeddings.Length);
        Assert.Equal(3, pack.Manifest.FormatVersion);
        Assert.All(pack.Entries, entry => Assert.Equal(7, entry.ExtraSamples));
        Assert.Equal(new long[] { 6, 7, 8, 9, 10, 11, 12 }, pack.Entries[0].ExtraGbifIds!.ToArray());

        // Os vetores que ficaram são os mesmos das 5 primeiras imagens.
        var vectors = await new FaunaPackReader().ReadReferenceEmbeddingsAsync(pack);
        for (var s = 0; s < 2; s++)
        {
            Assert.Equal(Limit, vectors[s].Count);
            for (var r = 0; r < Limit; r++)
                Assert.True(Cosine(original[s].Embeddings[r], vectors[s][r]) > 0.999f);
        }
    }

    [Fact]
    public async Task ImportIsDeterministic()
    {
        var path = WriteBigPack("repetido", 9, out _);

        var first = await new FaunaPackReader().InstallAsync(path, Path.Combine(directory, "installed-1"));
        var second = await new FaunaPackReader().InstallAsync(path, Path.Combine(directory, "installed-2"));

        static string[] Files(string root) => Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(root, file).Replace('\\', '/')).OrderBy(x => x, StringComparer.Ordinal).ToArray();

        Assert.Equal(Files(first.DirectoryPath), Files(second.DirectoryPath));
        Assert.Equal(
            first.Entries.SelectMany(entry => entry.References.Select(reference => reference.File)),
            second.Entries.SelectMany(entry => entry.References.Select(reference => reference.File)));
        Assert.Equal(
            File.ReadAllBytes(Path.Combine(first.DirectoryPath, "embeddings.bin")),
            File.ReadAllBytes(Path.Combine(second.DirectoryPath, "embeddings.bin")));
    }

    [Fact]
    public async Task PackAlreadyWithinTheLimitIsNotChanged()
    {
        var path = WriteBigPack("pequeno", 3, out _);

        var pack = await new FaunaPackReader().InstallAsync(path, Path.Combine(directory, "installed"));

        Assert.Equal(3, pack.Manifest.ReferencesPerSpecies);
        Assert.All(pack.Entries, entry => Assert.Equal(3, entry.References.Count));
        Assert.Equal(6, ImageFiles(pack.DirectoryPath));

        var before = File.ReadAllBytes(Path.Combine(pack.DirectoryPath, "species.json"));
        var result = FaunaPackTrimmer.Trim(pack.DirectoryPath, Limit);
        Assert.Equal(PackTrimResult.None, result);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(pack.DirectoryPath, "species.json")));
    }

    [Fact]
    public async Task InstalledLegacyPackIsReducedInPlace()
    {
        var path = WriteBigPack("legado", 12, out var original);

        // Pack instalado por uma versão antiga: tudo extraído, com 12 imagens por espécie.
        var legacy = Path.Combine(directory, "legacy");
        ZipFile.ExtractToDirectory(path, legacy);
        Assert.Equal(24, ImageFiles(legacy));

        var result = FaunaPackTrimmer.Trim(legacy, Limit);

        Assert.Equal(14, result.RemovedImages);
        Assert.True(result.FreedBytes > 14 * 6000);
        Assert.Equal(Limit * 2, ImageFiles(legacy));

        var pack = await new FaunaPackReader().LoadInstalledAsync(legacy);
        Assert.Equal(Limit, pack.Manifest.ReferencesPerSpecies);
        Assert.All(pack.Entries, entry => Assert.Equal(Limit, entry.References.Count));

        // Rodar de novo não faz mais nada.
        Assert.Equal(PackTrimResult.None, FaunaPackTrimmer.Trim(legacy, Limit));
        Assert.Empty(Directory.GetFiles(legacy, "*.trim", SearchOption.AllDirectories));

        // O embedding médio de cada espécie continua sendo o de TODAS as imagens originais, inclusive as removidas.
        for (var s = 0; s < 2; s++)
        {
            var mean = MeanOf(original[s].Embeddings);
            Assert.True(Cosine(mean, pack.Entries[s].Species.Embedding) > 0.9999f);
            Assert.Equal(12, pack.Entries[s].Species.ReferenceCount);
        }

        // Rodar o corte de novo (já em formato 3, dentro do limite) não muda nada.
        var vectors = await new FaunaPackReader().ReadSpeciesVectorsAsync(pack);
        Assert.All(vectors, item => Assert.Equal(Limit, item.Stored.Count));
        Assert.All(vectors, item => Assert.Equal(7, item.ExtraSamples));
    }

    [Fact]
    public void CorruptEmbeddingsAreLeftAloneForTheReaderToReport()
    {
        var path = WriteBigPack("corrompido", 8, out _);
        var folder = Path.Combine(directory, "corrompido");
        ZipFile.ExtractToDirectory(path, folder);

        var embeddings = Path.Combine(folder, "embeddings.bin");
        File.WriteAllBytes(embeddings, File.ReadAllBytes(embeddings).Take(5000).ToArray());
        var speciesBefore = File.ReadAllBytes(Path.Combine(folder, "species.json"));

        var result = FaunaPackTrimmer.Trim(folder, Limit);

        Assert.Equal(PackTrimResult.None, result);
        Assert.Equal(16, ImageFiles(folder));
        Assert.Equal(speciesBefore, File.ReadAllBytes(Path.Combine(folder, "species.json")));
    }

    [Fact]
    public async Task SpeciesMeanIsTheNormalizedAverageOfItsImages()
    {
        var path = WriteBigPack("media", 3, out var original);

        var pack = await new FaunaPackReader().InstallAsync(path, Path.Combine(directory, "installed"));

        var mean = new float[512];
        foreach (var vector in original[0].Embeddings)
            for (var i = 0; i < 512; i++) mean[i] += vector[i] / 3;
        var norm = (float)Math.Sqrt(mean.Sum(x => x * x));
        for (var i = 0; i < 512; i++) mean[i] /= norm;

        Assert.True(Cosine(mean, pack.Entries[0].Species.Embedding) > 0.999f);
        Assert.Equal(3, pack.Entries[0].Species.ReferenceCount);
        // O vetor de cada imagem não fica na memória: só a média da espécie é usada na identificação.
        Assert.Empty(pack.Entries[0].Species.ReferenceEmbeddings);
    }

    // Pack já com fotos só de embedding (formato 3): escreve, lê, calcula a média e reaproveita os vetores.
    [Fact]
    public async Task PackWithEmbeddingOnlyImagesRoundTrips()
    {
        var work = Path.Combine(directory, "work-extras");
        var random = new Random(5);
        var item = Species("a", 5, random, work);
        var extras = Enumerable.Range(0, 8).Select(_ => RandomUnitVector(random)).ToList();
        for (var i = 0; i < extras.Count; i++) item.AddExtra(extras[i], 100 + i);
        Assert.Equal(13, item.SampleCount);

        var path = Path.Combine(directory, "extras.faunapack");
        PackWriter.Write(path, "extras", new List<PackSpecies> { item }, work, "extras20261213");

        var pack = await new FaunaPackReader().InstallAsync(path, Path.Combine(directory, "installed"));

        Assert.Equal(3, pack.Manifest.FormatVersion);
        Assert.Equal(5, pack.Entries[0].References.Count);
        Assert.Equal(8, pack.Entries[0].ExtraSamples);
        Assert.Equal(13, pack.Entries[0].Species.ReferenceCount);
        Assert.Equal(5, ImageFiles(pack.DirectoryPath));

        var all = item.Embeddings.Concat(extras);
        Assert.True(Cosine(MeanOf(all), pack.Entries[0].Species.Embedding) > 0.9999f);

        var vectors = await new FaunaPackReader().ReadSpeciesVectorsAsync(pack);
        Assert.Equal(5, vectors[0].Stored.Count);
        Assert.Equal(8, vectors[0].ExtraSamples);
        Assert.NotNull(vectors[0].ExtraSum);
        Assert.Equal(new long[] { 100, 101, 102, 103, 104, 105, 106, 107 }, pack.Entries[0].ExtraGbifIds!.ToArray());
    }

    [Fact]
    public void ExcessFilesFollowTheOrderOfTheSpeciesFile()
    {
        var species = System.Text.Json.Nodes.JsonNode.Parse(
            "[{\"Species\":{\"Id\":\"a\"},\"References\":[{\"File\":\"images/a/1.jpg\"},{\"File\":\"images\\\\a\\\\2.jpg\"},{\"File\":\"images/a/3.jpg\"}]}]")!
            .AsArray();

        var excess = FaunaPackTrimmer.FindExcessFiles(species, 2);

        Assert.Equal(new[] { "images/a/3.jpg" }, excess.ToArray());
    }
}
