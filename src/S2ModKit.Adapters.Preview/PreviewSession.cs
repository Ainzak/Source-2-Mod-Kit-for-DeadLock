using System.Numerics;
using Microsoft.Extensions.Logging.Abstractions;
using OpenTK.Graphics.OpenGL;
using S2ModKit.Application;
using SteamDatabase.ValvePak;
using ValveResourceFormat;
using ValveResourceFormat.CompiledShader;
using ValveResourceFormat.IO;
using ValveResourceFormat.Renderer;
using ValveResourceFormat.Renderer.SceneNodes;
using ValveResourceFormat.Renderer.World;
using ValveResourceFormat.ResourceTypes;
using VRenderer = ValveResourceFormat.Renderer.Renderer;

namespace S2ModKit.Adapters.Preview;

/// <summary>
/// Where the session loads files from: archives in search order (first wins), the model, and the lighting: a map whose
/// lights, probes and post-processing surround the model at the origin (for example the game's hero-select scene,
/// <c>maps/ui/hero_select.vmap</c>; its archive must be in <c>Archives</c>), or else a light probe cubemap.
/// </summary>
public sealed record PreviewSessionOptions(IReadOnlyList<string> Archives, string ModelPath, string? EnvironmentMap = null, string? SceneMap = null);

/// <summary>
/// A live preview of one compiled model with the Source 2 Viewer renderer (ValveResourceFormat.Renderer): clip, time,
/// camera, then <see cref="Capture"/>. Create, use and dispose it on the thread whose OpenGL context is current.
/// Root motion is not applied (the model runs in place).
/// </summary>
public sealed partial class PreviewSession : IDisposable
{
    public const string DefaultEnvironmentMap = "materials/default/default_cube_pfm_2a7085f.vtex";
    private const int Samples = 4;

    private readonly GameFileLoader loader;
    private readonly List<Package> packages = [];
    private readonly RendererContext context;
    private readonly VRenderer renderer;
    private readonly Resource modelResource;
    private Resource? environment;
    private readonly ModelSceneNode node;
    private readonly TextRenderer text;
    private readonly InkOutline ink;
    private readonly PartPicker picker;
    private readonly PartGeometry geometry;
    private readonly HighlightOverlay highlight = new();

    /// <summary>The draw calls in the order the parts are numbered (fixed at opening).</summary>
    private readonly (RenderableMesh Mesh, DrawCall Draw)[] drawOrder;
    private readonly Dictionary<int, int> hiddenIndexCounts = [];
    private Framebuffer? main;
    private Framebuffer? display;
    private float time;
    private bool customResourcesLoaded;

