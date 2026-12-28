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
    // Primeiro o catálogo (download comum); se ele não existir ou não tiver a região, a lista de releases da API.
    public static async Task<PackPreviewOffer?> FindAsync(string region, CancellationToken cancellationToken)
    {
        foreach (var url in new[] { PackPreviewCatalog.CatalogUrl, PackPreviewCatalog.ReleasesUrl })
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                var json = await Http.GetStringAsync(url, timeout.Token);
                var offer = PackPreviewCatalog.FindForRegion(json, region);
                if (offer is not null)
                    return offer;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Tenta a próxima fonte.
            }
        }

        return null;
    }

    // Todos os estados com pack pronto (um por estado). Vazio quando não foi possível consultar.
    public static async Task<IReadOnlyList<PackPreviewOffer>> ListRegionsAsync(CancellationToken cancellationToken)
    {
        foreach (var url in new[] { PackPreviewCatalog.CatalogUrl, PackPreviewCatalog.ReleasesUrl })
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                var json = await Http.GetStringAsync(url, timeout.Token);
                var offers = PackPreviewCatalog.ListRegions(json);
                if (offers.Count > 0)
                    return offers;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Tenta a próxima fonte.
            }
        }

        return Array.Empty<PackPreviewOffer>();
    }

    // Baixa um arquivo para o caminho informado, avisando o total já baixado. Se o arquivo parcial já existe
    // (download interrompido), continua de onde parou (Range); se o servidor não aceitar, recomeça.
    public static async Task DownloadAsync(PackPreviewAsset asset, string path, Action<long> onBytes, CancellationToken cancellationToken)
    {
        long existing = 0;
        try
        {
            if (File.Exists(path))
                existing = new FileInfo(path).Length;
        }
        catch
        {
            existing = 0;
        }

        // Já completo (ou maior que o esperado): recomeça se for maior, aproveita se for igual.
        if (asset.Size > 0 && existing == asset.Size)
        {
            onBytes(existing);
            return;
        }

        if (existing > 0 && asset.Size > 0 && existing > asset.Size)
            existing = 0;

        using var request = new HttpRequestMessage(HttpMethod.Get, asset.Url);
        if (existing > 0)
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(existing, null);

        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var resumed = existing > 0 && response.StatusCode == System.Net.HttpStatusCode.PartialContent;
        if (existing > 0 && response.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // O arquivo parcial não serve mais: apaga e baixa do começo.
            try { File.Delete(path); } catch { /* recomeça por cima */ }
            existing = 0;
            using var again = await Http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            again.EnsureSuccessStatusCode();
            await CopyAsync(again, path, false, 0, onBytes, cancellationToken);
            return;
        }

        response.EnsureSuccessStatusCode();
        await CopyAsync(response, path, resumed, resumed ? existing : 0, onBytes, cancellationToken);
    }

    static async Task CopyAsync(HttpResponseMessage response, string path, bool append, long startAt, Action<long> onBytes, CancellationToken cancellationToken)
    {
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var output = new FileStream(path, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None);
        var buffer = new byte[128 * 1024];
        var total = startAt;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            total += read;
            onBytes(total);
        }
    }
}
