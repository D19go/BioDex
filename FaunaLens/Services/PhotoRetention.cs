using System.IO;
using System.Linq;
namespace FaunaLens.Services;

// Quais fotos capturadas (câmera e galeria, copiadas para a pasta do app) são mantidas no aparelho.
// Mantém as N mais recentes; 0 mantém todas. Sem dependências do Android, para os testes.
public static class PhotoRetention
{
    public const int KeepAll = 0;
    public const int KeepRecent = 5;

    // Opções exibidas na tela e o valor que cada uma grava.
    public static readonly string[] Labels = { "Manter todas", $"Manter as {KeepRecent} mais recentes" };
    static readonly int[] Values = { KeepAll, KeepRecent };

    public static int ValueAt(int index) => Values[Math.Clamp(index, 0, Values.Length - 1)];

    public static int IndexOf(int keep) => keep <= 0 ? 0 : 1;

    // Escolhe as fotos a apagar. A foto indicada em "exclude" (a que está aberta) nunca entra na lista
    // e conta como uma das mantidas.
    public static IReadOnlyList<string> SelectToDelete(
        IEnumerable<(string FullPath, DateTime Written)> photos,
        int keep,
        string? exclude = null)
    {
        if (keep <= 0)
            return Array.Empty<string>();

        var ordered = photos
            .OrderByDescending(photo => photo.Written)
            .ThenBy(photo => photo.FullPath, StringComparer.Ordinal)
            .ToList();

        // A foto aberta ocupa uma das vagas antes de qualquer outra, mesmo que seja a mais antiga.
        var reserved = ordered.Any(photo => string.Equals(photo.FullPath, exclude, StringComparison.Ordinal)) ? 1 : 0;
        var slots = keep - reserved;

        var output = new List<string>();
        foreach (var photo in ordered)
        {
            if (string.Equals(photo.FullPath, exclude, StringComparison.Ordinal))
                continue;

            if (slots > 0)
            {
                slots--;
                continue;
            }

            output.Add(photo.FullPath);
        }

        return output;
    }

    // Aplica a regra na pasta de fotos. Erros de arquivo não interrompem a identificação.
    public static int Apply(string directory, int keep, string? exclude)
    {
        if (keep <= 0)
            return 0;

        try
        {
            if (!Directory.Exists(directory))
                return 0;

            var fullExclude = string.IsNullOrWhiteSpace(exclude) ? null : Path.GetFullPath(exclude);
            var photos = new DirectoryInfo(directory)
                .GetFiles()
                .Select(file => (file.FullName, file.LastWriteTimeUtc));

            var deleted = 0;
            foreach (var path in SelectToDelete(photos, keep, fullExclude))
            {
                try
                {
                    File.Delete(path);
                    deleted++;
                }
                catch
                {
                    // Uma foto que não pode ser apagada fica para a próxima vez.
                }
            }

            return deleted;
        }
        catch
        {
            return 0;
        }
    }
}
