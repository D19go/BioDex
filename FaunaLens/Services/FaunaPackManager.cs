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

    // Nomes dos packs de grupo que a última instalação removeu por já estarem no pack completo.
    public IReadOnlyList<string> LastRemovedRedundant { get; private set; } = Array.Empty<string>();

    public async Task<FaunaPackData> InstallAsync(string sourcePath, CancellationToken cancellationToken = default)
    {
        LastRemovedRedundant = Array.Empty<string>();
        Directory.CreateDirectory(FileSystem.PackDirectory);
        var pack = await reader.InstallAsync(
            sourcePath,
            FileSystem.PackDirectory,
            cancellationToken);

        // A importação já reduziu o pack ao limite de imagens: não precisa verificar de novo na inicialização.
        MarkImageLimitChecked(pack.DirectoryPath);
        SetActivePackId(pack.Manifest.PackId);
        SetPackEnabled(pack.Manifest.PackId, true);
        await RemoveRedundantGroupPacksAsync(pack, cancellationToken);
        return pack;
    }

    // Validação ao instalar: animais repetidos entre o pack completo e um pack de grupo (Aves, Mamíferos...)
    // ficam só no completo; o pack de grupo individual é apagado.
    async Task RemoveRedundantGroupPacksAsync(FaunaPackData installed, CancellationToken cancellationToken)
    {
        try
        {
            var packs = await ListAsync(cancellationToken);
            (string, string, IReadOnlySet<string>) Describe(InstalledFaunaPack pack) =>
                (pack.PackId, pack.PackName, PackGroups.SpeciesIdsOf(Path.Combine(pack.DirectoryPath, "species.json")));

            var current = packs.FirstOrDefault(pack => pack.PackId == installed.Manifest.PackId);
            if (current is null)
                return;

            var redundant = PackGroups.RedundantPackIds(Describe(current), packs.Where(pack => pack.PackId != current.PackId).Select(Describe));
            var removed = new List<string>();
            foreach (var id in redundant.Distinct())
            {
                var pack = packs.FirstOrDefault(item => item.PackId == id);
                if (pack is null)
                    continue;

                Remove(pack.DirectoryPath);
                removed.Add(pack.PackName);
            }

            LastRemovedRedundant = removed;
        }
        catch
        {
            // A limpeza é só um cuidado extra: se falhar, os dois packs ficam instalados.
        }
    }

    static string LimitMarkerName => $"limite-{PackGrowthPolicy.MaxStoredImagesPerSpecies}.ok";

    static void MarkImageLimitChecked(string directory)
    {
        try
        {
            File.WriteAllBytes(Path.Combine(directory, LimitMarkerName), Array.Empty<byte>());
        }
        catch
        {
            // Sem o marcador, a verificação roda de novo na próxima abertura; não é erro.
        }
    }

    // Packs instalados antes do limite (com até 50 imagens por espécie) são reduzidos uma única vez:
    // ficam as primeiras imagens de cada espécie e o resto é apagado do aparelho. Um marcador em cada pasta
    // evita repetir. Não mexe nos packs enquanto uma criação está em andamento.
    public async Task<PackTrimResult> EnforceImageLimitAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(FileSystem.PackDirectory);
        if (PackBuildStateStore.Load(FileSystem.PackBuildStatePath).IsActive(DateTime.UtcNow))
            return PackTrimResult.None;

        var removed = 0;
        long freed = 0;
        foreach (var directory in Directory.GetDirectories(FileSystem.PackDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(Path.Combine(directory, LimitMarkerName)) || !File.Exists(Path.Combine(directory, "manifest.json")))
                continue;

            try
            {
                var result = await Task.Run(() => FaunaPackTrimmer.Trim(directory, PackGrowthPolicy.MaxStoredImagesPerSpecies), cancellationToken);
                removed += result.RemovedImages;
                freed += result.FreedBytes;
                MarkImageLimitChecked(directory);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Pack que não pôde ser reduzido continua como está e é tentado de novo na próxima abertura.
            }
        }

        return new PackTrimResult(removed, freed);
    }

    // Identifica o conjunto de packs marcados e a versão de cada um (data e tamanho dos arquivos principais).
    // Só olha metadados de arquivo: serve para saber se algo mudou sem reler os embeddings.
    public async Task<string> GetLoadSignatureAsync(CancellationToken cancellationToken = default)
    {
        var enabled = await GetEnabledPackIdsAsync(cancellationToken);
        var packs = await ListAsync(cancellationToken);
        var parts = new List<string>();

        foreach (var pack in packs.Where(pack => enabled.Contains(pack.PackId)).OrderBy(pack => pack.DirectoryPath, StringComparer.Ordinal))
        {
            var manifest = new FileInfo(Path.Combine(pack.DirectoryPath, "manifest.json"));
            var embeddings = new FileInfo(Path.Combine(pack.DirectoryPath, "embeddings.bin"));
            var species = new FileInfo(Path.Combine(pack.DirectoryPath, "species.json"));
            parts.Add($"{pack.DirectoryPath}|{manifest.LastWriteTimeUtc.Ticks}|{embeddings.Length}|{species.Length}");
        }

        return string.Join("\n", parts);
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
