using System.Text;
using S2ModKit.Adapters.Preview;

namespace S2ModKit.Desktop;

internal static class PreviewCacheKey
{
    // Search order matters. Split VPKs can replace a numbered payload independently of the index.
    public static string? Create(PreviewSessionOptions options)
    {
        var key = new StringBuilder().Append(options.ModelPath).Append('|').Append(options.SceneMap)
            .Append('|').Append(options.EnvironmentMap);
        try
        {
            foreach (var archive in options.Archives)
            {
                var file = new FileInfo(archive);
                Add(file);
                const string suffix = "_dir.vpk";
                if (file.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    var stem = file.Name[..^suffix.Length];
                    foreach (var segment in file.Directory!.EnumerateFiles(stem + "_*.vpk")
                        .Where(f => uint.TryParse(f.Name.AsSpan(stem.Length + 1, f.Name.Length - stem.Length - 5), out _))
                        .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        Add(segment);
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return key.ToString();

        void Add(FileInfo file) => key.Append('|').Append(file.FullName).Append('|').Append(file.Length)
            .Append('|').Append(file.LastWriteTimeUtc.Ticks);
    }
}
