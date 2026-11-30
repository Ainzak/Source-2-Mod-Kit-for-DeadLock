using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using S2ModKit.Adapters.Preview;
using S2ModKit.Application;

namespace S2ModKit.Desktop;

/// <summary>
/// Preview of one mod on its model: compare this mod / vanilla / another mod on the same model (camera, clip and time
/// kept), alone or with the other enabled mods; hero-select lighting; animation picker with a filter, play/pause, timeline;
/// camera presets over the view. Beside it the part tools: the picked part above three tabs (Parts: hide and show; Colour:
/// recolor; Shape: size, move and rotate where the CLI's checked operations allow), and one "Build edited mod" for all changes.
/// </summary>
internal sealed partial class PreviewPane : UserControl
{
    private const string Vanilla = "Vanilla";
    private static readonly IBrush Muted = AppTheme.Muted;
    private readonly UiLayout layout = UiLayout.Load();

    /// <summary>The outline of lists and pickers, so they read as controls on the panel.</summary>
    private static readonly IBrush Outline = AppTheme.Outline;
    private static readonly IBrush FoldHeader = AppTheme.Header;
    private static readonly IBrush FoldHeaderHover = AppTheme.HeaderHover;
    private static readonly IBrush FoldBody = AppTheme.Section;
    private static readonly IBrush Good = AppTheme.Good;
    private static readonly IBrush Warn = AppTheme.Warning;
    private readonly AppSettings settings;
    private readonly PreviewControl preview = new();
    private readonly TextBlock overlay = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontSize = 16 };
    private readonly Button loadPreview = new() { Content = "Show 3D preview", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontSize = 16, Padding = new Thickness(18, 10), IsVisible = false };
    private bool previewWanted;

    /// <summary>Opens the 3D preview as soon as a mod is shown (false: only after "Show 3D preview", so switching mods stays quick and
    /// the mod's file is not held open).</summary>
    public bool OpenAutomatically { get; set; }
    private readonly ComboBox compare = new() { MinWidth = 220 };
    private readonly ComboBox model = new() { MinWidth = 220 };
    private readonly CheckBox withLoaded = new() { Content = "Include my enabled mods" };
    private readonly TextBox filter = new() { PlaceholderText = "Filter animations", Width = 160 };
    private readonly ComboBox animations = new() { MinWidth = 280 };
    private readonly ToggleButton play = new() { Content = "Pause", IsChecked = true, Width = 70 };
    private readonly Slider timeline = new() { Minimum = 0, Maximum = 1, MinWidth = 200 };
    private readonly TextBlock timeText = new() { VerticalAlignment = VerticalAlignment.Center, Width = 100 };
    private readonly Border gameNote = new()
    {
        IsVisible = false,
        Background = AppTheme.Section,
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(8, 5),
        Margin = new Thickness(8),
        MaxWidth = 340,
        HorizontalAlignment = HorizontalAlignment.Right,
        VerticalAlignment = VerticalAlignment.Top,
        Child = new TextBlock
        {
            Text = "Glow and see-through look different in the game: the game draws them with its own lighting and blending, so a "
                + "see-through part can vanish here and show tinted in the game. Check them in the game.",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        },
    };

    private bool madeLooks;
    private readonly TextBlock stats = new() { Foreground = Muted, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(8) };

    // part tools
    private readonly ComboBox partPicker = new() { MinWidth = 250, BorderThickness = new Thickness(1), BorderBrush = Outline };
    private readonly ListBox partList = new() { SelectionMode = SelectionMode.Single };
    private readonly ToggleButton partsTab = new() { Content = "Parts" };
    private readonly ToggleButton colourTab = new() { Content = "Colour" };
    private readonly ToggleButton shapeTab = new() { Content = "Shape" };
    private readonly ContentControl toolHost = new();
    private readonly TextBlock buildingNote = new()
    {
        IsVisible = false,
        FontSize = 14,
        FontWeight = FontWeight.SemiBold,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 0, 0, 6),
        Foreground = AppTheme.Warning,
    };

    private readonly TextBlock changeSummary = new() { Foreground = Muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
    private readonly Button buildEdited = new() { Content = "Build edited mod", IsEnabled = false };
    private IReadOnlyList<PartRow> parts = [];
    private PartRow? selected;
    private readonly List<PartRow> selection = [];
    private readonly CheckBox multiPick = new() { Content = "Select multiple parts" };
    private readonly StackPanel selectedRows = new() { MaxWidth = 220 };
    private readonly ScrollViewer selectedPanel = new()
    {
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top,
        Margin = new Thickness(8, 54, 0, 0),
        MaxHeight = 220,
        Background = AppTheme.Side,
        IsVisible = false,
    };
    private bool selecting;
    private Point pressedAt;

    // colour
    private readonly StackPanel colorPanel = new() { Spacing = 2, Margin = new Thickness(8, 6), IsVisible = false };
    private readonly TextBlock colorTitle = new() { FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock colorHint = new() { Text = "Pick a part to recolor it.", Foreground = Muted, Margin = new Thickness(8, 10), TextWrapping = TextWrapping.Wrap };
    private readonly Slider hue = new() { Minimum = -180, Maximum = 180, Value = 0 };
    private readonly Slider saturation = new() { Minimum = 0, Maximum = 2, Value = 1 };
    private readonly Slider brightness = new() { Minimum = 0, Maximum = 3, Value = 1 };
    private readonly Slider shine = new() { Minimum = 0, Maximum = 1, Value = 0 };
    private readonly Slider seeThrough = new() { Minimum = 0, Maximum = 0.95, Value = 0 };
    private readonly TextBlock seeThroughNote = new() { Foreground = Muted, FontSize = 13, TextWrapping = TextWrapping.Wrap, IsVisible = false };   // only when the preview cannot show it
    private readonly Hint seeThroughHint = new("See-through (work in progress)", string.Empty);
    private readonly Hint shineHint = new("Shine", string.Empty);
    private readonly CheckBox paint = new() { Content = "Paint a colour" };
    private readonly ColorPicker paintColor = new();
    private readonly Slider paintStrength = new() { Minimum = 0, Maximum = 1, Value = 1 };
    private readonly Avalonia.Threading.DispatcherTimer colorDelay = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private bool settingSliders;
    private bool sampling;
    private readonly CheckBox onlyLike = new() { Content = "Only colours like" };
    private readonly Border sampleSwatch = new() { Width = 40, Height = 16, CornerRadius = new CornerRadius(3), Background = Brushes.Gray };
    private readonly Button pickColor = new() { Content = "Pick on model" };
    private readonly Slider tolerance = new() { Minimum = 0.02, Maximum = 0.5, Value = 0.15 };
    private readonly Dictionary<int, (RgbColor Target, float Tolerance)> ranges = [];

    // shape
    private readonly TextBlock shapeStatus = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
    private readonly CheckBox keepProportions = new() { Content = "Keep proportions", IsChecked = true };
    private readonly Slider[] size = [Shape(0.25, 4, 1), Shape(0.25, 4, 1), Shape(0.25, 4, 1)];        // width (Y), height (Z), depth (X)
    private readonly Slider[] move = [Shape(-40, 40, 0), Shape(-40, 40, 0), Shape(-40, 40, 0)];        // left/right (Y), up/down (Z), fwd/back (X)
    private readonly Slider[] turn = [Shape(-180, 180, 0), Shape(-180, 180, 0), Shape(-180, 180, 0)];  // tilt (about Y), turn (about Z), roll (about X)
    private readonly ComboBox pivot = new() { ItemsSource = new[] { "the part's centre", "the part's base", "the part's top" }, SelectedIndex = 0, MinWidth = 170 };
    private readonly StackPanel shapeControls = new() { Spacing = 2 };
    private readonly Avalonia.Threading.DispatcherTimer shapeDelay = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private IReadOnlyDictionary<int, PartShapeCapability> refusedShapes = new Dictionary<int, PartShapeCapability>();   // parts the direct reshape refuses
    private string? modelRefusal = "Checking which parts can be reshaped...";
    private readonly Dictionary<int, string> previewRefusals = [];
    private int capabilityRequest;

    /// <summary>Raised by "Build edited mod": the shown mod (null for the base game), its model, the hidden parts, the recolored
    /// parts and the reshaped parts.</summary>
    public event Action<ModEntry?, string, IReadOnlySet<int>, IReadOnlyDictionary<int, ColorAdjustment>, IReadOnlyDictionary<int, PartShape>, IReadOnlyDictionary<string, EffectColorChange>, IReadOnlyDictionary<int, float>, IReadOnlyList<S2ModKit.Adapters.Source2.AddedEffect>, IReadOnlyDictionary<int, float>, IReadOnlyDictionary<int, S2ModKit.Adapters.Source2.MaterialLook>>? BuildRequested;

    private IReadOnlyList<string> allAnimations = [];

    /// <summary>For window pictures: selects the first animation whose name contains <paramref name="text"/>.</summary>
    public void ClipForShot(string text)
    {
        if (allAnimations.FirstOrDefault(name => name.Contains(text, StringComparison.OrdinalIgnoreCase)) is { } clip)
        {
            animations.SelectedItem = clip;
        }
    }
    private readonly StackPanel abilityBar = new() { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(8), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom };
    private Task<IReadOnlyDictionary<string, IReadOnlyList<HeroAbility>>?>? abilityData;

    /// <summary>The ability buttons of the open model: slot, name and the clip each plays (null: no matching clip, no button).</summary>
    public IReadOnlyList<(int Slot, string Name, IReadOnlyList<string> Clips)> AbilityClips { get; private set; } = [];
    private ModEntry? mod;
    private IReadOnlyList<ModEntry> others = [];
    private bool updating;

    public PreviewPane(AppSettings settings)
    {
        this.settings = settings;
        preview.MaxFps = settings.PreviewFps;
        preview.CacheModels = settings.CacheModels;
        var top = Row(new TextBlock { Text = "Show", VerticalAlignment = VerticalAlignment.Center }, compare, model, withLoaded);
        var anim = Row(filter, animations, play, timeline, timeText);
        var cameras = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(8), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        foreach (var preset in PreviewControl.Presets)
        {
            cameras.Children.Add(Button(preset.Name, () => preview.SetCamera(preset)));
        }

        var view = new Grid { Background = AppTheme.Background };
        view.Children.Add(preview);
        view.Children.Add(overlay);
        view.Children.Add(loadPreview);
        loadPreview.Click += (_, _) => LoadPreview();
        view.Children.Add(cameras);
        selectedPanel.Content = selectedRows;
        view.Children.Add(selectedPanel);
        view.Children.Add(abilityBar);
        view.Children.Add(stats);
        view.Children.Add(gameNote);
        var root = new DockPanel();
        foreach (var bar in new[] { top, anim })
        {
            DockPanel.SetDock(bar, Dock.Top);
            root.Children.Add(bar);
        }

        var tools = BuildTools();
        DockPanel.SetDock(tools, Dock.Right);
        root.Children.Add(tools);
        var splitter = new Border { Width = 6, Background = AppTheme.Background, Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.SizeWestEast) };
        ToolTip.SetTip(splitter, "Drag to make the edit pane wider or narrower");
        DockPanel.SetDock(splitter, Dock.Right);
        root.Children.Add(splitter);
        (double X, double Width)? dragging = null;
        splitter.PointerPressed += (_, e) =>
        {
            dragging = (e.GetPosition(root).X, tools.Width);
            e.Pointer.Capture(splitter);
            e.Handled = true;
        };
        splitter.PointerMoved += (_, e) =>
        {
            if (dragging is { } start)
            {
                tools.Width = Math.Clamp(start.Width - (e.GetPosition(root).X - start.X), UiLayout.MinPaneWidth, UiLayout.MaxPaneWidth);
            }
        };
        splitter.PointerReleased += (_, e) =>
        {
            if (dragging is not null)
            {
                dragging = null;
                e.Pointer.Capture(null);
                layout.PaneWidth = tools.Width;
                layout.Save();
            }
        };
        root.Children.Add(view);
        Content = root;

        partList.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<PartRow>((row, _) => row is null ? new StackPanel() : PartItem(row));   // null while a recycled row is cleared
        partPicker.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<PartRow>((row, _) =>
            new TextBlock { Text = row is null ? string.Empty : $"{row.Label}. {row.Name}" });
        PulseOnRowHover<ListBoxItem>(partList);
        PulseOnRowHover<ComboBoxItem>(partPicker);
        partPicker.DropDownClosed += (_, _) => preview.Highlight = -1;
        partList.SelectionChanged += (_, _) => SelectPart(partList.SelectedItem as PartRow, multiPick.IsChecked == true);
        partPicker.SelectionChanged += (_, _) => SelectPart(partPicker.SelectedItem as PartRow, multiPick.IsChecked == true);
        shine.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty && !settingSliders)
            {
                foreach (var row in selection.Where(part => preview.Session?.PartNormalTexture(part.Index) is not null))
                {
                    if (shine.Value > 0.005)
                    {
                        preview.PartShines[row.Index] = (float)shine.Value;
                    }
                    else
                    {
                        preview.PartShines.Remove(row.Index);
                    }

                    preview.RequestPartShine(row.Index, shine.Value > 0.005 ? (float)shine.Value : null);

                }

                UpdateSummary();
            }
        };
        seeThrough.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty && !settingSliders)
            {
                foreach (var row in selection.Where(part => preview.Session?.PartColorTexture(part.Index) is not null))
                {
                    if (seeThrough.Value > 0.005)
                    {
                        preview.PartSeeThrough[row.Index] = (float)seeThrough.Value;
                    }
                    else
                    {
                        preview.PartSeeThrough.Remove(row.Index);
                    }


                    _ = ShowSeeThroughAsync(row.Index, (float)seeThrough.Value);
                }

                UpdateSummary();
            }
        };
        foreach (var slider in new[] { hue, saturation, brightness, paintStrength })
        {
            slider.PropertyChanged += (_, e) =>
            {
                if (e.Property == RangeBase.ValueProperty && !settingSliders)
                {
                    colorDelay.Start();                                     // consume the latest value on the next tick, even during a drag
                }
            };
        }

        pickColor.Click += (_, _) => SetSampling(!sampling);
        paintColor.ColorChanged += _ =>
        {
            if (!settingSliders)
            {
                paint.IsChecked = true;                                     // choosing a colour means painting with it
                colorDelay.Start();
            }
        };
        KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Escape && sampling)
            {
                SetSampling(false);
            }
            else if (e.Key == Avalonia.Input.Key.Escape && placing is not null)
            {
                placing = null;                                              // placing an added effect cancelled
                addedStatus.Text = "Placing cancelled.";
            }
        };
        onlyLike.IsCheckedChanged += (_, _) =>
        {
            if (!settingSliders)
            {
                ApplyRange();
            }
        };
        tolerance.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty && !settingSliders)
            {
                ApplyRange();
            }
        };
        paint.IsCheckedChanged += (_, _) =>
        {
            if (!settingSliders)
            {
                ApplyColor();
            }
        };
        colorDelay.Tick += (_, _) =>
        {
            colorDelay.Stop();
            ApplyColor();
        };
        for (var axis = 0; axis < 3; axis++)
        {
            var index = axis;
            size[axis].PropertyChanged += (_, e) =>
            {
                if (e.Property == RangeBase.ValueProperty && !settingSliders)
                {
                    if (keepProportions.IsChecked == true)
                    {
                        settingSliders = true;                              // one size drives the other two
                        foreach (var other in size.Where((_, i) => i != index))
                        {
                            other.Value = size[index].Value;
                        }

                        settingSliders = false;
                    }

                    QueueShape();
                }
            };
            move[axis].PropertyChanged += (_, e) => ShapeSliderChanged(e);
            turn[axis].PropertyChanged += (_, e) => ShapeSliderChanged(e);
        }

        pivot.SelectionChanged += (_, _) => QueueShape();
        shapeDelay.Tick += (_, _) =>
        {
            shapeDelay.Stop();
            ApplyShape();
        };
        buildEdited.Click += (_, _) =>
        {
            FlushPartEdits();
            if (model.SelectedItem is string modelPath && CanBuild)
            {
                BuildRequested?.Invoke(compare.SelectedIndex == 0 ? mod : null, modelPath, preview.Hidden.ToHashSet(),
                    new Dictionary<int, ColorAdjustment>(preview.PartColors), new Dictionary<int, PartShape>(preview.PartShapes), EffectChanges, new Dictionary<int, float>(preview.PartShines), AddedEffects, new Dictionary<int, float>(preview.PartSeeThrough),
                    new Dictionary<int, S2ModKit.Adapters.Source2.MaterialLook>(preview.PartLooks));
            }
        };
        ToolTip.SetTip(withLoaded, "Off: this mod alone on the unmodded game.\nOn: also load every mod the game currently loads (enabled pakNN_dir.vpk files)"
            + " beneath it, to see how this mod looks together with them, for example with a texture or animation mod for the same hero.");
        view.AddHandler(PointerPressedEvent, (_, e) =>
        {
            pressedAt = e.GetPosition(view);
            preview.BeginDrag(pressedAt, !e.GetCurrentPoint(view).Properties.IsLeftButtonPressed);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel | Avalonia.Interactivity.RoutingStrategies.Bubble, true);
        view.AddHandler(PointerMovedEvent, (_, e) => preview.DragTo(e.GetPosition(view), view.Bounds.Height),
            Avalonia.Interactivity.RoutingStrategies.Tunnel | Avalonia.Interactivity.RoutingStrategies.Bubble, true);
        view.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            preview.EndDrag();
            if (e.Source is Control source && (source == selectedPanel || selectedPanel.IsVisualAncestorOf(source)))
            {
                return;
            }

            var at = e.GetPosition(view);
            var click = e.InitialPressMouseButton == Avalonia.Input.MouseButton.Left && Math.Abs(at.X - pressedAt.X) + Math.Abs(at.Y - pressedAt.Y) < 4;
            if (click && sampling)
            {
                SetSampling(false);
                preview.RequestSample(at, sampled =>
                {
                    if (sampled is not { } hit)
                    {
                        return;
                    }

                    if (selection.Count <= 1)
                    {
                        SelectPart(parts.FirstOrDefault(part => part.Index == hit.Part));
                    }

                    foreach (var target in selection)
                    {
                        ranges[target.Index] = (hit.Color, (float)tolerance.Value);
                    }
                    settingSliders = true;
                    onlyLike.IsChecked = true;
                    settingSliders = false;
                    ApplyRange();
                });
            }
            else if (click && effectsTab.IsChecked == true && PlaceAt(at))
            {
                // an added effect was waiting for its place
            }
            else if (click)
            {
                var toggle = multiPick.IsChecked == true || e.KeyModifiers.HasFlag(Avalonia.Input.KeyModifiers.Control);
                preview.RequestPick(at, picked => SelectPart(picked is { } index ? parts.FirstOrDefault(part => part.Index == index) : null, toggle));   // a click, not a drag
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        view.AddHandler(PointerWheelChangedEvent, (_, e) => preview.Zoom(e.Delta.Y),
            Avalonia.Interactivity.RoutingStrategies.Tunnel | Avalonia.Interactivity.RoutingStrategies.Bubble, true);

        compare.SelectionChanged += (_, _) => Reopen();
        model.SelectionChanged += (_, _) => Reopen();
        withLoaded.IsCheckedChanged += (_, _) => Reopen();
        filter.TextChanged += (_, _) => ApplyFilter();
        animations.SelectionChanged += (_, _) =>
        {
            if (!updating && animations.SelectedItem is string clip)
            {
                preview.SetClip(clip);
                play.IsChecked = true;
            }
        };
        play.IsCheckedChanged += (_, _) =>
        {
            preview.Playing = play.IsChecked == true;
            play.Content = preview.Playing ? "Pause" : "Play";
        };
        timeline.PropertyChanged += (_, e) =>
        {
            if (!updating && e.Property == RangeBase.ValueProperty)
            {
                preview.Seek((float)timeline.Value);
                play.IsChecked = false;
            }
        };
        preview.Opened += OnOpened;
        preview.Progress += (t, length) =>
        {
            if (!ReferenceEquals(animations.SelectedItem, preview.ClipName) && (animations.SelectedItem as string) != preview.ClipName)
            {
                ApplyFilter();                                             // an ability played once and the clip before it is back
            }

            updating = true;
            timeline.Maximum = Math.Max(length, 0.001);
            timeline.Value = t;
            timeText.Text = $"{t:F2} / {length:F2} s";
            updating = false;
        };
        preview.FrameStats += (fps, w, h) => stats.Text = $"{fps:F0} fps, {w} x {h}, {preview.GlInfo}";
        ShowTab(partsTab);
    }

    public PreviewControl Control => preview;

    /// <summary>For window pictures: opens tool <paramref name="tab"/> (Parts, Colour or Shape) with part number <paramref name="part"/> picked.</summary>
    public void ShowForShot(string? tab, int? part)
    {
        if (part is { } number)
        {
            SelectPart(number == 0 ? parts.FirstOrDefault(row => row.Piece is not null) : parts.FirstOrDefault(row => row.Index == number - 1));   // 0: the first separate mesh
        }

        ShowTab(tab?.ToUpperInvariant() switch { "COLOUR" or "COLOR" => colourTab, "SHAPE" => shapeTab, "EFFECTS" => effectsTab, _ => partsTab });
        if (string.Equals(tab, "effects", StringComparison.OrdinalIgnoreCase))
        {
            SetAllEffectChecks(true);                                        // shows the before and after colours
        }
    }

    private readonly Dictionary<string, byte[]> seeThroughMaterials = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Shows part <paramref name="part"/> see-through in the preview with the same edited material the build writes (made once per material).</summary>
    private async Task ShowSeeThroughAsync(int part, float amount)
    {
        if (preview.Session is not { } session)
        {
            return;
        }

        byte[]? material = null;
        if (amount > 0.005f)
        {
            var path = session.PartMaterialPath(part) + "_c";
            if (!seeThroughMaterials.TryGetValue(path, out material))
            {
                var archives = shownArchives;
                try
                {
                    material = await Task.Run(() => EffectFiles.ReadFirst(archives, path) is { } bytes
                        ? S2ModKit.Adapters.Source2.CompiledMaterialEdit.SetOpacity(bytes, path, S2ModKit.Adapters.Source2.CompiledMaterialEdit.Opacity(bytes, path) ?? 1f)
                        : null).ConfigureAwait(true);
                }
                catch (S2ModKit.Domain.S2ModKitException exception)
                {
                    seeThroughNote.Text = $"The preview cannot show it: {exception.Error.Summary} The build still makes it see-through.";
                    seeThroughNote.IsVisible = true;
                    return;
                }

                if (material is null)
                {
                    return;
                }

                seeThroughMaterials[path] = material;
            }
        }

        preview.RequestPartSeeThrough(part, amount, material, refusal =>
        {
            if (refusal is not null)
            {
                seeThroughNote.Text = refusal + " The build still makes it see-through.";
                seeThroughNote.IsVisible = true;
                AppLog.Shown(seeThroughNote.Text);
            }
        });
    }

    /// <summary>Shows that a build is running (null: it ended): a large note above the changes, and the build button off.</summary>
    public void ShowBuilding(string? note)
    {
        buildingNote.Text = note ?? string.Empty;
        buildingNote.IsVisible = note is not null;
        buildEdited.Content = note is null ? "Build edited mod" : "Building...";
        buildEdited.IsEnabled = note is null && CanBuild;
    }

    /// <summary>For the window's screenshot mode: opens the Shine hint.</summary>
    public void OpenHintForShot() => shineHint.OpenForShot();

    /// <summary>For the window's screenshot mode: makes the selected part see-through by <paramref name="amount"/>.</summary>
    public void SeeThroughForShot(double amount) => seeThrough.Value = amount;

    /// <summary>For the window's screenshot mode: shifts the selected part's hue.</summary>
    public void HueForShot(double degrees) => hue.Value = degrees;

    /// <summary>The parts currently hidden in the preview (indices into the session's parts).</summary>
    public IReadOnlyCollection<int> HiddenParts => preview.Hidden;

    /// <summary>The parts of the open model, in draw order.</summary>
    public IReadOnlyList<PreviewPart> Parts => [.. parts.Select(row => row.Part)];

    private bool CanBuild => compare.SelectedIndex <= (mod is null ? 0 : 1)                                // this mod, or the base game
        && (preview.Hidden.Count > 0 || preview.PartColors.Count > 0 || preview.PartShines.Count > 0 || preview.PartSeeThrough.Count > 0 || preview.PartLooks.Count > 0 || preview.PartShapes.Count > 0 || effectChanges.Count > 0 || NewAddedCount > 0);

    /// <summary>Closes the preview session (it keeps the shown archives open) and waits until it is released.</summary>
    public async Task ReleaseAsync()
    {
        CloseEffectsWindow();                                               // its view keeps the archives open too
        await Task.WhenAny(preview.CloseAsync(), Task.Delay(3000));
    }

    /// <summary>Shows <paramref name="entry"/> (null: vanilla <paramref name="vanillaModel"/>); others on the same model can be compared.</summary>
    public void Show(ModEntry? entry, IReadOnlyList<ModEntry> all, string? vanillaModel = null)
    {
        colorDelay.Stop();
        shapeDelay.Stop();
        SelectPart(null);
        mod = entry;
        installed = all;
        updating = true;
        model.ItemsSource = entry?.Models ?? (vanillaModel is null ? [] : [vanillaModel]);
        model.SelectedIndex = 0;
        model.IsVisible = (entry?.Models.Count ?? 1) > 1;
        others = entry is null ? [] : [.. all.Where(other => other != entry && other.Models.Intersect(entry.Models, StringComparer.OrdinalIgnoreCase).Any())];
        compare.ItemsSource = entry is null ? new[] { Vanilla } : (string[])["This mod", Vanilla, .. others.Select(other => other.Name)];
        compare.SelectedIndex = 0;
        updating = false;
        previewWanted = OpenAutomatically;
        if (previewWanted)
        {
            Reopen();
            return;
        }

        CloseEffectsWindow();
        preview.Suspend();
        effectGroups = [];
        effectsView = null;
        if (effectsTab.IsChecked == true)
        {
            toolHost.Content = EffectsView();
        }

        overlay.IsVisible = false;
        loadPreview.IsVisible = true;
    }

    private Grid BuildTools()
    {
        var tools = new Grid { Width = layout.PaneWidth, RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto"), Background = AppTheme.Side };
        var picked = new StackPanel { Margin = new Thickness(10, 8), Spacing = 4 };
        picked.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children =
            {
                new TextBlock { Text = "Part", VerticalAlignment = VerticalAlignment.Center, Foreground = Muted, FontSize = 14 }, partPicker,
                new Hint("Picking a part", "Hover a part in the list to highlight it on the model; click the model to pick the part under the pointer."),
            },
        });
        picked.Children.Add(Wrap(multiPick, Button("Select all", SelectAllParts)));
        ToolTip.SetTip(multiPick, "Toggle parts by clicking them. Ctrl-click also toggles a part in the preview.");
        tools.Children.Add(picked);

        var tabs = new UniformGrid { Columns = 4, Margin = new Thickness(10, 0, 10, 6) };
        foreach (var tab in new[] { partsTab, colourTab, shapeTab, effectsTab })
        {
            tab.HorizontalAlignment = HorizontalAlignment.Stretch;
            tab.HorizontalContentAlignment = HorizontalAlignment.Center;
            tab.Click += (_, _) => ShowTab(tab);
            tabs.Children.Add(tab);
        }

        Grid.SetRow(tabs, 1);
        tools.Children.Add(tabs);
        Grid.SetRow(toolHost, 2);
        tools.Children.Add(toolHost);

        var footer = new StackPanel { Margin = new Thickness(10, 8) };
        footer.Children.Add(buildingNote);
        footer.Children.Add(changeSummary);
        footer.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { Button("Cancel all", CancelAll), buildEdited } });
        Grid.SetRow(footer, 3);
        tools.Children.Add(footer);

        // colour
        colorPanel.Children.Add(colorTitle);
        colorPanel.Children.Add(Fold("colour.adjust", Heading("Hue and brightness"),
            Labelled("Hue shift (°)", hue), Labelled("Saturation", saturation), Labelled("Brightness", brightness)));
        colorPanel.Children.Add(Fold("colour.paint", Heading("Paint a colour"),
            paint, paintColor, Labelled("Strength", paintStrength), Wrap(onlyLike, sampleSwatch, pickColor), Labelled("Tolerance", tolerance)));
        colorPanel.Children.Add(Fold("colour.surface", Heading("Shine, see-through and glow"),
            [Labelled("Shine (%)", shine, 100, shineHint), Labelled("See-through (WIP) (%)", seeThrough, 100, seeThroughHint), seeThroughNote, .. LookRows()]));
        colorPanel.Children.Add(Wrap(Button("Reset colour", ResetColor)));

        // shape
        shapeControls.Children.Add(Fold("shape.size", Heading("Size"),
            keepProportions, Labelled("Width (×)", size[0]), Labelled("Height (×)", size[1]), Labelled("Depth (×)", size[2])));
        shapeControls.Children.Add(Fold("shape.position", Heading("Position"),
            Labelled("Left/right", move[0]), Labelled("Up/down", move[1]), Labelled("Fwd/back", move[2])));
        shapeControls.Children.Add(Fold("shape.rotation", Heading("Rotation"),
            Labelled("Tilt (°)", turn[0]), Labelled("Turn (°)", turn[1]), Labelled("Roll (°)", turn[2]),
            new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 6, 0, 0), Children = { new TextBlock { Text = "Around", Foreground = Muted, VerticalAlignment = VerticalAlignment.Center }, pivot } }));
        shapeControls.Children.Add(Wrap(Button("Reset shape", ResetShape)));
        return tools;
    }

    private void ShowTab(ToggleButton tab)
    {
        foreach (var other in new[] { partsTab, colourTab, shapeTab, effectsTab })
        {
            other.IsChecked = other == tab;
        }

        if (tab == effectsTab)
        {
            toolHost.Content = EffectsView();
            return;
        }

        StopEffectPreview();                                                // the other tools work on the model

        if (tab == partsTab)
        {
            var view = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
            view.Children.Add(Wrap(Button("Show all", () => SetHidden(parts.Where(part => part.Piece is null).Select(part => part.Index), false)), Button("Hide picked part", () => ToggleSelected())));
            Grid.SetRow(partList, 1);
            partList.Margin = new Thickness(4, 0);
            Detach(partList);
            view.Children.Add(partList);
            toolHost.Content = view;
        }
        else if (tab == colourTab)
        {
            Detach(colorHint);
            Detach(colorPanel);
            toolHost.Content = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = new StackPanel { Children = { colorHint, colorPanel } } };
            ShowColor();
        }
        else
        {
            Detach(shapeStatus);
            Detach(shapeControls);
            toolHost.Content = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = new StackPanel { Margin = new Thickness(10, 4), Children = { shapeStatus, shapeControls } },
            };
            ShowShape();
        }
    }

    private static void Detach(Control control)
    {
        switch (control.Parent)
        {
            case Panel panel:
                panel.Children.Remove(control);
                break;
            case ContentControl host:
                host.Content = null;
                break;
            case Decorator decorator:
                decorator.Child = null;
                break;
        }
    }

    public void LoadPreview()
    {
        previewWanted = true;
        loadPreview.IsVisible = false;
        Reopen();
    }

    private void Reopen()
    {
        if (updating || model.SelectedItem is not string modelPath || !previewWanted)
        {
            return;
        }

        colorDelay.Stop();
        shapeDelay.Stop();
        SelectPart(null);
        madeLooks = false;                                                  // until the next model opens
        ShowGameNote();

        var shown = compare.SelectedIndex switch
        {
            0 => mod,
            1 => null,
            var i => others[i - 2],
        };
        var archives = new List<string>();
        if (shown is not null)
        {
            archives.AddRange(shown.Files);
        }

        if (withLoaded.IsChecked == true)                                   // the other loaded mods below it, in game order
        {
            archives.AddRange(Directory.EnumerateFiles(settings.AddonsRoot, "pak*_dir.vpk").Order(StringComparer.OrdinalIgnoreCase)
                .Where(file => !archives.Contains(file, StringComparer.OrdinalIgnoreCase)));
        }

        archives.Add(Path.Combine(settings.Game, "citadel", "pak01_dir.vpk"));
        archives.Add(Path.Combine(settings.Game, "core", "pak01_dir.vpk"));
        archives.Add(Path.Combine(settings.Game, "citadel", "maps", "ui", "hero_select.vpk"));

        overlay.Text = $"Loading {(shown?.Name ?? Vanilla)}...";
        overlay.IsVisible = true;
        preview.Open(new PreviewSessionOptions(archives, modelPath, SceneMap: "maps/ui/hero_select.vmap"));
        shownArchives = archives;
        seeThroughMaterials.Clear();                                       // another model or mod: its own materials
        _ = LoadEffectsAsync(modelPath);
        _ = ReadCapabilitiesAsync(archives, modelPath);
    }

    /// <summary>Asks the direct reshape, in the background, which parts of the opened model can be reshaped.</summary>
    private async Task ReadCapabilitiesAsync(IReadOnlyList<string> archives, string modelPath)
    {
        var request = ++capabilityRequest;
        refusedShapes = new Dictionary<int, PartShapeCapability>();
        modelRefusal = "Checking which parts can be reshaped...";
        ShowShape();
        try
        {
            var (refused, refusal) = await Task.Run(() => ShapeCapabilities.ReadAsync(archives, modelPath)).ConfigureAwait(true);
            if (request != capabilityRequest)
            {
                return;                                                     // another model opened meanwhile
            }

            (refusedShapes, modelRefusal) = (refused, refusal);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or NotSupportedException or InvalidOperationException)
        {
            if (request == capabilityRequest)
            {
                modelRefusal = "Could not check this model for reshaping: " + exception.Message;
            }
        }

        if (request == capabilityRequest)
        {
            ShowShape();
        }
    }

    private void OnOpened(PreviewSession? session, TimeSpan elapsed, string? error)
    {
        if (session is null)
        {
            overlay.Text = $"Could not open the preview: {error}";
            AppLog.Shown(overlay.Text);
            return;
        }

        overlay.IsVisible = false;
        ShowListedEffects(session);                                         // a mod built here with added effects plays them
        stats.Text = $"opened in {elapsed.TotalSeconds:F1} s";
        madeLooks = session.HasMadeLooks;
        ShowGameNote();
        parts = [.. session.Parts.SelectMany((part, index) => session.Pieces.Where(piece => piece.Part == index).Select(piece => new PartRow(piece.Index, part, piece))
            .Prepend(new PartRow(index, part)))];                           // a part made of separate meshes lists them under it, for their own colours
        ranges.Clear();
        previewRefusals.Clear();
        selected = null;
        partList.ItemsSource = parts;
        partPicker.ItemsSource = parts;
        allAnimations = [.. session.Animations.Order(StringComparer.OrdinalIgnoreCase)];
        ApplyFilter();
        _ = ShowAbilitiesAsync(session.Animations);
        SelectPart(null);
    }

    /// <summary>Buttons 1-4 over the preview for the hero's abilities whose animation the model has (the game's own data names them).</summary>
    private async Task ShowAbilitiesAsync(IReadOnlyList<string> clips)
    {
        abilityBar.Children.Clear();
        AbilityClips = [];
        if (model.SelectedItem is not string modelPath)
        {
            return;
        }

        abilityData ??= Task.Run(() => HeroAbilities.Read(settings.Game, Path.Combine(settings.Data, "hero-abilities.json")));
        var abilities = HeroAbilities.Of(await abilityData.ConfigureAwait(true), modelPath);
        if (model.SelectedItem as string != modelPath)
        {
            return;                                                         // another model was opened meanwhile
        }

        AbilityClips = [.. abilities.Where(ability => ability.Slot is >= 1 and <= 4).Select(ability => (ability.Slot, ability.Name, ability.PlayList is { Count: > 0 } list ? list : HeroAbilities.PhasesFor(ability, clips)))];
        foreach (var (slot, name, phases) in AbilityClips)
        {
            if (phases.Count == 0)
            {
                continue;
            }

            var button = new Button { Content = $"{slot}  {name}", Opacity = 0.9 };
            ToolTip.SetTip(button, $"Plays the {name} animation once: {string.Join(", then ", phases.Select(Path.GetFileNameWithoutExtension))}.");
            button.Click += (_, _) =>
            {
                preview.PlaySequence(phases);
                play.IsChecked = true;
            };
            abilityBar.Children.Add(button);
        }
    }

    private void ApplyFilter()
    {
        updating = true;
        var text = filter.Text ?? string.Empty;
        var shown = allAnimations.Where(name => name.Contains(text, StringComparison.OrdinalIgnoreCase)).ToArray();
        animations.ItemsSource = shown;
        animations.SelectedItem = preview.ClipName is { } current && shown.Contains(current) ? current : null;
        updating = false;
    }

    /// <summary>Makes <paramref name="row"/> the picked part everywhere (picker, list, colour and shape tools).</summary>
    private void SelectPart(PartRow? row, bool toggle = false)
    {
        if (selecting)
        {
            return;
        }

        if (toggle && row is null)
        {
            return;
        }

        FlushPartEdits();
        if (!toggle)
        {
            selection.Clear();
        }

        if (row is not null && !selection.Remove(row))
        {
            selection.Add(row);
        }

        UpdatePartSelection();
    }

    private void SelectAllParts()
    {
        if (preview.Session is null || parts.Count == 0)
        {
            return;
        }

        FlushPartEdits();
        selection.Clear();
        selection.AddRange(parts.Where(part => part.Piece is null));
        multiPick.IsChecked = true;
        UpdatePartSelection();
    }

    private void UpdatePartSelection()
    {
        var row = selection.LastOrDefault();
        selectedRows.Children.Clear();
        foreach (var part in selection)
        {
            var label = new TextBlock { Text = $"{part.Label}. {part.Name}", TextWrapping = TextWrapping.Wrap, Background = Brushes.Transparent };
            PulseOnHover(label, part);
            selectedRows.Children.Add(label);
        }
        selectedPanel.IsVisible = selection.Count > 0;
        selecting = true;
        selected = row;
        partPicker.SelectedItem = row;
        partList.SelectedItem = row;
        if (row is not null)
        {
            partList.ScrollIntoView(row);
        }

        selecting = false;
        if (row is null)
        {
            preview.Highlight = -1;
        }
        ShowColor();
        ShowShape();
        UpdateSummary();
    }

    private StackPanel PartItem(PartRow row)
    {
        var visible = new CheckBox { IsChecked = !preview.Hidden.Contains(row.Index), VerticalAlignment = VerticalAlignment.Center, IsVisible = row.Piece is null };
        visible.IsCheckedChanged += (_, _) => SetHidden([row.Index], visible.IsChecked != true);
        var item = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Margin = new Thickness(row.Piece is null ? 0 : 28, 0, 0, 0),
            Children =
            {
                visible,
                new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = $"{row.Label}. {row.Name}", FontWeight = row.Piece is null ? FontWeight.SemiBold : FontWeight.Normal, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 300 },
                        new TextBlock { Text = row.Piece is { } piece ? $"separate mesh - {piece.Triangles:N0} triangles, own colour" : $"{row.Part.Mesh} - {row.Part.Indices / 3:N0} triangles", Foreground = Muted, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 300 },
                    },
                },
            },
        };
        return item;
    }

    private void PulseOnRowHover<T>(ItemsControl list) where T : ContentControl
    {
        // The container owns the padding and indentation outside the item template.
        list.Styles.Add(new Style(x => x.OfType<T>()) { Setters = { new Setter(BackgroundProperty, Brushes.Transparent) } });
        T? hovered = null;
        void Enter(object? sender, Avalonia.Input.PointerEventArgs e)
        {
            if (sender is T { Content: PartRow row } container)
            {
                hovered = container;
                preview.Highlight = row.Index;
            }
        }

        void Leave(object? sender, Avalonia.Input.PointerEventArgs e)
        {
            if (ReferenceEquals(hovered, sender))
            {
                hovered = null;
                preview.Highlight = -1;
            }
        }

        list.ContainerPrepared += (_, e) =>
        {
            e.Container.PointerEntered += Enter;
            e.Container.PointerExited += Leave;
        };
        list.ContainerClearing += (_, e) =>
        {
            e.Container.PointerEntered -= Enter;
            e.Container.PointerExited -= Leave;
            if (ReferenceEquals(hovered, e.Container))
            {
                hovered = null;
                preview.Highlight = -1;
            }
        };
    }

    private void PulseOnHover(Control item, PartRow row)
    {
        item.PointerEntered += (_, _) => preview.Highlight = row.Index;
        item.PointerExited += (_, _) => preview.Highlight = -1;
    }

    private void SetHidden(IEnumerable<int> indices, bool hidden)
    {
        foreach (var index in indices.Select(index => parts.FirstOrDefault(row => row.Index == index)?.PartIndex ?? index).Distinct().ToArray())   // a piece hides with its part
        {
            _ = hidden ? preview.Hidden.Add(index) : preview.Hidden.Remove(index);
        }

        selecting = true;
        partList.ItemsSource = null;                                        // redraw the check boxes
        partList.ItemsSource = parts;
        partList.SelectedItem = selected;
        selecting = false;
        UpdateSummary();
    }

    /// <summary>The note on the view that glow and see-through differ in the game: for a mod with them, or while they are edited.</summary>
    private void ShowGameNote() =>
        gameNote.IsVisible = madeLooks || preview.PartLooks.Count > 0 || preview.PartSeeThrough.Values.Any(amount => amount > 0.005f);

    private void UpdateSummary()
    {
        ShowGameNote();
        var changes = new List<string>();
        if (preview.Hidden.Count > 0)
        {
            changes.Add($"{preview.Hidden.Count} hidden");
        }

        if (preview.PartColors.Count > 0)
        {
            changes.Add($"{preview.PartColors.Count} recolored");
        }

        if (preview.PartShapes.Count > 0)
        {
            changes.Add($"{preview.PartShapes.Count} reshaped");
        }

        if (preview.PartShines.Count > 0)
        {
            changes.Add($"{preview.PartShines.Count} shiny");
        }

        if (preview.PartSeeThrough.Count > 0)
        {
            changes.Add($"{preview.PartSeeThrough.Count} see-through");
        }

        if (preview.PartLooks.Count > 0)
        {
            changes.Add($"{preview.PartLooks.Count} glowing");
        }

        if (NewAddedCount > 0)
        {
            changes.Add($"{NewAddedCount} effect{(NewAddedCount == 1 ? string.Empty : "s")} added");
        }

        if (effectChanges.Count > 0)
        {
            changes.Add($"effects of {effectChanges.Count} group{(effectChanges.Count == 1 ? string.Empty : "s")} recolored");
        }

        changeSummary.Text = changes.Count == 0 ? "No changes yet." : "Changes: " + string.Join(" · ", changes);
        buildEdited.IsEnabled = CanBuild;
        ToolTip.SetTip(buildEdited, "Builds one edited version with every change (reshaped parts through the checked model operations); the original stays as a disabled version.");
    }

    private void ShowColor()
    {
        if (selected is not { } row || preview.Session?.PartColorTexture(row.Index) is not { } texture || selection.Any(part => preview.Session.PartColorTexture(part.Index) is null))
        {
            colorPanel.IsVisible = false;
            colorHint.IsVisible = true;
            colorHint.Text = selected is null ? "Pick a part to recolor it." : "A selected part has no colour texture to recolor.";
            return;
        }

        colorPanel.IsVisible = true;
        colorHint.IsVisible = false;
        preview.PrepareColor(row.Index);                                    // unpack its texture now, not on the first colour change
        colorTitle.Text = selection.Count > 1 ? $"Colour of {selection.Count} selected parts" : $"Colour of part {row.Label} ({texture[(texture.LastIndexOf('/') + 1)..]})";
        var change = preview.PartColors.GetValueOrDefault(row.Index) ?? new ColorAdjustment();
        settingSliders = true;
        hue.Value = change.HueShiftDegrees;
        saturation.Value = change.Saturation;
        brightness.Value = change.Brightness;
        shine.Value = preview.PartShines.GetValueOrDefault(row.Index);
        seeThrough.Value = preview.PartSeeThrough.GetValueOrDefault(row.Index);
        seeThroughHint.Text = "Only this part or piece turns see-through: it gets its own copy of the material and colour texture, so the rest keeps its "
            + "colours and outline. What is behind it, or its hollow inside, shows. A see-through part has no dark outline. Far away (lower levels of "
            + "detail) it stays solid. Building writes one texture copy per see-through part: a few seconds.";
        seeThroughNote.IsVisible = false;
        ShowLook(row);
        shine.IsEnabled = preview.Session?.PartNormalTexture(row.Index) is not null;
        shineHint.Text = shine.IsEnabled ? "Shine lowers the part's roughness: it reflects like latex or metal in game."
            : "This part's material has no roughness texture, so shine cannot change it.";
        paint.IsChecked = change.Colorize is not null;
        if (change.Colorize is { } painted)
        {
            paintColor.Show(Color.FromRgb((byte)(painted.R * 255), (byte)(painted.G * 255), (byte)(painted.B * 255)));
            paintStrength.Value = change.ColorizeStrength;
        }

        onlyLike.IsChecked = ranges.ContainsKey(row.Index);
        if (ranges.TryGetValue(row.Index, out var range))
        {
            tolerance.Value = range.Tolerance;
            sampleSwatch.Background = new SolidColorBrush(Color.FromRgb((byte)(range.Target.R * 255), (byte)(range.Target.G * 255), (byte)(range.Target.B * 255)));
        }

        settingSliders = false;
    }

    private void FlushPartEdits()
    {
        if (colorDelay.IsEnabled)
        {
            colorDelay.Stop();
            ApplyColor();
        }

        if (shapeDelay.IsEnabled)
        {
            shapeDelay.Stop();
            ApplyShape();
        }
    }

    private void ApplyColor()
    {
        var previous = selected is null ? new ColorAdjustment() : preview.PartColors.GetValueOrDefault(selected.Index) ?? new ColorAdjustment();
        foreach (var part in selection)
        {
            ApplyColor(part, previous);
        }

        UpdateSummary();
    }

    private void ApplyColor(PartRow row, ColorAdjustment previous)
    {
        if (preview.Session?.PartColorTexture(row.Index) is null)
        {
            return;
        }

        var color = paintColor.Color;
        var change = new ColorAdjustment((float)hue.Value, (float)saturation.Value, (float)brightness.Value,
            Colorize: paint.IsChecked == true ? new RgbColor(color.R / 255f, color.G / 255f, color.B / 255f) : null,
            ColorizeStrength: (float)paintStrength.Value,
            ColorizeLightness: paint.IsChecked == true);                  // painting black or white works too
        if (row != selected)
        {
            var current = preview.PartColors.GetValueOrDefault(row.Index) ?? new ColorAdjustment();
            change = current with
            {
                HueShiftDegrees = change.HueShiftDegrees == previous.HueShiftDegrees ? current.HueShiftDegrees : change.HueShiftDegrees,
                Saturation = change.Saturation == previous.Saturation ? current.Saturation : change.Saturation,
                Brightness = change.Brightness == previous.Brightness ? current.Brightness : change.Brightness,
                Colorize = change.Colorize == previous.Colorize ? current.Colorize : change.Colorize,
                ColorizeLightness = change.Colorize == previous.Colorize ? current.ColorizeLightness : change.ColorizeLightness,
                ColorizeStrength = change.ColorizeStrength == previous.ColorizeStrength ? current.ColorizeStrength : change.ColorizeStrength,
            };
        }

        var unchanged = change == new ColorAdjustment();
        if (unchanged)
        {
            preview.PartColors.Remove(row.Index);
        }
        else
        {
            preview.PartColors[row.Index] = change;
        }

        preview.RequestPartColor(row.Index, unchanged ? null : change);
    }

    private void ApplyRange()
    {
        if (selected is not { } row || !ranges.TryGetValue(row.Index, out var range))
        {
            return;
        }

        foreach (var target in selection)
        {
            ranges[target.Index] = (range.Target, (float)tolerance.Value);
            preview.RequestColorRange(target.Index, onlyLike.IsChecked == true ? range.Target : null, (float)tolerance.Value);
        }
        sampleSwatch.Background = new SolidColorBrush(Color.FromRgb((byte)(range.Target.R * 255), (byte)(range.Target.G * 255), (byte)(range.Target.B * 255)));

    }

    private void ResetColor()
    {
        foreach (var row in selection)
        {
            preview.PartShines.Remove(row.Index);
            preview.PartLooks.Remove(row.Index);
            preview.RequestPartShine(row.Index, null);
            preview.PartColors.Remove(row.Index);
            ranges.Remove(row.Index);
            preview.RequestColorRange(row.Index, null, 0);
            preview.RequestPartColor(row.Index, null);
        }

        ShowColor();
        UpdateSummary();
    }

    /// <summary>Shows what the picked part allows (from the CLI's checked operations and the preview) and its current shape.</summary>
    private void ShowShape()
    {
        var capability = selected is { } row ? CapabilityOf(row) : null;
        var previewRefusal = selected is { Piece: not null } piece ? $"A separate mesh takes its own colour; reshape or hide its whole part {piece.PartIndex + 1}."
            : selected is { } picked ? previewRefusals.GetValueOrDefault(picked.Index) ?? preview.Session?.PartShapeRefusal(picked.Index) : null;
        var level = previewRefusal is null ? capability?.Level ?? ShapeLevel.None : ShapeLevel.None;
        (shapeStatus.Text, shapeStatus.Foreground) = selected is null ? ("Pick a part to reshape it.", Muted)
            : modelRefusal is { } refused && capability is null ? (refused, Warn)
            : previewRefusal is not null ? (previewRefusal, Warn)
            : level == ShapeLevel.Full ? ("✓ " + capability!.Reason, Good)
            : (capability?.Reason ?? "This part cannot be reshaped.", Warn);
        foreach (var other in selection.Where(part => part != selected))
        {
            var refusal = other.Piece is not null ? "Select the whole part to reshape it." : previewRefusals.GetValueOrDefault(other.Index) ?? preview.Session?.PartShapeRefusal(other.Index);
            var otherCapability = CapabilityOf(other);
            var allowed = refusal is null ? otherCapability?.Level ?? ShapeLevel.None : ShapeLevel.None;
            if (allowed < level)
            {
                level = allowed;
                (shapeStatus.Text, shapeStatus.Foreground) = ($"{other.Label}. {refusal ?? otherCapability?.Reason ?? modelRefusal}", Warn);
            }
        }

        shapeControls.IsEnabled = level != ShapeLevel.None;
        keepProportions.IsEnabled = level == ShapeLevel.Full;
        if (level is ShapeLevel.EvenSize or ShapeLevel.EvenSizeAndMove)
        {
            keepProportions.IsChecked = true;                               // the checked operation allows an even size only
        }

        foreach (var slider in turn)
        {
            slider.IsEnabled = level == ShapeLevel.Full;
        }

        foreach (var slider in move)
        {
            slider.IsEnabled = level is ShapeLevel.Full or ShapeLevel.EvenSizeAndMove;
        }

        pivot.IsEnabled = level == ShapeLevel.Full;
        var shape = selected is { } current ? preview.PartShapes.GetValueOrDefault(current.Index) ?? PartShape.Identity : PartShape.Identity;
        settingSliders = true;
        (size[0].Value, size[1].Value, size[2].Value) = (shape.Scale.Y, shape.Scale.Z, shape.Scale.X);
        (move[0].Value, move[1].Value, move[2].Value) = (shape.Move.Y, shape.Move.Z, shape.Move.X);
        (turn[0].Value, turn[1].Value, turn[2].Value) = (shape.RotationDegrees.Y, shape.RotationDegrees.Z, shape.RotationDegrees.X);
        pivot.SelectedIndex = (int)shape.Pivot;
        settingSliders = false;
    }

    /// <summary>What the checked operations allow for part <paramref name="index"/> (the build uses the same level).</summary>
    public ShapeLevel ShapeLevelOf(int index) =>
        parts.FirstOrDefault(row => row.Index == index) is { } row ? CapabilityOf(row)?.Level ?? ShapeLevel.None : ShapeLevel.None;

    private PartShapeCapability? CapabilityOf(PartRow row) =>
        modelRefusal is not null ? null : refusedShapes.GetValueOrDefault(row.PartIndex) ?? ShapeCapabilities.Allowed;

    private void ShapeSliderChanged(AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == RangeBase.ValueProperty && !settingSliders)
        {
            QueueShape();
        }
    }

    private void QueueShape()
    {
        if (!settingSliders)
        {
            shapeDelay.Stop();
            shapeDelay.Start();
        }
    }

    private void ApplyShape()
    {
        if (selected is not { } row)
        {
            return;
        }

        var shape = new PartShape(
            new System.Numerics.Vector3((float)size[2].Value, (float)size[0].Value, (float)size[1].Value),
            new System.Numerics.Vector3((float)turn[2].Value, (float)turn[0].Value, (float)turn[1].Value),
            new System.Numerics.Vector3((float)move[2].Value, (float)move[0].Value, (float)move[1].Value),
            (ShapePivot)Math.Max(0, pivot.SelectedIndex));
        if (!shapeControls.IsEnabled)
        {
            return;
        }

        var previous = preview.PartShapes.GetValueOrDefault(row.Index) ?? PartShape.Identity;
        foreach (var part in selection)
        {
            var current = preview.PartShapes.GetValueOrDefault(part.Index) ?? PartShape.Identity;
            WriteShape(part.Index, new PartShape(
                MergeAxes(current.Scale, previous.Scale, shape.Scale),
                MergeAxes(current.RotationDegrees, previous.RotationDegrees, shape.RotationDegrees),
                MergeAxes(current.Move, previous.Move, shape.Move),
                previous.Pivot == shape.Pivot ? current.Pivot : shape.Pivot));
        }

        UpdateSummary();
    }

    private static System.Numerics.Vector3 MergeAxes(System.Numerics.Vector3 current, System.Numerics.Vector3 previous, System.Numerics.Vector3 next) =>
        new(previous.X == next.X ? current.X : next.X, previous.Y == next.Y ? current.Y : next.Y, previous.Z == next.Z ? current.Z : next.Z);

    private void WriteShape(int index, PartShape shape)
    {
        if (shape.IsIdentity)
        {
            preview.PartShapes.Remove(index);
        }
        else
        {
            preview.PartShapes[index] = shape;
        }

        preview.RequestPartShape(index, shape.IsIdentity ? null : shape, refusal => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (refusal is not null)
            {
                previewRefusals[index] = refusal;
                preview.PartShapes.Remove(index);
                ShowShape();
            }

            UpdateSummary();
        }));
        UpdateSummary();
    }

    private void ResetShape()
    {
        foreach (var row in selection)
        {
            preview.PartShapes.Remove(row.Index);
            if (row.Piece is null)
            {
                preview.RequestPartShape(row.Index, null);
            }
        }

        ShowShape();
        UpdateSummary();
    }

    private void ToggleSelected()
    {
        if (selected is { } row)
        {
            SetHidden([row.Index], !preview.Hidden.Contains(row.PartIndex));
        }
    }

    private void SetSampling(bool on)
    {
        sampling = on;
        pickColor.Content = on ? "Cancel (Esc)" : "Pick on model";
    }

    /// <summary>Drops every recolor, colour range, shape and hidden part since the model opened (nothing was built).</summary>
    private void CancelAll()
    {
        SetAllEffectChecks(false);                                           // unticked groups go back to their colours
        effectChanges.Clear();
        ClearAddedEffects(keepExisting: true);
        RefreshAddedList(null);
        _ = ApplyPlacedAsync(files: false);
        foreach (var part in preview.PartColors.Keys.ToArray())
        {
            preview.RequestPartColor(part, null);
        }

        foreach (var part in preview.PartShines.Keys.ToArray())
        {
            preview.RequestPartShine(part, null);
        }

        preview.PartShines.Clear();
        foreach (var part in preview.PartSeeThrough.Keys.ToArray())
        {
            preview.RequestPartSeeThrough(part, 0, null);                    // solid again on screen too
        }

        preview.PartSeeThrough.Clear();
        preview.PartLooks.Clear();

        foreach (var part in ranges.Keys.ToArray())
        {
            preview.RequestColorRange(part, null, 0);
        }

        foreach (var part in preview.PartShapes.Keys.ToArray())
        {
            preview.RequestPartShape(part, null);
        }

        preview.PartColors.Clear();
        preview.PartShapes.Clear();
        ranges.Clear();
        SetSampling(false);
        SetHidden(parts.Where(part => part.Piece is null).Select(part => part.Index), false);
        ShowColor();
        ShowShape();
    }

    private static Slider Shape(double minimum, double maximum, double value) => new() { Minimum = minimum, Maximum = maximum, Value = value, Height = 36 };

    private static TextBlock Heading(string title) => new() { Text = title, FontWeight = FontWeight.SemiBold, FontSize = 14, VerticalAlignment = VerticalAlignment.Center };

    /// <summary>A section that folds; whether it is folded is remembered (<see cref="UiLayout"/>).</summary>
    private Expander Fold(string key, Control header, params Control[] content)
    {
        var body = new StackPanel { Spacing = 4 };
        foreach (var control in content)
        {
            Detach(control);
            body.Children.Add(control);
        }

        var fold = new Expander
        {
            Header = header,
            Content = body,
            IsExpanded = !layout.Folded.Contains(key),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 4, 0, 0),
        };
        // the theme's near-black header stood out too hard on the panel: a header one step lighter than the panel instead
        foreach (var (name, brush) in new[]
        {
            ("ExpanderHeaderBackground", FoldHeader), ("ExpanderHeaderBackgroundPointerOver", FoldHeaderHover), ("ExpanderHeaderBackgroundPressed", FoldHeaderHover),
            ("ExpanderHeaderBackgroundDisabled", FoldHeader), ("ExpanderContentBackground", FoldBody), ("ExpanderHeaderBorderBrush", Outline),
            ("ExpanderHeaderBorderBrushPointerOver", Outline), ("ExpanderHeaderBorderBrushPressed", Outline), ("ExpanderContentBorderBrush", Outline),
        })
        {
            fold.Resources[name] = brush;
        }

        fold.PropertyChanged += (_, e) =>
        {
            if (e.Property != Expander.IsExpandedProperty)
            {
                return;
            }

            layout.Folded.Remove(key);
            if (!fold.IsExpanded)
            {
                layout.Folded.Add(key);
            }

            layout.Save();
        };
        return fold;
    }

    private static Grid Section(string title, Control? extra = null)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(0, 8, 0, 0) };
        row.Children.Add(new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) });
        if (extra is not null)
        {
            Grid.SetColumn(extra, 1);
            row.Children.Add(extra);
        }

        return row;
    }

    /// <summary>A slider and an editable value in display units, both using the same range.</summary>
    private static Grid Labelled(string label, Slider slider, double factor = 1, Hint? hint = null)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("140,*,64"), Margin = new Thickness(0, 1) };
        var text = new TextBlock { Text = label, Foreground = Muted, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(hint is null ? text : Hint.Beside(text, hint));
        Detach(slider);
        Grid.SetColumn(slider, 1);
        row.Children.Add(slider);
        var input = new TextBox
        {
            FontSize = 13,
            Width = 60,
            MinHeight = 0,
            Height = 24,
            Padding = new Thickness(4, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(input, FormattableString.Invariant($"{slider.Minimum * factor:g} to {slider.Maximum * factor:g}. Enter to apply, Esc to cancel."));
        string Display() => (slider.Value * factor).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        Avalonia.Automation.AutomationProperties.SetName(input, label);
        void Commit()
        {
            if (slider.IsEffectivelyEnabled && input.Text != Display() && double.TryParse(input.Text?.Replace(',', '.'),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var entered) && double.IsFinite(entered))
            {
                slider.Value = Math.Clamp(entered / factor, slider.Minimum, slider.Maximum);
            }

            input.Text = Display();
        }

        input.Text = Display();
        input.IsEnabled = slider.IsEnabled;
        input.GotFocus += (_, _) => input.SelectAll();
        input.LostFocus += (_, _) => Commit();
        input.KeyDown += (_, e) =>
        {
            if (e.Key is Avalonia.Input.Key.Enter or Avalonia.Input.Key.Escape)
            {
                if (e.Key == Avalonia.Input.Key.Enter)
                {
                    Commit();
                }
                else
                {
                    input.Text = Display();
                }

                input.SelectAll();
                e.Handled = true;
            }
        };
        slider.PropertyChanged += (_, e) =>
        {
            if (e.Property == RangeBase.ValueProperty)
            {
                input.Text = Display();
            }
            else if (e.Property == IsEnabledProperty)
            {
                input.IsEnabled = slider.IsEnabled;
            }
        };
        Grid.SetColumn(input, 2);
        row.Children.Add(input);
        return row;
    }

    private static WrapPanel Wrap(params Control[] children)
    {
        var row = new WrapPanel { ItemSpacing = 6, LineSpacing = 6, Margin = new Thickness(8, 4) };
        foreach (var child in children)
        {
            Detach(child);
            row.Children.Add(child);
        }

        return row;
    }

    private static StackPanel Row(params Control[] children)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(8, 6) };
        foreach (var child in children)
        {
            row.Children.Add(child);
        }

        return row;
    }

    private static Button Button(string text, Action action)
    {
        var button = new Button { Content = text };
        button.Click += (_, _) => action();
        return button;
    }
}

/// <summary>A part card: its index in draw order and what the preview reports about it.</summary>
/// <summary>A row of the parts list: a part, or a separate mesh (<paramref name="Piece"/>) of the part above it.</summary>
internal sealed record PartRow(int Index, PreviewPart Part, S2ModKit.Adapters.Preview.PartPiece? Piece = null)
{
    public int PartIndex => Piece?.Part ?? Index;

    /// <summary>"3" for part 3, "3.2" for its second-largest separate mesh.</summary>
    public string Label => Piece is { } piece ? $"{piece.Part + 1}.{piece.Number}" : $"{Index + 1}";

    public string Name => Part.Material[(Part.Material.LastIndexOf('/') + 1)..];
}
