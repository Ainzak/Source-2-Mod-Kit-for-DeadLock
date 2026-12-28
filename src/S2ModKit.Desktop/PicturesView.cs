using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using S2ModKit.Application;

namespace S2ModKit.Desktop;

/// <summary>A picture mod built earlier (<c>picture-mods/&lt;folder&gt;/recipe.json</c>), to open and build again.</summary>
internal sealed record SavedPictureMod(string Folder, string Name, string? HeroName);

internal sealed record PictureInstallResult(string Message, string? PackagePath = null);

/// <summary>
/// The Pictures tab: put pictures and GIFs on map paintings and on a hero's pictures. Left: the targets (measured paintings, every
/// hero, picture mods built before); middle: the result playing as it will in the game ("as in the room" approximates the room's
/// light and the glow); right: one or two pictures, fit, brightness, glow, speed and Build. The build is an ordinary mod: it is
/// installed into My mods under its name, with its first frame as the card picture.
/// </summary>
internal sealed class PicturesView : UserControl
{
    private static readonly IBrush Muted = AppTheme.Muted;
    private readonly AppSettings settings;
    private readonly PictureModBuilder builder;
    private readonly TextBox heroFilter = new() { PlaceholderText = "Find a hero" };
    private readonly ListBox targets = new() { Background = Brushes.Transparent };
    private readonly TextBlock title = new() { FontSize = 18, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock info = new() { Foreground = Muted, TextWrapping = TextWrapping.Wrap };
    private readonly WrapPanel preview = new() { HorizontalAlignment = HorizontalAlignment.Center };
    private readonly CheckBox roomLight = new() { Content = "As in the room (approximate)", IsChecked = true };
    private readonly StackPanel sources = new() { Spacing = 6 };
    private readonly ComboBox fit = new() { ItemsSource = new[] { "Whole picture", "Fill and crop" }, SelectedIndex = 0, MinWidth = 150 };
    private readonly Slider glow = new() { Minimum = 0, Maximum = 2, Value = 0.5 };
    private readonly Slider speed = new() { Minimum = 0.25, Maximum = 3, Value = 1 };
    private readonly StackPanel heroKinds = new() { Spacing = 2 };
    private readonly Grid glowRow;
    private readonly Grid speedRow;
    private readonly TextBox name = new() { PlaceholderText = "Name of the mod" };
    private readonly Button build = new() { Content = "Build pictures mod", HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center, Padding = new Thickness(12, 8) };
    private readonly SelectableTextBlock status = new() { Foreground = Muted, TextWrapping = TextWrapping.Wrap };
    private readonly Button showInstalled = new() { Content = "Show in My mods", IsVisible = false };
    private readonly DispatcherTimer player = new();
    private readonly Dictionary<string, PictureSet> drafts = [];
    private readonly Dictionary<string, PictureChoice> choices = [];
    private readonly Dictionary<string, (CheckBox Box, Button Button, Image Thumb, TextBlock Detail)> rows = [];
    private readonly CheckBox original = new() { Content = "Show original" };
    private readonly StackPanel tools = new() { Spacing = 6 };
    private readonly Button shared = new() { Content = "Set shared image…" };
    private readonly Button useShared = new() { Content = "Use shared" };
    private readonly Button stack = new() { Content = "Stack…" };
    private readonly Button copy = new() { Content = "Copy to…" };
    private readonly HashSet<string> changed = [];
    public bool HasUnsavedPictures => changed.Count > 0;
    private readonly List<Image> frames = [];
    private List<WriteableBitmap> playing = [];
    private List<PictureSlot> slots = [];
    private readonly Dictionary<(string File, bool Animated, DateTime Stamp), IReadOnlyList<PictureFrame>> decoded = [];
    private static readonly SemaphoreSlim PreviewGate = new(1, 1);
    private object? target;
    private PictureSlot? active;
    private int frame;
    private int refresh;
    private int targetSelection;
    private bool loading;
    private bool listing;
    private bool building;
    private IReadOnlyList<string>? shot;
    private PictureSource[] linked = [];
    private readonly HashSet<string> dirty = [];
    private string? HeroName => target switch { Hero hero => hero.Name, SavedPictureMod saved => saved.HeroName, _ => null };
    private string DraftKey => (target as SavedPictureMod)?.Folder ?? HeroName ?? "Hideout";
    private PaintingTarget? Painting => PictureTargets.Shipped.Paintings.FirstOrDefault(p => p.Id == active?.Id);

    public PicturesView(AppSettings settings, Control modeSwitch)
    {
        this.settings = settings;
        builder = new PictureModBuilder(settings, PictureTargets.Shipped);
        glowRow = Row("Glow", glow, "0.00");
        speedRow = Row("Speed", speed, "0.00x");

        var header = new StackPanel { Spacing = 8, Margin = new Thickness(12) };
        header.Children.Add(modeSwitch);
        header.Children.Add(new TextBlock
        {
            Text = "Picture replacement is still in development. Check the result in Deadlock after installing.",
            Foreground = Muted,
            TextWrapping = TextWrapping.Wrap,
        });
        header.Children.Add(heroFilter);
        var side = new DockPanel { Width = UiLayout.Load().PicturesWidth, Background = AppTheme.Side };
        DockPanel.SetDock(header, Dock.Top);
        side.Children.Add(header);
        side.Children.Add(targets);

        var all = new Button { Content = "All" };
        var clear = new Button { Content = "None" };
        ToolTip.SetTip(shared, "Fill empty rows and update shared images. Custom images stay unchanged.");
        ToolTip.SetTip(all, "Include every available row");
        ToolTip.SetTip(clear, "Exclude all rows without losing images");
        all.Click += (_, _) => SelectAll(true);
        clear.Click += (_, _) => SelectAll(false);
        shared.Click += async (_, _) => Assign(await ChooseAsync(), true);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { shared, all, clear } };
        var footer = new StackPanel { Spacing = 6, Children = { name, build, status, showInstalled } };
        DockPanel.SetDock(actions, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        var right = new DockPanel { Margin = new Thickness(10), Children = { actions, footer, new ScrollViewer { Content = heroKinds } } };
        var replace = new Button { Content = "Replace…" };
        var restore = new Button { Content = "Restore" };
        replace.Click += async (_, _) => Assign(await ChooseAsync());
        stack.Click += async (_, _) =>
        {
            if (active is not null && choices[active.Id].Sources is [var first] && await ChooseAsync() is [var second, ..])
            {
                Update(choices[active.Id] with { Sources = [first, second], Enabled = true, Shared = false });
            }
        };
        restore.Click += (_, _) => Update(new PictureChoice(active!.Id, [], Enabled: false));
        useShared.Click += (_, _) => Update(choices[active!.Id] with { Sources = linked, Enabled = true, Shared = true });
        var buttons = new WrapPanel();
        foreach (var button in new[] { replace, stack, copy, useShared, restore })
        {
            button.Margin = new Thickness(0, 0, 6, 4);
            buttons.Children.Add(button);
        }

        tools.Children.Add(buttons);
        tools.Children.Add(sources);
        tools.Children.Add(Row("Fit", fit, null));
        tools.Children.Add(glowRow);
        tools.Children.Add(speedRow);
        showInstalled.Click += async (_, _) =>
        {
            if (showInstalled.Tag is string package && ShowInstalled is { } show)
            {
                await show(package);
            }
        };
        var settingsPanel = new Border { Width = 318, Background = AppTheme.Side, Child = right };

        var middle = new StackPanel { Spacing = 8, Margin = new Thickness(16) };
        middle.Children.Add(title);
        middle.Children.Add(info);
        middle.Children.Add(roomLight);
        middle.Children.Add(original);
        middle.Children.Add(preview);
        middle.Children.Add(tools);
        DragDrop.SetAllowDrop(middle, true);
        middle.AddHandler(DragDrop.DropEvent, (_, e) => Assign(Dropped(e)));
        var root = new DockPanel();
        DockPanel.SetDock(side, Dock.Left);
        DockPanel.SetDock(settingsPanel, Dock.Right);
        root.Children.Add(side);
        root.Children.Add(MainWindow.SidebarGrip(side, root, (layout, width) => layout.PicturesWidth = width, settingsPanel.Width + 320));
        root.Children.Add(settingsPanel);
        root.Children.Add(new Border { Background = AppTheme.Main, Child = new ScrollViewer { Content = middle } });
        Content = root;

        targets.ItemTemplate = new FuncDataTemplate<object>((row, _) => row switch
        {
            string heading => new TextBlock { Text = heading, Foreground = Muted, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 8, 0, 0), IsHitTestVisible = false },
            PaintingTarget painting => Item(painting.Map, "Patron portrait and wall art"),
            Hero hero => Item(hero.Name, "Cards, icons, hero screen background"),
            SavedPictureMod saved => Item(saved.Name, "Built before: open to change and build again"),
            _ => new TextBlock(),
        });
        targets.SelectionChanged += (_, _) =>
        {
            if (listing) return;
            if (targets.SelectedItem is string)
            {
                listing = true;
                targets.SelectedItem = target;
                listing = false;
                return;
            }

            _ = SelectAsync(targets.SelectedItem);
        };
        heroFilter.TextChanged += (_, _) => ShowTargets();
        original.IsCheckedChanged += (_, _) => Refresh();
        fit.SelectionChanged += (_, _) => SettingsChanged();
        glow.ValueChanged += (_, _) => SettingsChanged();
        speed.ValueChanged += (_, _) => SettingsChanged();
        player.Tick += (_, _) => Advance();
        build.Click += async (_, _) => await BuildAsync();
        ShowTargets();
        Refresh();
    }

