using System.Globalization;
using Android.App;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Android.Widget;
using FaunaLens.Models;
using FaunaLens.Services;

namespace FaunaLens;

// Propriedades de um FaunaPack: dados gerais e, para cada espécie, o nome e quantas imagens o pack tem.
[Activity(Label = "Propriedades do FaunaPack", Exported = false, ScreenOrientation = ScreenOrientation.Portrait)]
public sealed class PackPropertiesActivity : Activity
{
    public const string ExtraPackDirectory = "pack_directory";

    LinearLayout? content;

    // Miniaturas: no máximo duas decodificações ao mesmo tempo. Antes, uma tarefa por imagem de todo o pack
    // disparava junto, o que travava a tela e podia estourar a memória em packs grandes.
    readonly SemaphoreSlim thumbnailGate = new(2);
    readonly List<Android.Graphics.Bitmap> thumbnails = new();
    bool destroyed;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        ThemeController.Apply(this);
        base.OnCreate(savedInstanceState);

        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        root.SetPadding(32, 24, 32, 24);
        root.SetOnApplyWindowInsetsListener(new SystemBarInsetsListener(32, 24));

        var scroll = new ScrollView(this);
        content = new LinearLayout(this) { Orientation = Orientation.Vertical };
        scroll.AddView(content);
        root.AddView(scroll, new LinearLayout.LayoutParams(-1, -1));
        SetContentView(BottomNavigation.Wrap(this, root));

        var directory = Intent?.GetStringExtra(ExtraPackDirectory);
        _ = ShowAsync(directory);
    }

    async Task ShowAsync(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            AddText("Pack não informado.");
            return;
        }

        try
        {
            var pack = await new FaunaPackReader().LoadForInspectionAsync(directory);
            Render(pack);
        }
        catch (Exception ex)
        {
            AddText($"Não foi possível ler o pack: {ex.Message}");
        }
    }

    void Render(FaunaPackData pack)
    {
        var manifest = pack.Manifest;
        var settings = manifest.BuildSettings;
        var target = manifest.ReferencesPerSpecies;
        var totalImages = pack.Entries.Sum(entry => entry.Species.ImagePaths.Count);
        var partial = pack.Entries.Count(entry => entry.Species.ImagePaths.Count < target);
        var missing = pack.Entries.Sum(entry => entry.References.Count - entry.Species.ImagePaths.Count);

        var region = settings is null
            ? "não informada"
            : FaunaPackManager.RegionLabel(settings.Country, settings.StateProvince) + $" · {settings.Country}";

        var created = DateTime.TryParse(manifest.CreatedUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var utc)
            ? utc.ToLocalTime().ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture)
            : "não informada";

        AddTitle(manifest.PackName);
        AddText($"Identificador: {manifest.PackId}\nRegião: {region}\nCriado em: {created}");

        AddHeading("Resumo");
        // Esta leitura não calcula o embedding: o total vem do species.json (fotos guardadas + só embedding).
        var embeddingSamples = pack.Entries.Sum(entry => entry.References.Count + entry.ExtraSamples);
        var summary = $"{pack.Entries.Count} espécies · {totalImages} imagens guardadas · {embeddingSamples} fotos no embedding";
        summary += partial == 0
            ? $"\nTodas as espécies têm {target} imagens."
            : $"\n{partial} espécie(s) com menos de {target} imagens (pack parcial).";
        if (missing > 0)
            summary += $"\n{missing} imagem(ns) do pack não estão no aparelho.";
        if (pack.Entries.Count == 0)
            summary = "O pack não tem espécies.";
        AddText(summary);

        if (settings is not null)
        {
            var licenses = settings.AllowBySa ? "CC0, CC BY e CC BY-SA" : "CC0 e CC BY";
            var perRound = settings.ImagesPerSpecies > 0 ? $"{settings.ImagesPerSpecies} imagens por espécie em cada criação" : "";
            AddText($"Criação: até {settings.MaxSpecies} espécies, {settings.SearchPages} páginas do GBIF, licenças {licenses}.\n{perRound}".TrimEnd());
        }

        AddHeading("Espécies");
        foreach (var entry in pack.Entries)
        {
            var species = entry.Species;
            var name = string.IsNullOrWhiteSpace(species.CommonName) ? species.ScientificName : species.CommonName;
            var count = entry.Species.ImagePaths.Count;
            // Todas as fotos que entram no embedding: as guardadas mais as usadas só no embedding (sem arquivo).
            var samples = entry.References.Count + entry.ExtraSamples;
            var line = new TextView(this) { TextSize = 15 };
            line.SetIncludeFontPadding(true);
            line.Text = $"{name}\n{species.ScientificName} · {count} {(count == 1 ? "imagem guardada" : "imagens guardadas")} · {samples} no embedding";
            line.SetPadding(0, 12, 0, 4);
            content!.AddView(line);
            content.AddView(BuildReferenceRow(species.ImagePaths));
        }
    }

    // Referências visuais da espécie, em rolagem lateral. Mostra só as imagens já baixadas; carregam em segundo plano.
    View BuildReferenceRow(IReadOnlyList<string> paths)
    {
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };

        foreach (var path in paths.Where(System.IO.File.Exists))
        {
            var view = new ImageView(this);
            view.SetBackgroundColor(Android.Graphics.Color.Rgb(238, 238, 238));
            view.SetScaleType(ImageView.ScaleType.CenterCrop);
            view.Click += (_, _) => StartActivity(ImageViewerActivity.CreateIntent(this, path));
            row.AddView(view, new LinearLayout.LayoutParams(Dp(120), Dp(120)) { RightMargin = Dp(8) });
            _ = LoadThumbnailAsync(path, view);
        }

        var scroll = new HorizontalScrollView(this) { HorizontalScrollBarEnabled = false };
        scroll.SetPadding(0, 0, 0, 16);
        scroll.AddView(row, new FrameLayout.LayoutParams(-2, -2));
        return scroll;
    }

    async Task LoadThumbnailAsync(string path, ImageView view)
    {
        await thumbnailGate.WaitAsync();
        Android.Graphics.Bitmap? bitmap = null;
        try
        {
            if (destroyed)
                return;

            bitmap = await Task.Run(() =>
            {
                try
                {
                    return ImageLoader.Load(path, 240);
                }
                catch
                {
                    return null;
                }
            });
        }
        finally
        {
            thumbnailGate.Release();
        }

        if (bitmap is null)
            return;

        // A tela pode ter sido fechada enquanto a imagem carregava.
        if (destroyed)
        {
            bitmap.Recycle();
            bitmap.Dispose();
            return;
        }

        thumbnails.Add(bitmap);
        view.SetImageBitmap(bitmap);
    }

    protected override void OnDestroy()
    {
        destroyed = true;
        foreach (var bitmap in thumbnails)
        {
            bitmap.Recycle();
            bitmap.Dispose();
        }

        thumbnails.Clear();
        base.OnDestroy();
    }

    int Dp(int value) => (int)(value * Resources!.DisplayMetrics!.Density);

    void AddTitle(string text)
    {
        var view = new TextView(this) { Text = text, TextSize = 24 };
        view.SetTypeface(null, Android.Graphics.TypefaceStyle.Bold);
        content!.AddView(view);
    }

    void AddHeading(string text)
    {
        var view = new TextView(this) { Text = text, TextSize = 18 };
        view.SetTypeface(null, Android.Graphics.TypefaceStyle.Bold);
        view.SetPadding(0, 32, 0, 8);
        content!.AddView(view);
    }

    void AddText(string text)
    {
        content!.AddView(new TextView(this) { Text = text });
    }
}
