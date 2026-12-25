using Android.App;
using Android.Content;
using Android.OS;
using AndroidX.Core.App;
using FaunaLens.Models;

namespace FaunaLens.Services;

// Baixa e instala os packs de uma região em segundo plano, como serviço em primeiro plano (com notificação):
// o download continua com o app minimizado ou fechado. O pedido e o andamento ficam em disco
// (PackDownloadStateStore); os arquivos parciais também, então um download interrompido continua de onde parou.
[Service(Exported = false, ForegroundServiceType = Android.Content.PM.ForegroundService.TypeDataSync)]
public sealed class PackDownloadService : Service
{
    public const string ActionStart = "FaunaLens.PackDownload.START";
    public const string ActionCancel = "FaunaLens.PackDownload.CANCEL";

    const int NotificationId = 7201;
    const string ChannelId = "pack_download";

    CancellationTokenSource? cancellation;
    Task? worker;
    bool startFailed;

    public override void OnCreate()
    {
        base.OnCreate();
        CrashLog.Install();
        CreateNotificationChannel();
        try
        {
            StartForeground(NotificationId, BuildNotification("Preparando o download do pack...", 0, true, true));
        }
        catch (Exception ex)
        {
            startFailed = true;
            CrashLog.Write("Download de pack sem permissão de primeiro plano", ex);
            PackDownloadStateStore.Update(FileSystem.PackDownloadStatePath, s =>
            {
                s.Status = "failed";
                s.Error = "O Android não deixou o download rodar em segundo plano agora. Tente de novo mais tarde.";
                s.Acknowledged = false;
            });
        }
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (startFailed)
        {
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        if (intent?.Action == ActionCancel)
        {
            cancellation?.Cancel();
            return StartCommandResult.NotSticky;
        }

        if (worker is null || worker.IsCompleted)
        {
            cancellation?.Dispose();
            cancellation = new CancellationTokenSource();
            worker = RunAsync(cancellation.Token);
        }

        return StartCommandResult.NotSticky;
    }

    async Task RunAsync(CancellationToken token)
    {
        var path = FileSystem.PackDownloadStatePath;
        var state = PackDownloadStateStore.Load(path);
        var wakeLock = AcquireWakeLock();
        var lastSave = DateTime.MinValue;
        var lastNotifiedPercent = -1;

        // Sinal de vida a cada 15 s, mesmo sem progresso (a tela principal usa isso para saber se o serviço segue ativo).
        using var heartbeat = new System.Threading.Timer(_ =>
        {
            try { PackDownloadStateStore.Update(path, s => { }); }
            catch (Exception ex) { CrashLog.Write("Heartbeat do download de pack", ex); }
        }, null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));

        try
        {
            if (state.Assets.Count == 0)
                throw new InvalidOperationException("Pedido de download não encontrado.");

            Directory.CreateDirectory(FileSystem.PackDirectory);
            var manager = new FaunaPackManager();
            var sizes = state.Assets.Select(asset => asset.Size).ToList();
            var installed = 0;
            string? lastError = null;
            var removed = new List<string>();

            PackDownloadStateStore.Update(path, s =>
            {
                s.Status = "running";
                s.Error = null;
            });

            for (var index = 0; index < state.Assets.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var asset = state.Assets[index];
                var partial = System.IO.Path.Combine(FileSystem.Root, PackDownloadState.PartialFileName(asset.Url));
                var currentIndex = index;
                try
                {
                    await PackPreviewDownloader.DownloadAsync(
                        new PackPreviewAsset(asset.Name, asset.Url, asset.Size), partial, bytes =>
                        {
                            var percent = PackDownloadState.OverallPercent(sizes, currentIndex, bytes);
                            if (percent == lastNotifiedPercent && DateTime.UtcNow - lastSave < TimeSpan.FromSeconds(2))
                                return;

                            lastNotifiedPercent = percent;
                            lastSave = DateTime.UtcNow;
                            var message = $"Baixando {state.Region}: {percent}% ({asset.Name})";
                            PackDownloadStateStore.Update(path, s =>
                            {
                                s.Percent = percent;
                                s.Message = message;
                            });
                            UpdateNotification(message, percent, false, true);
                        }, token);

                    var installing = $"Instalando {asset.Name}...";
                    PackDownloadStateStore.Update(path, s => s.Message = installing);
                    UpdateNotification(installing, PackDownloadState.OverallPercent(sizes, index + 1, 0), false, true);

                    await Task.Run(() => manager.InstallAsync(partial, CancellationToken.None).GetAwaiter().GetResult(), CancellationToken.None);
                    removed.AddRange(manager.LastRemovedRedundant);
                    installed++;
                    try { File.Delete(partial); } catch { /* arquivo temporário */ }
                }
                catch (System.OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Mantém o parcial só se o erro foi de rede; se a instalação falhou, o arquivo está ruim.
                    lastError = ex.Message;
                    CrashLog.Write($"Download do pack {asset.Name}", ex);
                    if (ex is not HttpRequestException and not IOException)
                        try { File.Delete(partial); } catch { /* arquivo temporário */ }
                }
            }

            if (installed == 0)
                throw new InvalidOperationException(lastError ?? "Nenhum pack foi instalado.");

            if (state.SetAsCurrentRegion)
                AppSettings.SetRegionState(new RegionState(state.Region));
            var note = removed.Count > 0 ? $"\nPacks repetidos removidos: {string.Join(", ", removed.Distinct())}." : "";
            var done = $"Pack de {state.Region} ({state.Title}) instalado: {installed} de {state.Assets.Count} arquivo(s)." + note +
                (lastError is null ? "" : $" Falhou em alguns ({lastError}).");
            PackDownloadStateStore.Update(path, s =>
            {
                s.Status = "completed";
                s.Percent = 100;
                s.Installed = installed;
                s.Message = done;
                s.Acknowledged = false;
            });
            UpdateNotification($"Pack de {state.Region} instalado.", 100, false, false);
        }
        catch (System.OperationCanceledException)
        {
            PackDownloadStateStore.Update(path, s =>
            {
                s.Status = "failed";
                s.Error = "Download cancelado. O que já foi baixado fica guardado para continuar depois.";
                s.Message = s.Error;
                s.Acknowledged = false;
            });
            UpdateNotification("Download cancelado.", 0, false, false);
        }
        catch (Exception ex)
        {
            CrashLog.Write("Download de pack", ex);
            PackDownloadStateStore.Update(path, s =>
            {
                s.Status = "failed";
                s.Error = ex.Message;
                s.Message = $"Não consegui baixar o pack ({ex.Message}). Verifique a conexão e tente de novo pelo menu.";
                s.Acknowledged = false;
            });
            UpdateNotification("O download do pack falhou. Abra o app para ver o motivo.", 0, false, false);
        }
        finally
        {
            ReleaseWakeLock(wakeLock);
            cancellation?.Dispose();
            cancellation = null;
            worker = null;
            StopForeground(false); // mantém a notificação final visível
            StopSelf();
        }
    }

