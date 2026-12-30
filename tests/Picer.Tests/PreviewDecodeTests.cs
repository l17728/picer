using Picer.Core.Imaging;
using Picer.Core.Vision;

namespace Picer.Tests;

public sealed class PreviewDecodeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DiskBudgetEvictsOnlyOldOwnedEntries(bool agent)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string Entry(char key) => Path.Combine(root.FullName, agent
                ? $"42.agent-{new string(key, 64)}.v1.jpg" : $"v1-{new string(key, 64)}.jpg");
            foreach (var path in new[] { Entry('a'), Entry('b'), Entry('z'), Path.Combine(root.FullName, "42.v1.jpg") })
            {
                File.WriteAllBytes(path, new byte[100]);
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-1));
                File.SetLastAccessTimeUtc(path, DateTime.UtcNow.AddDays(-1));
            }
            File.SetLastAccessTimeUtc(Entry('b'), DateTime.UtcNow);
            var budget = new Picer.Core.Thumbnails.ThumbnailDiskBudget(root.FullName, agent, 150);
            Assert.Equal(1, budget.Trim(long.MaxValue));
            Assert.False(File.Exists(Entry('a')));
            Assert.Equal(3, root.GetFiles().Length);
            Assert.Equal(0, budget.Trim(0));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void JpegPreviewUsesReducedDecodeWithoutChangingFullLoad()
    {
        using var original = new RasterImage(2048, 1024, new RgbPixel(120, 40, 30));
        using var buffer = new MemoryStream();
        original.SaveAsJpeg(buffer);
        buffer.Position = 0;
        using var small = RasterImage.LoadPreview(buffer, 256);
        Assert.InRange(small.Width, 256, 1024);
        Assert.Equal(small.Height * 2, small.Width);
        small.FitPreview(160);
        Assert.Equal((160, 80), (small.Width, small.Height));
        small.FitPreview(256);
        Assert.Equal((160, 80), (small.Width, small.Height));
        buffer.Position = 0;
        using var full = RasterImage.Load(buffer);
        Assert.Equal(2048, full.Width);
        using var crop = FaceThumbnailCropper.CropInPlace(small, new(0.9f, 0.9f, 0.1f, 0.1f));
        using var result = RasterImage.Load(crop);
        Assert.Equal((160, 160), (result.Width, result.Height));
        Assert.InRange(result[0, 0].R, (byte)110, (byte)130);
    }
}
