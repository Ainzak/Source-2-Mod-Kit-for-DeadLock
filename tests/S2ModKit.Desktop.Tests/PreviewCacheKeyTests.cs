using S2ModKit.Adapters.Preview;
using S2ModKit.Desktop;

namespace S2ModKit.Desktop.Tests;

public sealed class PreviewCacheKeyTests
{
    [Fact]
    public void ReuseRequiresTheSameModelSceneMountOrderAndArchiveVersions()
    {
        using var root = new ModTestRoot();
        var index = root.In("pak99_dir.vpk");
        var segment = root.In("pak99_000.vpk");
        var map = root.In("scene.vpk");
        foreach (var file in new[] { index, segment, map })
        {
            File.WriteAllBytes(file, [1]);
        }

        var options = new PreviewSessionOptions([index, map], "hero", SceneMap: "scene");
        var key = PreviewCacheKey.Create(options);
        Assert.NotNull(key);
        Assert.Equal(key, PreviewCacheKey.Create(options with { Archives = [index, map] }));
        Assert.NotEqual(key, PreviewCacheKey.Create(options with { Archives = [map, index] }));
        Assert.NotEqual(key, PreviewCacheKey.Create(options with { ModelPath = "other" }));
        Assert.NotEqual(key, PreviewCacheKey.Create(options with { SceneMap = null }));
        File.SetLastWriteTimeUtc(segment, DateTime.UtcNow.AddDays(-1));
        Assert.NotEqual(key, PreviewCacheKey.Create(options));
        var updated = PreviewCacheKey.Create(options);
        File.WriteAllBytes(index, [1, 2]);
        Assert.NotEqual(updated, PreviewCacheKey.Create(options));
        File.Delete(index);
        Assert.Null(PreviewCacheKey.Create(options));
    }
}