    private PreviewSession(PreviewSessionOptions options)
    {
        loader = new GameFileLoader(null, null);
        foreach (var path in options.Archives)
        {
            var package = new Package();
            package.OptimizeEntriesForBinarySearch(StringComparison.OrdinalIgnoreCase);
            package.Read(path);
            packages.Add(package);
            loader.AddPackageToSearch(package);
        }

        context = new RendererContext(loader, NullLogger.Instance) { MaxTextureSize = 4096 };
        GLEnvironment.SetDefaultRenderState(context);
        renderer = new VRenderer(context);
        renderer.Initialize();
        var scene = renderer.Scene;

        EnsureTargets(64, 64);
        if (options.SceneMap is { } map)
        {
            var mapPath = map.EndsWith("_c", StringComparison.Ordinal) ? map : map + "_c";
            var world = WorldLoader.LoadMap(mapPath, scene)
                ?? throw Domain.Errors.Input("PREVIEW_SCENE_MISSING", $"Scene map '{mapPath}' did not load.", "Add the map's VPK to the archives.");
            foreach (var mapNode in scene.AllNodes.ToArray())
            {
                mapNode.LayerEnabled = false;                              // keep the map's lights, probes and post-processing, not its props or helpers
            }
        }
        else
        {
            LoadProbe(options.EnvironmentMap ?? DefaultEnvironmentMap, scene);
        }

        var modelPath = options.ModelPath.EndsWith("_c", StringComparison.Ordinal) ? options.ModelPath[..^2] : options.ModelPath;
        modelResource = loader.LoadFileCompiled(modelPath)
            ?? throw Domain.Errors.Input("PREVIEW_MODEL_MISSING", $"'{modelPath}_c' is not in the archives.", "Check the model path and the --game/--addon archives.");
        if (modelResource.DataBlock is not Model model)
        {
            throw Domain.Errors.Input("PREVIEW_MODEL_TYPE", $"'{modelPath}_c' is not a model.", "Pass a .vmdl path.");
        }

        ReadListedEffects(model);
        node = new ModelSceneNode(scene, model);
        node.SetOverrideLod(0);
        scene.Add(node, true);
        ink = new InkOutline(loader, model, node);
        picker = new PartPicker(model, node.RenderableMeshes.Select(mesh => mesh.MeshIndex).ToHashSet());
        geometry = new PartGeometry(model, node.RenderableMeshes.Select(mesh => mesh.MeshIndex).ToHashSet());
        scene.Initialize();
        text = new TextRenderer(context, renderer.Camera);
        text.Load();

        var state = renderer.Postprocess.State;
        var exposure = state.ExposureSettings;
        exposure.AutoExposureEnabled = false;
        state.ExposureSettings = exposure;
        renderer.Postprocess.State = state;
        Bounds = node.BoundingBox;

        // VRF enumerates opaque, overlay and blended draws in separate buckets. VertexIdOffset is
        // assigned before bucketing, in the same source order as the picker, masks and model writer.
        var meshOrder = model.GetEmbeddedMeshesForLod(0).Select((mesh, index) => (mesh.MeshIndex, index))
            .ToDictionary(item => item.MeshIndex, item => item.index);
        drawOrder = [.. node.RenderableMeshes.OrderBy(mesh => meshOrder.GetValueOrDefault(mesh.MeshIndex, int.MaxValue))
            .SelectMany(mesh => mesh.DrawCalls.OrderBy(draw => draw.VertexIdOffset).Select(draw => (mesh, draw)))];
        Parts = [.. drawOrder.Select(item => new PreviewPart(item.Mesh.Name, item.Draw.Material.Material.Name, item.Draw.Material.ShaderName, item.Draw.IndexCount))];
        HasMadeLooks = node.RenderableMeshes.SelectMany(mesh => mesh.DrawCalls).Any(draw =>
            draw.Material.Material.Name.Contains("_s2mk_own", StringComparison.OrdinalIgnoreCase)
            && (draw.Material.Material.IntParams.GetValueOrDefault("F_TRANSLUCENT") != 0 || draw.Material.Material.IntParams.GetValueOrDefault("F_SELF_ILLUM") != 0));
        Pieces = picker.Count == Parts.Count
            ? [.. Enumerable.Range(0, Parts.Count).SelectMany(part => picker.PiecesOf(part).Select((piece, number) => new PartPiece(piece, part, number + 1, picker.TriangleCount(piece))))]
            : [];
        if (Parts.FirstOrDefault(part => part.Shader == "error") is { } broken)
        {
            throw Domain.Errors.Verification("PREVIEW_MATERIAL_ERROR", $"Material '{broken.Material}' of '{broken.Mesh}' did not load (error shader).", "Add the archive that ships this material.");
        }
    }

    public static string RendererName => $"ValveResourceFormat.Renderer {typeof(VRenderer).Assembly.GetName().Version}; {GLEnvironment.GpuRendererAndDriver}";

    public IReadOnlyList<PreviewPart> Parts { get; }

    /// <summary>True when a part uses a material copy made by the app (<c>_s2mk_own</c>) that is see-through or glowing: the preview
    /// draws those differently from the game.</summary>
    public bool HasMadeLooks { get; }

    /// <summary>The separate meshes of parts made of several (index from <c>Parts.Count</c> up): each can take its own colour.</summary>
    public IReadOnlyList<PartPiece> Pieces { get; }

