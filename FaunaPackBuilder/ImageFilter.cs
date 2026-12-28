using System.Text.Json;

namespace FaunaPackBuilder;

// Filtro de qualidade das fotos de referência. Mantém só fotos de animal vivo, visível e em primeiro plano,
// de qualquer fase da vida. Descarta pegadas, restos mortais, ossos, fezes, espécimes de coleção, desenhos
// e fotos em que o animal não aparece. As frases e os limites vêm de .github/scripts/filtro_clip.py
// (gravados no textos.json); aqui só se aplica a regra. Sem dependências de ONNX, para os testes.
public sealed class ClipTexts
{
    public double Scale { get; init; } = 100;
    // Vetores de texto (normalizados) por grupo. "bom" é o animal vivo; os outros são motivos de recusa.
    public Dictionary<string, float[][]> Groups { get; init; } = new();
    public Dictionary<string, double> Reject { get; init; } = new();
    public double MinGood { get; init; } = 0.15;
    public int MinKeep { get; init; } = 8;
    public double MinLuminance { get; init; } = 15;

    public const string GoodGroup = "bom";

    public static ClipTexts Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var groups = new Dictionary<string, float[][]>();
        foreach (var group in root.GetProperty("groups").EnumerateObject())
        {
            groups[group.Name] = group.Value.GetProperty("vectors").EnumerateArray()
                .Select(vector => vector.EnumerateArray().Select(value => value.GetSingle()).ToArray())
                .ToArray();
        }

        if (!groups.ContainsKey(GoodGroup))
            throw new InvalidDataException("textos.json sem o grupo \"bom\".");

        var reject = new Dictionary<string, double>();
        if (root.TryGetProperty("reject", out var rejectElement))
            foreach (var item in rejectElement.EnumerateObject())
                reject[item.Name] = item.Value.GetDouble();

        return new ClipTexts
        {
            Scale = root.TryGetProperty("scale", out var scale) ? scale.GetDouble() : 100,
            Groups = groups,
            Reject = reject,
            MinGood = root.TryGetProperty("min_good", out var minGood) ? minGood.GetDouble() : 0.15,
            MinKeep = root.TryGetProperty("min_keep", out var minKeep) ? minKeep.GetInt32() : 8,
            MinLuminance = root.TryGetProperty("min_luminance", out var luminance) ? luminance.GetDouble() : 15
        };
    }
}

// Resultado da análise de uma foto. Good é a probabilidade do grupo "bom" (animal visível e em primeiro plano).
public sealed record ImageVerdict(string Top, double TopProbability, double Good, bool Rejected, string Reason);

// Foto que passou pela recusa. Id aponta para a lista de quem chamou.
public sealed record ImageCandidate(int Id, float[] Vector, double Good, long GbifId, string Creator);

public static class ImageFilter
{
    // Probabilidade de cada grupo (softmax entre os grupos; o logit do grupo é o da frase mais parecida).
    // imageVector e os vetores de texto precisam estar normalizados.
    public static Dictionary<string, double> Probabilities(ClipTexts texts, float[] imageVector)
    {
        var logits = new Dictionary<string, double>();
        foreach (var (group, vectors) in texts.Groups)
        {
            var best = double.NegativeInfinity;
            foreach (var vector in vectors)
                best = Math.Max(best, Dot(vector, imageVector));
            logits[group] = texts.Scale * best;
        }

        var max = logits.Values.Max();
        var exp = logits.ToDictionary(item => item.Key, item => Math.Exp(item.Value - max));
        var total = exp.Values.Sum();
        return exp.ToDictionary(item => item.Key, item => item.Value / total);
    }

    public static ImageVerdict Classify(ClipTexts texts, float[] imageVector)
    {
        var probabilities = Probabilities(texts, imageVector);
        var top = probabilities.OrderByDescending(item => item.Value).ThenBy(item => item.Key, StringComparer.Ordinal).First();
        var good = probabilities[ClipTexts.GoodGroup];

        // Só os grupos com limite recusam. "distante" (animal pequeno ou longe) não recusa: pesa na ordem de escolha.
        if (texts.Reject.TryGetValue(top.Key, out var limit) && top.Value >= limit)
            return new ImageVerdict(top.Key, top.Value, good, true, top.Key);

        return new ImageVerdict(top.Key, top.Value, good, false, "");
    }

    public static bool IsTooDark(ClipTexts texts, double meanLuminance) => meanLuminance < texts.MinLuminance;

    // Das fotos aceitas, as que ficam no cálculo da espécie: as melhores primeiro, até o máximo.
    // Fotos com Good abaixo de MinGood só entram para a espécie não ficar com menos de MinKeep.
    public static List<ImageCandidate> Keep(ClipTexts texts, IReadOnlyList<ImageCandidate> accepted, int maxCount)
    {
        var ordered = accepted.OrderByDescending(item => item.Good).ThenBy(item => item.Id).ToList();
        var kept = ordered.Where(item => item.Good >= texts.MinGood).Take(maxCount).ToList();
        if (kept.Count < texts.MinKeep)
        {
            var target = Math.Min(Math.Min(texts.MinKeep, maxCount), ordered.Count);
            foreach (var item in ordered)
            {
                if (kept.Count >= target)
                    break;
                if (!kept.Contains(item))
                    kept.Add(item);
            }
        }

        return kept;
    }

    // As fotos que vão dentro do pack (e aparecem para o usuário): as de animal mais visível, variadas.
    // Cada nova foto perde pontos por ser parecida com as já escolhidas, do mesmo registro ou do mesmo autor.
    public static List<ImageCandidate> PickReferences(IReadOnlyList<ImageCandidate> kept, int count)
    {
        var chosen = new List<ImageCandidate>();
        var remaining = kept.OrderByDescending(item => item.Good).ThenBy(item => item.Id).ToList();
        while (chosen.Count < count && remaining.Count > 0)
        {
            ImageCandidate? best = null;
            var bestScore = double.NegativeInfinity;
            foreach (var item in remaining)
            {
                var score = item.Good;
                if (chosen.Count > 0)
                {
                    score -= 0.35 * chosen.Max(other => Dot(other.Vector, item.Vector));
                    if (chosen.Any(other => other.GbifId == item.GbifId))
                        score -= 0.25;
                    if (item.Creator.Length > 0 && chosen.Any(other => string.Equals(other.Creator, item.Creator, StringComparison.OrdinalIgnoreCase)))
                        score -= 0.10;
                }

                if (score > bestScore)
                {
                    bestScore = score;
                    best = item;
                }
            }

            chosen.Add(best!);
            remaining.Remove(best!);
        }

        return chosen;
    }

    static double Dot(float[] a, float[] b)
    {
        double sum = 0;
        var length = Math.Min(a.Length, b.Length);
        for (var i = 0; i < length; i++)
            sum += (double)a[i] * b[i];
        return sum;
    }
}
