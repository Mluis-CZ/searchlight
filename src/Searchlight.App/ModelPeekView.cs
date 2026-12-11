using System.Numerics;
using System.Runtime.InteropServices;
using Searchlight.Core.Preview;
using Searchlight.App.Services;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.Scenes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Microsoft.Graphics.DirectX;

namespace Searchlight.App;

/// <summary>
/// The quick 3D peek: a native composition scene (no browser, no three.js) that shows a small
/// STL / GLB model, slowly turning. Drag to turn it by hand. Lives inside any XAML element.
/// </summary>
public sealed partial class ModelPeekView : Grid
{
    private readonly Compositor _compositor;
    private readonly SceneVisual _scene;
    private readonly SceneNode _root;   // centre of the control, scale to its size (Y flipped: model Y up)
    private readonly SceneNode _tilt;   // look slightly from above; drag up/down changes it
    private readonly SceneNode _spin;   // turns around the vertical axis
    private SceneNode? _model;
    private float _tiltDegrees = 22f;
    private Point? _dragFrom;
    private bool _spinning;

    public ModelPeekView()
    {
        Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent); // hit-testable for dragging
        IsHitTestVisible = true;
        _compositor = ElementCompositionPreview.GetElementVisual(this).Compositor;
        _scene = SceneVisual.Create(_compositor);
        _root = SceneNode.Create(_compositor);
        _tilt = SceneNode.Create(_compositor);
        _spin = SceneNode.Create(_compositor);
        _root.Children.Add(_tilt);
        _tilt.Children.Add(_spin);
        _scene.Root = _root;
        _tilt.Transform.RotationAxis = Vector3.UnitX;
        _tilt.Transform.RotationAngleInDegrees = _tiltDegrees;
        _spin.Transform.RotationAxis = Vector3.UnitY;
        ElementCompositionPreview.SetElementChildVisual(this, _scene);

