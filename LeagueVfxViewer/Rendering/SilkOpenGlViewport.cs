using System.ComponentModel;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using LeagueVfxViewer.Models;
using Silk.NET.OpenGL;

namespace LeagueVfxViewer.Rendering;

public sealed unsafe class SilkOpenGlViewport : HwndHost
{
    private const int WsChild = 0x40000000;
    private const int WsClipChildren = 0x02000000;
    private const int WsClipSiblings = 0x04000000;
    private const uint PfdDrawToWindow = 0x00000004;
    private const uint PfdSupportOpenGl = 0x00000020;
    private const uint PfdDoubleBuffer = 0x00000001;
    private const byte PfdTypeRgba = 0;
    private const byte PfdMainPlane = 0;
    private const uint WmPaint = 0x000F;
    private const uint WmEraseBackground = 0x0014;
    public static Color PreviewColor { get; } = Color.FromRgb(99, 128, 107);
    private const uint WmNcHitTest = 0x0084;
    private const uint WmCaptureChanged = 0x0215;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmMouseMove = 0x0200;
    private const uint WmMouseWheel = 0x020A;
    private const uint WmXButtonDown = 0x020B;
    private const uint WmXButtonUp = 0x020C;
    private const uint WmXButtonDoubleClick = 0x020D;

    private nint _window;
    private nint _deviceContext;
    private nint _renderContext;
    private GL? _gl;
    private uint _program;
    private uint _vertexArray;
    private uint _positionBuffer;
    private uint _normalBuffer;
    private uint _uvBuffer;
    private int _hasDiffuse;
    private readonly Dictionary<ParticleTextureData, uint> _diffuse = [];
    private uint _indexBuffer;
    private uint _particleProgram;
    private uint _particleVertexArray;
    private uint _particleBuffer;
    private uint _sceneProgram;
    private uint _sceneVertexArray;
    private uint _sceneBuffer;
    private int _indexCount;
    private int _mvpLocation;
    private int _modelLocation;
    private int _particleMvpLocation;
    private int _particleRightLocation;
    private int _particleUpLocation;
    private int _particleTextureLocation;
    private int _sceneMvpLocation;
    private readonly Dictionary<(ParticleTextureData Image, bool Linear), uint> _particleTextures = [];
    private readonly Dictionary<string, int> _materialUniforms = [];
    private uint _fallbackParticleTexture;
    private uint _refractionScene;
    private int _sceneWidth, _sceneHeight;
    private MeshPreviewData? _pendingMesh;
    private AnimatedMeshPreviewData? _animatedMesh;
    private Vector3[]? _skinnedPositions;
    private Vector3[]? _skinnedNormals;
    private float _animationTime;
    private Matrix4x4[] _world = [], _skinning = [];
    private int _effectTick;
    public event Action<int>? FrameChanged;
    internal event Action<int>? HistoryRequested;
    public int CurrentFrame => _animatedMesh is {} mesh
        ? Math.Min(mesh.FrameCount - 1, (int)(_animationTime * mesh.SampleFps + 0.0001f)) : 0;
    private float _animationSpeed = 1;
    private bool _animationPaused;
    private Vector3 _center;
    private float _defaultDistance = 10;
    private float _distance = 10;
    private float _yaw = 0.65f;
    private float _pitch = 0.25f;
    private bool _dragging;
    private int _lastX;
    private int _lastY;
    private bool _isRendering;
    private readonly ParticleSimulator _particleSimulator = new();
    private readonly Stopwatch _frameTimer = Stopwatch.StartNew();
    private long _lastFrameTicks;

    public string? InitializationError { get; private set; }

    public void SetMesh(MeshPreviewData mesh)
    {
        _animatedMesh = null;
        _pendingMesh = mesh;
        var size = mesh.BoundsMax - mesh.BoundsMin;
        _center = (mesh.BoundsMin + mesh.BoundsMax) * 0.5f;
        _defaultDistance = Math.Max(0.1f, Math.Max(size.X, Math.Max(size.Y, size.Z)) * 1.8f);
        ResetView();
        if (_gl is not null)
        {
            MakeCurrent();
            UploadMesh(mesh);
        }
    }

    public void ClearMesh()
    {
        _particleSimulator.JointWorld = [];
        if (_gl != null)
        {
            MakeCurrent();
            ClearDiffuse();
        }
        _pendingMesh = null;
        _animatedMesh = null;
        _skinnedPositions = null;
        _skinnedNormals = null;
        _indexCount = 0;
    }

    public void SetAnimatedMesh(AnimatedMeshPreviewData mesh)
    {
        _pendingMesh = null;
        _animatedMesh = mesh;
        _world = new Matrix4x4[mesh.JointNames.Count];
        _skinning = new Matrix4x4[_world.Length];
        _effectTick = 0;
        _skinnedPositions = new Vector3[mesh.BindPositions.Length];
        _skinnedNormals = new Vector3[mesh.BindNormals.Length];
        _animationTime = 0;
        _animationPaused = false;
        _particleSimulator.IsPaused = false;
        var size = mesh.BoundsMax - mesh.BoundsMin;
        _center = (mesh.BoundsMin + mesh.BoundsMax) * 0.5f;
        _defaultDistance = Math.Max(0.1f, Math.Max(size.X, Math.Max(size.Y, size.Z)) * 1.8f);
        ResetView();
        if (_gl is not null)
        {
            MakeCurrent();
            UploadAnimatedMesh(mesh);
        }
    }

    public void SetAnimationPaused(bool paused) => _animationPaused = paused;
    public void SetAnimationPlaybackSpeed(float speed) => _animationSpeed = Math.Clamp(speed, 0.05f, 4f);
    public void RestartAnimation()
    {
        _animationTime = 0;
        RestartParticles();
        FrameChanged?.Invoke(0);
    }

    public void SeekFrame(int frame)
    {
        if (_animatedMesh is not {} mesh) return;
        _animationPaused = true;
        _particleSimulator.IsPaused = true;
        _animationTime = Math.Clamp(frame, 0, mesh.FrameCount - 1) / mesh.SampleFps;
        if (_gl != null)
        {
            MakeCurrent();
            UpdateAnimatedMesh(0, force: true);
        }
        FrameChanged?.Invoke(CurrentFrame);
    }

    public void SetParticleSystem(ParticleSystemDefinition? definition, bool resetView = true)
    {
        _particleSimulator.SetDefinition(definition);
        _effectTick = 0;
        if (resetView)
        {
            _center = new Vector3(100, 30, 0);
            _defaultDistance = 550;
            ResetView();
        }
        if (_gl is not null)
        {
            MakeCurrent();
            UploadParticleTextures(definition);
            if (_animatedMesh != null && _animationPaused) UpdateAnimatedMesh(0, force: true);
        }
    }

    public void SetParticleAttachment(ParticleAttachment attachment) => _particleSimulator.Attachment = attachment;
    public void SetParticleAttachmentJoint(int jointIndex) => _particleSimulator.AttachmentJoint = jointIndex;
    public void RestartParticles()
    {
        _effectTick = 0;
        _particleSimulator.Restart();
    }
    public void SetParticlesPaused(bool paused) => _particleSimulator.IsPaused = paused;
    public void SetParticleChildren(bool enabled) => _particleSimulator.PlayChildren = enabled;
    public void SetParticleReplay(float seconds) => _particleSimulator.ReplayInterval = seconds;
    internal event Action ParticleReplayed
    {
        add => _particleSimulator.Replayed += value;
        remove => _particleSimulator.Replayed -= value;
    }

    public void CenterParticleView()
    {
        _center = new Vector3(0, 65, 0);
        _defaultDistance = 1250;
        ResetView();
    }
    public void SetParticlePlaybackSpeed(float speed) => _particleSimulator.PlaybackSpeed = Math.Clamp(speed, 0.05f, 4f);

    public void ClearParticles() => _particleSimulator.SetDefinition(null);

