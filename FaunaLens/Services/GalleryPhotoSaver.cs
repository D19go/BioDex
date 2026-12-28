using Android.Content;
using Android.Media;
using Android.OS;
using Android.Provider;

namespace FaunaLens.Services;

// Guarda uma cópia da foto tirada pelo app na galeria do aparelho (Imagens/FaunaLens).
// A cópia fica fora da pasta do app: continua lá se o app for desinstalado e aparece em qualquer galeria.
public static class GalleryPhotoSaver
{
    public const string FolderName = "FaunaLens";

    public static string FileNameFor(DateTime now) => $"FaunaLens_{now:yyyyMMdd_HHmmss}.jpg";

    // Devolve true quando a cópia foi gravada. Qualquer falha devolve false e a foto segue na pasta interna do app.
    public static bool Save(Context context, string sourcePath)
    {
        try
        {
            if (!File.Exists(sourcePath))
                return false;

            var name = FileNameFor(DateTime.Now);
            return Build.VERSION.SdkInt >= BuildVersionCodes.Q
                ? SaveWithMediaStore(context, sourcePath, name)
                : SaveToPublicFolder(context, sourcePath, name);
        }
        catch
        {
            return false;
        }
    }

    // Android 10 ou mais novo: o MediaStore grava na galeria sem pedir permissão.
    static bool SaveWithMediaStore(Context context, string sourcePath, string name)
    {
        var resolver = context.ContentResolver;
        if (resolver is null)
            return false;

        var values = new ContentValues();
        values.Put("_display_name", name);
        values.Put("mime_type", "image/jpeg");
        values.Put("relative_path", $"Pictures/{FolderName}");
        values.Put("is_pending", 1);

        var uri = resolver.Insert(MediaStore.Images.Media.ExternalContentUri!, values);
        if (uri is null)
            return false;

        try
        {
            using (var output = resolver.OpenOutputStream(uri)
                ?? throw new IOException("Não foi possível gravar na galeria."))
            using (var input = File.OpenRead(sourcePath))
                input.CopyTo(output);

            var done = new ContentValues();
            done.Put("is_pending", 0);
            resolver.Update(uri, done, null, null);
            return true;
        }
        catch
        {
            resolver.Delete(uri, null, null);
            return false;
        }
    }

    // Android 9 ou mais antigo: copia para Imagens/FaunaLens e avisa a galeria.
    static bool SaveToPublicFolder(Context context, string sourcePath, string name)
    {
        var pictures = Android.OS.Environment.GetExternalStoragePublicDirectory(Android.OS.Environment.DirectoryPictures);
        if (pictures is null)
            return false;

        var folder = Path.Combine(pictures.AbsolutePath, FolderName);
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, name);
        File.Copy(sourcePath, target, overwrite: true);
        MediaScannerConnection.ScanFile(context, new[] { target }, new[] { "image/jpeg" }, null);
        return true;
    }
}
