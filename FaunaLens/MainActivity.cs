using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Provider;
using Android.Views;
using Android.Widget;
using AndroidX.Core.Content;
using FaunaLens.Models;
using FaunaLens.Services;
using Uri = Android.Net.Uri;

namespace FaunaLens;

// Sem Label: o nome do ícone vem do ApplicationTitle do build (Biodex, BioDex1, BioDex2, BioDex3...).
[Activity(MainLauncher = true, Exported = true, ScreenOrientation = ScreenOrientation.Portrait, LaunchMode = LaunchMode.SingleTop)]
public sealed class MainActivity : Activity
{
    const int CameraRequest = 4101;
    const int PermissionRequest = 4102;
    const int GalleryRequest = 4104;
    const int PackRequest = 4105;
    const int NotificationPermissionRequest = 4106;
    const int ManagePacksRequest = 4107;
    const int FirstRunLocationRequest = 4311;
    public static bool OpenIdentifyOnResume;
    static readonly TimeSpan RegionCheckInterval = TimeSpan.FromMinutes(10);

    ImageView? preview;
    LinearLayout? matchImages;
    TextView? alternatives;
    MirroredStatus? status;
    TextView? identifyStatus;
    Button? pointsChip;
    Button? identifyPointsChip;
    View? bottomNav;
    LinearLayout? scoreTable;
    LinearLayout? identifyOverlay;
    LinearLayout? drawerPanel;
    View? drawerScrim;
    TextView? result;
    Button? identifyButton;
    Uri? pendingUri;
    string? pendingPath;

    // Fotos processadas na identificação. A partir da 6ª, as anteriores saem da memória.
    const int ReleaseEarlierPhotosAt = 6;
    const string PendingPathKey = "pending_camera_path";
    int processedPhotoCount;
    readonly List<Bitmap> matchBitmaps = new();
    // Versão dos packs já carregados na memória. Se não mudou, voltar para esta tela não recarrega nada.
    string? loadedPacksSignature;
    bool storageMigrated;
    // Cada identificação mostra suas imagens de referência; resultado de uma identificação antiga é descartado.
    int matchImagesRequest;

