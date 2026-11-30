using System.Text.Json;
using FaunaLens.Models;

namespace FaunaLens.Services;

// Region: estado da criação ("São Paulo"), "Brasil inteiro", ou vazio quando o pack não informa as opções de criação.
public sealed record InstalledFaunaPack(
    string PackId,
    string PackName,
    int SpeciesCount,
    int ReferencesPerSpecies,
    string DirectoryPath,
    string Region = "",
    string Country = "BR");

public sealed class FaunaPackManager
{
    const string PreferencesName = "faunalens_packs";
    const string ActivePackKey = "active_pack_id";
    const string EnabledPacksKey = "enabled_pack_ids";

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    readonly FaunaPackReader reader = new();

    public async Task<FaunaPackData> InstallAsync(string sourcePath, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(FileSystem.PackDirectory);
        var pack = await reader.InstallAsync(
            sourcePath,
            FileSystem.PackDirectory,
            cancellationToken);

        SetActivePackId(pack.Manifest.PackId);
        SetPackEnabled(pack.Manifest.PackId, true);
        return pack;
    }

    public async Task<IReadOnlyList<InstalledFaunaPack>> ListAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(FileSystem.PackDirectory);
        var directories = Directory.GetDirectories(FileSystem.PackDirectory);
        var output = new List<InstalledFaunaPack>();

        foreach (var directory in directories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var manifestPath = Path.Combine(directory, "manifest.json");
            if (!File.Exists(manifestPath))
                continue;

            try
            {
                await using var stream = File.OpenRead(manifestPath);
                var manifest = await JsonSerializer.DeserializeAsync<FaunaPackManifest>(
                    stream,
                    JsonOptions,
                    cancellationToken);

                if (manifest is null || string.IsNullOrWhiteSpace(manifest.PackId))
                    continue;

                var country = string.IsNullOrWhiteSpace(manifest.BuildSettings?.Country)
                    ? "BR"
                    : manifest.BuildSettings!.Country.Trim().ToUpperInvariant();
                var stateProvince = manifest.BuildSettings?.StateProvince?.Trim();
                var region = manifest.BuildSettings is null
                    ? string.Empty
                    : RegionLabel(country, stateProvince);

                output.Add(new InstalledFaunaPack(
                    manifest.PackId,
                    manifest.PackName,
                    manifest.SpeciesCount,
                    manifest.ReferencesPerSpecies,
                    directory,
                    region,
                    country));
            }
            catch
            {
                // Um pacote inválido não impede os outros de aparecerem.
            }
        }

        return output
            .OrderBy(x => x.PackName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    // Pack que a criação deve ampliar: o escolhido para atualização ou, na falta dele, o da mesma região.
    public async Task<InstalledFaunaPack?> FindBaselineAsync(PackBuildOptions options, CancellationToken cancellationToken = default)
    {
        var packs = await ListAsync(cancellationToken);

        if (!string.IsNullOrWhiteSpace(options.UpdatePackId))
            return packs.FirstOrDefault(pack => pack.PackId == options.UpdatePackId);

        var region = RegionLabel(options.Country, options.StateProvince);
        return packs.FirstOrDefault(pack =>
            pack.Region.Length > 0
            && string.Equals(pack.Country, options.Country, StringComparison.OrdinalIgnoreCase)
            && BrazilRegions.Same(pack.Region, region));
    }

    // Nome de exibição da região: o estado, ou "país inteiro" quando não há estado escolhido.
    public static string RegionLabel(string country, string? stateProvince) =>
        string.IsNullOrWhiteSpace(stateProvince) ? WholeCountryLabel(country) : stateProvince.Trim();

    public static string WholeCountryLabel(string? country) =>
        string.Equals(country, "BR", StringComparison.OrdinalIgnoreCase)
            ? BrazilRegions.WholeCountry
            : $"Todo o país ({(string.IsNullOrWhiteSpace(country) ? "BR" : country.Trim().ToUpperInvariant())})";

    public async Task<FaunaPackData> LoadAsync(
        string directoryPath,
        CancellationToken cancellationToken = default)
    {
        var pack = await reader.LoadInstalledAsync(directoryPath, cancellationToken);
        SetActivePackId(pack.Manifest.PackId);
        return pack;
    }

    // Packs marcados para a identificação. Antes da primeira marcação, usa o pack ativo (ou o primeiro).
    public async Task<IReadOnlySet<string>> GetEnabledPackIdsAsync(CancellationToken cancellationToken = default)
    {
        if (EnabledPreferences()?.Contains(EnabledPacksKey) != true)
        {
            var packs = await ListAsync(cancellationToken);
            var active = GetActivePackId();
            var first = packs.FirstOrDefault(pack => pack.PackId == active) ?? packs.FirstOrDefault();
            if (first is not null)
                SetPackEnabled(first.PackId, true);
        }

        return ReadEnabledIds();
    }

    public void SetPackEnabled(string packId, bool enabled)
    {
        var ids = ReadEnabledIds();
        if (enabled)
            ids.Add(packId);
        else
            ids.Remove(packId);

        EnabledPreferences()?.Edit()?.PutString(EnabledPacksKey, string.Join("\n", ids))?.Apply();
    }

    // Carrega todos os packs marcados. Um pack inválido não impede os outros.
    public async Task<List<FaunaPackData>> LoadEnabledAsync(CancellationToken cancellationToken = default)
    {
        var enabled = await GetEnabledPackIdsAsync(cancellationToken);
        var packs = await ListAsync(cancellationToken);
        var output = new List<FaunaPackData>();

        foreach (var pack in packs.Where(pack => enabled.Contains(pack.PackId)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                output.Add(await reader.LoadInstalledAsync(pack.DirectoryPath, cancellationToken));
            }
            catch
            {
                // Pack inválido: a identificação segue com os outros.
            }
        }

        return output;
    }

    HashSet<string> ReadEnabledIds()
    {
        var raw = EnabledPreferences()?.GetString(EnabledPacksKey, "") ?? "";
        return raw.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
    }

    Android.Content.ISharedPreferences? EnabledPreferences() =>
        Android.App.Application.Context.GetSharedPreferences(PreferencesName, Android.Content.FileCreationMode.Private);

    public string? GetActivePackId()
    {
        var preferences = Android.App.Application.Context.GetSharedPreferences(
            PreferencesName,
            Android.Content.FileCreationMode.Private);

        return preferences?.GetString(ActivePackKey, null);
    }

    public void SetActivePackId(string packId)
    {
        var preferences = Android.App.Application.Context.GetSharedPreferences(
            PreferencesName,
            Android.Content.FileCreationMode.Private);

        preferences?.Edit()?.PutString(ActivePackKey, packId)?.Apply();
    }

    public void Remove(string directoryPath)
    {
        if (!Directory.Exists(directoryPath))
            return;

        var fullDirectory = Path.GetFullPath(directoryPath);
        var root = Path.GetFullPath(FileSystem.PackDirectory) + Path.DirectorySeparatorChar;

        if (!fullDirectory.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("O pacote está fora da pasta de instalação do Biodex.");

        Directory.Delete(fullDirectory, true);

        var active = GetActivePackId();
        if (!string.IsNullOrWhiteSpace(active))
        {
            var activeDirectory = Path.Combine(FileSystem.PackDirectory, active);
            if (!Directory.Exists(activeDirectory))
            {
                var preferences = Android.App.Application.Context.GetSharedPreferences(
                    PreferencesName,
                    Android.Content.FileCreationMode.Private);
                preferences?.Edit()?.Remove(ActivePackKey)?.Apply();
            }
        }
    }
}