    PowerManager.WakeLock? AcquireWakeLock()
    {
        try
        {
            var power = (PowerManager?)GetSystemService(PowerService);
            var wakeLock = power?.NewWakeLock(WakeLockFlags.Partial, "Biodex:PackDownload");
            wakeLock?.Acquire((long)TimeSpan.FromHours(2).TotalMilliseconds);
            return wakeLock;
        }
        catch (Exception ex)
        {
            CrashLog.Write("Wake lock do download de pack", ex);
            return null;
        }
    }

    static void ReleaseWakeLock(PowerManager.WakeLock? wakeLock)
    {
        try
        {
            if (wakeLock is { IsHeld: true })
                wakeLock.Release();
        }
        catch (Exception ex)
        {
            CrashLog.Write("Liberar o wake lock do download de pack", ex);
        }
    }

    void CreateNotificationChannel()
    {
        if (Build.VERSION.SdkInt < BuildVersionCodes.O)
            return;

        var manager = (NotificationManager?)GetSystemService(NotificationService);
        manager?.CreateNotificationChannel(new NotificationChannel(ChannelId, "Download de FaunaPack", NotificationImportance.Low)
        {
            Description = "Progresso do download de FaunaPacks em segundo plano."
        });
    }

    void UpdateNotification(string text, int progress, bool indeterminate, bool ongoing)
    {
        try
        {
            NotificationManagerCompat.From(this).Notify(NotificationId, BuildNotification(text, progress, indeterminate, ongoing));
        }
        catch (Exception ex)
        {
            // Sem permissão de notificação o download segue; só não há aviso na barra.
            CrashLog.Write("Notificação do download de pack", ex);
        }
    }

