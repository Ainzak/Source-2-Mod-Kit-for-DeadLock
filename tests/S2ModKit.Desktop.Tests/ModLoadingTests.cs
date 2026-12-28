namespace S2ModKit.Desktop.Tests;

public sealed class ModLoadingTests
{
    private sealed class Probe(bool running) : S2ModKit.Application.IGameProcessProbe
    {
        public bool IsGameRunning() => running;
    }

    [Fact]
    public void AddsOnlyOneEntryAndKeepsFormatting()
    {
        const string input = "\uFEFFSearchPaths\r\n{\r\n// Game citadel/addons\r\n  Game_UILanguage citadel_*LANGUAGE*\r\n  Game citadel // base\r\n  Game core\r\n}\r\n";
        var edited = ModLoading.Enable(input);
        Assert.Equal(input.Replace("  Game citadel //", "  Game\t\t\t\tcitadel/addons\r\n  Mod\t\t\t\tcitadel\r\n  Write\t\t\t\tcitadel\r\n  Game citadel //", StringComparison.Ordinal), edited);
        Assert.Equal(edited, ModLoading.Enable(edited));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Mod citadel\n")]
    [InlineData("Write citadel\n")]
    [InlineData("Mod citadel\nWrite citadel\n")]
    public void AddonFirstKeepsConfigurationInCitadel(string existing)
    {
        var source = $"SearchPaths\n{{\nGame citadel/addons\n{existing}Game citadel\nGame core\n}}";
        var result = ModLoading.Enable(source);
        Assert.Equal(result, ModLoading.Enable(result));
        var lines = result.Split('\n').Select(l => string.Join(' ', l.Split('\t', StringSplitOptions.RemoveEmptyEntries))).ToArray();
        Assert.Single(lines, l => l == "Mod citadel");
        Assert.Single(lines, l => l == "Write citadel");
        Assert.Single(lines, l => l == "Game citadel/addons");
    }

    [Theory]
    [InlineData("\"Game\" \"citadel\\addons\"")]
    [InlineData("GaMe   ./CITADEL/./Addons/ // custom formatting")]
    [InlineData("Game citadel/addons\nGame citadel/addons")]
    public void LeavesAnExistingMountExactlyWhereItIs(string mount)
    {
        var source = $"SearchPaths\n{{\nGame citadel\n{mount}\nGame core\n}}";
        Assert.Equal(source, ModLoading.Enable(source));
    }

    [Theory]
    [InlineData("Game citadel")]
    [InlineData("SearchPaths\n{\nGame citadel\nGame citadel\n}")]
    [InlineData("SearchPaths\n{\nGame citadel\n")]
    [InlineData("SearchPaths\n{\nGame core\n}")]
    [InlineData("SearchPaths\n{\nGame custom/mods\nGame citadel\n}")]
    [InlineData("#base \"other.gi\"\nSearchPaths\n{\nGame citadel\n}")]
    [InlineData("SearchPaths\n{\nGame+Mod |gameinfo_path|addons\nGame citadel\n}")]
    public void RejectsUnknownLayout(string input) => Assert.Throws<InvalidDataException>(() => ModLoading.Enable(input));

    [Fact]
    public void BacksUpOnlyWhenClosedAndUnchanged()
    {
        var root = Directory.CreateTempSubdirectory("s2mk-loading-");
        try
        {
            var game = new AppSettings(root.FullName, root.FullName);
            var folder = root.CreateSubdirectory("citadel").FullName;
            File.WriteAllBytes(Path.Combine(folder, "pak01_dir.vpk"), []);
            var path = Path.Combine(folder, "gameinfo.gi");
            Assert.False(ModLoading.ShouldSuggest(game));
            File.WriteAllText(path, "SearchPaths\n{\nGame custom\nGame citadel\n}");
            Assert.False(ModLoading.ShouldSuggest(game));
            File.Delete(path);
            var live = Environment.GetEnvironmentVariable("S2MODKIT_TEST_GAME");
            if (string.IsNullOrEmpty(live)) File.WriteAllText(path, "SearchPaths\n{\nGame citadel\n}");
            else File.Copy(Path.Combine(live, "citadel", "gameinfo.gi"), path);
            var plan = ModLoading.Inspect(game);
            if (plan.Enabled) return;
            Assert.True(ModLoading.ShouldSuggest(game));
            Assert.Throws<InvalidDataException>(() => plan.Apply(game, new Probe(true)));
            File.AppendAllText(path, "\n");
            Assert.Throws<InvalidDataException>(() => plan.Apply(game, new Probe(false)));
            var current = ModLoading.Inspect(game);
            current.Apply(game, new Probe(false));
            Assert.True(ModLoading.Inspect(game).Enabled);
            Assert.False(ModLoading.ShouldSuggest(game));
            Assert.Equal(current.Before, File.ReadAllBytes(Assert.Single(Directory.GetFiles(folder, "*.bak"))));
            Assert.True(Directory.Exists(game.AddonsRoot));
        }
        finally
        {
            root.Delete(true);
        }
    }
}