    public Func<PictureBuild, string, Task<PictureInstallResult>>? InstallRequested { get; set; }
    public Func<string, Task>? ShowInstalled { get; set; }

    public void ShowForShot(IReadOnlyList<string> pictures)
    {
        shot = pictures;
        targets.SelectedItem = PictureTargets.Shipped.Paintings[0];
    }

    private void ShowTargets()
    {
        var filter = heroFilter.Text?.Trim() ?? string.Empty;
        var rows = new List<object> { "Map paintings" };
        rows.AddRange(PictureTargets.Shipped.Paintings);
        rows.Add("Hero pictures");
        rows.AddRange(Hero.Catalogue.Where(hero => filter.Length == 0 || hero.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).OrderBy(hero => hero.Name, StringComparer.OrdinalIgnoreCase));
        var saved = Saved();
        if (saved.Count > 0)
        {
            rows.Add("Picture mods built before");
            rows.AddRange(saved);
        }

        listing = true;
        targets.ItemsSource = rows;
        targets.SelectedItem = target;
        listing = false;
    }

    private PictureSet Snapshot() => new(string.IsNullOrWhiteSpace(name.Text) ? "Pictures" : name.Text.Trim(), HeroName, [.. choices.Values]);

    private async Task SelectAsync(object? row)
    {
        if (active is not null) drafts[DraftKey] = Snapshot();
        var ticket = ++targetSelection;
        target = row;
        active = null;
        foreach (var rowControl in rows.Values) (rowControl.Thumb.Source as IDisposable)?.Dispose();
        rows.Clear();
        slots = [];
        dirty.Clear();
        choices.Clear();
        linked = [];
        heroKinds.Children.Clear();
        preview.Children.Clear();
        title.Text = "Loading pictures…";
        info.Text = "";
        status.Text = "";
        showInstalled.IsVisible = false;
        Refresh();
        if (row is null)
        {
            title.Text = "Choose a hero or Hideout";
            return;
        }
        try
        {
            var key = DraftKey;
            var hero = HeroName is { } h ? Hero.Catalogue.First(x => x.Name == h) : null;
            var loaded = await Task.Run(() => builder.Slots(hero));
            if (ticket != targetSelection) return;
            slots = loaded;
            var draft = drafts.GetValueOrDefault(key) ?? (row is SavedPictureMod saved ?
                PictureSet.Load(saved.Folder, [.. slots.Select(x => x.Id)]) : null);
            name.Text = draft?.Name ?? $"{HeroName ?? "Hideout"} pictures";
            foreach (var slot in slots)
            {
                var choice = draft?.Choices.FirstOrDefault(c => c.Id == slot.Id) ??
                    new PictureChoice(slot.Id, [], slot.Animated ? PictureFit.Whole : PictureFit.Fill, false);
                choices.Add(slot.Id, choice);
                if (choice.Shared) linked = choice.Sources;
                AddRow(slot);
            }

            var missing = (hero is null ? PictureTargets.Shipped.Atlases.SelectMany(a => a.Regions.Select(r => (r.Id, r.Name))) :
                PictureTargets.Shipped.HeroPictures.Select(k => (k.Id, k.Name))).Where(x => !choices.ContainsKey(x.Id));
            foreach (var item in missing)
                heroKinds.Children.Add(new TextBlock { Text = item.Name + " (unavailable)", Foreground = Muted });
            if (draft?.Choices.Any(c => c.Enabled && !choices.ContainsKey(c.Id)) == true)
                Say("Some saved targets are unavailable and will be omitted.");
            if (slots.Count == 0) throw new InvalidDataException("No pictures available.");
            FocusSlot(slots.FirstOrDefault(x => choices[x.Id].Enabled) ?? slots[0]);
            if (shot is not null)
            {
                Assign([.. shot.Select(path => new PictureSource(path))]);
                shot = null;
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException or S2ModKit.Domain.S2ModKitException)
        {
            if (ticket == targetSelection) Say(ex.Message);
        }
    }

    private void AddRow(PictureSlot slot)
    {
        var box = new CheckBox { IsChecked = choices[slot.Id].Enabled, VerticalAlignment = VerticalAlignment.Center };
        var thumb = new Image { Width = 48, Height = 44 };
        var detail = new TextBlock { Foreground = Muted, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
        var button = new Button
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(4),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
            {
                thumb, new StackPanel { Width = 156, Children = { new TextBlock { Text = slot.Name }, detail } },
            }
            },
        };
        var panel = new DockPanel { Background = Brushes.Transparent, Children = { box, button } };
        rows.Add(slot.Id, (box, button, thumb, detail));
        box.IsCheckedChanged += (_, _) =>
        {
            if (loading) return;
            choices[slot.Id] = choices[slot.Id] with { Enabled = box.IsChecked == true };
            changed.Add(DraftKey);
            FocusSlot(slot);
        };
        button.Click += (_, _) => FocusSlot(slot);
        thumb.PointerPressed += async (_, e) =>
        {
            if (choices[slot.Id].Sources.Length != 0 || !e.GetCurrentPoint(thumb).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            FocusSlot(slot);
            Assign(await ChooseAsync());
        };
        DragDrop.SetAllowDrop(panel, true);
        panel.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            FocusSlot(slot);
            Assign(Dropped(e));
        });
        heroKinds.Children.Add(panel);
        dirty.Add(slot.Id);
    }

    private static PictureSource[] Dropped(DragEventArgs e)
    {
        e.Handled = true;
        return [.. (e.DataTransfer.TryGetFiles() ?? []).Select(x => x.TryGetLocalPath()).OfType<string>().Take(2).Select(x => new PictureSource(x))];
    }

    private void SelectAll(bool enabled)
    {
        if (active is null) return;
        changed.Add(DraftKey);
        foreach (var slot in slots)
        {
            var c = choices[slot.Id];
            choices[slot.Id] = enabled && c.Sources.Length == 0 && linked.Length > 0
                ? c with { Sources = linked, Shared = true, Enabled = true } : c with { Enabled = enabled };
            dirty.Add(slot.Id);
        }

        FocusSlot(active!);
    }

    private void Assign(PictureSource[] input, bool share = false)
    {
        if (building || active is null || input.Length == 0) return;
        if (share)
        {
            changed.Add(DraftKey);
            linked = input;
            foreach (var slot in slots)
            {
                var c = choices[slot.Id];
                if (!c.Shared && c.Sources.Length > 0) continue;
                choices[slot.Id] = c with { Shared = true, Sources = input, Enabled = !c.Shared || c.Enabled };
                dirty.Add(slot.Id);
            }

            FocusSlot(active);
        }
        else Update(choices[active.Id] with { Sources = input, Enabled = true, Shared = false });
    }

    private void Update(PictureChoice choice)
    {
        changed.Add(DraftKey);
        choices[choice.Id] = choice;
        dirty.Add(choice.Id);
        FocusSlot(active!);
    }

    private void FocusSlot(PictureSlot slot)
    {
        active = slot;
        var choice = choices[slot.Id];
        stack.IsEnabled = choice.Sources.Length == 1;
        copy.IsEnabled = choice.Sources.Length != 0;
        var destinations = new MenuFlyout();
        foreach (var other in slots.Where(x => x != slot))
        {
            var item = new MenuItem { Header = other.Name };
            item.Click += (_, _) =>
            {
                var source = choices[slot.Id];
                Update(choices[other.Id] with { Sources = source.Sources, Fit = source.Fit, Enabled = true, Shared = false });
            };
            destinations.Items.Add(item);
        }
        copy.Flyout = destinations;
        loading = true;
        original.IsChecked = false;
        fit.SelectedIndex = choice.Fit == PictureFit.Fill ? 1 : 0;
        glow.Value = choice.Glow;
        speed.Value = choice.Speed;
        roomLight.IsVisible = glowRow.IsVisible = speedRow.IsVisible = slot.Animated;
        title.Text = $"{HeroName ?? "Hideout"} / {slot.Name}";
        info.Text = slot.Animated ? "Pictures and GIFs • Above the fireplace" :
            HeroName is null ? "Still image • Changes every frame using this art. GIFs use the first frame. Build nearby pictures together to avoid conflicts." :
            slot.Id is "card-critical" or "card-gloat" ? "Game texture name. The exact HUD trigger is unverified. GIFs use the first frame." :
            "Drop an image on a row or use Replace. GIFs use the first frame.";
        sources.Children.Clear();
        for (int i = 0; i < choice.Sources.Length; i++)
        {
            var index = i;
            var source = choice.Sources[i];
            var brightness = new Slider { Minimum = 20, Maximum = 200, Value = source.Brightness * 100 };
            brightness.ValueChanged += (_, _) =>
            {
                changed.Add(DraftKey);
                var c = choices[slot.Id];
                choices[slot.Id] = c with { Sources = [.. c.Sources.Select((s, j) => j == index ? s with { Brightness = (float)(brightness.Value / 100) } : s)], Shared = false };
                dirty.Add(slot.Id);
                Refresh();
            };
            sources.Children.Add(new TextBlock { Text = source.Label, TextTrimming = TextTrimming.CharacterEllipsis });
            sources.Children.Add(Row("Brightness", brightness, "0\\%"));
            if (choice.Sources.Length == 2)
            {
                var remove = new Button { Content = index == 0 ? "Remove top" : "Remove bottom" };
                remove.Click += (_, _) => Update(choices[slot.Id] with { Sources = [choices[slot.Id].Sources[1 - index]], Shared = false });
                sources.Children.Add(remove);
            }
        }

        if (choice.Sources.Length == 2)
        {
            var swap = new Button { Content = "Swap layers" };
            swap.Click += (_, _) => Update(choices[slot.Id] with { Sources = [.. choices[slot.Id].Sources.Reverse()], Shared = false });
            sources.Children.Add(swap);
        }

        loading = false;
        Refresh();
    }

    private void SettingsChanged()
    {
        if (loading || active is null) return;
        changed.Add(DraftKey);
        choices[active.Id] = choices[active.Id] with
        {
            Fit = fit.SelectedIndex == 1 ? PictureFit.Fill : PictureFit.Whole,
            Glow = (float)glow.Value,
            Speed = (float)speed.Value
        };
        dirty.Add(active.Id);
        Refresh();
    }

    private async Task<PictureSource[]> ChooseAsync()
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
        {
            return [];
        }

        var picked = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Pictures or GIFs (one, or two stacked)",
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("Pictures and GIFs") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif", "*.bmp"] }],
        });
        return [.. picked.Select(item => item.TryGetLocalPath()).OfType<string>().Take(2).Select(path => new PictureSource(path))];
    }

    private void Refresh()
    {
        if (loading) return;
        var ticket = ++refresh;
        player.Stop();
        shared.IsEnabled = name.IsEnabled = heroFilter.IsEnabled = !building;
        tools.IsVisible = original.IsVisible = active is not null;
        roomLight.IsVisible = active?.Animated == true;
        if (active is null) shared.IsEnabled = name.IsEnabled = false;
        useShared.IsEnabled = linked.Length > 0;
        var count = choices.Values.Count(c => c.Enabled);
        var missing = choices.Values.Count(c => c.Enabled && c.Sources.Length == 0);
        build.IsEnabled = !building && count > 0 && missing == 0 && active is not null;
        build.Content = building ? "Building…" : missing > 0 ? $"Choose {missing} more image(s)" : $"Build & install · {count}";
        if (active is null) return;
        loading = true;
        foreach (var (id, row) in rows)
        {
            var c = choices[id];
            row.Box.IsChecked = c.Enabled;
            row.Button.Background = active.Id == id ? AppTheme.Outline : Brushes.Transparent;
            row.Detail.Text = c.Sources.Length == 0 ? c.Enabled ? "Choose image…" : "Original"
                : (c.Enabled ? "" : "Off · ") + (c.Shared ? "Shared" : c.Sources[0].Label);
        }

        loading = false;
        DispatcherTimer.RunOnce(async () =>
        {
            if (ticket == refresh) await ComposeAsync(ticket);
        }, TimeSpan.FromMilliseconds(100));
    }

    private IReadOnlyList<PictureLayer> Layers(PictureChoice choice, bool animated) => [.. choice.Sources.Select(s =>
    {
        var key = (s.File, animated, File.GetLastWriteTimeUtc(s.File));
        if (!decoded.TryGetValue(key, out var images))
        {
            if (decoded.Count >= 12 || decoded.Values.Sum(v => v.Sum(f => f.Image.Rgba.LongLength)) > 96L * 1024 * 1024) decoded.Clear();
            decoded[key] = images = PictureFrames.Read(s.File, !animated);
        }

        return new PictureLayer(images, s.Brightness);
    })];

    private async Task ComposeAsync(int ticket)
    {
        await PreviewGate.WaitAsync();
        try
        {
            if (ticket != refresh || active is null) return;
            preview.Children.Clear();
            frames.Clear();
            foreach (var bitmap in playing) bitmap.Dispose();
            playing.Clear();
            var painting = Painting;
            var compare = original.IsChecked == true;
            foreach (var slot in slots.OrderByDescending(s => s == active))
            {
                if (slot != active && !dirty.Contains(slot.Id)) continue;
                var c = choices[slot.Id];
                var image = slot.Original;
                var scale = Math.Min(1.0, Math.Min(420.0 / image.Width, 370.0 / image.Height));
                var w = Math.Max(1, (int)(image.Width * scale));
                var h = Math.Max(1, (int)(image.Height * scale));
                var animate = slot == active && painting is not null && !compare && c.Enabled;
                var result = await Task.Run(() => c.Sources.Length == 0 ? null :
                    animate ? PictureModBuilder.PreviewPainting(painting!, Layers(c, true), c.Fit, c.Speed, h) :
                    PictureComposer.Compose(Layers(c, false), w, h, c.Fit, 1));
                if (ticket != refresh) return;
                var row = rows[slot.Id];
                if (dirty.Remove(slot.Id))
                {
                    var small = result?.Frames[0] ?? image;
                    var factor = 64.0 / Math.Max(small.Width, small.Height);
                    var old = row.Thumb.Source as IDisposable;
                    row.Thumb.Source = Bitmap(PictureComposer.Resize(small, Math.Max(1, (int)(small.Width * factor)), Math.Max(1, (int)(small.Height * factor))), [1, 1, 1]);
                    old?.Dispose();
                }

                if (slot != active) continue;
                var showResult = !compare && c.Enabled && result is not null;
                var tint = showResult && painting is not null && roomLight.IsChecked == true ?
                    painting.RoomTint.Select(channel => channel + c.Glow).ToArray() : [1f, 1f, 1f];
                playing = showResult ? [.. result!.Frames.Select(f => Bitmap(f, tint))] : [Bitmap(image, tint)];
                var shown = new Image { Width = w, Height = h, Source = playing[0] };
                frames.Add(shown);
                preview.Children.Add(shown);
                frame = 0;
                if (playing.Count > 1)
                {
                    player.Interval = TimeSpan.FromSeconds(1 / Math.Max(1, result!.FramesPerSecond));
                    player.Start();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or S2ModKit.Domain.S2ModKitException)
        {
            if (ticket == refresh) Say(ex.Message);
        }
        finally
        {
            PreviewGate.Release();
        }
    }

    private void Advance()
    {
        if (playing.Count < 2 || frames.Count == 0)
        {
            player.Stop();
            return;
        }

        frame = (frame + 1) % playing.Count;
        frames[0].Source = playing[frame];
    }

    private async Task BuildAsync()
    {
        if (building || InstallRequested is null || !build.IsEnabled) return;
        var request = Snapshot();
        var key = DraftKey;
        building = true;
        targets.IsEnabled = heroKinds.IsEnabled = tools.IsEnabled = false;
        Refresh();
        showInstalled.IsVisible = false;
        try
        {
            var built = await Task.Run(() => builder.BuildSetAsync(request));
            changed.Remove(key);
            var installed = await InstallRequested(built, request.Name);
            Say(installed.Message);
            showInstalled.Tag = installed.PackagePath;
            showInstalled.IsVisible = installed.PackagePath is not null && ShowInstalled is not null;
            ShowTargets();
        }
        catch (Exception exception) when (exception is S2ModKit.Domain.S2ModKitException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            Say("The pictures mod was not built: " + exception.Message);
        }
        finally
        {
            building = false;
            targets.IsEnabled = heroKinds.IsEnabled = tools.IsEnabled = true;
            Refresh();
        }
    }

    private List<SavedPictureMod> Saved()
    {
        var root = Path.Combine(settings.Data, "picture-mods");
        if (!Directory.Exists(root))
        {
            return [];
        }

        var list = new List<SavedPictureMod>();
        foreach (var folder in Directory.GetDirectories(root).Order(StringComparer.Ordinal).Reverse())
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "recipe.json")));
                var r = document.RootElement;
                if (r.GetProperty("schema").GetString() is not (PictureModBuilder.RecipeSchema or "picture-recipe@2"))
                {
                    continue;
                }

                string? Text(string key) => r.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                list.Add(new SavedPictureMod(folder, Text("name") ?? Path.GetFileName(folder), Text("hero")));
            }
            catch (Exception exception) when (exception is IOException or JsonException or KeyNotFoundException or InvalidOperationException)
            {
                AppLog.Info($"Picture mod '{folder}' was skipped: {exception.Message}");
            }
        }

        return list;
    }

    private void Say(string text)
    {
        status.Text = text;
        AppLog.Shown(text);
    }

    private static WriteableBitmap Bitmap(PreviewImage image, float[] tint)
    {
        var bitmap = new WriteableBitmap(new PixelSize(image.Width, image.Height), new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Unpremul);
        using var locked = bitmap.Lock();
        var pixels = new byte[image.Rgba.Length];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            for (var c = 0; c < 3; c++)
            {
                pixels[i + c] = (byte)Math.Clamp(image.Rgba[i + c] * tint[c], 0, 255);
            }

            pixels[i + 3] = 255;
        }

        for (var y = 0; y < image.Height; y++)
        {
            System.Runtime.InteropServices.Marshal.Copy(pixels, y * image.Width * 4, locked.Address + (y * locked.RowBytes), image.Width * 4);
        }

        return bitmap;
    }

    private static StackPanel Item(string heading, string detail) => new()
    {
        Margin = new Thickness(4, 2),
        Children =
        {
            new TextBlock { Text = heading, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
            new TextBlock { Text = detail, Foreground = Muted, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis },
        },
    };

    private static Grid Row(string label, Control control, string? format)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("90,*,52"), Margin = new Thickness(0, 2) };
        var text = new TextBlock { Text = label, Foreground = Muted, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(control, 1);
        grid.Children.Add(text);
        grid.Children.Add(control);
        if (format is not null && control is Slider slider)
        {
            var value = new TextBlock { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
            void Show() => value.Text = slider.Value.ToString(format, System.Globalization.CultureInfo.InvariantCulture);
            slider.PropertyChanged += (_, e) =>
            {
                if (e.Property == RangeBase.ValueProperty)
                {
                    Show();
                }
            };
            Show();
            Grid.SetColumn(value, 2);
            grid.Children.Add(value);
        }

        return grid;
    }
}