    Notification BuildNotification(string text, int progress, bool indeterminate, bool ongoing)
    {
        var builder = new NotificationCompat.Builder(this, ChannelId)
            .SetContentTitle("Biodex")
            .SetContentText(text)
            .SetSmallIcon(Android.Resource.Drawable.StatSysDownload)
            .SetOngoing(ongoing)
            .SetOnlyAlertOnce(true)
            .SetCategory(NotificationCompat.CategoryProgress)
            .SetContentIntent(OpenAppIntent());

        if (ongoing)
            builder.SetProgress(100, Math.Clamp(progress, 0, 100), indeterminate);

        return builder.Build();
    }

    PendingIntent OpenAppIntent()
    {
        var intent = new Intent(this, typeof(MainActivity)).SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
        return PendingIntent.GetActivity(this, 0, intent, PendingIntentFlags.Immutable)!;
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnDestroy()
    {
        cancellation?.Cancel();
        base.OnDestroy();
    }
}

// Único ponto que grava o pedido e inicia o serviço.
public static class PackDownloadLauncher
{
    public static void Start(Context context, string region, string title, IEnumerable<PackPreviewAsset> assets, bool setAsCurrentRegion = true)
    {
        PackDownloadStateStore.Save(FileSystem.PackDownloadStatePath, new PackDownloadState
        {
            Status = "queued",
            Region = region,
            Title = title,
            SetAsCurrentRegion = setAsCurrentRegion,
            Assets = assets.Select(asset => new PackDownloadAsset { Name = asset.Name, Url = asset.Url, Size = asset.Size }).ToList(),
            Message = $"Baixando {region}...",
            Acknowledged = true,
            UpdatedUtc = DateTime.UtcNow
        });

        StartService(context);
    }

    // O Android encerrou o serviço antes do fim: retoma do que já foi baixado. Devolve true se retomou.
    public static bool ResumeIfInterrupted(Context context)
    {
        var state = PackDownloadStateStore.Load(FileSystem.PackDownloadStatePath);
        if (!state.NeedsResume(DateTime.UtcNow))
            return false;

        PackDownloadStateStore.Update(FileSystem.PackDownloadStatePath, s => s.Status = "queued");
        StartService(context);
        return true;
    }

    public static void Cancel(Context context)
    {
        var intent = new Intent(context, typeof(PackDownloadService));
        intent.SetAction(PackDownloadService.ActionCancel);
        context.StartService(intent);
    }

    static void StartService(Context context)
    {
        var intent = new Intent(context, typeof(PackDownloadService));
        intent.SetAction(PackDownloadService.ActionStart);
        try
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
                context.StartForegroundService(intent);
            else
                context.StartService(intent);
        }
        catch (Exception ex)
        {
            CrashLog.Write("Início do download de pack recusado", ex);
            PackDownloadStateStore.Update(FileSystem.PackDownloadStatePath, s =>
            {
                s.Status = "failed";
                s.Error = "O Android não deixou o download começar agora. Tente de novo mais tarde.";
                s.Message = s.Error;
                s.Acknowledged = false;
            });
        }
    }
}