    readonly SpeciesCatalog catalog = new();
    readonly FaunaPackManager packManager = new();
    BioClipOnnxEngine? engine;
    IReadOnlyList<FaunaPackData> installedPacks = Array.Empty<FaunaPackData>();
    Handler? uiHandler;
    Bitmap? previewBitmap;
    bool engineLoading;
    bool engineLoadFailed;
    bool startupFinished;
    bool regionCheckRunning;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        CrashLog.Install();
        ThemeController.Apply(this);
        base.OnCreate(savedInstanceState);
        // A câmera pode fechar o app para liberar memória; sem isso, a foto tirada não teria caminho ao voltar.
        pendingPath = savedInstanceState?.GetString(PendingPathKey) ?? pendingPath;
        uiHandler = new Handler(Looper.MainLooper!);
        BuildUi();
        if (!FirstRunPermissions.IsDone(this))
            ShowFirstRunSetupDialog();
        _ = StartupAsync();
    }

    // Primeira abertura: explica por que a localização é pedida e só então a solicita (e só se o usuário aceitar).
    // A localização serve para escolher o pack da região; não é guardada nem enviada.
    void ShowFirstRunSetupDialog()
    {
        new AlertDialog.Builder(this)
            .SetTitle("Bem-vindo ao Biodex")
            .SetMessage("A identificação funciona offline: a IA já vem dentro do app.\n\n"
                + "Para escolher o FaunaPack da sua região (50 espécies, 5 fotos por espécie), o Biodex pode usar sua "
                + "localização aproximada, só para descobrir o estado. Ela não é guardada nem enviada.\n\n"
                + "Você também pode criar o pack depois, em Gerenciar FaunaPacks.")
            .SetPositiveButton("Usar minha localização", (_, _) =>
            {
                FirstRunPermissions.MarkDone(this);
                if (LocationRegionDetector.HasPermission(this))
                {
                    _ = StartFirstRunPackAsync();
                    return;
                }

                RequestPermissions(new[] { LocationRegionDetector.CoarseLocationPermission }, FirstRunLocationRequest);
            })
            .SetNegativeButton("Agora não", (_, _) => FirstRunPermissions.MarkDone(this))
            .SetCancelable(false)
            .Show();
    }

    // Depois que o usuário aceita a localização: escolhe o estado e cria o pack da região.
    async Task StartFirstRunPackAsync()
    {
        string? region = null;
        if (LocationRegionDetector.HasPermission(this))
            region = BrazilRegions.Canonical(await LocationRegionDetector.DetectStateAsync(this, CancellationToken.None));

        if (region is null)
        {
            result!.Text = "Não consegui identificar sua região. Crie o FaunaPack da sua região em Gerenciar FaunaPacks.";
            return;
        }

        AppSettings.SetAutoRegionEnabled(true);
        AppSettings.SetRegionState(new RegionState(region));
        StartRegionBuild(region);
    }

    // Modelo embutido no APK: na primeira abertura é copiado para o armazenamento privado (uma vez só).
    async Task EnsureBundledModelAsync()
    {
        if (File.Exists(FileSystem.ModelPath) || !EmbeddedModel.IsBundled(this))
            return;

        status!.Text = "Preparando a IA offline pela primeira vez...";
        try
        {
            await Task.Run(() => EmbeddedModel.CopyToPrivateStorage(this));
        }
        catch (Exception ex)
        {
            result!.Text = "Não consegui preparar a IA offline: " + ex.Message;
        }
    }

    async Task StartupAsync()
    {
        // Criação de pack que o Android encerrou: retoma do checkpoint salvo.
        await Task.Run(() => PackBuildLauncher.ResumeIfInterrupted(this));

        status!.Text = "Verificando os FaunaPacks instalados...";
        await EnforcePackImageLimitAsync();

        status!.Text = "Carregando catálogo de espécies...";
        await LoadCatalogOrInstalledPackAsync();
        await EnsureBundledModelAsync();
        await InitializeEngineAsync();
        startupFinished = true;
        _ = CheckRegionPacksAsync();
    }

    protected override void OnResume()
    {
        base.OnResume();
        RefreshPoints();

        // Outras telas pedem para abrir a identificação ao voltar (rodapé de navegação).
        if (OpenIdentifyOnResume)
        {
            OpenIdentifyOnResume = false;
            SetIdentifyOpen(true);
        }
        CheckPackBuildResult();

        // Antes do fim da inicialização, quem carrega o pack e verifica a região é a própria inicialização.
        if (startupFinished)
        {
            _ = SyncActivePackAsync();
            _ = CheckRegionPacksAsync();
        }
    }

    async Task InitializeEngineAsync()
    {
        if (engineLoading)
            return;

        engineLoading = true;
        try
        {
            var modelPath = FileSystem.ModelPath;
            if (File.Exists(modelPath))
            {
                status!.Text = "Carregando BioCLIP offline...";
                var newEngine = await Task.Run(() => new BioClipOnnxEngine(modelPath));
                engine?.Dispose();
                engine = newEngine;
                engineLoadFailed = false;
            }
        }
        catch (Exception ex)
        {
            engineLoadFailed = true;
            result!.Text = $"Não foi possível carregar o BioCLIP offline: {ex.Message}";
        }
        finally
        {
            engineLoading = false;
        }

        UpdateEngineStatus();
    }

    void RequestNotificationPermissionIfNeeded()
    {
        if (Build.VERSION.SdkInt < BuildVersionCodes.Tiramisu)
            return;

        const string permission = "android.permission.POST_NOTIFICATIONS";
        if (CheckSelfPermission(permission) != Permission.Granted)
            RequestPermissions(new[] { permission }, NotificationPermissionRequest);
    }

    void BuildUi()
    {
        var frame = new FrameLayout(this);

        // Tela principal (HUD): cabeçalho de ponta a ponta (avatar, logo e pontuação) e convite para identificar.
        var page = new LinearLayout(this) { Orientation = Orientation.Vertical };
        ApplyHudBackground(page);
        page.SetOnApplyWindowInsetsListener(new SystemBarInsetsListener(0, 0));

        LinearLayout BuildHeader(out Button chip)
        {
        var header = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        header.Background = Rounded(HudCard, 0);

        // Avatar circular com contorno verde (foto real entra com a rede social).
        var avatar = new Button(this) { Text = ScoreStore.DisplayName.Substring(0, 1).ToUpperInvariant(), TextSize = 18 };
        avatar.SetAllCaps(false);
        avatar.SetTextColor(HudText);
        avatar.Background = Circle(HudCard, HudGreen, 2);
        avatar.Click += (_, _) => OpenDrawer();
        header.AddView(avatar, new LinearLayout.LayoutParams(Dp(52), Dp(52)));

        // Logo centralizada: a espaço fixo à esquerda e à direita mantém o centro da tela.
        var logo = new ImageView(this);
        logo.SetImageResource(Resource.Drawable.logo_biodex);
        logo.SetScaleType(ImageView.ScaleType.FitCenter);
        header.AddView(logo, new LinearLayout.LayoutParams(0, Dp(56), 1f));

        // Painel de usuário e pontuação: só mostra o total (não abre nenhuma tela).
        chip = new Button(this) { TextSize = 13 };
        chip.SetAllCaps(false);
        chip.SetTextColor(HudText);
        chip.Background = Rounded(HudCard, 14, HudGreen, 2);
        header.AddView(chip, new LinearLayout.LayoutParams(-2, -2));
        return header;
        }

        var homeHeader = BuildHeader(out var homeChip);
        pointsChip = homeChip;
        page.AddView(homeHeader, new LinearLayout.LayoutParams(-1, -2));

        // Linha verde luminosa separando o cabeçalho do conteúdo.
        var headerLine = new View(this);
        headerLine.SetBackgroundColor(HudGreen);
        page.AddView(headerLine, new LinearLayout.LayoutParams(-1, Dp(2)));

        // Sem feed: a tela inicial só convida a identificar um animal.
        var home = new LinearLayout(this) { Orientation = Orientation.Vertical };
        home.SetGravity(GravityFlags.Center);
        home.SetPadding(Dp(24), Dp(24), Dp(24), Dp(120));
        var homeTitle = new TextView(this) { Text = "Identifique um animal", TextSize = 22, Gravity = GravityFlags.Center };
        homeTitle.SetTypeface(null, TypefaceStyle.Bold);
        homeTitle.SetTextColor(HudText);
        home.AddView(homeTitle, new LinearLayout.LayoutParams(-1, -2));
        var homeHint = new TextView(this)
        {
            Text = "Toque na lupa abaixo para tirar uma foto ou escolher da galeria. Pelo menu (toque na sua inicial) você importa, gerencia e cria FaunaPacks.",
            TextSize = 15,
            Gravity = GravityFlags.Center
        };
        homeHint.SetTextColor(HudMuted);
        homeHint.SetPadding(0, Dp(12), 0, 0);
        home.AddView(homeHint, new LinearLayout.LayoutParams(-1, -2));
        page.AddView(home, new LinearLayout.LayoutParams(-1, 0, 1f));
        frame.AddView(page, new FrameLayout.LayoutParams(-1, -1));

        // Painel da lupa: foto, identificação e resultados.
        identifyOverlay = new LinearLayout(this) { Orientation = Orientation.Vertical, Visibility = ViewStates.Gone };
        ApplyHudBackground(identifyOverlay);
        identifyOverlay.SetOnApplyWindowInsetsListener(new SystemBarInsetsListener(0, 0));

        // O mesmo cabeçalho da tela inicial (avatar, logo e pontos) ocupa o topo do painel; sem rodapé aqui.
        identifyOverlay.AddView(BuildHeader(out var identifyChip), new LinearLayout.LayoutParams(-1, -2));
        identifyPointsChip = identifyChip;
        var identifyLine = new View(this);
        identifyLine.SetBackgroundColor(HudGreen);
        identifyOverlay.AddView(identifyLine, new LinearLayout.LayoutParams(-1, Dp(2)));

        var closeIdentify = new Button(this) { Text = "✕ Fechar" };
        closeIdentify.Click += (_, _) => SetIdentifyOpen(false);
        identifyOverlay.AddView(closeIdentify, new LinearLayout.LayoutParams(-2, -2) { LeftMargin = Dp(16), TopMargin = Dp(12) });

        var identifyScroll = new ScrollView(this);
        var identifyContent = new LinearLayout(this) { Orientation = Orientation.Vertical };
        identifyContent.SetPadding(Dp(16), Dp(8), Dp(16), Dp(16));
        identifyScroll.AddView(identifyContent);
        identifyOverlay.AddView(identifyScroll, new LinearLayout.LayoutParams(-1, 0, 1f));

        preview = new ImageView(this);
        preview.SetBackgroundColor(Color.Rgb(238, 238, 238));
        preview.SetScaleType(ImageView.ScaleType.FitCenter);
        identifyContent.AddView(preview, new LinearLayout.LayoutParams(-1, Dp(300)));

        var camera = new Button(this) { Text = "Tirar foto" };
        camera.Click += (_, _) => TakePhoto();
        identifyContent.AddView(camera);

        var gallery = new Button(this) { Text = "Escolher da galeria" };
        gallery.Click += (_, _) => PickImage();
        identifyContent.AddView(gallery);

        identifyButton = new Button(this) { Text = "Identificar" };
        identifyButton.Enabled = false;
        identifyButton.Click += async (_, _) => await IdentifyAsync();
        identifyContent.AddView(identifyButton);

        identifyStatus = new TextView(this) { TextSize = 13 };
        identifyStatus.SetPadding(0, 12, 0, 4);
        identifyContent.AddView(identifyStatus);

        result = new TextView(this) { TextSize = 15 };
        result.SetPadding(0, 4, 0, 0);
        identifyContent.AddView(result);

        scoreTable = new LinearLayout(this) { Orientation = Orientation.Vertical };
        identifyContent.AddView(scoreTable);

        // Rolagem lateral, como nas fotos da publicação.
        matchImages = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        var matchScroll = new HorizontalScrollView(this) { HorizontalScrollBarEnabled = false };
        matchScroll.SetPadding(0, 12, 0, 0);
        matchScroll.AddView(matchImages, new FrameLayout.LayoutParams(-2, -2));
        identifyContent.AddView(matchScroll);

        alternatives = new TextView(this) { TextSize = 15 };
        alternatives.SetPadding(0, 12, 0, 0);
        identifyContent.AddView(alternatives);

        frame.AddView(identifyOverlay, new FrameLayout.LayoutParams(-1, -1));

        // Rodapé de navegação (casinha, +, lupa, avião): fica sobre a tela inicial e o painel de identificação.
        bottomNav = BottomNavigation.Create(this, () => SetIdentifyOpen(true), CloseHomePanels);
        frame.AddView(bottomNav, new FrameLayout.LayoutParams(-1, -2, GravityFlags.Bottom));

        // Painel lateral (ao tocar no avatar): tema, fotos guardadas e packs.
        drawerScrim = new View(this) { Visibility = ViewStates.Gone };
        drawerScrim.SetBackgroundColor(Color.Argb(110, 0, 0, 0));
        drawerScrim.Click += (_, _) => CloseDrawer();
        frame.AddView(drawerScrim, new FrameLayout.LayoutParams(-1, -1));

        drawerPanel = new LinearLayout(this) { Orientation = Orientation.Vertical, Visibility = ViewStates.Gone };
        ApplyHudBackground(drawerPanel);
        drawerPanel.SetPadding(Dp(16), Dp(24), Dp(16), Dp(16));
        drawerPanel.SetOnApplyWindowInsetsListener(new SystemBarInsetsListener(16, 24));

        var drawerHeader = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        drawerHeader.SetGravity(GravityFlags.CenterVertical);
        var brand = new TextView(this) { Text = "Biodex", TextSize = 22 };
        brand.SetTypeface(null, TypefaceStyle.Bold);
        drawerHeader.AddView(brand, new LinearLayout.LayoutParams(0, -2, 1f));
        var closeDrawer = new Button(this) { Text = "✕" };
        closeDrawer.Click += (_, _) => CloseDrawer();
        drawerHeader.AddView(closeDrawer, new LinearLayout.LayoutParams(-2, -2));
        drawerPanel.AddView(drawerHeader, new LinearLayout.LayoutParams(-1, -2));

        var drawerScroll = new ScrollView(this);
        var drawerContent = new LinearLayout(this) { Orientation = Orientation.Vertical };
        drawerScroll.AddView(drawerContent);
        drawerPanel.AddView(drawerScroll, new LinearLayout.LayoutParams(-1, 0, 1f));

        AddSection(drawerContent, "Aparência e sistema");
        var themeRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        themeRow.SetGravity(GravityFlags.CenterVertical);
        themeRow.AddView(new TextView(this) { Text = "Tema", TextSize = 15 }, new LinearLayout.LayoutParams(0, -2, 1f));

        var themeSpinner = new Spinner(this);
        themeSpinner.Adapter = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerItem, ThemeModes.Labels);
        themeSpinner.SetSelection(ThemeModes.IndexOf(AppSettings.GetThemeMode()));
        themeSpinner.ItemSelected += (_, args) => OnThemeSelected(args.Position);
        themeRow.AddView(themeSpinner, new LinearLayout.LayoutParams(0, -2, 2f));
        drawerContent.AddView(themeRow, new LinearLayout.LayoutParams(-1, -2));

        var keepRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        keepRow.SetGravity(GravityFlags.CenterVertical);
        keepRow.AddView(new TextView(this) { Text = "Fotos guardadas", TextSize = 15 }, new LinearLayout.LayoutParams(0, -2, 1f));
        var keepSpinner = new Spinner(this);
        keepSpinner.Adapter = new ArrayAdapter<string>(this, Android.Resource.Layout.SimpleSpinnerItem, PhotoRetention.Labels);
        keepSpinner.SetSelection(PhotoRetention.IndexOf(AppSettings.GetPhotoKeepRecent()));
        keepSpinner.ItemSelected += (_, args) => OnPhotoKeepSelected(args.Position);
        keepRow.AddView(keepSpinner, new LinearLayout.LayoutParams(0, -2, 2f));
        drawerContent.AddView(keepRow, new LinearLayout.LayoutParams(-1, -2));

        AddSection(drawerContent, "FaunaPacks");
        var importPackButton = new Button(this) { Text = "📦 Importar FaunaPack" };
        importPackButton.Click += async (_, _) => await PickPackAsync();
        drawerContent.AddView(importPackButton);

        var managePackButton = new Button(this) { Text = "📚 Gerenciar FaunaPacks" };
        managePackButton.Click += (_, _) => StartManagePacks();
        drawerContent.AddView(managePackButton);

        var createPackButton = new Button(this) { Text = "🧭 Criar FaunaPack por região" };
        createPackButton.Click += (_, _) => StartPackBuilder();
        drawerContent.AddView(createPackButton);

        status = new MirroredStatus(identifyStatus);

        frame.AddView(drawerPanel, new FrameLayout.LayoutParams(
            Math.Min(Dp(340), (int)(Resources!.DisplayMetrics!.WidthPixels * 0.85f)),
            -1,
            GravityFlags.Start));

        SetContentView(frame);
        RefreshPoints();
    }

    void AddSection(LinearLayout content, string title)
    {
        var label = new TextView(this) { Text = title, TextSize = 13 };
        label.SetTypeface(null, TypefaceStyle.Bold);
        label.SetPadding(0, Dp(16), 0, Dp(4));
        content.AddView(label);
    }

    void RefreshPoints()
    {
        var pointsText = $"🏆 {ScoreStore.DisplayName}\n★ {ScoreStore.TotalPoints:N0} pts";
        pointsChip!.Text = pointsText;
        if (identifyPointsChip is not null)
            identifyPointsChip.Text = pointsText;
    }

    // Cores do HUD, seguindo a especificação: verde-escuro com verde luminoso no escuro; claro no tema claro.
    bool IsDarkMode => HudBackground.IsDark(this);
    Color HudCard => IsDarkMode ? Color.Rgb(0, 29, 10) : Color.Rgb(255, 255, 255);
    Color HudGreen => Color.Rgb(32, 230, 0);
    Color HudText => IsDarkMode ? Color.Rgb(245, 245, 245) : Color.Rgb(16, 24, 16);
    Color HudMuted => IsDarkMode ? Color.Rgb(168, 168, 168) : Color.Rgb(90, 100, 90);

    Android.Graphics.Drawables.GradientDrawable Rounded(Color fill, int radiusDp, Color? stroke = null, int strokeDp = 0)
    {
        var shape = new Android.Graphics.Drawables.GradientDrawable();
        shape.SetCornerRadius(Dp(radiusDp));
        shape.SetColor(fill);
        if (stroke is Color line && strokeDp > 0)
            shape.SetStroke(Dp(strokeDp), line);
        return shape;
    }

    Android.Graphics.Drawables.GradientDrawable Circle(Color fill, Color stroke, int strokeDp)
    {
        var shape = Rounded(fill, 999, stroke, strokeDp);
        shape.SetShape(Android.Graphics.Drawables.ShapeType.Oval);
        return shape;
    }

    void Toast(string text)
    {
        Android.Widget.Toast.MakeText(this, text, ToastLength.Short)?.Show();
    }

    // Botão de início dentro da tela inicial: fecha a lupa e o painel lateral, deixando a tela inicial à vista.
    void CloseHomePanels()
    {
        SetIdentifyOpen(false);
        CloseDrawer();
    }

    void SetIdentifyOpen(bool open)
    {
        identifyOverlay!.Visibility = open ? ViewStates.Visible : ViewStates.Gone;
        // Com o painel de identificação aberto o rodapé some; o "Fechar" volta para a tela inicial.
        if (bottomNav is not null)
            bottomNav.Visibility = open ? ViewStates.Gone : ViewStates.Visible;
    }

    void OpenDrawer()
    {
        drawerScrim!.Visibility = ViewStates.Visible;
        drawerPanel!.Visibility = ViewStates.Visible;
    }

    void CloseDrawer()
    {
        drawerScrim!.Visibility = ViewStates.Gone;
        drawerPanel!.Visibility = ViewStates.Gone;
    }

    // Botão voltar fecha primeiro o painel lateral, depois o de identificação.
    public override void OnBackPressed()
    {
        if (drawerPanel?.Visibility == ViewStates.Visible)
        {
            CloseDrawer();
            return;
        }

        if (identifyOverlay?.Visibility == ViewStates.Visible)
        {
            SetIdentifyOpen(false);
            return;
        }

        base.OnBackPressed();
    }

    // Fundo do app (claro ou escuro, conforme o tema): ver HudBackground.
    void ApplyHudBackground(View view) => HudBackground.Apply(view, this);

    async Task LoadCatalogOrInstalledPackAsync()
    {
        try
        {
            // Modelo e packs de versões antigas passam para o armazenamento privado do app (uma vez por abertura).
            if (!storageMigrated)
            {
                await Task.Run(ModelStorage.MigrateToPrivateStorage);
                storageMigrated = true;
            }

            // Esta rotina roda a cada vez que a tela volta ao primeiro plano. Se os packs marcados não mudaram,
            // o catálogo que já está na memória continua valendo: reler todos os embeddings só gastava tempo e RAM.
            var signature = await Task.Run(() => packManager.GetLoadSignatureAsync());
            if (signature == loadedPacksSignature)
                return;

            // Leitura dos packs fora da thread de interface. Sem FaunaPack marcado, o app começa vazio.
            var packs = await Task.Run(() => packManager.LoadEnabledAsync());
            installedPacks = packs;
            catalog.LoadPacks(packs);
            loadedPacksSignature = signature;
        }
        catch
        {
            installedPacks = Array.Empty<FaunaPackData>();
            catalog.Clear();
            loadedPacksSignature = null;
        }
    }

    // Packs instalados antes do limite de imagens por espécie são reduzidos uma única vez, em segundo plano.
    async Task EnforcePackImageLimitAsync()
    {
        try
        {
            var result = await packManager.EnforceImageLimitAsync();
            if (result.RemovedImages > 0)
            {
                var megabytes = result.FreedBytes / (1024.0 * 1024.0);
                ShowResultText($"Packs reduzidos para {PackGrowthPolicy.MaxStoredImagesPerSpecies} imagens por animal: {result.RemovedImages} imagens removidas, {megabytes:0} MB liberados.");
            }
        }
        catch
        {
            // Não impede o app de abrir; a redução é tentada de novo na próxima abertura.
        }
    }

    void ShowResultText(string text)
    {
        if (result is not null)
            result.Text = text;
    }

    void UpdateEngineStatus()
    {
        var modelStatus = engine?.IsReady == true
            ? "BioCLIP offline pronto."
            : "A IA offline não está disponível neste aparelho. Reinstale o aplicativo.";

        var packStatus = installedPacks.Count == 0
            ? "Nenhum FaunaPack ativo. Crie um em “Criar FaunaPack por região” ou importe um .faunapack."
            : $"FaunaPacks ativos: {installedPacks.Count} ({catalog.Count} espécies). Marque ou desmarque em “Gerenciar FaunaPacks”.";

        status!.Text = modelStatus + "\n" + packStatus;
    }

    void TakePhoto()
    {
        if (CheckSelfPermission(Android.Manifest.Permission.Camera) != Permission.Granted)
        {
            RequestPermissions(new[] { Android.Manifest.Permission.Camera }, PermissionRequest);
            return;
        }

        var directory = new Java.IO.File(FileSystem.PhotoDirectory);
        directory.Mkdirs();

        pendingPath = System.IO.Path.Combine(
            directory.AbsolutePath,
            $"capture_{DateTime.UtcNow:yyyyMMdd_HHmmssfff}.jpg");

        var file = new Java.IO.File(pendingPath);
        pendingUri = FileProvider.GetUriForFile(this, $"{PackageName}.fileprovider", file);

        var intent = new Intent(MediaStore.ActionImageCapture);
        intent.PutExtra(MediaStore.ExtraOutput, pendingUri);
        intent.AddFlags(ActivityFlags.GrantWriteUriPermission | ActivityFlags.GrantReadUriPermission);
        StartActivityForResult(intent, CameraRequest);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == FirstRunLocationRequest)
        {
            if (grantResults.Length > 0 && grantResults[0] == Permission.Granted)
                _ = StartFirstRunPackAsync();
            else
                result!.Text = "Sem localização, você pode criar o FaunaPack da sua região em Gerenciar FaunaPacks.";
            return;
        }

        if (requestCode == PermissionRequest && grantResults.Length > 0 && grantResults[0] == Permission.Granted)
            TakePhoto();
    }

    void StartPackBuilder()
    {
        // A criação roda em segundo plano e carrega o próprio BioCLIP. Libera o desta tela para não manter dois na memória.
        engine?.Dispose();
        engine = null;
        StartActivity(new Intent(this, typeof(PackBuilderActivity)));
    }

    void StartPackUpdate(string directory)
    {
        if (PackBuildStateStore.Load(FileSystem.PackBuildStatePath).IsActive(DateTime.UtcNow))
        {
            result!.Text = "Já existe um FaunaPack sendo criado. Aguarde terminar ou cancele pela tela de criação.";
            return;
        }

        engine?.Dispose();
        engine = null;
        var intent = new Intent(this, typeof(PackBuilderActivity));
        intent.PutExtra(PackBuilderActivity.ExtraUpdatePackDirectory, directory);
        StartActivity(intent);
    }

    // Mostra uma única vez o resultado de uma criação feita em segundo plano e recarrega o pack, se foi criado.
    void CheckPackBuildResult()
    {
        var state = PackBuildStateStore.Load(FileSystem.PackBuildStatePath);
        if (state.Acknowledged || !state.IsFinished)
            return;

        PackBuildStateStore.Acknowledge(FileSystem.PackBuildStatePath);
        if (state.Status == "completed")
        {
            result!.Text = $"FaunaPack \"{state.PackName}\" pronto: {state.ResultSpeciesCount} espécies.";
            _ = ReloadPackAsync();
            return;
        }

        result!.Text = state.Status == "failed"
            ? $"A criação do FaunaPack falhou: {state.Error}"
            : "Criação do FaunaPack cancelada.";
    }

    async Task ReloadPackAsync()
    {
        await LoadCatalogOrInstalledPackAsync();
        // O BioCLIP (cerca de 170 MB) só é carregado de novo se ainda não estiver pronto: recarregar um pack
        // não muda o modelo, e criar outra sessão do ONNX duplicava a memória por alguns segundos.
        if (File.Exists(FileSystem.ModelPath) && engine?.IsReady != true)
            await InitializeEngineAsync();
        UpdateEngineStatus();
    }

    async Task PickPackAsync()
    {
        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("*/*");
        StartActivityForResult(intent, PackRequest);
        await Task.CompletedTask;
    }

    async Task InstallPackAsync(Uri uri)
    {
        Directory.CreateDirectory(FileSystem.PackDirectory);
        var temporaryPath = System.IO.Path.Combine(
            FileSystem.Root,
            $"faunapack_{Guid.NewGuid():N}.install");

        try
        {
            status!.Text = "Copiando FaunaPack para o armazenamento do aplicativo...";
            await using (var input = ContentResolver!.OpenInputStream(uri)
                ?? throw new InvalidOperationException("Não foi possível abrir o FaunaPack selecionado."))
            await using (var output = new System.IO.FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await input.CopyToAsync(output);
                await output.FlushAsync();
            }

            status.Text = "Validando e instalando FaunaPack...";
            var pack = await Task.Run(
                () => packManager.InstallAsync(temporaryPath).GetAwaiter().GetResult());

            await LoadCatalogOrInstalledPackAsync();
            UpdateEngineStatus();

            result!.Text =
                "FaunaPack instalado e carregado com sucesso.\n\n" +
                $"Pack: {pack.Manifest.PackName}\n" +
                $"Espécies: {pack.Entries.Count}\n" +
                $"Referências por espécie: {pack.Manifest.ReferencesPerSpecies}\n" +
                "\nO BioCLIP offline agora pode comparar a foto com este pacote.";
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    void StartManagePacks()
    {
        StartActivityForResult(new Intent(this, typeof(PackManagerActivity)), ManagePacksRequest);
    }

    // A seleção é feita na tela de gerenciamento: ao voltar, carrega o pack que ficou ativo.
    async Task SyncActivePackAsync()
    {
        try
        {
            await LoadCatalogOrInstalledPackAsync();
            UpdateEngineStatus();
        }
        catch (Exception ex)
        {
            result!.Text = $"Não foi possível carregar os FaunaPacks: {ex.Message}";
        }
    }

    // Só com a opção ligada: detecta o estado pela localização e cria o pack da região quando ela muda.
    async Task CheckRegionPacksAsync()
    {
        if (regionCheckRunning || !AppSettings.IsAutoRegionEnabled())
            return;

        regionCheckRunning = true;
        try
        {
            string? detected = null;
            var now = DateTime.UtcNow;
            if (now - AppSettings.GetLastRegionCheckUtc() >= RegionCheckInterval && LocationRegionDetector.HasPermission(this))
            {
                AppSettings.SetLastRegionCheckUtc(now);
                detected = await LocationRegionDetector.DetectStateAsync(this, CancellationToken.None);
            }

            var installedRegions = (await packManager.ListAsync()).Select(pack => pack.Region).ToList();
            var buildActive = PackBuildStateStore.Load(FileSystem.PackBuildStatePath).IsActive(DateTime.UtcNow);
            var modelReady = File.Exists(FileSystem.ModelPath);

            var plan = RegionPackPlanner.Plan(AppSettings.GetRegionState(), detected, installedRegions, buildActive, modelReady);
            AppSettings.SetRegionState(plan.Next);

            if (plan.StartRegion is not null)
                StartRegionBuild(plan.StartRegion);
        }
        catch (Exception)
        {
            // Localização indisponível ou arquivo ilegível: tenta de novo na próxima abertura.
        }
        finally
        {
            regionCheckRunning = false;
        }
    }

    void StartRegionBuild(string region)
    {
        // Como na tela de criação, libera o BioCLIP desta tela: o serviço carrega o próprio.
        engine?.Dispose();
        engine = null;

        RequestNotificationPermissionIfNeeded();
        // Região automática: 50 espécies, 5 fotos por espécie.
        PackBuildLauncher.Start(this, new PackBuildOptions
        {
            PackName = $"Animais - {region}",
            StateProvince = region,
            MaxSpecies = 50,
            ImagesPerSpecies = PackGrowthPolicy.MaxStoredImagesPerSpecies
        }.Normalized());
        result!.Text = $"Mudança de região detectada: criando um FaunaPack de {region} em segundo plano. Acompanhe pela notificação.";
    }

    void OnThemeSelected(int position)
    {
        if (position < 0 || position >= ThemeModes.Values.Length)
            return;

        var mode = ThemeModes.Values[position];
        if (mode == AppSettings.GetThemeMode())
            return;

        // Recria a tela para aplicar o tema. A foto aberta não é mantida nessa troca.
        AppSettings.SetThemeMode(mode);
        Recreate();
    }

    protected override void OnSaveInstanceState(Bundle outState)
    {
        base.OnSaveInstanceState(outState);
        if (!string.IsNullOrWhiteSpace(pendingPath))
            outState.PutString(PendingPathKey, pendingPath);
    }

    void PickImage()
    {
        StartActivityForResult(ImagePicker.Create(multiple: false, max: 1), GalleryRequest);
    }

    void LoadImageFromFile(string path, string sourceText)
    {
        var displayBitmap = ImageLoader.Load(path, 1024);
        preview!.SetImageBitmap(displayBitmap);
        previewBitmap?.Recycle();
        previewBitmap?.Dispose();
        previewBitmap = displayBitmap;
        pendingPath = path;
        // Aplica a configuração de fotos guardadas: apaga as capturas antigas, a foto aberta fica sempre.
        PhotoRetention.Apply(FileSystem.PhotoDirectory, AppSettings.GetPhotoKeepRecent(), path);

        processedPhotoCount++;
        if (processedPhotoCount >= ReleaseEarlierPhotosAt)
            ReleaseEarlierMatchBitmaps();
        identifyButton!.Enabled = true;
        status!.Text = engine?.IsReady == true
            ? $"{sourceText} pronta para identificação offline.\nCatálogo: {catalog.SourceName}."
            : $"{sourceText} carregada, mas a IA offline não está disponível. Reinstale o aplicativo.";
        result!.Text = string.Empty;
        scoreTable?.RemoveAllViews();
    }

    void ImportGalleryImage(Uri uri)
    {
        Directory.CreateDirectory(FileSystem.PhotoDirectory);
        var path = System.IO.Path.Combine(FileSystem.PhotoDirectory, $"gallery_{DateTime.UtcNow:yyyyMMdd_HHmmssfff}.jpg");

        using (var input = ContentResolver!.OpenInputStream(uri)
            ?? throw new InvalidOperationException("Não foi possível abrir a imagem selecionada."))
        using (var output = File.Create(path))
            input.CopyTo(output);

        try
        {
            LoadImageFromFile(path, "Imagem da galeria");
        }
        catch
        {
            if (File.Exists(path))
                File.Delete(path);
            throw;
        }
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        // Alguns apps de câmera devolvem "cancelado" mesmo com a foto salva; por isso a câmera é verificada pelo arquivo.
        if (resultCode != Result.Ok && requestCode != CameraRequest)
            return;

        // A tela de gerenciamento devolve OK só quando o usuário pede para atualizar um pack.
        if (requestCode == ManagePacksRequest)
        {
            var directory = data?.GetStringExtra(PackBuilderActivity.ExtraUpdatePackDirectory);
            if (!string.IsNullOrWhiteSpace(directory))
                StartPackUpdate(directory);
            return;
        }

        if (requestCode == PackRequest && data?.Data is not null)
        {
            _ = InstallPackFromActivityResultAsync(data.Data);
            return;
        }

        if (requestCode == GalleryRequest && data?.Data is not null)
        {
            try
            {
                ImportGalleryImage(data.Data);
            }
            catch (Exception ex)
            {
                result!.Text = $"Falha ao carregar a imagem: {ex.Message}";
                status!.Text = "Não foi possível carregar a imagem da galeria.";
            }
            return;
        }

        if (requestCode != CameraRequest || string.IsNullOrWhiteSpace(pendingPath))
            return;

        if (!File.Exists(pendingPath) || new FileInfo(pendingPath).Length == 0)
        {
            result!.Text = "A câmera não salvou a foto. Tente de novo.";
            return;
        }

        try
        {
            LoadImageFromFile(pendingPath, "Foto capturada");
        }
        catch (Exception ex)
        {
            result!.Text = $"Falha ao carregar a foto: {ex.Message}";
            status!.Text = "Não foi possível carregar a foto capturada.";
        }
    }

    async Task InstallPackFromActivityResultAsync(Uri uri)
    {
        try
        {
            await InstallPackAsync(uri);
        }
        catch (Exception ex)
        {
            result!.Text = $"Falha ao instalar o FaunaPack: {ex.Message}";
            UpdateEngineStatus();
        }
    }

    void OnPhotoKeepSelected(int index)
    {
        var keep = PhotoRetention.ValueAt(index);
        if (keep == AppSettings.GetPhotoKeepRecent())
            return;

        AppSettings.SetPhotoKeepRecent(keep);
        // Aplica logo na pasta, sem esperar a próxima foto.
        PhotoRetention.Apply(FileSystem.PhotoDirectory, keep, pendingPath);
    }

    // Libera as fotos de referência de identificações anteriores. Remove as views antes, para nunca desenhar bitmap reciclado.
    void ReleaseEarlierMatchBitmaps()
    {
        matchImages?.RemoveAllViews();
        foreach (var bitmap in matchBitmaps)
        {
            bitmap.Recycle();
            bitmap.Dispose();
        }
        matchBitmaps.Clear();
    }

    // Mostra as imagens de referência do animal mais provável, só quando a identificação é confiante.
    // Outras possibilidades ficam logo abaixo das fotos. Toque numa foto para abri-la em tamanho maior.
    async Task ShowMatchImagesAsync(IReadOnlyList<SpeciesMatch> matches)
    {
        // As imagens da identificação anterior saem da memória antes de carregar as novas. Antes elas se acumulavam
        // até a 6ª foto, e cada identificação confiante somava dezenas de bitmaps.
        ReleaseEarlierMatchBitmaps();
        alternatives!.Text = ResultFormatter.FormatAlternatives(matches);
        var request = ++matchImagesRequest;
        if (matches.Count == 0 || matches[0].Score < ResultFormatter.MinConfidentScore)
            return;

        // Referências do pack, em rolagem lateral. Cada imagem é decodificada fora da thread de interface,
        // uma por vez, para não travar a tela nem somar picos de memória.
        var paths = matches[0].Species.ImagePaths.Where(File.Exists).ToList();
        foreach (var path in paths)
        {
            var bitmap = await Task.Run(() =>
            {
                try
                {
                    return ImageLoader.Load(path, 320);
                }
                catch
                {
                    // Uma imagem que não abre não impede as outras nem o resultado.
                    return null;
                }
            });

            if (bitmap is null)
                continue;

            // Veio uma identificação mais nova enquanto esta carregava: descarta esta imagem.
            if (request != matchImagesRequest)
            {
                bitmap.Recycle();
                bitmap.Dispose();
                return;
            }

            matchBitmaps.Add(bitmap);
            var view = new ImageView(this);
            view.SetBackgroundColor(Color.Rgb(238, 238, 238));
            view.SetScaleType(ImageView.ScaleType.CenterCrop);
            view.SetImageBitmap(bitmap);
            var imagePath = path;
            view.Click += (_, _) => StartActivity(ImageViewerActivity.CreateIntent(this, imagePath));
            matchImages!.AddView(view, new LinearLayout.LayoutParams(Dp(150), Dp(160)) { RightMargin = Dp(8) });
        }
    }

    // Só identificações confiantes geram pontos (ou registro). Texto curto, adicionado ao resultado.
    string ScoreNote(IReadOnlyList<SpeciesMatch> matches)
    {
        if (matches.Count == 0 || matches[0].Score < ResultFormatter.MinConfidentScore)
            return "";

        var outcome = new ScoreStore().Record(matches[0].Species);

        // A tabela de pontos vai no próprio layout (scoreTable); o texto traz só avisos e critérios.
        BuildScoreTable(outcome);

        var lines = new List<string>();
        if (outcome.Risk == SpeciesRisk.Threatened)
            lines.Add("Espécie ameaçada: registrada, sem pontos.");
        if (outcome.Risk == SpeciesRisk.Dangerous)
            lines.Add("Aviso: espécie perigosa. Não se aproxime.");
        lines.Add($"Pontuação acumulada: {outcome.Total}.");
        return "\n\n" + string.Join("\n", lines);
    }

    // Tabela da pontuação, no estilo de planilha: nome à esquerda, valor à direita, linhas separadas.
    void BuildScoreTable(ScoreOutcome outcome)
    {
        scoreTable!.RemoveAllViews();
        if (outcome.Risk == SpeciesRisk.Threatened)
            return;

        AddScoreRow("Pontuação", "Valor", header: true);
        var repeat = outcome.PreviousRecords > 0 ? $" (registro nº {outcome.PreviousRecords + 1})" : "";
        AddScoreRow($"Individual{repeat}", outcome.Awarded.ToString());
        AddScoreRow("Primeira descoberta", BonusText(outcome.FirstDiscovery));
        AddScoreRow("Explorador", BonusText(outcome.Explorer));
        AddScoreRow("Colecionador", BonusText(outcome.Collector));
        AddScoreRow("Total", outcome.Earned.ToString(), bold: true);
    }

    static string BonusText(int points) => points > 0 ? $"+{points}" : "0";

    void AddScoreRow(string label, string value, bool header = false, bool bold = false)
    {
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        row.SetPadding(0, Dp(10), 0, Dp(10));

        var name = new TextView(this) { Text = label, TextSize = header ? 14 : 16 };
        name.SetTextColor(HudText);
        var amount = new TextView(this) { Text = value, TextSize = header ? 14 : 16 };
        amount.SetTextColor(HudText);
        amount.Gravity = GravityFlags.End;
        if (header || bold)
        {
            name.SetTypeface(null, TypefaceStyle.Bold);
            amount.SetTypeface(null, TypefaceStyle.Bold);
        }

        row.AddView(name, new LinearLayout.LayoutParams(0, -2, 1f));
        row.AddView(amount, new LinearLayout.LayoutParams(-2, -2));
        scoreTable!.AddView(row, new LinearLayout.LayoutParams(-1, -2));

        var divider = new View(this);
        divider.SetBackgroundColor(Color.Argb(70, 128, 128, 128));
        scoreTable.AddView(divider, new LinearLayout.LayoutParams(-1, Dp(1)));
    }

    async Task IdentifyAsync()
    {
        if (engine?.IsReady != true || string.IsNullOrWhiteSpace(pendingPath))
        {
            result!.Text = "Tire uma foto (ou escolha da galeria) antes de identificar. Se já fez isso, a IA offline ainda está carregando.";
            return;
        }

        if (catalog.Count == 0)
        {
            result!.Text = "Nenhuma espécie com embedding disponível no pacote atual.";
            return;
        }

        identifyButton!.Enabled = false;
        scoreTable?.RemoveAllViews();
        status!.Text = "Analisando foto com BioCLIP offline...";

        try
        {
            var imagePath = pendingPath;
            var embedding = await Task.Run(() => engine.EncodeImage(imagePath));
            var matches = catalog.Search(embedding, 5);
            result!.Text = ResultFormatter.Format(matches, includeAlternatives: false) + ScoreNote(matches);
            _ = ShowMatchImagesAsync(matches);
            status!.Text = "Identificação concluída.";
        }
        catch (Exception ex)
        {
            result!.Text = $"Falha na identificação: {ex.Message}";
            status!.Text = "Erro no mecanismo offline.";
        }
        finally
        {
            identifyButton.Enabled = true;
        }
    }

    int Dp(int value) => (int)(value * Resources!.DisplayMetrics!.Density);

    protected override void OnDestroy()
    {
        // Invalida carregamentos em andamento e libera os bitmaps da identificação.
        matchImagesRequest++;
        ReleaseEarlierMatchBitmaps();
        engine?.Dispose();
        engine = null;
        previewBitmap?.Dispose();
        previewBitmap = null;
        base.OnDestroy();
    }
}
