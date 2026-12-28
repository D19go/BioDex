using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace FaunaPackCli;

// Mesmo cálculo do BioClipEngine do app e do gerador Windows (recorte central 224, normalização CLIP),
// para que os embeddings gerados aqui sejam comparáveis aos do aparelho. Usa SkiaSharp, que roda no Linux.
public sealed class ImageEncoder : IDisposable
{
    const int Size = 224;
    readonly InferenceSession session;
    readonly string inputName;

    public ImageEncoder(string modelPath)
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_BASIC,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount),
            InterOpNumThreads = 1
        };

        session = new InferenceSession(modelPath, options);
        inputName = session.InputMetadata.Keys.First();
    }

    public float[] Encode(byte[] imageBytes)
    {
        var values = Preprocess(imageBytes);
        var tensor = new DenseTensor<float>(values, new[] { 1, 3, Size, Size });
        using var results = session.Run(new[] { NamedOnnxValue.CreateFromTensor(inputName, tensor) });
        var output = results.First().AsTensor<float>().ToArray();
        Normalize(output);
        return output;
    }

    // Miniatura para o pacote: lado maior de até 512 px, JPEG. Mesmo tamanho que o gerador Windows grava.
    public static byte[] MakeThumbnail(byte[] imageBytes, int maxSize = 512, int quality = 82)
    {
        using var source = SKBitmap.Decode(imageBytes) ?? throw new InvalidOperationException("Imagem inválida.");
        var scale = Math.Min(1d, Math.Min((double)maxSize / source.Width, (double)maxSize / source.Height));
        var width = Math.Max(1, (int)Math.Round(source.Width * scale));
        var height = Math.Max(1, (int)Math.Round(source.Height * scale));

        using var resized = source.Resize(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque), SKFilterQuality.High)
            ?? throw new InvalidOperationException("Não foi possível redimensionar a imagem.");
        using var image = SKImage.FromBitmap(resized);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, quality);
        return data.ToArray();
    }

    // Brilho médio (0 a 255) de uma imagem reduzida; serve para descartar fotos quase pretas.
    public static double MeanLuminance(byte[] imageBytes)
    {
        using var source = SKBitmap.Decode(imageBytes) ?? throw new InvalidOperationException("Imagem inválida.");
        using var small = source.Resize(new SKImageInfo(48, 48, SKColorType.Bgra8888, SKAlphaType.Opaque), SKFilterQuality.Low)
            ?? throw new InvalidOperationException("Não foi possível reduzir a imagem.");
        var pixels = small.Bytes;
        double sum = 0;
        for (var i = 0; i < 48 * 48; i++)
            sum += 0.299 * pixels[i * 4 + 2] + 0.587 * pixels[i * 4 + 1] + 0.114 * pixels[i * 4];
        return sum / (48 * 48);
    }

    static float[] Preprocess(byte[] imageBytes)
    {
        using var source = SKBitmap.Decode(imageBytes) ?? throw new InvalidOperationException("Imagem inválida.");
        var scale = Math.Max((float)Size / source.Width, (float)Size / source.Height);
        var width = Math.Max(Size, (int)Math.Round(source.Width * scale));
        var height = Math.Max(Size, (int)Math.Round(source.Height * scale));

        using var resized = source.Resize(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque), SKFilterQuality.High)
            ?? throw new InvalidOperationException("Não foi possível redimensionar a imagem.");

        var left = Math.Max(0, (width - Size) / 2);
        var top = Math.Max(0, (height - Size) / 2);
        using var crop = new SKBitmap(Size, Size, SKColorType.Bgra8888, SKAlphaType.Opaque);
        if (!resized.ExtractSubset(crop, new SKRectI(left, top, left + Size, top + Size)))
            throw new InvalidOperationException("Não foi possível recortar a imagem.");

        // Bgra8888: bytes na ordem B, G, R, A.
        var pixels = crop.Bytes;
        var data = new float[3 * Size * Size];
        for (var i = 0; i < Size * Size; i++)
        {
            var b = pixels[i * 4] / 255f;
            var g = pixels[i * 4 + 1] / 255f;
            var r = pixels[i * 4 + 2] / 255f;
            data[i] = (r - 0.48145466f) / 0.26862954f;
            data[Size * Size + i] = (g - 0.4578275f) / 0.26130258f;
            data[2 * Size * Size + i] = (b - 0.40821073f) / 0.27577711f;
        }

        return data;
    }

    static void Normalize(float[] vector)
    {
        double sum = 0;
        foreach (var value in vector) sum += value * value;
        var norm = Math.Sqrt(sum);
        if (norm == 0) return;
        for (var i = 0; i < vector.Length; i++) vector[i] = (float)(vector[i] / norm);
    }

    public void Dispose() => session.Dispose();
}
