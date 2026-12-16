using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Android.Widget;
using FaunaLens.Services;

namespace FaunaLens;

// Lista os FaunaPacks instalados. Marcar um pack o inclui na identificação (vários podem estar ativos);
// tocar no nome escolhe o pack para atualizar e ver propriedades. Também liga/desliga a criação automática por região.
[Activity(Label = "Gerenciar FaunaPacks", Exported = false, ScreenOrientation = ScreenOrientation.Portrait)]
public sealed class PackManagerActivity : Activity
{
    const int LocationPermissionRequest = 4130;

    readonly FaunaPackManager packManager = new();
    IReadOnlyList<InstalledFaunaPack> packs = Array.Empty<InstalledFaunaPack>();
    string? selectedPackId;
    LinearLayout? packList;
    Button? updateButton;
    Button? deleteButton;
    Button? propertiesButton;
    CheckBox? autoCheck;
    TextView? message;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        ThemeController.Apply(this);
        base.OnCreate(savedInstanceState);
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
                   "Toque no nome de um pack para escolhê-lo para atualizar ou ver propriedades."
        });

        packList = new LinearLayout(this) { Orientation = Orientation.Vertical };
        packList.SetPadding(0, 16, 0, 16);
        content.AddView(packList);

        updateButton = new Button(this) { Text = "Atualizar pack selecionado com mais imagens", Enabled = false };
        updateButton.Click += (_, _) => RequestUpdate();
        bottom.AddView(updateButton);

        deleteButton = new Button(this) { Text = "Excluir pack selecionado", Enabled = false };
        deleteButton.Click += (_, _) => RequestDelete();
        bottom.AddView(deleteButton);

        propertiesButton = new Button(this) { Text = "Propriedades do pack selecionado", Enabled = false };
        propertiesButton.Click += (_, _) => OpenProperties();
        bottom.AddView(propertiesButton);

        var autoTitle = new TextView(this) { Text = "Criação automática por região", TextSize = 18 };
        autoTitle.SetTypeface(null, Android.Graphics.TypefaceStyle.Bold);
        autoTitle.SetPadding(0, 32, 0, 8);
        content.AddView(autoTitle);

        autoCheck = new CheckBox(this)
        {
            Text = "Criar pack ao mudar de estado",
            Checked = AppSettings.IsAutoRegionEnabled()
        };
        autoCheck.Click += (_, _) => OnAutoToggled(autoCheck.Checked);
        content.AddView(autoCheck);

        content.AddView(new TextView(this)
        {
            TextSize = 13,
            Text = "Usa a localização aproximada do celular, verificada ao abrir o app (no máximo a cada 10 minutos). " +
                   "A primeira detecção só registra o estado. Quando o estado muda, cria sozinho um pack da nova região " +
                   "em segundo plano. Se a região já tiver um pack, amplia esse pack com imagens novas, sem repetir as que ele já tem."
        });

        message = new TextView(this) { TextSize = 13 };
        message.SetPadding(0, 16, 0, 0);
        content.AddView(message);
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
                    Text = "Nenhum FaunaPack instalado. Crie um por região ou importe um .faunapack na tela principal."
                });
            }
            else
            {
                foreach (var pack in packs)
                    packList.AddView(BuildRow(pack, enabled.Contains(pack.PackId)));
            }

            updateButton!.Enabled = selectedPackId is not null;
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

        var selected = id == selectedPackId ? "\n(selecionado para atualizar e ver propriedades)" : "";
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
        message!.Text = "Pack escolhido para atualizar e ver propriedades.";
        _ = RefreshPacksAsync();
    }

    // A atualização refaz o pack na tela de criação, então a tela principal é quem a abre (libera o BioCLIP dela antes).
    void RequestUpdate()
    {
        var pack = packs.FirstOrDefault(x => x.PackId == selectedPackId);
        if (pack is null)
        {
            message!.Text = "Escolha um pack primeiro.";
            return;
        }

        var intent = new Intent().PutExtra(PackBuilderActivity.ExtraUpdatePackDirectory, pack.DirectoryPath);
        SetResult(Result.Ok, intent);
        Finish();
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
            message!.Text = "Criação automática desligada.";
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