        SizeChanged += (_, _) => Fit();
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCaptureLost += (_, _) => EndDrag();
        Unloaded += (_, _) => StopSpin();
    }

    public bool HasModel => _model is not null;

    /// <summary>Turn on its own once a model is shown (the peek); gallery tiles turn only when asked.</summary>
    public bool AutoSpin { get; set; } = true;

    /// <summary>Drag to turn by hand. Off for gallery tiles, where a press selects the tile.</summary>
    public bool Interactive { get; set; } = true;

    /// <summary>Gallery: turn while the tile is under the pointer or selected.</summary>
    public void SetSpinning(bool spin)
    {
        if (spin)
        {
            StartSpin();
        }
        else
        {
            StopSpin();
        }
    }

    public void Clear()
    {
        StopSpin();
        _spin.Children.Clear();
        _model = null;
    }

    /// <summary>Must run on the UI thread; the mesh arrays are uploaded here.</summary>
    public void Show(MeshData mesh)
    {
        Clear();
        var sceneMesh = SceneMesh.Create(_compositor);
        sceneMesh.PrimitiveTopology = DirectXPrimitiveTopology.TriangleList;
        sceneMesh.FillMeshAttribute(SceneAttributeSemantic.Vertex, DirectXPixelFormat.R32G32B32Float, ToBuffer(mesh.Positions));
        sceneMesh.FillMeshAttribute(SceneAttributeSemantic.Normal, DirectXPixelFormat.R32G32B32Float, ToBuffer(mesh.Normals));
        // A baked sky/ground shade (by the model's up axis, which the spin never changes) keeps tops
        // light and undersides darker; texture coordinates go in before the indices.
        var shaded = TryFillShadeCoordinates(sceneMesh, mesh.Normals);
        sceneMesh.FillMeshAttribute(SceneAttributeSemantic.Index, DirectXPixelFormat.R32UInt, ToBuffer(mesh.Indices));

        var material = SceneMetallicRoughnessMaterial.Create(_compositor);
        material.BaseColorFactor = PeekColor(mesh.BaseColor);
        material.MetallicFactor = 0.2f;
        material.RoughnessFactor = 0.55f;
        material.IsDoubleSided = true;
        if (shaded)
        {
            TryApplyShadeRamp(material);
        }

        var renderer = SceneMeshRendererComponent.Create(_compositor);
        renderer.Mesh = sceneMesh;
        renderer.Material = material;

        _model = SceneNode.Create(_compositor);
        _model.Components.Add(renderer);
        _spin.Children.Add(_model);
        _spin.Transform.RotationAngleInDegrees = 35f;
        Fit();
        if (AutoSpin)
        {
            StartSpin();
        }
    }

    private static bool _shadeUnsupported;
    private CompositionVisualSurface? _shadeRamp;

    /// <summary>
    /// The scene takes no vertex colours, so the shade goes through a texture instead: a 1×256 grey
    /// ramp (light at the top) as the base colour, and each vertex picks its row with TexCoord0.
    /// Returns false when the scene refuses that too; the model then shows with the material only.
    /// </summary>
    /// <summary>
    /// The scene's built-in light is strong: white or very light file colours wash out to a flat
    /// silhouette. Colours are capped at a mid tone so light and shade both stay visible.
    /// </summary>
    internal static Vector4 PeekColor(Vector4? fileColor)
    {
        var c = fileColor ?? new Vector4(0.2f, 0.25f, 0.32f, 1f); // steel blue (linear)
        var max = MathF.Max(c.X, MathF.Max(c.Y, c.Z));
        var k = max > 0.3f ? 0.3f / max : 1f; // linear: 0.3 is a mid grey on screen
        return new Vector4(c.X * k, c.Y * k, c.Z * k, 1f);
    }

    private static bool TryFillShadeCoordinates(SceneMesh sceneMesh, float[] normals)
    {
        if (_shadeUnsupported)
        {
            return false;
        }
        try
        {
            var shade = BakeShade(normals);
            var uv = new float[shade.Length * 2];
            for (var i = 0; i < shade.Length; i++)
            {
                uv[i * 2] = 0.5f;
                uv[i * 2 + 1] = 1f - shade[i].X; // ramp row: 0 = light (top) … 1 = dark
            }
            sceneMesh.FillMeshAttribute(SceneAttributeSemantic.TexCoord0, DirectXPixelFormat.R32G32Float, ToBuffer(uv));
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or COMException)
        {
            App.Log.Write(Microsoft.Extensions.Logging.LogLevel.Information, "Peek", $"Shade coordinates not supported by the scene: {ex.Message}");
            _shadeUnsupported = true;
            return false;
        }
    }

    /// <summary>The grey ramp (light at the top) as the base colour texture; vertices pick their row.</summary>
    private void TryApplyShadeRamp(SceneMetallicRoughnessMaterial material)
    {
        try
        {
            var input = SceneSurfaceMaterialInput.Create(_compositor);
            input.Surface = _shadeRamp ??= CreateShadeRamp(_compositor);
            input.BitmapInterpolationMode = CompositionBitmapInterpolationMode.Linear;
            input.WrappingUMode = SceneWrappingMode.ClampToEdge;
            input.WrappingVMode = SceneWrappingMode.ClampToEdge;
            material.BaseColorInput = input;
        }
        catch (Exception ex) when (ex is ArgumentException or COMException or NotSupportedException)
        {
            App.Log.Write(Microsoft.Extensions.Logging.LogLevel.Information, "Peek", "Shade texture not supported by the scene", ex);
            _shadeUnsupported = true;
        }
    }

    /// <summary>
    /// The scene accepts only visual / mipmap surfaces as textures: a small sprite filled with a
    /// vertical grey gradient (1.0 at the top to 0.3 at the bottom), captured by a visual surface.
    /// </summary>
    private static CompositionVisualSurface CreateShadeRamp(Compositor compositor)
    {
        var gradient = compositor.CreateLinearGradientBrush();
        gradient.StartPoint = new Vector2(0, 0);
        gradient.EndPoint = new Vector2(0, 1);
        gradient.ColorStops.Add(compositor.CreateColorGradientStop(0f, Windows.UI.Color.FromArgb(255, 255, 255, 255)));
        gradient.ColorStops.Add(compositor.CreateColorGradientStop(1f, Windows.UI.Color.FromArgb(255, 77, 77, 77)));
        var sprite = compositor.CreateSpriteVisual();
        sprite.Size = new Vector2(8, 256);
        sprite.Brush = gradient;
        var surface = compositor.CreateVisualSurface();
        surface.SourceVisual = sprite;
        surface.SourceSize = sprite.Size;
        return surface;
    }

    /// <summary>Per-vertex grey: 1.0 facing up, about 0.4 facing down, 0.7 on the sides.</summary>
    internal static Vector4[] BakeShade(float[] normals)
    {
        var colors = new Vector4[normals.Length / 3];
        for (var i = 0; i < colors.Length; i++)
        {
            var n = new Vector3(normals[i * 3], normals[i * 3 + 1], normals[i * 3 + 2]);
            var up = 0.5f + 0.5f * Math.Clamp(n.Y, -1f, 1f);           // 0 down … 1 up
            var side = 0.08f * Math.Clamp(n.Z - n.X, -1f, 1f);          // a slight key from one side
            var g = Math.Clamp(0.4f + 0.6f * up + side, 0.3f, 1f);
            colors[i] = new Vector4(g, g, g, 1f);
        }
        return colors;
    }

    private void Fit()
    {
        float w = (float)ActualWidth, h = (float)ActualHeight;
        // Same set-up as the WinUI Gallery scene sample: origin at the centre, positive scale.
        // The scene's Y already points up on screen, so a Y-up model needs no flip.
        _scene.RelativeOffsetAdjustment = new Vector3(0.5f, 0.5f, 0f);
        float s = MathF.Max(1f, MathF.Min(w, h) * 0.72f);
        _root.Transform.Scale = new Vector3(s);
    }

    private void StartSpin()
    {
        if (_model is null || !Motion.Enabled || _spinning)
        {
            return;
        }
        var anim = _compositor.CreateScalarKeyFrameAnimation();
        anim.InsertExpressionKeyFrame(1f, "this.StartingValue + 360", _compositor.CreateLinearEasingFunction());
        anim.Duration = TimeSpan.FromSeconds(14);
        anim.IterationBehavior = AnimationIterationBehavior.Forever;
        _spin.Transform.StartAnimation("RotationAngleInDegrees", anim);
        _spinning = true;
    }

    private void StopSpin()
    {
        if (!_spinning)
        {
            return;
        }
        _spin.Transform.StopAnimation("RotationAngleInDegrees"); // keeps the current angle
        _spinning = false;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_model is null || !Interactive)
        {
            return;
        }
        StopSpin();
        _dragFrom = e.GetCurrentPoint(this).Position;
        CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragFrom is not { } from)
        {
            return;
        }
        var p = e.GetCurrentPoint(this).Position;
        _spin.Transform.RotationAngleInDegrees += (float)(p.X - from.X) * 0.6f;
        _tiltDegrees = Math.Clamp(_tiltDegrees + (float)(p.Y - from.Y) * 0.4f, -85f, 85f);
        _tilt.Transform.RotationAngleInDegrees = _tiltDegrees;
        _dragFrom = p;
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        ReleasePointerCapture(e.Pointer);
        EndDrag();
    }

    private void EndDrag()
    {
        if (_dragFrom is null)
        {
            return;
        }
        _dragFrom = null;
        if (AutoSpin)
        {
            StartSpin();
        }
    }

    // ---- Windows.Foundation.MemoryBuffer from managed arrays (IMemoryBufferByteAccess) ----

    private static MemoryBuffer ToBuffer<T>(T[] data) where T : unmanaged
    {
        var bytes = MemoryMarshal.AsBytes(data.AsSpan());
        var buffer = new MemoryBuffer((uint)bytes.Length);
        using (var reference = buffer.CreateReference())
        {
            unsafe
            {
                var span = GetBytes(reference);
                bytes.CopyTo(span);
            }
        }
        return buffer;
    }

    private static readonly Guid IID_IMemoryBufferByteAccess = new("5b0d3235-4dba-4d44-865e-8f1d0e4fd04d");

    private static unsafe Span<byte> GetBytes(IMemoryBufferReference reference)
    {
        nint unknown = WinRT.MarshalInspectable<IMemoryBufferReference>.FromManaged(reference);
        try
        {
            var iid = IID_IMemoryBufferByteAccess;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(unknown, in iid, out nint access));
            try
            {
                byte* data;
                uint capacity;
                var getBuffer = (delegate* unmanaged[Stdcall]<nint, byte**, uint*, int>)(*(void***)access)[3];
                Marshal.ThrowExceptionForHR(getBuffer(access, &data, &capacity));
                return new Span<byte>(data, (int)capacity);
            }
            finally
            {
                Marshal.Release(access); // the reference object keeps the memory alive
            }
        }
        finally
        {
            Marshal.Release(unknown);
        }
    }
}
