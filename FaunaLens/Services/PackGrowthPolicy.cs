namespace FaunaLens.Services;

// Regras de ampliação de um pack. Sem dependências do Android, para que os testes consigam compilar este arquivo.
public static class PackGrowthPolicy
{
    // Fotos guardadas por espécie (arquivos no pack e no aparelho). Cinco bastam para mostrar e mantêm o pack pequeno
    // (com 50 por espécie, os packs passavam de 1 GB no aparelho). Packs com mais fotos guardadas são reduzidos na importação.
    public const int MaxStoredImagesPerSpecies = FaunaPackBuilder.PackLimits.MaxStoredImagesPerSpecies;

    // Fotos que podem entrar no cálculo do embedding de uma espécie. As que passam das guardadas são processadas e
    // descartadas: só o vetor delas fica no pack (formato 3).
    public const int MaxImagesPerSpecies = FaunaPackBuilder.PackLimits.MaxImagesPerSpecies;

    // Fotos por espécie na criação automática por região: mais fotos no embedding identificam melhor,
    // e só as 5 primeiras ficam guardadas.
    public const int AutoRegionImagesPerSpecies = 20;

    // A cada N espécies novas, uma espécie que já está no pack recebe imagens novas.
    public const int NewAnimalsPerRepeat = 5;

    // Intervalo entre salvamentos parciais da criação. Cada salvamento regrava o pack inteiro,
    // então não pode ser curto demais; e precisa ser curto o bastante para não perder muito trabalho.
    public static readonly TimeSpan CheckpointInterval = TimeSpan.FromMinutes(3);

    // Indica se já passou tempo suficiente desde o último salvamento parcial.
    public static bool ShouldCheckpoint(DateTime lastSavedUtc, DateTime nowUtc, TimeSpan interval) =>
        nowUtc - lastSavedUtc >= interval;

    // Quantas fotos novas uma espécie ainda pode usar no embedding sem passar do limite.
    // existingImages conta as guardadas e as usadas só no embedding.
    public static int NewImagesAllowed(int existingImages, int requested)
    {
        var room = MaxImagesPerSpecies - Math.Max(0, existingImages);
        return Math.Clamp(Math.Min(requested, room), 0, MaxImagesPerSpecies);
    }

    // Ordem de processamento: 5 espécies novas, 1 já existente, e assim por diante.
    // Quando uma das listas acaba, a outra segue sozinha.
    public static List<T> Order<T>(IReadOnlyList<T> newAnimals, IReadOnlyList<T> repeatedAnimals)
    {
        var output = new List<T>(newAnimals.Count + repeatedAnimals.Count);
        var nextNew = 0;
        var nextRepeat = 0;
        var newSinceRepeat = 0;

        while (nextNew < newAnimals.Count || nextRepeat < repeatedAnimals.Count)
        {
            var repeatTurn = nextRepeat < repeatedAnimals.Count
                && (newSinceRepeat >= NewAnimalsPerRepeat || nextNew >= newAnimals.Count);

            if (repeatTurn)
            {
                output.Add(repeatedAnimals[nextRepeat++]);
                newSinceRepeat = 0;
            }
            else
            {
                output.Add(newAnimals[nextNew++]);
                newSinceRepeat++;
            }
        }

        return output;
    }
}
