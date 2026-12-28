using FaunaPackBuilder;
using Xunit;

namespace FaunaLens.Tests;

public class ImageFilterTests
{
    // Vetores de 2 dimensões bastam: bom = (1,0), morto = (0,1), pegada = (-1,0), distante = (0,-1).
    const string TextsJson = """
    {
      "scale": 100,
      "reject": { "morto": 0.5, "pegada": 0.6 },
      "min_good": 0.15, "min_keep": 3, "min_luminance": 15,
      "groups": {
        "bom": { "prompts": ["a"], "vectors": [[1, 0]] },
        "morto": { "prompts": ["b"], "vectors": [[0, 1]] },
        "pegada": { "prompts": ["c"], "vectors": [[-1, 0]] },
        "distante": { "prompts": ["d"], "vectors": [[0, -1]] }
      }
    }
    """;

    static ClipTexts Texts() => ClipTexts.Parse(TextsJson);

    [Fact]
    public void LivingAnimalIsAccepted()
    {
        var verdict = ImageFilter.Classify(Texts(), new[] { 1f, 0f });

        Assert.False(verdict.Rejected);
        Assert.Equal("bom", verdict.Top);
        Assert.True(verdict.Good > 0.99);
    }

    [Fact]
    public void DeadAnimalIsRejectedWithTheReason()
    {
        var verdict = ImageFilter.Classify(Texts(), new[] { 0.6f, 0.8f });

        Assert.True(verdict.Rejected);
        Assert.Equal("morto", verdict.Reason);
    }

    [Fact]
    public void FootprintIsRejected()
    {
        var verdict = ImageFilter.Classify(Texts(), new[] { -1f, 0f });

        Assert.True(verdict.Rejected);
        Assert.Equal("pegada", verdict.Reason);
    }

    [Fact]
    public void FarAwayAnimalIsNotRejectedOnlyRankedLower()
    {
        var verdict = ImageFilter.Classify(Texts(), new[] { 0f, -1f });

        Assert.Equal("distante", verdict.Top);
        Assert.False(verdict.Rejected);
        Assert.True(verdict.Good < 0.01);
    }

    [Fact]
    public void GroupBelowItsLimitDoesNotReject()
    {
        // "morto" é o grupo mais provável, mas com menos de 0,5 por causa de um grupo parecido: não recusa.
        var json = TextsJson.Replace("\"reject\": { \"morto\": 0.5", "\"reject\": { \"morto\": 1.5");
        var verdict = ImageFilter.Classify(ClipTexts.Parse(json), new[] { 0.6f, 0.8f });

        Assert.Equal("morto", verdict.Top);
        Assert.False(verdict.Rejected);
    }

    [Fact]
    public void TextsWithoutTheGoodGroupAreRejected() =>
        Assert.Throws<InvalidDataException>(() => ClipTexts.Parse("""{ "groups": { "morto": { "vectors": [[0,1]] } } }"""));

    [Fact]
    public void NearlyBlackPhotosAreTooDark()
    {
        Assert.True(ImageFilter.IsTooDark(Texts(), 4));
        Assert.False(ImageFilter.IsTooDark(Texts(), 80));
    }

    static ImageCandidate C(int id, double good, long gbif = 0, string creator = "", float x = 1, float y = 0) =>
        new(id, new[] { x, y }, good, gbif == 0 ? id : gbif, creator);

    [Fact]
    public void KeepTakesTheBestPhotosUpToTheLimit()
    {
        var accepted = new[] { C(0, 0.3), C(1, 0.9), C(2, 0.6), C(3, 0.5), C(4, 0.4) };

        var kept = ImageFilter.Keep(Texts(), accepted, 3);

        Assert.Equal(new[] { 1, 2, 3 }, kept.Select(item => item.Id));
    }

    [Fact]
    public void SpeciesWithFewGoodPhotosIsCompletedWithTheBestOfTheRest()
    {
        var accepted = new[] { C(0, 0.9), C(1, 0.05), C(2, 0.04), C(3, 0.01) };

        var kept = ImageFilter.Keep(Texts(), accepted, 75);

        // MinKeep = 3: a foto boa e as duas melhores das fracas.
        Assert.Equal(new[] { 0, 1, 2 }, kept.Select(item => item.Id));
    }

    [Fact]
    public void WeakPhotosAreDroppedWhenThereAreEnoughGoodOnes()
    {
        var accepted = new[] { C(0, 0.9), C(1, 0.8), C(2, 0.7), C(3, 0.01) };

        var kept = ImageFilter.Keep(Texts(), accepted, 75);

        Assert.DoesNotContain(kept, item => item.Id == 3);
    }

    [Fact]
    public void ReferencesPreferDifferentObservationsAndAuthors()
    {
        var accepted = new[]
        {
            C(0, 0.90, gbif: 10, creator: "Ana"),
            C(1, 0.89, gbif: 10, creator: "Ana"),   // mesma observação da primeira
            C(2, 0.80, gbif: 20, creator: "Bia"),
            C(3, 0.79, gbif: 30, creator: "Caio"),
        };

        var references = ImageFilter.PickReferences(accepted, 3);

        Assert.Equal(new[] { 0, 2, 3 }, references.Select(item => item.Id));
    }

    [Fact]
    public void ReferencesAreDeterministicAndLimited()
    {
        var accepted = Enumerable.Range(0, 20).Select(i => C(i, 0.5 + i * 0.01, creator: $"A{i}", x: 1, y: i * 0.01f)).ToList();

        var first = ImageFilter.PickReferences(accepted, 5).Select(item => item.Id).ToList();
        var second = ImageFilter.PickReferences(accepted.AsEnumerable().Reverse().ToList(), 5).Select(item => item.Id).ToList();

        Assert.Equal(5, first.Count);
        Assert.Equal(first, second);
    }

    [Fact]
    public void ReferencesWithFewPhotosReturnAllOfThem()
    {
        Assert.Equal(2, ImageFilter.PickReferences(new[] { C(0, 0.5), C(1, 0.4) }, 5).Count);
        Assert.Empty(ImageFilter.PickReferences(Array.Empty<ImageCandidate>(), 5));
    }
}