    /// <summary>The material of a part or piece.</summary>
    public string PartMaterial(int index) => Parts[picker.ParentOf(index)].Material;

    /// <summary>Rest-pose bounds of the model (camera framing).</summary>
    public AABB Bounds { get; }

    /// <summary>Length of the active clip in seconds (0 without a clip).</summary>
    public float ClipSeconds { get; private set; }

    public string? Clip { get; private set; }

    /// <summary>Ink outline shell thickness in model units before the material mask (0 = no outline).</summary>
    public float OutlineThickness { get; set; } = DefaultOutlineThickness;

    public const float DefaultOutlineThickness = 0.15f;

    /// <summary>Opens a session; an OpenGL 4.6 context must be current (see <see cref="InitializeGl"/>).</summary>
    public static PreviewSession Open(PreviewSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!glInitialized)
        {
            throw new InvalidOperationException("Call PreviewSession.InitializeGl with the host's current context first.");
        }

        return new PreviewSession(options);
    }

    /// <summary>Selects a clip (.vnmclip path in the archives, or a clip name embedded in the model); paused at time 0.</summary>
    public void SetClip(string clipPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clipPath);
        var path = clipPath.EndsWith("_c", StringComparison.Ordinal) ? clipPath[..^2] : clipPath;
        string? key = null;
        if (path.EndsWith(".vnmclip", StringComparison.OrdinalIgnoreCase))
        {
            customResourcesLoaded |= !node.Animations.ContainsKey(path);
            if (!node.LoadAnimationClip(path))
            {
                throw Domain.Errors.Input("PREVIEW_CLIP_MISSING", $"Clip '{path}_c' did not load.", "Check the clip path; addon clips must be in an --addon archive.");
            }

            key = node.Animations.Keys.FirstOrDefault(name => name.Equals(path, StringComparison.OrdinalIgnoreCase))
                ?? node.Animations.Keys.FirstOrDefault(name => Path.GetFileName(name).Equals(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            key = node.Animations.Keys.FirstOrDefault(name => name.Equals(path, StringComparison.OrdinalIgnoreCase));
        }

        if (key is null)
        {
            throw Domain.Errors.Input("PREVIEW_CLIP_MISSING", $"Clip '{clipPath}' is not available for this model.", "Pass a .vnmclip path or an animation name of the model.");
        }

        node.SetAnimationByName(key);
        var animation = node.AnimationController.ActiveAnimation
            ?? throw Domain.Errors.Input("PREVIEW_CLIP_MISSING", $"Clip '{clipPath}' could not be played on this model.", "Pass a clip made for this model's skeleton.");
        ClipSeconds = animation.FrameCount <= 1 || animation.Fps <= 0 ? 0f : (animation.FrameCount - 1) / animation.Fps;
        node.AnimationController.IsPaused = true;
        Clip = key;
        SetTime(0);
    }

    public void SetTime(float seconds)
    {
        time = ClipSeconds <= 0 ? 0 : Math.Clamp(seconds, 0, ClipSeconds);
        node.AnimationController.Time = time;
    }

    /// <summary>Renders one frame from the camera and returns top-down RGBA8 pixels.</summary>
    public PreviewImage Capture(PreviewView view, int width, int height, float fieldOfView = 30f)
    {
        RenderFrame(view, width, height, fieldOfView);
        GL.Finish();

        var bytes = new byte[width * height * 4];
        GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, display!.FboHandle);
        GL.ReadPixels(0, 0, width, height, PixelFormat.Rgba, PixelType.UnsignedByte, bytes);
        var error = GL.GetError();
        if (error != ErrorCode.NoError)
        {
            throw Domain.Errors.Verification("PREVIEW_GL_ERROR", $"OpenGL reported {error} while reading the frame.", "Update the graphics driver or lower --size.");
        }

        var flipped = new byte[bytes.Length];
        var row = width * 4;
        for (var y = 0; y < height; y++)
        {
            System.Buffer.BlockCopy(bytes, (height - 1 - y) * row, flipped, y * row, row);
        }

        for (var i = 3; i < flipped.Length; i += 4)
        {
            flipped[i] = 255;
        }

        return new PreviewImage(width, height, flipped);
    }

    /// <summary>
    /// Renders one frame and copies it into <paramref name="targetFramebuffer"/> (a host control's framebuffer, bottom-up
    /// like OpenGL); for a live view. Leaves that framebuffer bound.
    /// </summary>
    public void Present(int targetFramebuffer, PreviewView view, int width, int height, float fieldOfView = 30f, Vector2 pan = default)
    {
        RenderFrame(view, width, height, fieldOfView, pan);
        GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, display!.FboHandle);
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, targetFramebuffer);
        GL.BlitFramebuffer(0, 0, width, height, 0, 0, width, height, ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, targetFramebuffer);
    }

    /// <summary>Animation names the model can play (embedded clips and loaded .vnmclip files).</summary>
    public IReadOnlyList<string> Animations => [.. node.Animations.Keys];

    /// <summary>Multiplies part <paramref name="index"/> (order of <see cref="Parts"/>) by an RGBA tint; (1,1,1,1) clears it.</summary>
    public void SetPartTint(int index, Vector4 tint)
    {
        var draw = drawOrder[index].Draw;
        draw.TintColor = tint;
    }

    /// <summary>The part drawn with a pulsing highlight over the model (-1: none).</summary>
    public int HighlightPart { get; set; } = -1;

    /// <summary>Parts (indices into <see cref="Parts"/>) currently hidden.</summary>
    public IReadOnlyCollection<int> HiddenParts => hiddenIndexCounts.Keys;

    /// <summary>Hides or shows part <paramref name="index"/> (its draw call and its outline shell); the model is not changed.</summary>
    public void SetPartHidden(int index, bool hidden)
    {
        var draw = drawOrder[index].Draw;
        if (hidden && !hiddenIndexCounts.ContainsKey(index))
        {
            hiddenIndexCounts[index] = draw.IndexCount;
            draw.IndexCount = 0;
            ink.Hidden.Add(index);
        }
        else if (!hidden && hiddenIndexCounts.Remove(index, out var count))
        {
            draw.IndexCount = count;
            ink.Hidden.Remove(index);
        }

        foreach (var own in owns.Values.Where(item => ReferenceEquals(item.PieceOf, draw)))
        {
            own.Target.IndexCount = hiddenIndexCounts.ContainsKey(index) ? 0 : own.PieceCount;   // the part's pieces with their own copies hide with it
        }
    }

    /// <summary>The visible part under pixel (<paramref name="x"/>, <paramref name="y"/>) of the last frame drawn at
    /// <paramref name="width"/> x <paramref name="height"/>, in the current pose; null when the point hits nothing.</summary>
    public int? PickPart(float x, float y, int width, int height)
    {
        return PickWithUv(x, y, width, height)?.Part;
    }

    private (int Part, Vector2 Uv)? PickWithUv(float x, float y, int width, int height)
    {
        if (picker.Count != Parts.Count || Ray(x, y, width, height) is not { } ray)
        {
            return null;
        }

        return picker.PickWithUv(ray.Origin, ray.Direction, Skin(), node.Transform, hiddenIndexCounts.Keys.ToHashSet());
    }

    /// <summary>The skinning matrices of the current pose, by skeleton bone.</summary>
    private Matrix4x4[] Skin()
    {
        var bones = new Matrix4x4[Math.Max(1, node.AnimationController.Skeleton.Bones.Length)];
        node.AnimationController.GetSkinningMatrices(bones);
        return bones;
    }

    /// <summary>The view ray through pixel (<paramref name="x"/>, <paramref name="y"/>) of the last frame, or null.</summary>
    private (Vector3 Origin, Vector3 Direction)? Ray(float x, float y, int width, int height)
    {
        if (width <= 0 || height <= 0 || !Matrix4x4.Invert(renderer.Camera.ViewProjectionMatrix, out var inverse))
        {
            return null;
        }

        var ndc = new Vector2(x / width * 2 - 1, 1 - y / height * 2);
        Vector3 Unproject(float depth)
        {
            var point = Vector4.Transform(new Vector4(ndc, depth, 1), inverse);
            return new Vector3(point.X, point.Y, point.Z) / point.W;
        }

        var (a, b) = (Unproject(0.25f), Unproject(0.75f));
        var origin = renderer.Camera.Location;
        return (origin, Vector3.Normalize(Vector3.Distance(a, origin) < Vector3.Distance(b, origin) ? b - a : a - b));
    }

    private void RenderFrame(PreviewView view, int width, int height, float fieldOfView, Vector2 pan = default)
    {
        ArgumentNullException.ThrowIfNull(view);
        EnsureTargets(width, height);
        var camera = renderer.Camera;
        camera.FieldOfView = fieldOfView;
        camera.SetViewportSize(width, height);
        var center = new Vector3(Bounds.Center.X, Bounds.Center.Y, Bounds.Min.Z + Bounds.Size.Z * view.Height);
        var size = Bounds.Size;
        var vertical = camera.GetFOV();                                   // effective vertical angle (radians) after the viewport is set
        var horizontal = 2 * MathF.Atan(MathF.Tan(vertical / 2) * width / height);
        var fit = 0.72f * MathF.Max(size.Z / MathF.Tan(vertical / 2), MathF.Max(size.X, size.Y) / MathF.Tan(horizontal / 2));
        var yaw = view.YawDegrees * MathF.PI / 180f;
        var pitch = view.PitchDegrees * MathF.PI / 180f;
        var direction = new Vector3(MathF.Cos(yaw) * MathF.Cos(pitch), MathF.Sin(yaw) * MathF.Cos(pitch), MathF.Sin(pitch));
        var right = Vector3.Normalize(Vector3.Cross(direction, Vector3.UnitZ));
        var up = Vector3.Cross(right, direction);
        center += (right * pan.X + up * pan.Y) * size.Z;                  // pan in model heights, along the screen axes
        camera.SetLocation(center + direction * fit / view.Zoom);
        camera.LookAt(center);

        var update = new Scene.UpdateContext { Camera = camera, TextRenderer = text, Timestep = 0, Uptime = time };
        renderer.Uptime = time;
        renderer.DeltaTime = 0;
        node.AnimationController.Time = time;
        AdvanceEffect(camera);
        AdvancePlaced(camera);
        renderer.Update(update);
        while (true)
        {
            try
            {
                renderer.Render(main!);
                break;
            }
#pragma warning disable CA1031 // an effect the renderer cannot draw: stop it and draw the frame without it
            catch (Exception exception) when (effect is not null || placed.Exists(item => item.Node is not null))
#pragma warning restore CA1031
            {
                if (effect is not null)
                {
                    EffectError = $"The preview cannot draw this effect ({exception.Message}).";
                    StopEffect();
                }
                else
                {
                    DropPlaced(placed.Count - 1, $"The preview cannot draw this effect ({exception.Message}).");
                }
            }
        }

        if (effect is null)
        {
            ink.Draw(main!.FboHandle, width, height, camera.ViewProjectionMatrix, OutlineThickness);
        }

        if (effect is null && HighlightPart >= 0 && HighlightPart < picker.Total && picker.Count == Parts.Count && !hiddenIndexCounts.ContainsKey(picker.ParentOf(HighlightPart)))
        {
            var bones = new Matrix4x4[Math.Max(1, node.AnimationController.Skeleton.Bones.Length)];
            node.AnimationController.GetSkinningMatrices(bones);
            var occluders = Enumerable.Range(0, picker.Count).Where(part => !hiddenIndexCounts.ContainsKey(part)).SelectMany(part => picker.Posed(part, bones, node.Transform)).ToArray();
            highlight.Draw(main!.FboHandle, width, height, camera.ViewProjectionMatrix, picker.Posed(HighlightPart, bones, node.Transform), occluders,
                0.5f + (0.5f * MathF.Sin((float)Environment.TickCount64 / 160f)));
        }
        if (effect is null)
        {
            DrawPlacedMarker(main!.FboHandle, width, height, camera.ViewProjectionMatrix);
        }

        renderer.PostprocessRender(main!, display!, false);
    }

    private void EnsureTargets(int width, int height)
    {
        if (main is not null && main.Width == width && main.Height == height)
        {
            return;
        }

        if (main is not null && display is not null)                   // a live view resizes often: keep the post-processing
        {                                                               // and renderer resources (reloading them took about 1 s)
            main.Resize(width, height);
            display.Resize(width, height);
            return;
        }

        main = Framebuffer.Prepare("S2ModKit preview HDR", width, height, Samples, ImageFormat.RGBA16161616F, ImageFormat.D32);
        main.Initialize();
        renderer.MainFramebuffer = main;
        renderer.Postprocess.Load(Samples);
        renderer.LoadRendererResources();
        display = Framebuffer.Prepare("S2ModKit preview display", width, height, 0, ImageFormat.RGBA8888, null);
        display.Initialize();
    }

    private void LoadProbe(string envPath, Scene scene)
    {
        environment = File.Exists(envPath) ? ReadFile(envPath) : loader.LoadFileCompiled(envPath.EndsWith("_c", StringComparison.Ordinal) ? envPath[..^2] : envPath);
        if (environment is null)
        {
            throw Domain.Errors.Input("PREVIEW_ENVMAP_MISSING", $"Light probe '{envPath}' was not found.", "Pass --envmap with a .vtex_c file or a texture path inside the archives.");
        }

        VRenderer.LoadDefaultLighting(scene, environment);
    }

    private static Resource ReadFile(string path)
    {
        var resource = new Resource { FileName = Path.GetFullPath(path) };
        resource.Read(resource.FileName);
        return resource;
    }

    /// <summary>
    /// Closes the archive files now (no OpenGL needed), so a mod's file can be renamed or deleted while the preview is hidden and draws no
    /// frame. The session cannot load anything afterwards; <see cref="Dispose"/> still frees the GPU side on the next frame.
    /// </summary>
    public void ReleaseFiles()
    {
        SetOverlay(null);
        foreach (var package in packages)
        {
            package.Dispose();
        }

        packages.Clear();
    }

    /// <summary>Restores a browsing session before reuse. Sessions with private material copies or
    /// external overlays are rebuilt because the renderer can retain their resource bindings.</summary>
    public bool PrepareForCache()
    {
        if (customResourcesLoaded || packages.Count == 0 || opacityResources.Count > 0)
        {
            return false;
        }

        ShowEffect(null);
        ClearPlaced();
        MarkedPlaced = HighlightPart = -1;
        foreach (var index in hiddenIndexCounts.Keys.ToArray())
        {
            SetPartHidden(index, false);
        }
        foreach (var index in partShapes.Keys.ToArray())
        {
            SetPartShape(index, null);
        }
        foreach (var index in partShine.Keys.ToArray())
        {
            SetPartShine(index, null);
        }
        ranges.Clear();
        masks.Clear();
        if (partColors.Count > 0)
        {
            SetPartColors([.. partColors.Keys.Select(index => new KeyValuePair<int, S2ModKit.Application.ColorAdjustment?>(index, null))]);
        }
        EnsureTargets(64, 64);
        return true;
    }

    public void Dispose()
    {
        StopEffect();
        ClearPlaced();
        DisposeOpacity();
        SetOverlay(null);
        ink.Dispose();
        highlight.Dispose();
        DeleteRecolored();
        main?.Delete();
        display?.Delete();
        modelResource.Dispose();
        environment?.Dispose();
        context.Dispose();
        loader.Dispose();
        foreach (var package in packages)
        {
            package.Dispose();
        }
    }
}
