using System.Text.Json;

namespace FaunaLens.Services;

// Uma identificação do histórico: o animal, os pontos ganhos naquela vez e a miniatura da foto.
public sealed record HistoryEntry(
    string Id,
    string CommonName,
    string ScientificName,
    int Points,
    DateTime Utc,
    string? Photo);

// Histórico de identificações, guardado em uma pasta do app (history.json + uma miniatura por registro).
// Sem dependências do Android, para os testes.
public sealed class HistoryLog
{
    public const int MaxEntries = 500;
    const string FileName = "history.json";

    readonly string directory;

    public HistoryLog(string directory) => this.directory = directory;

    string IndexPath => Path.Combine(directory, FileName);

    public string PhotoPath(string photo) => Path.Combine(directory, photo);

    public static string PhotoNameFor(string id) => id + ".jpg";

    // Mais recente primeiro. Arquivo ausente ou corrompido vira histórico vazio.
    public IReadOnlyList<HistoryEntry> Load()
    {
        try
        {
            if (!File.Exists(IndexPath))
                return Array.Empty<HistoryEntry>();

            var entries = JsonSerializer.Deserialize<List<HistoryEntry>>(File.ReadAllText(IndexPath)) ?? new List<HistoryEntry>();
            return entries.OrderByDescending(entry => entry.Utc).ToList();
        }
        catch
        {
            return Array.Empty<HistoryEntry>();
        }
    }

    // Acrescenta um registro. Passando de MaxEntries, os mais antigos saem junto com as miniaturas.
    public HistoryEntry Add(string commonName, string scientificName, int points, DateTime utc, string? photo, string? id = null)
    {
        Directory.CreateDirectory(directory);
        var entry = new HistoryEntry(id ?? Guid.NewGuid().ToString("N"), commonName, scientificName, points, utc, photo);

        var entries = Load().ToList();
        entries.Insert(0, entry);

        foreach (var old in entries.Skip(MaxEntries).ToList())
        {
            DeletePhoto(old.Photo);
            entries.Remove(old);
        }

        File.WriteAllText(IndexPath, JsonSerializer.Serialize(entries));
        return entry;
    }

    // Soma dos pontos ganhos que estão registrados no histórico.
    public int TotalPoints() => Load().Sum(entry => entry.Points);

    void DeletePhoto(string? photo)
    {
        if (string.IsNullOrWhiteSpace(photo))
            return;

        try { File.Delete(PhotoPath(photo)); } catch { /* miniatura já removida */ }
    }
}
