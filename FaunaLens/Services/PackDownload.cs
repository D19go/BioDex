using System.Text.Json;

namespace FaunaLens.Services;

// Pedido e andamento do download de packs em segundo plano. Sem dependências do Android, para os testes.
public sealed class PackDownloadAsset
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public long Size { get; set; }
}

public sealed class PackDownloadState
{
    // queued, running, completed, failed
    public string Status { get; set; } = "queued";
    public string Region { get; set; } = "";
    public string Title { get; set; } = "";
    // Falso no download de um estado escolhido à mão: o estado atual do aparelho (usado pelo download automático) não muda.
    public bool SetAsCurrentRegion { get; set; } = true;
    public List<PackDownloadAsset> Assets { get; set; } = new();
    public int Percent { get; set; }
    public string Message { get; set; } = "";
    public int Installed { get; set; }
    public string? Error { get; set; }
    // Falso até a tela principal mostrar o resultado e recarregar os packs.
    public bool Acknowledged { get; set; } = true;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    // O serviço grava o estado a cada poucos segundos; sem gravação recente ele não está mais rodando.
    public static readonly TimeSpan HeartbeatTimeout = TimeSpan.FromSeconds(60);

    public bool IsRunning => Status is "queued" or "running";
    public bool IsActive(DateTime nowUtc) => IsRunning && nowUtc - UpdatedUtc < HeartbeatTimeout;
    // O Android encerrou o serviço no meio: o pedido continua salvo e pode ser retomado.
    public bool NeedsResume(DateTime nowUtc) => IsRunning && Assets.Count > 0 && !IsActive(nowUtc);
    public bool HasResultToShow => !IsRunning && !Acknowledged;

    // Percentual do total: arquivos já concluídos (pelo tamanho do catálogo) mais os bytes do arquivo atual.
    public static int OverallPercent(IReadOnlyList<long> sizes, int currentIndex, long currentBytes)
    {
        var total = sizes.Sum();
        if (total <= 0)
            return 0;

        var done = sizes.Take(Math.Max(0, currentIndex)).Sum() + Math.Max(0, currentBytes);
        return (int)Math.Clamp(done * 100 / total, 0, 100);
    }

    // Nome estável do arquivo parcial de um download: permite continuar de onde parou.
    public static string PartialFileName(string url)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url));
        return "preview_" + Convert.ToHexString(hash, 0, 8).ToLowerInvariant() + ".part";
    }
}

public static class PackDownloadStateStore
{
    static readonly object Gate = new();

    public static PackDownloadState Load(string path)
    {
        lock (Gate)
        {
            try
            {
                if (File.Exists(path))
                    return JsonSerializer.Deserialize<PackDownloadState>(File.ReadAllText(path)) ?? new PackDownloadState { Status = "idle" };
            }
            catch
            {
                // Arquivo corrompido: recomeça sem estado.
            }

            return new PackDownloadState { Status = "idle" };
        }
    }

    public static void Save(string path, PackDownloadState state)
    {
        lock (Gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(state));
            File.Move(temporary, path, overwrite: true);
        }
    }

    public static void Update(string path, Action<PackDownloadState> change)
    {
        lock (Gate)
        {
            var state = Load(path);
            change(state);
            state.UpdatedUtc = DateTime.UtcNow;
            Save(path, state);
        }
    }
}
