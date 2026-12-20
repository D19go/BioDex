using System.Globalization;
using Android.App;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Android.Widget;
using FaunaLens.Services;

namespace FaunaLens;

// Histórico de identificações: foto, nome do animal, data e pontos ganhos, com o total acumulado no alto.
[Activity(Label = "Histórico", Exported = false, ScreenOrientation = ScreenOrientation.Portrait)]
public sealed class HistoryActivity : Activity
{
    readonly List<Bitmap> thumbnails = new();
    bool destroyed;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        ThemeController.Apply(this);
        base.OnCreate(savedInstanceState);

        var root = new LinearLayout(this) { Orientation = Orientation.Vertical };
        root.SetPadding(32, 24, 32, 24);
        root.SetOnApplyWindowInsetsListener(new SystemBarInsetsListener(32, 24));

        root.AddView(new TextView(this) { Text = "Histórico", TextSize = 22 });
        root.AddView(new TextView(this)
        {
            Text = $"Pontos ganhos no total: {ScoreStore.TotalPoints}",
            TextSize = 16
        });

        var scroll = new ScrollView(this);
        var list = new LinearLayout(this) { Orientation = Orientation.Vertical };
        list.SetPadding(0, Dp(12), 0, 0);
        scroll.AddView(list);
        root.AddView(scroll, new LinearLayout.LayoutParams(-1, -1));
        SetContentView(BottomNavigation.Wrap(this, root));

        var log = new HistoryLog(FileSystem.HistoryDirectory);
        var entries = log.Load();
        if (entries.Count == 0)
        {
            list.AddView(new TextView(this)
            {
                Text = "Nenhuma identificação ainda. Identifique um animal para ele aparecer aqui.",
                TextSize = 15
            });
            return;
        }

        foreach (var entry in entries)
            list.AddView(BuildRow(log, entry), new LinearLayout.LayoutParams(-1, -2));
    }

    View BuildRow(HistoryLog log, HistoryEntry entry)
    {
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        row.SetPadding(0, Dp(8), 0, Dp(8));

        var photo = new ImageView(this);
        photo.SetScaleType(ImageView.ScaleType.CenterCrop);
        row.AddView(photo, new LinearLayout.LayoutParams(Dp(72), Dp(72)) { RightMargin = Dp(12) });
        if (!string.IsNullOrWhiteSpace(entry.Photo))
            _ = LoadThumbnailAsync(photo, log.PhotoPath(entry.Photo));

        var texts = new LinearLayout(this) { Orientation = Orientation.Vertical };
        texts.AddView(new TextView(this)
        {
            Text = string.IsNullOrWhiteSpace(entry.CommonName) ? entry.ScientificName : entry.CommonName,
            TextSize = 16
        });
        if (!string.IsNullOrWhiteSpace(entry.CommonName) && !string.IsNullOrWhiteSpace(entry.ScientificName))
            texts.AddView(new TextView(this) { Text = entry.ScientificName, TextSize = 13 });
        texts.AddView(new TextView(this)
        {
            Text = entry.Utc.ToLocalTime().ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture),
            TextSize = 12
        });
        row.AddView(texts, new LinearLayout.LayoutParams(0, -2, 1f));

        row.AddView(new TextView(this) { Text = $"+{entry.Points} pts", TextSize = 16 });
        return row;
    }

    async Task LoadThumbnailAsync(ImageView target, string path)
    {
        var bitmap = await Task.Run(() => File.Exists(path) ? BitmapFactory.DecodeFile(path) : null);
        if (bitmap is null)
            return;

        if (destroyed)
        {
            bitmap.Recycle();
            return;
        }

        thumbnails.Add(bitmap);
        target.SetImageBitmap(bitmap);
    }

    int Dp(int value) => (int)(value * Resources!.DisplayMetrics!.Density);

    protected override void OnDestroy()
    {
        destroyed = true;
        foreach (var bitmap in thumbnails)
            bitmap.Recycle();
        thumbnails.Clear();
        base.OnDestroy();
    }
}
