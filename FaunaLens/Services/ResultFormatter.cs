using FaunaLens.Models;
using System.Text;

namespace FaunaLens.Services;

public static class ResultFormatter
{
    // Valor inicial; precisa ser calibrado com fotos reais no aparelho
    // (fotos de espécies do pacote vs. fotos de outras coisas).
    public const float MinConfidentScore = 0.60f;

    // includeAlternatives = false quando a tela mostra as outras possibilidades em outro lugar (abaixo das fotos).
    public static string Format(IReadOnlyList<SpeciesMatch> matches, bool includeAlternatives = true)
    {
        if (matches.Count == 0) return "Nenhuma espécie com embedding disponível no pacote atual.";

        var best = matches[0];
        var sb = new StringBuilder();

        if (best.Score < MinConfidentScore)
        {
            sb.AppendLine("Não consegui reconhecer esse animal com confiança.");
            sb.AppendLine("Ele pode não estar no catálogo ativo, ou a foto pode estar distante/escura.");
            sb.AppendLine();
            sb.AppendLine("CANDIDATOS DE BAIXA CONFIANÇA");
            foreach (var m in matches) sb.AppendLine($"• {m.Species.CommonName}: {m.Score:P1}");
            return sb.ToString();
        }

        sb.AppendLine($"Provável identificação: {best.Species.CommonName}");
        if (!string.IsNullOrWhiteSpace(best.Species.ScientificName))
            sb.AppendLine(best.Species.ScientificName);
        sb.AppendLine($"Similaridade: {best.Score:P1}");

        // Logo abaixo da porcentagem: tamanho, peso e o que mais houver sobre o animal (só os campos preenchidos).
        var fields = new (string Label, string Value)[]
        {
            ("Tamanho", best.Species.Height),
            ("Peso", best.Species.Weight),
            ("Dieta", best.Species.Diet),
            ("Habitat", best.Species.Habitat),
            ("Biomas", best.Species.Biomes ?? "")
        }.Where(x => !string.IsNullOrWhiteSpace(x.Value));

        foreach (var (label, value) in fields) sb.AppendLine($"{label}: {value}");

        if (!string.IsNullOrWhiteSpace(best.Species.Curiosities))
        {
            sb.AppendLine();
            sb.AppendLine("CURIOSIDADE");
            sb.AppendLine(best.Species.Curiosities);
        }

        if (includeAlternatives)
        {
            var alternatives = FormatAlternatives(matches);
            if (alternatives.Length > 0)
            {
                sb.AppendLine();
                sb.Append(alternatives);
            }
        }

        return sb.ToString();
    }

    // Outras possibilidades da identificação confiante. Vazio quando não há o que mostrar.
    public static string FormatAlternatives(IReadOnlyList<SpeciesMatch> matches)
    {
        if (matches.Count < 2 || matches[0].Score < MinConfidentScore) return "";

        var sb = new StringBuilder();
        sb.AppendLine("OUTRAS POSSIBILIDADES");
        foreach (var m in matches.Skip(1)) sb.AppendLine($"• {m.Species.CommonName}: {m.Score:P1}");
        return sb.ToString();
    }
}
