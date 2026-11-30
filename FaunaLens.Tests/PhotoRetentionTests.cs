using FaunaLens.Services;
using Xunit;

namespace FaunaLens.Tests;

public sealed class PhotoRetentionTests
{
    static readonly DateTime Start = new(2026, 11, 30, 10, 0, 0, DateTimeKind.Utc);

    // Sete fotos, da mais antiga (p1) à mais recente (p7).
    static List<(string FullPath, DateTime Written)> Seven() =>
        Enumerable.Range(1, 7)
            .Select(i => ($"/captures/p{i}.jpg", Start.AddMinutes(i)))
            .ToList();

    [Fact]
    public void KeepAllDeletesNothing()
    {
        Assert.Empty(PhotoRetention.SelectToDelete(Seven(), PhotoRetention.KeepAll));
    }

    [Fact]
    public void KeepFiveDeletesTheTwoOldest()
    {
        var delete = PhotoRetention.SelectToDelete(Seven(), 5);

        Assert.Equal(new[] { "/captures/p1.jpg", "/captures/p2.jpg" }, delete.OrderBy(p => p).ToArray());
    }

    [Fact]
    public void OpenPhotoIsKeptEvenWhenItIsOld()
    {
        var delete = PhotoRetention.SelectToDelete(Seven(), 5, exclude: "/captures/p1.jpg");

        Assert.DoesNotContain("/captures/p1.jpg", delete);
        Assert.Equal(2, delete.Count);
        Assert.Contains("/captures/p2.jpg", delete);
        Assert.Contains("/captures/p3.jpg", delete);
    }

    [Fact]
    public void FewerPhotosThanLimitDeletesNothing()
    {
        var three = Seven().Take(3).ToList();

        Assert.Empty(PhotoRetention.SelectToDelete(three, 5));
    }

    [Fact]
    public void SettingIndexMapsToValueAndBack()
    {
        Assert.Equal(PhotoRetention.KeepAll, PhotoRetention.ValueAt(0));
        Assert.Equal(PhotoRetention.KeepRecent, PhotoRetention.ValueAt(1));
        Assert.Equal(0, PhotoRetention.IndexOf(PhotoRetention.KeepAll));
        Assert.Equal(1, PhotoRetention.IndexOf(PhotoRetention.KeepRecent));
    }
}