    public void ResetView()
    {
        _distance = _defaultDistance;
        _yaw = 0.65f;
        _pitch = 0.25f;
    }

    public void Orbit(float yawDelta, float pitchDelta)
    {
        _yaw = MathF.IEEERemainder(_yaw + yawDelta, MathF.Tau);
        _pitch = Math.Clamp(_pitch + pitchDelta, -1.55f, 1.55f);
    }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        _window = CreateWindowEx(
            0,
            "STATIC",
            string.Empty,
            // HwndHost positions and shows the child after layout.
            WsChild | WsClipChildren | WsClipSiblings,
            0,
            0,
            Math.Max(1, (int)ActualWidth),
            Math.Max(1, (int)ActualHeight),
            hwndParent.Handle,
            0,
            0,
            0);
        if (_window == 0)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the OpenGL child window.");
        }

        try
        {
            InitializeContext();
        }
        catch (Exception exception)
        {
            InitializationError = exception.Message;
        }

        CompositionTarget.Rendering += CompositionTarget_Rendering;
        return new HandleRef(this, _window);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        CompositionTarget.Rendering -= CompositionTarget_Rendering;
        MakeCurrent();
        DeleteGlResources();
        _gl?.Dispose();
        _gl = null;
        WglMakeCurrent(0, 0);

        if (_renderContext != 0)
        {
            WglDeleteContext(_renderContext);
            _renderContext = 0;
        }

        if (_deviceContext != 0)
        {
            ReleaseDC(_window, _deviceContext);
            _deviceContext = 0;
        }

        if (_window != 0)
        {
            DestroyWindow(_window);
            _window = 0;
        }
    }

    // HwndHost owns placement and DPI scaling. The STATIC control must not
    // paint over the double-buffered OpenGL surface between frames.
    protected override nint WndProc(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        var x = unchecked((short)((long)lParam & 0xffff));
        var y = unchecked((short)(((long)lParam >> 16) & 0xffff));
        switch ((uint)message)
        {
            case WmEraseBackground when _gl != null:
                handled = true;
                return 1;
            case WmPaint when _gl != null:
                ValidateRect(hwnd, 0);
                handled = true;
                return 0;
            case WmNcHitTest:
                // A STATIC child can return HTTRANSPARENT and pass drags to the parent.
                handled = true;
                return 1; // HTCLIENT
            case WmCaptureChanged:
                _dragging = false;
                break;
            case WmLButtonDown:
                _dragging = true;
                _lastX = x;
                _lastY = y;
                SetCapture(hwnd);
                handled = true;
                break;
            case WmLButtonUp when _dragging:
                _dragging = false;
                ReleaseCapture();
                handled = true;
                break;
            case WmMouseMove when _dragging:
                Orbit((x - _lastX) * 0.01f, (_lastY - y) * 0.01f);
                _lastX = x;
                _lastY = y;
                handled = true;
                break;
            // The native OpenGL child receives mouse messages outside WPF's routed events.
            case WmXButtonDown or WmXButtonDoubleClick or WmXButtonUp when HistoryRequested != null:
                var button = ((long)wParam >> 16) & 0xffff;
                if (button is not (1 or 2)) break;
                if ((uint)message != WmXButtonUp) HistoryRequested(button == 1 ? -1 : 1);
                handled = true;
                return 1;
            case WmMouseWheel:
                var delta = unchecked((short)(((long)wParam >> 16) & 0xffff));
                _distance = Math.Max(0.01f, _distance * (delta > 0 ? 0.88f : 1.14f));
                handled = true;
                break;
        }

        return 0;
    }

    private void InitializeContext()
    {
        _deviceContext = GetDC(_window);
        if (_deviceContext == 0)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not acquire the viewport device context.");
        }

        var descriptor = new PixelFormatDescriptor
        {
            Size = (ushort)Marshal.SizeOf<PixelFormatDescriptor>(),
            Version = 1,
            Flags = PfdDrawToWindow | PfdSupportOpenGl | PfdDoubleBuffer,
            PixelType = PfdTypeRgba,
            ColorBits = 32,
            DepthBits = 24,
            StencilBits = 8,
            LayerType = PfdMainPlane
        };
        var pixelFormat = ChoosePixelFormat(_deviceContext, ref descriptor);
        if (pixelFormat == 0 || !SetPixelFormat(_deviceContext, pixelFormat, ref descriptor))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not configure the OpenGL pixel format.");
        }

        _renderContext = WglCreateContext(_deviceContext);
        if (_renderContext == 0 || !WglMakeCurrent(_deviceContext, _renderContext))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not create the OpenGL rendering context.");
        }

        _gl = GL.GetApi(LoadOpenGlFunction);
        InitializeGlResources();
        if (_pendingMesh is not null)
        {
            UploadMesh(_pendingMesh);
        }
        else if (_animatedMesh is not null)
        {
            UploadAnimatedMesh(_animatedMesh);
        }
    }

    private void InitializeGlResources()
    {
        var gl = _gl!;
        gl.Enable(EnableCap.DepthTest);
        var background = PreviewColor;
        gl.ClearColor(background.R / 255f, background.G / 255f, background.B / 255f, 1f);
        gl.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
        SwapBuffers(_deviceContext);

        const string vertexSource = """
            #version 120
            attribute vec3 aPosition;
            attribute vec3 aNormal;
            attribute vec2 aUv;
            varying vec2 vUv;
            uniform mat4 uMvp;
            uniform mat4 uModel;
            varying float vLight;
            varying float vHeight;
            void main() {
                vec3 normal = normalize(mat3(uModel) * aNormal);
                vec3 lightDirection = normalize(vec3(0.4, 0.8, 0.6));
                vLight = 0.28 + max(dot(normal, lightDirection), 0.0) * 0.72;
                vHeight = aPosition.y;
                vUv = aUv;
                gl_Position = uMvp * vec4(aPosition, 1.0);
            }
            """;
        const string fragmentSource = """
            #version 120
            varying vec2 vUv;
            uniform sampler2D uDiffuse;
            uniform bool uHasDiffuse;
            varying float vLight;
            varying float vHeight;
            void main() {
                vec3 low = vec3(0.10, 0.32, 0.48);
                vec3 high = vec3(0.25, 0.72, 0.82);
                vec3 color = mix(low, high, clamp(vHeight * 0.003 + 0.45, 0.0, 1.0));
                if (uHasDiffuse) color = texture2D(uDiffuse, vUv).rgb;
                gl_FragColor = vec4(color * (uHasDiffuse ? 0.65 + 0.35 * vLight : vLight), 1.0);
            }
            """;

        const string particleVertexSource = """
            #version 120
            attribute vec3 aPosition;
            attribute vec2 aOffset;
            attribute vec4 aColor;
            attribute vec2 aUv;
            attribute vec4 aMapUvs;
            attribute vec4 aCells;
            attribute vec4 aMixer;
            attribute vec3 aLookupDrive;
            varying vec4 vMapUvs, vCells, vMixer;
            varying vec3 vLookupDrive;
            uniform mat4 uMvp;
            uniform vec3 uCameraRight;
            uniform vec3 uCameraUp;
            varying vec4 vColor;
            varying vec2 vUv;
            void main() {
                vec3 worldPosition = aPosition + uCameraRight * aOffset.x + uCameraUp * aOffset.y;
                gl_Position = uMvp * vec4(worldPosition, 1.0);
                vColor = aColor;
                vUv = aUv;
                vMapUvs = aMapUvs;
                vCells = aCells;
                vMixer = aMixer;
                vLookupDrive = aLookupDrive;
            }
            """;
        const string particleFragmentSource = """
            #version 120
            varying vec4 vColor;
            varying vec2 vUv;
            uniform sampler2D uTexture;
            varying vec4 vMapUvs, vCells, vMixer;
            varying vec3 vLookupDrive;
            uniform sampler2D uMult, uLookup, uErosion;
            uniform sampler2D uNormalMap, uScene;
            uniform vec3 uRefraction;
            uniform vec4 uMaps, uGrid, uBand;
            uniform vec3 uAddress;
            // Hardware decodes particle RGB before filtering. The window
            // framebuffer expects display values, while alpha remains linear.
            vec3 toSrgb(vec3 c) {
                c = max(c, vec3(0.0));
                return mix(12.92*c, 1.055*pow(c, vec3(1.0/2.4))-0.055, step(vec3(0.0031308), c));
            }
            vec2 address(vec2 uv, float mode) {
                if (mode < 0.5) return fract(uv);
                if (mode < 1.5) return 1.0 - abs(mod(uv, 2.0) - 1.0);
                if (mode > 2.5 && (any(lessThan(uv, vec2(0.0))) || any(greaterThan(uv, vec2(1.0))))) discard;
                return clamp(uv, 0.0, 1.0);
            }
            void main() {
                vec2 uv = (vCells.xy + address(vMapUvs.xy, uAddress.x)) / uGrid.xy;
                vec4 base = texture2D(uTexture, uv);
                vec4 color = base * vColor;
                vec2 lookup = vLookupDrive.xy;
                if (uMaps.x > 0.5) {
                    lookup = (vCells.zw + address(vMapUvs.zw, uAddress.y)) / uGrid.zw;
                    color *= texture2D(uMult, lookup);
                }
                if (uMaps.y > 0.5) color *= texture2D(uLookup, lookup);
                if (uMaps.z > 0.5) {
                    vec4 mask = base;
                    if (uMaps.z > 1.5) mask = texture2D(uErosion, address(vMapUvs.xy, uAddress.z));
                    mask.rgb = toSrgb(mask.rgb);
                    float d = dot(mask, vMixer) - vLookupDrive.z;
                    color.a *= smoothstep(-uBand.x, 0.0, d) * (1.0 - smoothstep(uBand.z-uBand.y, uBand.z, d));
                }
                if (color.a < uMaps.w) discard;
                if (uRefraction.z > 0.0) {
                    vec4 normal = texture2D(uNormalMap, address(vMapUvs.xy, uAddress.x));
                    if (color.a * normal.a <= 0.0) discard;
                    vec2 delta = (normal.rg * 2.0 - 1.0) * vec2(1.0, -1.0);
                    vec2 sceneUv = gl_FragCoord.xy * uRefraction.xy;
                    vec2 offset = delta * uRefraction.z * clamp(color.a * normal.a, 0.0, 1.0);
                    gl_FragColor = vec4(texture2D(uScene, sceneUv + offset).rgb, 1.0);
                    return;
                }
                color.rgb = toSrgb(color.rgb);
                if (uBand.w > 0.5) {
                    float opacity = clamp(dot(color.rgb, vec3(0.2126, 0.7152, 0.0722)), 0.0, 1.0);
                    color = vec4(0.0, 0.0, 0.0, opacity * vColor.a);
                }
                gl_FragColor = color;
            }
            """;
        const string sceneVertexSource = """
            #version 120
            attribute vec3 aPosition;
            attribute vec4 aColor;
            uniform mat4 uMvp;
            varying vec4 vColor;
            void main() { gl_Position = uMvp * vec4(aPosition, 1.0); vColor = aColor; }
            """;
        const string sceneFragmentSource = """
            #version 120
            varying vec4 vColor;
            void main() { gl_FragColor = vColor; }
            """;

        var vertexShader = CompileShader(ShaderType.VertexShader, vertexSource);
        var fragmentShader = CompileShader(ShaderType.FragmentShader, fragmentSource);
        _program = gl.CreateProgram();
        gl.AttachShader(_program, vertexShader);
        gl.AttachShader(_program, fragmentShader);
        gl.BindAttribLocation(_program, 0, "aPosition");
        gl.BindAttribLocation(_program, 1, "aNormal");
        gl.BindAttribLocation(_program, 2, "aUv");
        gl.LinkProgram(_program);
        gl.GetProgram(_program, ProgramPropertyARB.LinkStatus, out var linked);
        gl.DeleteShader(vertexShader);
        gl.DeleteShader(fragmentShader);
        if (linked == 0)
        {
            throw new InvalidOperationException($"OpenGL shader link failed: {gl.GetProgramInfoLog(_program)}");
        }

        _mvpLocation = gl.GetUniformLocation(_program, "uMvp");
        _modelLocation = gl.GetUniformLocation(_program, "uModel");
        _hasDiffuse = gl.GetUniformLocation(_program, "uHasDiffuse");
        _uvBuffer = gl.GenBuffer();
        _vertexArray = gl.GenVertexArray();
        _positionBuffer = gl.GenBuffer();
        _normalBuffer = gl.GenBuffer();
        _indexBuffer = gl.GenBuffer();

        var particleVertexShader = CompileShader(ShaderType.VertexShader, particleVertexSource);
        var particleFragmentShader = CompileShader(ShaderType.FragmentShader, particleFragmentSource);
        _particleProgram = gl.CreateProgram();
        gl.AttachShader(_particleProgram, particleVertexShader);
        gl.AttachShader(_particleProgram, particleFragmentShader);
        gl.BindAttribLocation(_particleProgram, 0, "aPosition");
        gl.BindAttribLocation(_particleProgram, 1, "aOffset");
        gl.BindAttribLocation(_particleProgram, 2, "aColor");
        gl.BindAttribLocation(_particleProgram, 3, "aUv");
        gl.BindAttribLocation(_particleProgram, 4, "aMapUvs");
        gl.BindAttribLocation(_particleProgram, 5, "aCells");
        gl.BindAttribLocation(_particleProgram, 6, "aMixer");
        gl.BindAttribLocation(_particleProgram, 7, "aLookupDrive");
        gl.LinkProgram(_particleProgram);
        gl.GetProgram(_particleProgram, ProgramPropertyARB.LinkStatus, out var particleLinked);
        gl.DeleteShader(particleVertexShader);
        gl.DeleteShader(particleFragmentShader);
        if (particleLinked == 0)
        {
            throw new InvalidOperationException($"OpenGL particle shader link failed: {gl.GetProgramInfoLog(_particleProgram)}");
        }
        _particleMvpLocation = gl.GetUniformLocation(_particleProgram, "uMvp");
        _particleRightLocation = gl.GetUniformLocation(_particleProgram, "uCameraRight");
        _particleUpLocation = gl.GetUniformLocation(_particleProgram, "uCameraUp");
        _particleTextureLocation = gl.GetUniformLocation(_particleProgram, "uTexture");
        foreach (var name in new[] { "uMult", "uLookup", "uErosion", "uMaps", "uGrid", "uBand", "uAddress",
            "uNormalMap", "uScene", "uRefraction" })
            _materialUniforms[name] = gl.GetUniformLocation(_particleProgram, name);
        _particleVertexArray = gl.GenVertexArray();
        _particleBuffer = gl.GenBuffer();
        CreateFallbackParticleTexture();
        UploadParticleTextures(_particleSimulator.Definition);

        var sceneVertexShader = CompileShader(ShaderType.VertexShader, sceneVertexSource);
        var sceneFragmentShader = CompileShader(ShaderType.FragmentShader, sceneFragmentSource);
        _sceneProgram = gl.CreateProgram();
        gl.AttachShader(_sceneProgram, sceneVertexShader);
        gl.AttachShader(_sceneProgram, sceneFragmentShader);
        gl.BindAttribLocation(_sceneProgram, 0, "aPosition");
        gl.BindAttribLocation(_sceneProgram, 1, "aColor");
        gl.LinkProgram(_sceneProgram);
        gl.GetProgram(_sceneProgram, ProgramPropertyARB.LinkStatus, out var sceneLinked);
        gl.DeleteShader(sceneVertexShader);
        gl.DeleteShader(sceneFragmentShader);
        if (sceneLinked == 0) throw new InvalidOperationException($"OpenGL scene shader link failed: {gl.GetProgramInfoLog(_sceneProgram)}");
        _sceneMvpLocation = gl.GetUniformLocation(_sceneProgram, "uMvp");
        _sceneVertexArray = gl.GenVertexArray();
        _sceneBuffer = gl.GenBuffer();
    }

    private uint CompileShader(ShaderType type, string source)
    {
        var shader = _gl!.CreateShader(type);
        _gl.ShaderSource(shader, source);
        _gl.CompileShader(shader);
        _gl.GetShader(shader, ShaderParameterName.CompileStatus, out var compiled);
        if (compiled == 0)
        {
            throw new InvalidOperationException($"OpenGL shader compilation failed: {_gl.GetShaderInfoLog(shader)}");
        }

        return shader;
    }

    private void UploadMesh(MeshPreviewData mesh)
    {
        ClearDiffuse();
        var gl = _gl!;
        var normals = BuildNormals(mesh.Positions, mesh.Indices);
        _indexCount = mesh.Indices.Length;

        gl.BindVertexArray(_vertexArray);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _positionBuffer);
        fixed (Vector3* positions = mesh.Positions)
        {
            gl.BufferData(
                BufferTargetARB.ArrayBuffer,
                (nuint)(mesh.Positions.Length * sizeof(Vector3)),
                positions,
                BufferUsageARB.StaticDraw);
        }
        gl.EnableVertexAttribArray(0);
        gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, (uint)sizeof(Vector3), null);

        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _normalBuffer);
        fixed (Vector3* normalData = normals)
        {
            gl.BufferData(
                BufferTargetARB.ArrayBuffer,
                (nuint)(normals.Length * sizeof(Vector3)),
                normalData,
                BufferUsageARB.StaticDraw);
        }
        gl.EnableVertexAttribArray(1);
        gl.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, (uint)sizeof(Vector3), null);

        gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, _indexBuffer);
        fixed (int* indices = mesh.Indices)
        {
            gl.BufferData(
                BufferTargetARB.ElementArrayBuffer,
                (nuint)(mesh.Indices.Length * sizeof(int)),
                indices,
                BufferUsageARB.StaticDraw);
        }
        gl.BindVertexArray(0);
    }

    private static Vector3[] BuildNormals(Vector3[] positions, int[] indices)
    {
        var normals = new Vector3[positions.Length];
        for (var index = 0; index + 2 < indices.Length; index += 3)
        {
            var first = indices[index];
            var second = indices[index + 1];
            var third = indices[index + 2];
            if ((uint)first >= positions.Length || (uint)second >= positions.Length || (uint)third >= positions.Length)
            {
                continue;
            }

            var normal = Vector3.Cross(positions[second] - positions[first], positions[third] - positions[first]);
            normals[first] += normal;
            normals[second] += normal;
            normals[third] += normal;
        }

        for (var index = 0; index < normals.Length; index++)
        {
            normals[index] = normals[index].LengthSquared() > 0.000001f
                ? Vector3.Normalize(normals[index])
                : Vector3.UnitY;
        }

        return normals;
    }

    private void UploadAnimatedMesh(AnimatedMeshPreviewData mesh)
    {
        ClearDiffuse();
        foreach (var surface in mesh.Surfaces)
            if (surface.Texture is { } texture && !_diffuse.ContainsKey(texture))
                _diffuse[texture] = UploadTexture(texture, TextureWrapMode.Repeat);
        _indexCount = mesh.Indices.Length;
        var gl = _gl!;
        gl.BindVertexArray(_vertexArray);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _uvBuffer);
        fixed (Vector2* uv = mesh.Uvs)
            gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(mesh.Uvs.Length * sizeof(Vector2)), uv, BufferUsageARB.StaticDraw);
        gl.EnableVertexAttribArray(2);
        gl.VertexAttribPointer(2, 2, VertexAttribPointerType.Float, false, (uint)sizeof(Vector2), null);
        gl.BindBuffer(BufferTargetARB.ElementArrayBuffer, _indexBuffer);
        fixed (int* indices = mesh.Indices)
            gl.BufferData(BufferTargetARB.ElementArrayBuffer, (nuint)(mesh.Indices.Length * sizeof(int)), indices, BufferUsageARB.StaticDraw);
        gl.BindVertexArray(0);
        UpdateAnimatedMesh(0, force: true);
    }

    private void UpdateAnimatedMesh(float elapsed, bool force = false)
    {
        var mesh = _animatedMesh;
        if (mesh is null || _skinnedPositions is null || _skinnedNormals is null) return;
        var previousFrame = CurrentFrame;
        if (!_animationPaused) _animationTime += elapsed * _animationSpeed;
        if (!force && _animationPaused) return;
        var duration = Math.Max(0.0001f, mesh.Duration);
        if (_animationTime >= duration) RestartParticles();
        _animationTime %= duration;
        if (previousFrame != CurrentFrame) FrameChanged?.Invoke(CurrentFrame);
        var matrices = _skinning;
        _particleSimulator.JointWorld = _world;
        // Replay the same attachment poses on a seek as during normal playback.
        if (_particleSimulator.Definition is { Emitters.Count: > 0 })
        {
            const int ticksPerSecond = 60;
            int target = (int)(_animationTime * ticksPerSecond + 0.0001f);
            if (target < _effectTick) RestartParticles();
            while (_effectTick < target)
            {
                mesh.SamplePose(++_effectTick / (float)ticksPerSecond, _world, matrices);
                _particleSimulator.Step(1f / ticksPerSecond);
            }
        }
        mesh.SamplePose(_animationTime, _world, matrices);
        for (var index = 0; index < mesh.BindPositions.Length; index++)
        {
            var joints = mesh.BlendJoints[index];
            var weights = mesh.BlendWeights[index];
            var position = Vector3.Zero;
            var normal = Vector3.Zero;
            var appliedWeight = 0f;
            ApplySkinWeight((int)joints.X, weights.X);
            ApplySkinWeight((int)joints.Y, weights.Y);
            ApplySkinWeight((int)joints.Z, weights.Z);
            ApplySkinWeight((int)joints.W, weights.W);
            _skinnedPositions[index] = appliedWeight > 0.0001f ? position / appliedWeight : mesh.BindPositions[index];
            _skinnedNormals[index] = normal.LengthSquared() > 0.000001f ? Vector3.Normalize(normal) : mesh.BindNormals[index];

            void ApplySkinWeight(int joint, float weight)
            {
                if (!float.IsFinite(weight) || weight <= 0 || (uint)joint >= matrices.Length) return;
                position += Vector3.Transform(mesh.BindPositions[index], matrices[joint]) * weight;
                normal += Vector3.TransformNormal(mesh.BindNormals[index], matrices[joint]) * weight;
                appliedWeight += weight;
            }
        }

        var gl = _gl!;
        gl.BindVertexArray(_vertexArray);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _positionBuffer);
        fixed (Vector3* positions = _skinnedPositions)
            gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(_skinnedPositions.Length * sizeof(Vector3)), positions, BufferUsageARB.StreamDraw);
        gl.EnableVertexAttribArray(0);
        gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, (uint)sizeof(Vector3), null);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _normalBuffer);
        fixed (Vector3* normals = _skinnedNormals)
            gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(_skinnedNormals.Length * sizeof(Vector3)), normals, BufferUsageARB.StreamDraw);
        gl.EnableVertexAttribArray(1);
        gl.VertexAttribPointer(1, 3, VertexAttribPointerType.Float, false, (uint)sizeof(Vector3), null);
        gl.BindVertexArray(0);
    }

    private void CompositionTarget_Rendering(object? sender, EventArgs e)
    {
        if (_isRendering || _gl is null || _window == 0 || !IsVisible)
        {
            if (!IsVisible) _lastFrameTicks = 0;
            return;
        }

        _isRendering = true;
        try
        {
            Render();
        }
        finally
        {
            _isRendering = false;
        }
    }

    private void Render()
    {
        MakeCurrent();
        var gl = _gl!;
        if (!GetClientRect(_window, out var client) || client.Right <= 0 || client.Bottom <= 0) return;
        var width = client.Right;
        var height = client.Bottom;
        gl.Viewport(0, 0, (uint)width, (uint)height);
        gl.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);

        var elapsedTicks = _frameTimer.ElapsedTicks;
        var elapsed = _lastFrameTicks == 0 ? 0 : (float)(elapsedTicks - _lastFrameTicks) / Stopwatch.Frequency;
        _lastFrameTicks = elapsedTicks;
        UpdateAnimatedMesh(elapsed);
        if (_animatedMesh == null) _particleSimulator.Update(elapsed);

        if (_indexCount > 0 || _particleSimulator.Definition is not null)
        {
            var horizontal = _distance * MathF.Cos(_pitch);
            var camera = _center + new Vector3(
                horizontal * MathF.Sin(_yaw),
                _distance * MathF.Sin(_pitch),
                horizontal * MathF.Cos(_yaw));
            var model = Matrix4x4.Identity;
            var view = Matrix4x4.CreateLookAt(camera, _center, Vector3.UnitY);
            var projection = Matrix4x4.CreatePerspectiveFieldOfView(
                MathF.PI / 4f,
                (float)width / height,
                Math.Max(0.01f, _distance / 1000f),
                Math.Max(1000f, _distance * 100f));
            var mvp = model * view * projection;

            if (_animatedMesh == null && _particleSimulator.Definition is not null) DrawSceneGuides(mvp);

            if (_indexCount > 0)
            {
                gl.UseProgram(_program);
                UploadMatrix(_mvpLocation, mvp);
                UploadMatrix(_modelLocation, model);
                gl.BindVertexArray(_vertexArray);
                gl.ActiveTexture(TextureUnit.Texture0);
                if (_animatedMesh is { Surfaces.Count: > 0 } animated)
                {
                    foreach (var surface in animated.Surfaces)
                    {
                        var handle = surface.Texture is { } map ? _diffuse.GetValueOrDefault(map) : 0;
                        gl.Uniform1(_hasDiffuse, handle == 0 ? 0 : 1);
                        gl.BindTexture(TextureTarget.Texture2D, handle);
                        gl.DrawElements(PrimitiveType.Triangles, (uint)surface.Count, DrawElementsType.UnsignedInt, (void*)(surface.Start * sizeof(int)));
                    }
                }
                else
                {
                    gl.Uniform1(_hasDiffuse, 0);
                    gl.DrawElements(PrimitiveType.Triangles, (uint)_indexCount, DrawElementsType.UnsignedInt, null);
                }
                gl.BindVertexArray(0);
            }

            var cameraForward = Vector3.Normalize(_center - camera);
            var cameraRight = Vector3.Normalize(Vector3.Cross(cameraForward, Vector3.UnitY));
            var cameraUp = Vector3.Normalize(Vector3.Cross(cameraRight, cameraForward));
            DrawParticles(mvp, cameraRight, cameraUp, cameraForward, width, height);
        }

        SwapBuffers(_deviceContext);
    }

    // Reading the row-major System.Numerics bytes as GL columns already gives
    // the transpose needed by GLSL's matrix * column-vector convention.
    private void UploadMatrix(int location, Matrix4x4 matrix) =>
        _gl!.UniformMatrix4(location, 1, false, (float*)&matrix);

    private void DrawParticles(Matrix4x4 mvp, Vector3 cameraRight, Vector3 cameraUp, Vector3 cameraForward, int width, int height)
    {
        foreach (var batch in _particleSimulator.BuildRenderBatches(cameraRight, cameraUp))
        {
            if (batch.Emitter.CanDistort) CaptureRefractionScene(width, height);
            if (batch.Emitter.RenderCorners is {} corners)
            {
                foreach (var group in batch.Particles.Chunk(Math.Max(1, 65536 / corners.Length)))
                {
                    var triangles = new ParticleQuadVertex[corners.Length * group.Length];
                    int i = 0;
                    foreach (var p in group)
                    {
                        var size = new Vector3(p.Size, p.RayGap);
                        foreach (var v in corners)
                            triangles[i++] = new(p.Position + Vector3.Transform(v.Position * size, p.Orientation),
                                Vector2.Zero, p.Color * v.Color, v.Uv);
                    }
                    ApplyMaterial(new(batch.Emitter, group), triangles);
                    DrawParticleBatch(mvp, cameraRight, cameraUp, batch.Emitter, triangles);
                }
                continue;
            }
            var vertices = batch.Emitter.Primitive switch
            {
                ParticlePrimitive.Trail => BuildTrailVertices(batch, cameraForward),
                ParticlePrimitive.Beam => BuildBeamVertices(batch, cameraForward),
                ParticlePrimitive.Ray => BuildRayVertices(batch, cameraForward),
                ParticlePrimitive.ArbitraryQuad => BuildPlanarVertices(batch),
                _ => BuildQuadVertices(batch)
            };
            ApplyMaterial(batch, vertices);
            DrawParticleBatch(mvp, cameraRight, cameraUp, batch.Emitter, vertices);
        }
    }

    // Capture only the passes already drawn, including earlier heat waves.
    // Keep the copy GPU-side and reuse its storage between frames.
    private void CaptureRefractionScene(int width, int height)
    {
        var gl = _gl!;
        gl.ActiveTexture(TextureUnit.Texture5);
        if (_refractionScene == 0)
        {
            _refractionScene = gl.GenTexture();
            gl.BindTexture(TextureTarget.Texture2D, _refractionScene);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
            gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        }
        else gl.BindTexture(TextureTarget.Texture2D, _refractionScene);
        if (_sceneWidth != width || _sceneHeight != height)
        {
            gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8, (uint)width, (uint)height,
                0, Silk.NET.OpenGL.PixelFormat.Rgba, PixelType.UnsignedByte, null);
            (_sceneWidth, _sceneHeight) = (width, height);
        }
        gl.CopyTexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, 0, 0, (uint)width, (uint)height);
        gl.ActiveTexture(TextureUnit.Texture0);
    }

    private void DrawSceneGuides(Matrix4x4 mvp)
    {
        var vertices = new List<SceneLineVertex>();
        var minor = new Vector4(0.12f, 0.15f, 0.19f, 0.7f);
        var major = new Vector4(0.22f, 0.28f, 0.34f, 0.8f);
        for (var offset = -300; offset <= 300; offset += 50)
        {
            var color = offset == 0 ? major : minor;
            vertices.Add(new SceneLineVertex(new Vector3(-300, 0, offset), color));
            vertices.Add(new SceneLineVertex(new Vector3(300, 0, offset), color));
            vertices.Add(new SceneLineVertex(new Vector3(offset, 0, -300), color));
            vertices.Add(new SceneLineVertex(new Vector3(offset, 0, 300), color));
        }
        AddMarker(vertices, Vector3.Zero, new Vector4(0.2f, 0.8f, 1, 1));
        AddMarker(vertices, new Vector3(250, 0, 0), new Vector4(1, 0.25f, 0.3f, 1));

        var data = vertices.ToArray();
        var gl = _gl!;
        gl.UseProgram(_sceneProgram);
        UploadMatrix(_sceneMvpLocation, mvp);
        gl.BindVertexArray(_sceneVertexArray);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _sceneBuffer);
        fixed (SceneLineVertex* pointer = data)
            gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(data.Length * sizeof(SceneLineVertex)), pointer, BufferUsageARB.StreamDraw);
        gl.EnableVertexAttribArray(0);
        gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 28, (void*)0);
        gl.EnableVertexAttribArray(1);
        gl.VertexAttribPointer(1, 4, VertexAttribPointerType.Float, false, 28, (void*)12);
        gl.DrawArrays(PrimitiveType.Lines, 0, (uint)data.Length);
        gl.BindVertexArray(0);
    }

    private static void AddMarker(List<SceneLineVertex> vertices, Vector3 position, Vector4 color)
    {
        vertices.Add(new SceneLineVertex(position + new Vector3(-12, 0.5f, 0), color));
        vertices.Add(new SceneLineVertex(position + new Vector3(12, 0.5f, 0), color));
        vertices.Add(new SceneLineVertex(position + new Vector3(0, 0.5f, -12), color));
        vertices.Add(new SceneLineVertex(position + new Vector3(0, 0.5f, 12), color));
        vertices.Add(new SceneLineVertex(position, color));
        vertices.Add(new SceneLineVertex(position + new Vector3(0, 45, 0), color));
    }

    private static void ApplyMaterial(ParticleRenderBatch batch, ParticleQuadVertex[] vertices)
    {
        var emitter = batch.Emitter;
        var m = emitter.Material;
        var grid = new Vector2(emitter.AtlasColumns, emitter.AtlasRows);
        int stride = emitter.RenderCorners?.Length ?? 6;
        for (int i = 0; i < vertices.Length; i += stride)
        {
            var p = batch.Particles[i / stride];
            var cell = new Vector2(p.Frame % emitter.AtlasColumns, p.Frame / emitter.AtlasColumns);
            var maskCell = new Vector2(p.Frame % m.MultGrid.X, MathF.Floor(p.Frame / m.MultGrid.X) % m.MultGrid.Y);
            var primary = m.BaseUv.Transform(p.AgeFraction, p.Lifetime);
            var mult = m.MultUv.Transform(p.AgeFraction, p.Lifetime);
            var lookup = m.LookupUv(p.AgeFraction, p.BirthRandom, p.Direction.Length());
            var drive = m.Drive?.Evaluate(p.AgeFraction, float.Lerp) ?? 0;
            var mixer = m.Mixer.Evaluate(p.AgeFraction, Vector4.Lerp);
            for (int j = i; j < i + stride; j++)
            {
                var uv = vertices[j].Uv;
                if (emitter.Primitive is not (ParticlePrimitive.Trail or ParticlePrimitive.Beam)) uv = uv * grid - cell;
                var a = Vector2.Transform(uv, primary);
                var b = Vector2.Transform(uv, mult);
                vertices[j] = vertices[j] with
                {
                    MapUvs = new(a.X, a.Y, b.X, b.Y), Cells = new(cell.X, cell.Y, maskCell.X, maskCell.Y),
                    Mixer = mixer, LookupDrive = new(lookup, drive)
                };
            }
        }
    }

    private void DrawParticleBatch(
        Matrix4x4 mvp,
        Vector3 cameraRight,
        Vector3 cameraUp,
        ParticleEmitterDefinition emitter,
        ParticleQuadVertex[] vertices)
    {
        if (vertices.Length == 0) return;
        var gl = _gl!;
        ConfigureParticleBlend(emitter.CanDistort ? ParticleBlendMode.Alpha : emitter.PreviewBlendMode);
        gl.UseProgram(_particleProgram);
        UploadMatrix(_particleMvpLocation, mvp);
        gl.Uniform3(_particleRightLocation, cameraRight.X, cameraRight.Y, cameraRight.Z);
        gl.Uniform3(_particleUpLocation, cameraUp.X, cameraUp.Y, cameraUp.Z);
        var m = emitter.Material;
        void Bind(int unit, string name, ParticleTextureData? image, bool linear = false)
        {
            gl.ActiveTexture((TextureUnit)((int)TextureUnit.Texture0 + unit));
            gl.BindTexture(TextureTarget.Texture2D, image == null ? _fallbackParticleTexture :
                _particleTextures.GetValueOrDefault((image, linear), _fallbackParticleTexture));
            gl.Uniform1(_materialUniforms[name], unit);
        }
        Bind(1, "uMult", m.Mult?.Image);
        Bind(2, "uLookup", m.Lookup?.Image);
        Bind(3, "uErosion", m.Erosion?.Image);
        if (emitter.CanDistort)
        {
            Bind(4, "uNormalMap", emitter.DistortionMap!.Image, linear: true);
            gl.Uniform1(_materialUniforms["uScene"], 5);
            gl.Uniform3(_materialUniforms["uRefraction"], 1f / _sceneWidth, 1f / _sceneHeight, emitter.DistortionStrength);
        }
        else gl.Uniform3(_materialUniforms["uRefraction"], 0f, 0f, 0f);
        gl.Uniform4(_materialUniforms["uMaps"], m.Mult?.Image == null ? 0f : 1f, m.Lookup?.Image == null ? 0f : 1f,
            m.Drive == null ? 0f : m.Erosion?.Image == null ? 1f : 2f, m.AlphaRef);
        gl.Uniform4(_materialUniforms["uGrid"], (float)emitter.AtlasColumns, emitter.AtlasRows, m.MultGrid.X, m.MultGrid.Y);
        gl.Uniform4(_materialUniforms["uBand"], Math.Max(.0001f,m.FeatherIn), Math.Max(.0001f,m.FeatherOut), m.Width, emitter.PreviewDarkeningMask ? 1f : 0f);
        gl.Uniform3(_materialUniforms["uAddress"], (float)m.BaseUv.Address, m.MultUv.Address, emitter.ErosionAddress);
        gl.ActiveTexture(TextureUnit.Texture0);
        gl.BindTexture(TextureTarget.Texture2D, emitter.Texture is {} texture ? _particleTextures.GetValueOrDefault((texture, false), _fallbackParticleTexture) : _fallbackParticleTexture);
        gl.Uniform1(_particleTextureLocation, 0);
        gl.BindVertexArray(_particleVertexArray);
        gl.BindBuffer(BufferTargetARB.ArrayBuffer, _particleBuffer);
        fixed (ParticleQuadVertex* data = vertices)
        {
            gl.BufferData(BufferTargetARB.ArrayBuffer, (nuint)(vertices.Length * sizeof(ParticleQuadVertex)), data, BufferUsageARB.StreamDraw);
        }
        uint stride = (uint)sizeof(ParticleQuadVertex);
        gl.EnableVertexAttribArray(0);
        gl.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, stride, (void*)0);
        gl.EnableVertexAttribArray(1);
        gl.VertexAttribPointer(1, 2, VertexAttribPointerType.Float, false, stride, (void*)12);
        gl.EnableVertexAttribArray(2);
        gl.VertexAttribPointer(2, 4, VertexAttribPointerType.Float, false, stride, (void*)20);
        gl.EnableVertexAttribArray(3);
        gl.VertexAttribPointer(3, 2, VertexAttribPointerType.Float, false, stride, (void*)36);
        for (uint index = 4; index <= 7; index++)
        {
            gl.EnableVertexAttribArray(index);
            gl.VertexAttribPointer(index, index == 7 ? 3 : 4, VertexAttribPointerType.Float, false, stride, (void*)(44 + (index-4)*16));
        }
        gl.DrawArrays(PrimitiveType.Triangles, 0, (uint)vertices.Length);
        gl.BindVertexArray(0);
        gl.DepthMask(true);
        gl.Disable(EnableCap.Blend);
    }

    private static ParticleQuadVertex[] BuildQuadVertices(ParticleRenderBatch batch)
    {
        var result = new ParticleQuadVertex[batch.Particles.Count * 6];
        var destination = 0;
        foreach (var particle in batch.Particles)
        {
            var half = batch.Emitter.Primitive == ParticlePrimitive.CameraUnitQuad ? particle.Size * 0.5f : particle.Size;
            var cosine = MathF.Cos(particle.Rotation);
            var sine = MathF.Sin(particle.Rotation);
            Vector2 Rotate(float x, float y) => new(x * half.X * cosine - y * half.Y * sine,
                                                   x * half.X * sine + y * half.Y * cosine);
            var leftBottom = Rotate(-1, -1);
            var rightBottom = Rotate(1, -1);
            var rightTop = Rotate(1, 1);
            var leftTop = Rotate(-1, 1);
            GetFrameUvs(batch.Emitter, particle.Frame, out var uvLeft, out var uvTop, out var uvRight, out var uvBottom);
            AddQuad(result, ref destination, particle.Position, particle.Color,
                leftBottom, rightBottom, rightTop, leftTop,
                new Vector2(uvLeft, uvBottom), new Vector2(uvRight, uvBottom),
                new Vector2(uvRight, uvTop), new Vector2(uvLeft, uvTop));
        }
        return result;
    }

    private static ParticleQuadVertex[] BuildTrailVertices(ParticleRenderBatch batch, Vector3 cameraForward)
    {
        if (batch.Particles.Count < 2) return BuildQuadVertices(batch);
        var result = new ParticleQuadVertex[(batch.Particles.Count - 1) * 6];
        var destination = 0;
        for (var index = 0; index + 1 < batch.Particles.Count; index++)
        {
            var first = batch.Particles[index];
            var second = batch.Particles[index + 1];
            var tangent = second.Position - first.Position;
            if (tangent.LengthSquared() < 0.00001f) continue;
            var cross = Vector3.Cross(cameraForward, tangent);
            if (cross.LengthSquared() < 1e-8f) continue;
            var side = Vector3.Normalize(cross);
            var firstSide = side * first.Size.X * 0.5f;
            var secondSide = side * second.Size.X * 0.5f;
            var t0 = (float)index / (batch.Particles.Count - 1);
            var t1 = (float)(index + 1) / (batch.Particles.Count - 1);
            AddWorldQuad(result, ref destination, first.Color,
                first.Position - firstSide, first.Position + firstSide,
                second.Position + secondSide, second.Position - secondSide,
                new Vector2(0, t0), new Vector2(1, t0), new Vector2(1, t1), new Vector2(0, t1));
        }
        return destination == result.Length ? result : result[..destination];
    }

    private static ParticleQuadVertex[] BuildPlanarVertices(ParticleRenderBatch batch)
    {
        var result = new ParticleQuadVertex[batch.Particles.Count * 6];
        var destination = 0;
        foreach (var particle in batch.Particles)
        {
            var half = particle.Size;
            var cosine = MathF.Cos(particle.Rotation);
            var sine = MathF.Sin(particle.Rotation);
            Vector3 Corner(float x, float z)
            {
                if (!batch.Emitter.GroundPlane)
                    return particle.Position + Vector3.Transform(new Vector3(x * half.X, z * half.Y, 0), particle.Orientation);
                var rotatedX = x * half.X * cosine - z * half.Y * sine;
                var rotatedZ = x * half.X * sine + z * half.Y * cosine;
                return particle.Position + new Vector3(rotatedX, 0, rotatedZ);
            }
            GetFrameUvs(batch.Emitter, particle.Frame, out var left, out var top, out var right, out var bottom);
            AddWorldQuad(result, ref destination, particle.Color,
                Corner(-1, -1), Corner(1, -1), Corner(1, 1), Corner(-1, 1),
                new Vector2(left, bottom), new Vector2(left, top),
                new Vector2(right, top), new Vector2(right, bottom));
        }
        return result;
    }

    private static ParticleQuadVertex[] BuildRayVertices(ParticleRenderBatch batch, Vector3 cameraForward)
    {
        var result = new ParticleQuadVertex[batch.Particles.Count * 6];
        int destination = 0;
        foreach (var particle in batch.Particles)
        {
            var axis = Vector3.Transform(Vector3.UnitZ, particle.Orientation);
            var cross = Vector3.Cross(cameraForward, axis);
            if (cross.LengthSquared() < 1e-8f) continue;
            var side = Vector3.Normalize(cross) * (particle.Size.X * 0.5f);
            var start = particle.Position + axis * particle.RayGap;
            var end = start + axis * particle.Size.Y;
            GetFrameUvs(batch.Emitter, particle.Frame, out var left, out var top, out var right, out var bottom);
            AddWorldQuad(result, ref destination, particle.Color,
                start - side, start + side, end + side, end - side,
                new(left, bottom), new(right, bottom), new(right, top), new(left, top));
        }
        return destination == result.Length ? result : result[..destination];
    }

    private static ParticleQuadVertex[] BuildBeamVertices(ParticleRenderBatch batch, Vector3 cameraForward)
    {
        var particle = batch.Particles[0];
        var start = particle.Position;
        var axis = particle.Direction.LengthSquared() > 1e-8f
            ? Vector3.Normalize(particle.Direction) : Vector3.Transform(Vector3.UnitZ, particle.Orientation);
        var end = start + axis * 250f;
        var cross = Vector3.Cross(cameraForward, axis);
        if (cross.LengthSquared() < 1e-8f) return [];
        var side = Vector3.Normalize(cross) * particle.Size.X * 0.5f;
        var result = new ParticleQuadVertex[6];
        var destination = 0;
        AddWorldQuad(result, ref destination, particle.Color,
            start - side, start + side, end + side, end - side,
            new Vector2(0, 1), new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1));
        return result;
    }

    private static void AddQuad(
        ParticleQuadVertex[] destination, ref int index, Vector3 center, Vector4 color,
        Vector2 a, Vector2 b, Vector2 c, Vector2 d, Vector2 uvA, Vector2 uvB, Vector2 uvC, Vector2 uvD)
    {
        destination[index++] = new ParticleQuadVertex(center, a, color, uvA);
        destination[index++] = new ParticleQuadVertex(center, b, color, uvB);
        destination[index++] = new ParticleQuadVertex(center, c, color, uvC);
        destination[index++] = new ParticleQuadVertex(center, a, color, uvA);
        destination[index++] = new ParticleQuadVertex(center, c, color, uvC);
        destination[index++] = new ParticleQuadVertex(center, d, color, uvD);
    }

    private static void AddWorldQuad(
        ParticleQuadVertex[] destination, ref int index, Vector4 color,
        Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector2 uvA, Vector2 uvB, Vector2 uvC, Vector2 uvD)
    {
        destination[index++] = new ParticleQuadVertex(a, Vector2.Zero, color, uvA);
        destination[index++] = new ParticleQuadVertex(b, Vector2.Zero, color, uvB);
        destination[index++] = new ParticleQuadVertex(c, Vector2.Zero, color, uvC);
        destination[index++] = new ParticleQuadVertex(a, Vector2.Zero, color, uvA);
        destination[index++] = new ParticleQuadVertex(c, Vector2.Zero, color, uvC);
        destination[index++] = new ParticleQuadVertex(d, Vector2.Zero, color, uvD);
    }

    private static void GetFrameUvs(ParticleEmitterDefinition emitter, int frame, out float left, out float top, out float right, out float bottom)
    {
        var column = frame % emitter.AtlasColumns;
        var row = frame / emitter.AtlasColumns % emitter.AtlasRows;
        left = (float)column / emitter.AtlasColumns;
        right = (float)(column + 1) / emitter.AtlasColumns;
        top = (float)row / emitter.AtlasRows;
        bottom = (float)(row + 1) / emitter.AtlasRows;
    }

    private void ConfigureParticleBlend(ParticleBlendMode mode)
    {
        var gl = _gl!;
        if (mode == ParticleBlendMode.None)
        {
            gl.Disable(EnableCap.Blend);
            gl.DepthMask(true);
            return;
        }
        gl.Enable(EnableCap.Blend);
        gl.DepthMask(false);
        switch (mode)
        {
            case ParticleBlendMode.Alpha:
                gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.OneMinusSrcAlpha); break;
            case ParticleBlendMode.PremultipliedAlpha:
                gl.BlendFunc(BlendingFactor.One, BlendingFactor.OneMinusSrcAlpha); break;
            case ParticleBlendMode.Subtract:
                gl.BlendFunc(BlendingFactor.Zero, BlendingFactor.OneMinusSrcColor); break;
            case ParticleBlendMode.TargetAlpha:
                gl.BlendFunc(BlendingFactor.OneMinusDstAlpha, BlendingFactor.DstAlpha); break;
            default:
                gl.BlendFunc(BlendingFactor.SrcAlpha, BlendingFactor.One); break;
        }
    }

    private void UploadParticleTextures(ParticleSystemDefinition? definition)
    {
        var gl = _gl;
        if (gl is null) return;
        foreach (var texture in _particleTextures.Values.Distinct()) gl.DeleteTexture(texture);
        _particleTextures.Clear();
        if (definition is null) return;
        void Upload(ParticleTextureData? texture, bool linear)
        {
            if (texture != null && !_particleTextures.ContainsKey((texture, linear)))
                _particleTextures[(texture, linear)] = UploadTexture(texture, TextureWrapMode.ClampToEdge,
                    linear ? InternalFormat.Rgba8 : InternalFormat.Srgb8Alpha8);
        }
        foreach (var emitter in definition.AllEmitters())
        {
            Upload(emitter.Texture, false);
            foreach (var map in emitter.Material.Maps()) Upload(map.Image, false);
            Upload(emitter.DistortionMap?.Image, true);
        }
        gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    private void ClearDiffuse()
    {
        foreach (var id in _diffuse.Values) _gl!.DeleteTexture(id);
        _diffuse.Clear();
        _gl!.BindVertexArray(_vertexArray);
        _gl.DisableVertexAttribArray(2);
        _gl.BindVertexArray(0);
    }

    private uint UploadTexture(ParticleTextureData texture, TextureWrapMode wrap, InternalFormat format = InternalFormat.Rgba8)
    {
        var gl = _gl!;
        var handle = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, handle);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)wrap);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)wrap);
        fixed (byte* pixels = texture.RgbaPixels)
        {
            gl.TexImage2D(TextureTarget.Texture2D, 0, format,
                (uint)texture.Width, (uint)texture.Height, 0, Silk.NET.OpenGL.PixelFormat.Rgba, PixelType.UnsignedByte, pixels);
        }
        return handle;
    }

    private void CreateFallbackParticleTexture()
    {
        const int size = 64;
        var pixels = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                var dx = (x + 0.5f) / size * 2 - 1;
                var dy = (y + 0.5f) / size * 2 - 1;
                var distance = MathF.Sqrt(dx * dx + dy * dy);
                var alpha = Math.Clamp(1 - distance, 0, 1);
                var offset = (y * size + x) * 4;
                pixels[offset] = 255;
                pixels[offset + 1] = 255;
                pixels[offset + 2] = 255;
                pixels[offset + 3] = (byte)(alpha * alpha * 255);
            }
        var gl = _gl!;
        _fallbackParticleTexture = gl.GenTexture();
        gl.BindTexture(TextureTarget.Texture2D, _fallbackParticleTexture);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS, (int)TextureWrapMode.ClampToEdge);
        gl.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT, (int)TextureWrapMode.ClampToEdge);
        fixed (byte* data = pixels)
        {
            gl.TexImage2D(TextureTarget.Texture2D, 0, InternalFormat.Rgba8,
                size, size, 0, Silk.NET.OpenGL.PixelFormat.Rgba, PixelType.UnsignedByte, data);
        }
        gl.BindTexture(TextureTarget.Texture2D, 0);
    }

    private void DeleteGlResources()
    {
        if (_gl is null)
        {
            return;
        }

        if (_positionBuffer != 0) _gl.DeleteBuffer(_positionBuffer);
        if (_normalBuffer != 0) _gl.DeleteBuffer(_normalBuffer);
        if (_indexBuffer != 0) _gl.DeleteBuffer(_indexBuffer);
        if (_particleBuffer != 0) _gl.DeleteBuffer(_particleBuffer);
        if (_sceneBuffer != 0) _gl.DeleteBuffer(_sceneBuffer);
        foreach (var texture in _diffuse.Values) _gl.DeleteTexture(texture);
        _diffuse.Clear();
        if (_uvBuffer != 0) _gl.DeleteBuffer(_uvBuffer);
        foreach (var texture in _particleTextures.Values.Distinct()) _gl.DeleteTexture(texture);
        _particleTextures.Clear();
        if (_fallbackParticleTexture != 0) _gl.DeleteTexture(_fallbackParticleTexture);
        if (_refractionScene != 0) _gl.DeleteTexture(_refractionScene);
        _refractionScene = 0;
        _sceneWidth = _sceneHeight = 0;
        if (_vertexArray != 0) _gl.DeleteVertexArray(_vertexArray);
        if (_particleVertexArray != 0) _gl.DeleteVertexArray(_particleVertexArray);
        if (_sceneVertexArray != 0) _gl.DeleteVertexArray(_sceneVertexArray);
        if (_program != 0) _gl.DeleteProgram(_program);
        if (_particleProgram != 0) _gl.DeleteProgram(_particleProgram);
        if (_sceneProgram != 0) _gl.DeleteProgram(_sceneProgram);
    }

    private void MakeCurrent()
    {
        if (_deviceContext != 0 && _renderContext != 0)
        {
            WglMakeCurrent(_deviceContext, _renderContext);
        }
    }

    private static nint LoadOpenGlFunction(string name)
    {
        var address = WglGetProcAddress(name);
        if (address is 0 or 1 or 2 or 3 or -1)
        {
            var module = GetModuleHandle("opengl32.dll");
            address = GetProcAddress(module, name);
        }

        return address;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct SceneLineVertex(Vector3 Position, Vector4 Color);

    [StructLayout(LayoutKind.Sequential)]
    private struct PixelFormatDescriptor
    {
        public ushort Size;
        public ushort Version;
        public uint Flags;
        public byte PixelType;
        public byte ColorBits;
        public byte RedBits;
        public byte RedShift;
        public byte GreenBits;
        public byte GreenShift;
        public byte BlueBits;
        public byte BlueShift;
        public byte AlphaBits;
        public byte AlphaShift;
        public byte AccumBits;
        public byte AccumRedBits;
        public byte AccumGreenBits;
        public byte AccumBlueBits;
        public byte AccumAlphaBits;
        public byte DepthBits;
        public byte StencilBits;
        public byte AuxBuffers;
        public byte LayerType;
        public byte Reserved;
        public uint LayerMask;
        public uint VisibleMask;
        public uint DamageMask;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(int extendedStyle, string className, string windowName, int style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint GetDC(nint window);
    [DllImport("user32.dll", SetLastError = true)] private static extern int ReleaseDC(nint window, nint deviceContext);
    [StructLayout(LayoutKind.Sequential)]
    private struct ClientRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out ClientRect rect);
    [DllImport("user32.dll")] private static extern bool ValidateRect(nint window, nint rect);
    [DllImport("user32.dll")] private static extern nint SetCapture(nint window);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("gdi32.dll", SetLastError = true)] private static extern int ChoosePixelFormat(nint deviceContext, ref PixelFormatDescriptor descriptor);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool SetPixelFormat(nint deviceContext, int format, ref PixelFormatDescriptor descriptor);
    [DllImport("gdi32.dll")] private static extern bool SwapBuffers(nint deviceContext);
    [DllImport("opengl32.dll", EntryPoint = "wglCreateContext", SetLastError = true)] private static extern nint WglCreateContext(nint deviceContext);
    [DllImport("opengl32.dll", EntryPoint = "wglDeleteContext", SetLastError = true)] private static extern bool WglDeleteContext(nint context);
    [DllImport("opengl32.dll", EntryPoint = "wglMakeCurrent", SetLastError = true)] private static extern bool WglMakeCurrent(nint deviceContext, nint context);
    [DllImport("opengl32.dll", EntryPoint = "wglGetProcAddress", CharSet = CharSet.Ansi)] private static extern nint WglGetProcAddress(string name);
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string moduleName);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] private static extern nint GetProcAddress(nint module, string name);
}
