using System.Text.Json;

namespace FaunaLens.Services;

// Grupos de animais dos packs publicados: um pack completo ("Todos") e um pack por grupo.
// Sem dependências do Android, para os testes.
public static class PackGroups
{
    public const string All = "Todos";

    // Ordem de exibição na escolha do usuário.
    public static readonly string[] DisplayOrder = { All, "Aves", "Mamíferos", "Répteis", "Anfíbios", "Insetos", "Aracnídeos" };

    // Grupos que ficam fora do pack completo ("Todos" = vertebrados): são muitas espécies, então são baixados à parte.
    public static readonly string[] OutsideAll = { "Insetos", "Aracnídeos" };

    public static bool IsOutsideAll(string group) => OutsideAll.Contains(group);

    // Texto do pack completo nas escolhas do usuário.
    public static string Label(string group) => group == All ? "TODOS (vertebrados)" : group.ToUpperInvariant();

    static readonly (string Prefix, string Group)[] ClassNames =
    {
        ("Aves", "Aves"), ("Mammalia", "Mamíferos"), ("Reptilia", "Répteis"), ("Amphibia", "Anfíbios"),
        ("Insecta", "Insetos"), ("Arachnida", "Aracnídeos")
    };

    // "Aves-Sao-Paulo-.faunapack" -> Aves; "FaunaPack-Sao-Paulo.faunapack" (ou qualquer outro nome) -> Todos.
    public static string OfAssetName(string assetName)
    {
        foreach (var (prefix, group) in ClassNames)
        {
            if (assetName.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase))
                return group;
        }

        return All;
    }

    // Nome do pack instalado: "Aves - São Paulo" -> (Aves, São Paulo); "São Paulo" -> (Todos, São Paulo).
    public static (string Group, string Region) OfPackName(string packName)
    {
        var name = (packName ?? "").Trim();
        var separator = name.IndexOf(" - ", StringComparison.Ordinal);
        if (separator > 0)
        {
            var head = name[..separator].Trim();
            foreach (var (prefix, group) in ClassNames)
            {
                if (string.Equals(head, prefix, StringComparison.OrdinalIgnoreCase))
                    return (group, name[(separator + 3)..].Trim());
            }
        }

        return (All, name);
    }

    public static int OrderOf(string group)
    {
        var index = Array.IndexOf(DisplayOrder, group);
        return index < 0 ? DisplayOrder.Length : index;
    }

    // Packs instalados que ficam repetidos quando "newPack" entra: um pack de grupo some quando o pack completo
    // da mesma região (que tem todas as espécies dele) está instalado. O pack completo nunca é removido por isso.
    // Se o novo pack é de grupo e o completo já existe, o repetido é o novo.
    public static IReadOnlyList<string> RedundantPackIds(
        (string PackId, string PackName, IReadOnlySet<string> SpeciesIds) newPack,
        IEnumerable<(string PackId, string PackName, IReadOnlySet<string> SpeciesIds)> installed)
    {
        var redundant = new List<string>();
        var newGroup = OfPackName(newPack.PackName).Group;

        foreach (var other in installed)
        {
            if (other.PackId == newPack.PackId || other.SpeciesIds.Count == 0 || newPack.SpeciesIds.Count == 0)
                continue;

            var otherGroup = OfPackName(other.PackName).Group;
            if (newGroup == All && otherGroup != All && other.SpeciesIds.IsSubsetOf(newPack.SpeciesIds))
                redundant.Add(other.PackId);
            else if (newGroup != All && otherGroup == All && newPack.SpeciesIds.IsSubsetOf(other.SpeciesIds))
                redundant.Add(newPack.PackId);
        }

        return redundant;
    }

    // Ids das espécies de um species.json de pack. Arquivo ausente ou ilegível devolve conjunto vazio.
    public static IReadOnlySet<string> SpeciesIdsOf(string speciesJsonPath)
    {
        try
        {
            if (!File.Exists(speciesJsonPath))
                return new HashSet<string>();

            using var stream = File.OpenRead(speciesJsonPath);
            using var document = JsonDocument.Parse(stream);
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                if (entry.TryGetProperty("Species", out var species) || entry.TryGetProperty("species", out species))
                {
                    if ((species.TryGetProperty("Id", out var id) || species.TryGetProperty("id", out id))
                        && id.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(id.GetString()))
                        ids.Add(id.GetString()!);
                }
            }

            return ids;
        }
        catch
        {
            return new HashSet<string>();
        }
    }
}
