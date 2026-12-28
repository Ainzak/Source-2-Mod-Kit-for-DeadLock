using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace S2ModKit.Desktop;

internal sealed record ModLoading(string Path, byte[] Before, byte[] After)
{
    internal bool Enabled => Before.AsSpan().SequenceEqual(After);
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static bool ShouldSuggest(AppSettings settings)
    {
        try
        {
            return settings.GameFound && !Inspect(settings).Enabled;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return false;
        }
    }

    internal static ModLoading Inspect(AppSettings settings)
    {
        if (!settings.GameFound) throw new InvalidDataException("Select the Deadlock game folder first.");
        var path = System.IO.Path.Combine(settings.Game, "citadel", "gameinfo.gi");
        var before = File.ReadAllBytes(path);
        var source = Utf8.GetString(before);
        return new ModLoading(path, before, Utf8.GetBytes(Enable(source)));
    }

    internal static string Enable(string source)
    {
        var lines = source.Split('\n');
        static string Code(string line) => line.Split("//", 2)[0].Trim().TrimStart('\uFEFF').Replace("\"", "", StringComparison.Ordinal).Trim();
        var headers = Enumerable.Range(0, lines.Length).Where(i => Code(lines[i]).Equals("SearchPaths", StringComparison.OrdinalIgnoreCase)).ToArray();
        const string unsupported = "Custom or unrecognized search paths. No changes suggested.";
        if (headers.Length != 1 || source.Contains('\0') || lines.Any(line => Code(line).StartsWith('#') ||
            Code(line).Contains("/*", StringComparison.Ordinal))) throw new InvalidDataException(unsupported);
        var start = headers[0] + 1;
        while (start < lines.Length && Code(lines[start]).Length == 0) start++;
        if (start >= lines.Length || Code(lines[start]) != "{") throw new InvalidDataException(unsupported);
        int game = -1;
        var addons = -1;
        var mod = false;
        var write = false;
        var custom = false;
        var end = start + 1;
        for (; end < lines.Length && Code(lines[end]) != "}"; end++)
        {
            var code = Code(lines[end]);
            if (code.Length == 0) continue;
            var parts = code.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2 || code.Contains('{') || code.Contains('}')) throw new InvalidDataException(unsupported);
            var key = parts[0].ToLowerInvariant();
            var path = string.Join('/', parts[1].Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Where(part => part != ".")).ToLowerInvariant();
            if (key != "game")
            {
                mod |= key == "mod" && path == "citadel";
                write |= key == "write" && path == "citadel";
                custom |= (key, path) is not (("game_language" or "game_uilanguage", "citadel_*language*") or
                    ("game_lowviolence", "citadel_lv") or ("mod" or "write", "citadel" or "core"));
                continue;
            }

            switch (path)
            {
                case "citadel":
                    if (game >= 0) throw new InvalidDataException(unsupported);
                    game = end;
                    break;
                case "citadel/addons":
                    if (addons < 0) addons = end;
                    break;
                case "core":
                    break;
                default:
                    custom = true;
                    break;
            }
        }

        if (end == lines.Length || game < 0) throw new InvalidDataException(unsupported);
        if (addons >= 0 && (addons > game || (mod && write))) return source;
        if (custom) throw new InvalidDataException(unsupported);
        var result = lines.ToList();
        var indent = lines[game][..(lines[game].Length - lines[game].TrimStart().Length)];
        var newline = lines[game].EndsWith('\r') ? "\r" : "";
        // Without explicit Mod and Write paths the first Game mount also owns cfg lookup and writes.
        if (addons < 0) result.Insert(game++, $"{indent}Game\t\t\t\tcitadel/addons{newline}");
        if (!mod) result.Insert(game++, $"{indent}Mod\t\t\t\tcitadel{newline}");
        if (!write) result.Insert(game, $"{indent}Write\t\t\t\tcitadel{newline}");
        return string.Join('\n', result);
    }

    internal string Apply(AppSettings settings, S2ModKit.Application.IGameProcessProbe probe)
    {
        if (Enabled) return "Mod loading is already enabled.";
        var current = Inspect(settings);
        if (current.Path != Path || !current.Before.AsSpan().SequenceEqual(Before) || !current.After.AsSpan().SequenceEqual(After))
            throw new InvalidDataException("Game files changed. Check again.");
        if (probe.IsGameRunning()) throw new InvalidDataException("Close Deadlock before enabling mods.");
        var backup = Path + $".s2modkit-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.bak";
        var temp = backup + ".tmp";
        Directory.CreateDirectory(settings.AddonsRoot);
        try
        {
            File.WriteAllBytes(temp, After);
            if (!File.ReadAllBytes(Path).AsSpan().SequenceEqual(Before) || probe.IsGameRunning())
                throw new InvalidDataException("Game state changed. Check again.");
            File.Replace(temp, Path, backup);
        }
        finally
        {
            File.Delete(temp);
        }

        if (!File.ReadAllBytes(Path).AsSpan().SequenceEqual(After) || !File.ReadAllBytes(backup).AsSpan().SequenceEqual(Before))
            throw new IOException($"Verify gameinfo.gi and its backup at {backup}.");
        AppLog.Info(JsonSerializer.Serialize(new
        {
            operation = "enable_mod_loading@1",
            backup,
            input = Convert.ToHexString(SHA256.HashData(Before)),
            output = Convert.ToHexString(SHA256.HashData(After)),
        }));
        return $"Mod loading enabled. Backup saved at {backup}";
    }
}
