using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Android.Widget;
using FaunaLens.Services;

namespace FaunaLens;

// Lista os FaunaPacks instalados. Marcar um pack o inclui na identificação (vários podem estar ativos);
// tocar no nome escolhe o pack para excluir e ver propriedades. Também liga/desliga o download automático por região.
[Activity(Label = "Gerenciar FaunaPacks", Exported = false, ScreenOrientation = ScreenOrientation.Portrait)]
public sealed class PackManagerActivity : Activity
{
    const int LocationPermissionRequest = 4130;

    readonly FaunaPackManager packManager = new();
    IReadOnlyList<InstalledFaunaPack> packs = Array.Empty<InstalledFaunaPack>();
    string? selectedPackId;
    LinearLayout? packList;
    Button? deleteButton;
    Button? propertiesButton;
    CheckBox? autoCheck;
    TextView? message;
    Button? otherStateButton;
    Handler? uiHandler;
    bool watching;
    bool destroyed;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        ThemeController.Apply(this);
        base.OnCreate(savedInstanceState);
        uiHandler = new Handler(Looper.MainLooper!);
        BuildUi();
        _ = RefreshPacksAsync();
    }

    void BuildUi()
    {
        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        root.SetPadding(32, 24, 32, 24);
        root.SetOnApplyWindowInsetsListener(new SystemBarInsetsListener(32, 24));

        var scroll = new ScrollView(this);
        var content = new LinearLayout(this) { Orientation = Orientation.Vertical };
        scroll.AddView(content);
        root.AddView(scroll, new LinearLayout.LayoutParams(-1, 0, 1f));

        // Botões fixos no rodapé, fora da rolagem.
        var bottom = new LinearLayout(this) { Orientation = Orientation.Vertical };
        bottom.SetPadding(0, 16, 0, 0);
        root.AddView(bottom, new LinearLayout.LayoutParams(-1, -2));
        SetContentView(BottomNavigation.Wrap(this, root));

        var title = new TextView(this) { Text = "Gerenciar FaunaPacks", TextSize = 24 };
        title.SetTypeface(null, Android.Graphics.TypefaceStyle.Bold);
        content.AddView(title);

        content.AddView(new TextView(this)
        {
            Text = "Marque os packs que a identificação usa (pode marcar vários). " +
                   "Toque no nome de um pack para escolhê-lo e excluir ou ver propriedades."
        });

        packList = new LinearLayout(this) { Orientation = Orientation.Vertical };
        packList.SetPadding(0, 16, 0, 16);
        content.AddView(packList);

        otherStateButton = new Button(this) { Text = "Baixar pack de outro estado" };
        otherStateButton.Click += (_, _) => _ = ChooseOtherStateAsync();
        content.AddView(otherStateButton);

        content.AddView(new TextView(this)
        {
            TextSize = 13,
            Text = "Lista os estados que já têm pack pronto. O download continua em segundo plano e não muda o estado usado pelo download automático."
        });

        deleteButton = new Button(this) { Text = "Excluir pack selecionado", Enabled = false };
        deleteButton.Click += (_, _) => RequestDelete();
        bottom.AddView(deleteButton);

        propertiesButton = new Button(this) { Text = "Propriedades do pack selecionado", Enabled = false };
        propertiesButton.Click += (_, _) => OpenProperties();
        bottom.AddView(propertiesButton);

        var autoTitle = new TextView(this) { Text = "Download automático por região", TextSize = 18 };
        autoTitle.SetTypeface(null, Android.Graphics.TypefaceStyle.Bold);
        autoTitle.SetPadding(0, 32, 0, 8);
        content.AddView(autoTitle);

        autoCheck = new CheckBox(this)
        {
            Text = "Baixar o pack ao mudar de estado",
            Checked = AppSettings.IsAutoRegionEnabled()
        };
        autoCheck.Click += (_, _) => OnAutoToggled(autoCheck.Checked);
        content.AddView(autoCheck);

        content.AddView(new TextView(this)
        {
            TextSize = 13,
            Text = "Usa a localização aproximada do celular, verificada ao abrir o app (no máximo a cada 10 minutos). " +
                   "A primeira detecção só registra o estado. Quando o estado muda, o app oferece baixar o pack pronto da nova região."
        });

        message = new TextView(this) { TextSize = 13 };
        message.SetPadding(0, 16, 0, 0);
        content.AddView(message);
    }

    // Consulta o catálogo, deixa escolher o estado e o grupo de animais e baixa em segundo plano.
    async Task ChooseOtherStateAsync()
    {
        var current = PackDownloadStateStore.Load(FileSystem.PackDownloadStatePath);
        if (current.IsActive(DateTime.UtcNow))
        {
            message!.Text = $"Já existe um download em andamento ({current.Region}). Espere terminar para baixar outro.";
            WatchDownload();
            return;
        }

        otherStateButton!.Enabled = false;
        message!.Text = "Consultando os packs disponíveis...";
        try
        {
            var offers = await PackPreviewDownloader.ListRegionsAsync(CancellationToken.None);
            if (destroyed)
                return;

            if (offers.Count == 0)
            {
                message.Text = "Não consegui consultar os packs disponíveis. Verifique a conexão e tente de novo.";
                return;
            }

            var installed = await InstalledGroupsByRegionAsync();
            var choices = offers
                .Select(offer => (Offer: offer, Options: offer.GroupOptions(GroupsOf(installed, offer.Region))))
                .Where(item => item.Options.Count > 0)
                .ToList();

            if (choices.Count == 0)
            {
                message.Text = "Você já tem todos os packs disponíveis.";
                return;
            }

            var labels = choices.Select(item =>
            {
                var complete = item.Options.FirstOrDefault(option => option.Title == PackGroups.All) ?? item.Options[0];
                var megabytes = complete.TotalBytes / 1024d / 1024d;
                var installedNote = GroupsOf(installed, item.Offer.Region).Count > 0 ? " (parcial instalado)" : "";
                return $"{item.Offer.Region} – até {megabytes:0} MB{installedNote}";
            }).ToArray();

            message.Text = "";
            new AlertDialog.Builder(this)
                .SetTitle("Baixar pack de qual estado?")
                .SetItems(labels, (_, args) => ChooseGroup(choices[args.Which].Offer.Region, choices[args.Which].Options))
                .SetNegativeButton("Cancelar", (_, _) => { })
                .Show();
        }
        catch (Exception ex)
        {
            message!.Text = $"Falha ao consultar os packs: {ex.Message}";
        }
        finally
        {
            otherStateButton!.Enabled = true;
        }
    }

    void ChooseGroup(string region, IReadOnlyList<PackPreviewOffer> options)
    {
        if (options.Count == 1)
        {
            StartDownload(region, options[0]);
            return;
        }

        var labels = options.Select(option =>
        {
            var megabytes = option.TotalBytes / 1024d / 1024d;
            var name = option.Title == PackGroups.All ? "TODOS" : option.Title.ToUpperInvariant();
            return $"{name} – cerca de {megabytes:0} MB";
        }).ToArray();

        new AlertDialog.Builder(this)
            .SetTitle($"Pack de {region}")
            .SetItems(labels, (_, args) => StartDownload(region, options[args.Which]))
            .SetNegativeButton("Cancelar", (_, _) => { })
            .Show();
    }

    void StartDownload(string region, PackPreviewOffer offer)
    {
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu &&
            CheckSelfPermission(Android.Manifest.Permission.PostNotifications) != Permission.Granted)
            RequestPermissions(new[] { Android.Manifest.Permission.PostNotifications }, 4107);

        PackDownloadLauncher.Start(this, region, offer.Title, offer.Assets, setAsCurrentRegion: false);
        message!.Text = $"Baixando o pack de {region} em segundo plano: 0%. Pode sair do app; o progresso aparece na notificação.";
        WatchDownload();
    }

    // Mostra o andamento enquanto esta tela está aberta e atualiza a lista quando termina.
    // O resultado fica "não visto" para a tela principal recarregar os packs ao voltar.
    void WatchDownload()
    {
        if (watching)
            return;

        watching = true;
        void Tick()
        {
            if (destroyed)
            {
                watching = false;
                return;
            }

            var state = PackDownloadStateStore.Load(FileSystem.PackDownloadStatePath);
            if (state.IsRunning)
            {
                if (state.NeedsResume(DateTime.UtcNow))
                    PackDownloadLauncher.ResumeIfInterrupted(this);
                else if (!string.IsNullOrEmpty(state.Message))
                    message!.Text = state.Message;

                uiHandler?.PostDelayed(Tick, 1000);
                return;
            }

            watching = false;
            if (state.HasResultToShow)
            {
                message!.Text = state.Status == "completed"
                    ? state.Message
                    : string.IsNullOrWhiteSpace(state.Message) ? "O download do pack falhou." : state.Message;
                _ = RefreshPacksAsync();
            }
        }

        uiHandler?.Post(Tick);
    }

    // Grupos (Todos, Aves...) já instalados, por região.
    async Task<Dictionary<string, HashSet<string>>> InstalledGroupsByRegionAsync()
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        try
        {
            foreach (var pack in await packManager.ListAsync())
            {
                var (group, packRegion) = PackGroups.OfPackName(pack.PackName);
                var region = string.IsNullOrWhiteSpace(packRegion) ? pack.Region ?? "" : packRegion;
                if (string.IsNullOrWhiteSpace(region))
                    continue;

                var key = result.Keys.FirstOrDefault(known => BrazilRegions.Same(known, region)) ?? region.Trim();
                if (!result.TryGetValue(key, out var groups))
                    result[key] = groups = new HashSet<string>();
                groups.Add(group);
            }
        }
        catch
        {
            // Sem a lista, oferece tudo.
        }

        return result;
    }

    static HashSet<string> GroupsOf(Dictionary<string, HashSet<string>> installed, string region)
    {
        var key = installed.Keys.FirstOrDefault(known => BrazilRegions.Same(known, region));
        return key is not null ? installed[key] : new HashSet<string>();
    }

    protected override void OnResume()
    {
        base.OnResume();
        // Voltando para a tela com um download em andamento, volta a mostrar o andamento.
        if (PackDownloadStateStore.Load(FileSystem.PackDownloadStatePath).IsRunning)
            WatchDownload();
    }

    protected override void OnDestroy()
    {
        destroyed = true;
        base.OnDestroy();
    }

    async Task RefreshPacksAsync()
    {
        try
        {
            packs = await packManager.ListAsync();
            var enabled = await packManager.GetEnabledPackIdsAsync();

            var activeId = packManager.GetActivePackId();
            selectedPackId = packs.Any(pack => pack.PackId == activeId) ? activeId : null;

            packList!.RemoveAllViews();
            if (packs.Count == 0)
            {
                packList.AddView(new TextView(this)
                {
                    Text = "Nenhum FaunaPack instalado. Importe um .faunapack pelo menu da tela principal."
                });
            }
            else
            {
                foreach (var pack in packs)
                    packList.AddView(BuildRow(pack, enabled.Contains(pack.PackId)));
            }

            deleteButton!.Enabled = selectedPackId is not null;
            propertiesButton!.Enabled = selectedPackId is not null;
        }
        catch (Exception ex)
        {
            message!.Text = $"Falha ao listar FaunaPacks: {ex.Message}";
        }
    }

    View BuildRow(InstalledFaunaPack pack, bool enabled)
    {
        var id = pack.PackId;
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetPadding(0, 8, 0, 8);
        row.SetClipChildren(false);
        row.SetClipToPadding(false);

        var check = new CheckBox(this) { Checked = enabled };
        check.Click += (_, _) => SetEnabled(id, check.Checked);
        row.AddView(check);

        var selected = id == selectedPackId ? "\n(selecionado para excluir e ver propriedades)" : "";
        var label = new TextView(this) { Text = Describe(pack) + selected };
        // O texto de várias linhas estava sendo cortado embaixo: reserva a altura da fonte e um respiro entre as linhas.
        label.SetIncludeFontPadding(true);
        label.SetLineSpacing(0, 1.15f);
        label.SetPadding(8, 4, 0, 12);
        label.Click += (_, _) => SelectPack(id);
        row.AddView(label, new LinearLayout.LayoutParams(0, -2, 1f));

        return row;
    }

    static string Describe(InstalledFaunaPack pack)
    {
        var scope = pack.Region.Length == 0 ? string.Empty : $" · {pack.Region}";
        return $"{pack.PackName}\n{pack.SpeciesCount} espécies · {pack.ReferencesPerSpecies} imagens guardadas por espécie{scope}";
    }

    void SetEnabled(string packId, bool enabled)
    {
        packManager.SetPackEnabled(packId, enabled);
        message!.Text = enabled
            ? "Pack incluído na identificação. A tela principal carrega os packs marcados ao voltar."
            : "Pack removido da identificação. A tela principal carrega os packs marcados ao voltar.";
    }

    void SelectPack(string packId)
    {
        packManager.SetActivePackId(packId);
        message!.Text = "Pack escolhido para excluir e ver propriedades.";
        _ = RefreshPacksAsync();
    }

    // Pede confirmação e apaga o pack escolhido (arquivos e vetores) do aparelho.
    void RequestDelete()
    {
        var pack = packs.FirstOrDefault(x => x.PackId == selectedPackId);
        if (pack is null)
        {
            message!.Text = "Escolha um pack primeiro.";
            return;
        }

        new AlertDialog.Builder(this)
            .SetTitle("Excluir FaunaPack?")
            .SetMessage($"\"{pack.PackName}\" será apagado deste aparelho, com as imagens guardadas. " +
                        "Não dá para desfazer; para ter o pack de novo, importe ou crie outro.")
            .SetPositiveButton("Excluir", (_, _) => DeletePack(pack))
            .SetNegativeButton("Cancelar", (_, _) => { })
            .Show();
    }

    void DeletePack(InstalledFaunaPack pack)
    {
        try
        {
            packManager.SetPackEnabled(pack.PackId, false);
            packManager.Remove(pack.DirectoryPath);
            selectedPackId = null;
            message!.Text = $"Pack \"{pack.PackName}\" excluído. A tela principal recarrega os packs ao voltar.";
        }
        catch (Exception ex)
        {
            message!.Text = $"Não foi possível excluir o pack: {ex.Message}";
        }

        _ = RefreshPacksAsync();
    }

    // Nome e quantidade de imagens de cada espécie do pack escolhido.
    void OpenProperties()
    {
        var pack = packs.FirstOrDefault(x => x.PackId == selectedPackId);
        if (pack is null)
        {
            message!.Text = "Escolha um pack primeiro.";
            return;
        }

        var intent = new Intent(this, typeof(PackPropertiesActivity));
        intent.PutExtra(PackPropertiesActivity.ExtraPackDirectory, pack.DirectoryPath);
        StartActivity(intent);
    }

    void OnAutoToggled(bool enable)
    {
        if (!enable)
        {
            AppSettings.SetAutoRegionEnabled(false);
            message!.Text = "Download automático desligado.";
            return;
        }

        if (LocationRegionDetector.HasPermission(this))
        {
            EnableAutoRegion();
            return;
        }

        RequestPermissions(new[] { LocationRegionDetector.CoarseLocationPermission }, LocationPermissionRequest);
    }

    void EnableAutoRegion()
    {
        AppSettings.SetAutoRegionEnabled(true);
        // Faz a verificação já na próxima vez que a tela principal aparecer, sem esperar o intervalo.
        AppSettings.SetLastRegionCheckUtc(DateTime.MinValue);
        message!.Text = "Criação automática ligada. O estado é verificado ao abrir o app.";
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode != LocationPermissionRequest)
            return;

        if (grantResults.Length > 0 && grantResults[0] == Permission.Granted)
        {
            EnableAutoRegion();
            return;
        }

        autoCheck!.Checked = false;
        AppSettings.SetAutoRegionEnabled(false);
        message!.Text = "Sem permissão de localização, a criação automática fica desligada.";
    }
}
