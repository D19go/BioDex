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

    // Opções para o usuário escolher: "Todos" (pack completo) e um item por grupo (Aves, Mamíferos...).
    // Grupos já instalados não são oferecidos; com o pack completo instalado, não há o que oferecer.
    // Release antiga sem pack completo: "Todos" baixa todos os arquivos dela.
    public IReadOnlyList<PackPreviewOffer> GroupOptions(IReadOnlySet<string>? installedGroups = null)
    {
        installedGroups ??= new HashSet<string>();
        if (installedGroups.Contains(PackGroups.All))
            return Array.Empty<PackPreviewOffer>();

        var options = new List<PackPreviewOffer>();
        var complete = Assets.Where(asset => asset.Group == PackGroups.All).ToList();
        var groups = Assets.Where(asset => asset.Group != PackGroups.All).ToList();

        if (complete.Count > 0)
            options.Add(new PackPreviewOffer(Tag, PackGroups.All, complete));
        else if (groups.Count > 1)
            options.Add(new PackPreviewOffer(Tag, PackGroups.All, groups.Where(asset => !installedGroups.Contains(asset.Group)).ToList()));

        foreach (var name in PackGroups.DisplayOrder.Where(group => group != PackGroups.All))
        {
            if (installedGroups.Contains(name))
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

            if (assets.Count > 0)
                return new PackPreviewOffer(tag, title, assets);
        }

        return null;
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
