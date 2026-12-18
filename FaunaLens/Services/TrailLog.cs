using System.Globalization;
using System.Text;
using System.Text.Json;

namespace FaunaLens.Services;

// Um avistamento feito durante uma trilha: o animal e os pontos ganhos naquela identificação.
public sealed record TrailSighting(string CommonName, string ScientificName, int Points, DateTime Utc);

public sealed class Trail
{
    public DateTime StartedUtc { get; set; }
    public DateTime? EndedUtc { get; set; }
    public List<TrailSighting> Sightings { get; set; } = new();

    public int TotalPoints => Sightings.Sum(sighting => sighting.Points);

    public int DistinctSpecies => Sightings
        .Select(sighting => string.IsNullOrWhiteSpace(sighting.ScientificName) ? sighting.CommonName : sighting.ScientificName)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Count();
}

// Guarda a trilha em andamento (sobrevive ao fechamento do app) e a última trilha finalizada.
// Sem dependências do Android, para os testes.
public sealed class TrailStore
{
    readonly string directory;

    public TrailStore(string directory) => this.directory = directory;

    string CurrentPath => Path.Combine(directory, "trail_current.json");
    string LastPath => Path.Combine(directory, "trail_last.json");

    public Trail? Current => Read(CurrentPath);

    public Trail? Last => Read(LastPath);

    public bool IsActive => Current is not null;

    // Começa uma trilha nova. Se já havia uma em andamento, ela continua e é devolvida.
    public Trail Start(DateTime utc)
    {
        var existing = Current;
        if (existing is not null)
            return existing;

        var trail = new Trail { StartedUtc = utc };
        Write(CurrentPath, trail);
        return trail;
    }

    // Registra um avistamento na trilha em andamento. Sem trilha ativa, não faz nada e devolve null.
    public Trail? AddSighting(string commonName, string scientificName, int points, DateTime utc)
    {
        var trail = Current;
        if (trail is null)
            return null;

        trail.Sightings.Add(new TrailSighting(commonName, scientificName, Math.Max(0, points), utc));
        Write(CurrentPath, trail);
        return trail;
    }

    // Encerra a trilha em andamento e a guarda como a última. Sem trilha ativa, devolve null.
    public Trail? Finish(DateTime utc)
    {
        var trail = Current;
        if (trail is null)
            return null;

        trail.EndedUtc = utc;
        Write(LastPath, trail);
        try { File.Delete(CurrentPath); } catch { /* já removida */ }
        return trail;
    }

    Trail? Read(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<Trail>(File.ReadAllText(path)) : null;
        }
        catch
        {
            return null;
        }
    }

    void Write(string path, Trail trail)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(path, JsonSerializer.Serialize(trail));
    }
}

// Texto do relatório da trilha, mostrado na tela.
public static class TrailReport
{
    public static string Duration(TimeSpan span)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours} h {span.Minutes:00} min"
            : $"{Math.Max(0, span.Minutes)} min";
    }

    public static string Format(Trail trail, DateTime nowUtc)
    {
        var end = trail.EndedUtc ?? nowUtc;
        var builder = new StringBuilder();
        builder.AppendLine(trail.EndedUtc is null ? "Trilha em andamento" : "Relatório da trilha");
        builder.AppendLine($"Início: {trail.StartedUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)}");
        if (trail.EndedUtc is not null)
            builder.AppendLine($"Fim: {end.ToLocalTime().ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)}");
        builder.AppendLine($"Duração: {Duration(end - trail.StartedUtc)}");
        builder.AppendLine($"Avistamentos: {trail.Sightings.Count} ({trail.DistinctSpecies} espécies diferentes)");
        builder.AppendLine($"Pontos ganhos: {trail.TotalPoints}");

        if (trail.Sightings.Count == 0)
        {
            builder.AppendLine();
            builder.Append("Nenhum animal identificado nesta trilha.");
            return builder.ToString();
        }

        builder.AppendLine();
        var number = 1;
        foreach (var sighting in trail.Sightings)
        {
            var name = string.IsNullOrWhiteSpace(sighting.CommonName) ? sighting.ScientificName : sighting.CommonName;
            var time = sighting.Utc.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
            builder.AppendLine($"{number}. {name} · {time} · +{sighting.Points} pts");
            number++;
        }

        return builder.ToString().TrimEnd();
    }
}
