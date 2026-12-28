using System.Text.Json;

namespace FaunaLens.Services;

// Um arquivo .faunapack de uma prévia publicada.
public sealed record PackPreviewAsset(string Name, string Url, long Size)
{
    // "Todos" (pack completo) ou o grupo do arquivo: Aves, Mamíferos, Répteis, Anfíbios.
    public string Group => PackGroups.OfAssetName(Name);
}

// Prévia de uma região: os packs já prontos (um por classe de animais) publicados em uma release do GitHub.
public sealed record PackPreviewOffer(string Tag, string Title, IReadOnlyList<PackPreviewAsset> Assets)
{
    public long TotalBytes => Assets.Sum(asset => asset.Size);

    // "FaunaPacks São Paulo (100%)" -> "São Paulo".
    public string Region => PackPreviewCatalog.RegionOf(Title);

    // Opções para o usuário escolher: "Todos" (pack completo) e um item por grupo (Aves, Mamíferos...).
    // Grupos já instalados não são oferecidos; com o pack completo instalado, só os grupos fora dele (insetos, aracnídeos).
    // Release antiga sem pack completo: "Todos" baixa todos os arquivos dela.
    public IReadOnlyList<PackPreviewOffer> GroupOptions(IReadOnlySet<string>? installedGroups = null)
    {
        installedGroups ??= new HashSet<string>();
        var completeInstalled = installedGroups.Contains(PackGroups.All);

        var options = new List<PackPreviewOffer>();
        var complete = Assets.Where(asset => asset.Group == PackGroups.All).ToList();
        var groups = Assets.Where(asset => asset.Group != PackGroups.All).ToList();

        // Release antiga sem pack completo: "Todos" junta os grupos dos vertebrados (insetos e aracnídeos ficam à parte).
        var inAll = groups.Where(asset => !PackGroups.IsOutsideAll(asset.Group) && !installedGroups.Contains(asset.Group)).ToList();
        if (!completeInstalled)
        {
            if (complete.Count > 0)
                options.Add(new PackPreviewOffer(Tag, PackGroups.All, complete));
            else if (groups.Count(asset => !PackGroups.IsOutsideAll(asset.Group)) > 1)
                options.Add(new PackPreviewOffer(Tag, PackGroups.All, inAll));
        }

        foreach (var name in PackGroups.DisplayOrder.Where(group => group != PackGroups.All))
        {
            if (installedGroups.Contains(name))
                continue;

            // Com o pack completo instalado, só faltam os grupos que ele não inclui (insetos e aracnídeos).
            if (completeInstalled && !PackGroups.IsOutsideAll(name))
                continue;

            var assets = groups.Where(asset => asset.Group == name).ToList();
            if (assets.Count > 0)
                options.Add(new PackPreviewOffer(Tag, name, assets));
        }

        return options.Where(option => option.Assets.Count > 0).ToList();
    }
}

// Procura, nas releases do repositório, os packs prontos de uma região. Sem dependências do Android, para ser testado.
// As releases "packs-<execução>" são criadas pelo gerador de packs com o título "FaunaPacks <região> (<percentual>%)".
public static class PackPreviewCatalog
{
    // Catálogo publicado pelo gerador (download comum, sem limite de API). A API de releases fica como segunda opção.
    public const string CatalogUrl = "https://github.com/D19go/BioDex/releases/download/catalogo-packs/catalogo.json";
    public const string ReleasesUrl = "https://api.github.com/repos/D19go/BioDex/releases?per_page=100";
    const string TagPrefix = "packs-";
    const string TitlePrefix = "FaunaPacks ";

    // A primeira release (a mais recente, na ordem do GitHub) da região que tenha ao menos um pack.
    public static PackPreviewOffer? FindForRegion(string releasesJson, string region)
    {
        if (string.IsNullOrWhiteSpace(releasesJson) || string.IsNullOrWhiteSpace(region))
            return null;

        using var document = JsonDocument.Parse(releasesJson);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (Flag(release, "draft") || Flag(release, "prerelease"))
                continue;

            var tag = Text(release, "tag_name");
            var title = Text(release, "name");
            if (!tag.StartsWith(TagPrefix, StringComparison.Ordinal) || !title.StartsWith(TitlePrefix, StringComparison.Ordinal))
                continue;

            if (!BrazilRegions.Same(RegionOf(title), region))
                continue;

            var offer = ParseOffer(release, tag, title);
            if (offer is not null)
                return offer;
        }

        return null;
    }

    // Uma oferta por região (a release mais recente de cada uma, na ordem do catálogo), em ordem alfabética.
    // Serve para o usuário escolher baixar o pack de outro estado.
    public static IReadOnlyList<PackPreviewOffer> ListRegions(string releasesJson)
    {
        var offers = new List<(string Region, PackPreviewOffer Offer)>();
        if (string.IsNullOrWhiteSpace(releasesJson))
            return Array.Empty<PackPreviewOffer>();

        using var document = JsonDocument.Parse(releasesJson);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            return Array.Empty<PackPreviewOffer>();

        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (Flag(release, "draft") || Flag(release, "prerelease"))
                continue;

            var tag = Text(release, "tag_name");
            var title = Text(release, "name");
            if (!tag.StartsWith(TagPrefix, StringComparison.Ordinal) || !title.StartsWith(TitlePrefix, StringComparison.Ordinal))
                continue;

            var region = RegionOf(title);
            if (region.Length == 0 || offers.Any(known => BrazilRegions.Same(known.Region, region)))
                continue;

            var offer = ParseOffer(release, tag, title);
            if (offer is not null)
                offers.Add((region, offer));
        }

        return offers
            .OrderBy(item => item.Region, StringComparer.Create(new System.Globalization.CultureInfo("pt-BR"), true))
            .Select(item => item.Offer)
            .ToList();
    }

    static PackPreviewOffer? ParseOffer(JsonElement release, string tag, string title)
    {
        var assets = new List<PackPreviewAsset>();
        if (release.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in list.EnumerateArray())
            {
                var name = Text(asset, "name");
                var url = Text(asset, "browser_download_url");
                if (!name.EndsWith(".faunapack", StringComparison.OrdinalIgnoreCase) || !url.StartsWith("https://", StringComparison.Ordinal))
                    continue;

                var size = asset.TryGetProperty("size", out var sizeElement) && sizeElement.TryGetInt64(out var value) ? value : 0;
                assets.Add(new PackPreviewAsset(name, url, size));
            }
        }

        return assets.Count > 0 ? new PackPreviewOffer(tag, title, assets) : null;
    }

    // "FaunaPacks São Paulo (100%)" -> "São Paulo".
    public static string RegionOf(string title)
    {
        var text = title.StartsWith(TitlePrefix, StringComparison.Ordinal) ? title[TitlePrefix.Length..] : title;
        var open = text.LastIndexOf(" (", StringComparison.Ordinal);
        return (open >= 0 ? text[..open] : text).Trim();
    }

    static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    static bool Flag(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
