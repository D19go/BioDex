namespace FaunaLens.Services;

// Procura e baixa a prévia de uma região (packs prontos publicados no GitHub).
public static class PackPreviewDownloader
{
    static readonly HttpClient Http = CreateClient();

    static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Biodex-Android");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    // Null quando não há prévia da região ou quando não foi possível consultar (sem internet, limite da API...).
    public static async Task<PackPreviewOffer?> FindAsync(string region, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var json = await Http.GetStringAsync(PackPreviewCatalog.ReleasesUrl, timeout.Token);
            return PackPreviewCatalog.FindForRegion(json, region);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    // Baixa um arquivo para o caminho informado, avisando o total já baixado.
    public static async Task DownloadAsync(PackPreviewAsset asset, string path, Action<long> onBytes, CancellationToken cancellationToken)
    {
        using var response = await Http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        var buffer = new byte[128 * 1024];
        long total = 0;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            total += read;
            onBytes(total);
        }
    }
}
