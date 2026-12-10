using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using MediaColor = System.Windows.Media.Color;
using MediaBrushes = System.Windows.Media.Brushes;

namespace MajorCraftLauncher.Controls
{
    /// <summary>
    /// Native hardware-accelerated WPF Viewport3D Minecraft player skin &amp; cape mannequin
    /// (Classic 4px &amp; Slim 3px + 2nd overlay layer + 64x32 cape).
    /// Supports aspect-aware full-body camera framing, mouse drag 360-degree orbit,
    /// crisp pixel-art NearestNeighbor sampling, and framerate-independent idle animation.
    /// Zero external libraries.
    /// </summary>
    public sealed class SkinViewer3D : Border
    {
        private readonly Viewport3D viewport;
        private readonly PerspectiveCamera camera;
        private readonly Model3DGroup characterGroup;
        private readonly AxisAngleRotation3D yawRotation;
        private readonly AxisAngleRotation3D pitchRotation;
        private readonly AxisAngleRotation3D leftArmSwing;
        private readonly AxisAngleRotation3D rightArmSwing;
        private readonly AxisAngleRotation3D leftLegSwing;
        private readonly AxisAngleRotation3D rightLegSwing;
        private readonly AxisAngleRotation3D capeTilt;
        private readonly AxisAngleRotation3D headTurn;
        private readonly TranslateTransform3D bobTransform;
        private readonly Stopwatch frameClock = new Stopwatch();

        private bool isDragging;
        private System.Windows.Point lastMouse;
        private double targetYaw = -22;
        private double currentYaw = -22;
        private double targetPitch = 6;
        private double currentPitch = 6;
        private double animPhase;
        private double lastElapsedSec;
        private double lastInactiveRenderSec;
        private bool animating;
        private bool externallyPaused;
        private string currentPose = "walk"; // walk | idle | back
        private Window hostWindow;
        private static BitmapSource cachedDefaultSkin;

        public SkinViewer3D()
        {
            Background = MediaBrushes.Transparent;
            Cursor = Cursors.Hand;
            ClipToBounds = true;

            yawRotation = new AxisAngleRotation3D(new Vector3D(0, 1, 0), currentYaw);
            pitchRotation = new AxisAngleRotation3D(new Vector3D(1, 0, 0), currentPitch);
            leftArmSwing = new AxisAngleRotation3D(new Vector3D(1, 0, 0), 0);
            rightArmSwing = new AxisAngleRotation3D(new Vector3D(1, 0, 0), 0);
            leftLegSwing = new AxisAngleRotation3D(new Vector3D(1, 0, 0), 0);
            rightLegSwing = new AxisAngleRotation3D(new Vector3D(1, 0, 0), 0);
            capeTilt = new AxisAngleRotation3D(new Vector3D(1, 0, 0), 12);
            headTurn = new AxisAngleRotation3D(new Vector3D(0, 1, 0), 0);
            bobTransform = new TranslateTransform3D(0, 0, 0);

            characterGroup = new Model3DGroup();
            var rootTransforms = new Transform3DGroup();
            rootTransforms.Children.Add(bobTransform);
            rootTransforms.Children.Add(new RotateTransform3D(yawRotation));
            rootTransforms.Children.Add(new RotateTransform3D(pitchRotation));
            characterGroup.Transform = rootTransforms;

            var scene = new Model3DGroup();
            // Balanced studio lighting (warm amber key + violet rim + cool ambient fill)
            scene.Children.Add(new AmbientLight(MediaColor.FromRgb(176, 182, 202)));
            scene.Children.Add(new DirectionalLight(MediaColor.FromRgb(255, 232, 210), new Vector3D(-0.45, -0.55, -0.8)));
            scene.Children.Add(new DirectionalLight(MediaColor.FromRgb(145, 110, 245), new Vector3D(0.7, 0.2, 0.6)));
            scene.Children.Add(characterGroup);

            camera = new PerspectiveCamera
            {
                // WPF FieldOfView is HORIZONTAL; UpdateCameraFraming() computes exact Z for full head-to-toe fit
                Position = new Point3D(0, 2.2, 68),
                LookDirection = new Vector3D(0, -0.015, -1),
                UpDirection = new Vector3D(0, 1, 0),
                FieldOfView = 50
            };

            viewport = new Viewport3D
            {
                IsHitTestVisible = false,
                Camera = camera
            };
            RenderOptions.SetBitmapScalingMode(viewport, BitmapScalingMode.NearestNeighbor);
            viewport.Children.Add(new ModelVisual3D { Content = scene });

            Child = viewport;

            SizeChanged += (s, e) => UpdateCameraFraming();

            MouseLeftButtonDown += (s, e) =>
            {
                if (e.ClickCount == 2)
                {
                    SetTargetYawShortest(-22);
                    targetPitch = 6;
                    return;
                }
                isDragging = true;
                Cursor = Cursors.SizeAll;
                lastMouse = e.GetPosition(this);
                CaptureMouse();
            };
            MouseLeftButtonUp += (s, e) =>
            {
                isDragging = false;
                Cursor = Cursors.Hand;
                ReleaseMouseCapture();
            };
            LostMouseCapture += (s, e) =>
            {
                isDragging = false;
                Cursor = Cursors.Hand;
            };
            MouseMove += (s, e) =>
            {
                if (!isDragging) return;
                var pos = e.GetPosition(this);
                double dx = pos.X - lastMouse.X;
                double dy = pos.Y - lastMouse.Y;
                lastMouse = pos;
                targetYaw += dx * 0.85;
                targetPitch = Math.Max(-22, Math.Min(28, targetPitch + dy * 0.45));
            };

            Loaded += (s, e) =>
            {
                AttachHostWindow();
                UpdateCameraFraming();
                RefreshAnimationState();
            };
            Unloaded += (s, e) =>
            {
                DetachHostWindow();
                StopAnimation();
            };
            IsVisibleChanged += (s, e) =>
            {
                if (IsVisible) UpdateCameraFraming();
                RefreshAnimationState();
            };

            SetSkin(null, "classic", null);
        }

        private void UpdateCameraFraming()
        {
            double w = ActualWidth > 20 ? ActualWidth : 288.0;
            double h = ActualHeight > 20 ? ActualHeight : 178.0;
            double aspect = w / h;

            // Character spans Y = -14.0 (feet) to Y = +18.38 (hat top) -> height 32.38, center Y = +2.19
            // Target ~42.5 world units vertically so full head-to-toe character + glowing podium fit with clean headroom
            const double desiredVisibleHeight = 42.5;
            double desiredVisibleWidth = desiredVisibleHeight * aspect;
            double halfFovRad = (camera.FieldOfView * 0.5) * Math.PI / 180.0;
            double dist = (desiredVisibleWidth * 0.5) / Math.Tan(halfFovRad);
            dist = Math.Max(46.0, Math.Min(120.0, dist));

            camera.Position = new Point3D(0, 2.0, dist);
            camera.LookDirection = new Vector3D(0, -0.35 / dist, -1);
        }

        public void SetSkin(byte[] pngBytes, string model, byte[] capeBytes = null)
        {
            BitmapSource skin = null;
            if (pngBytes != null && pngBytes.Length > 32)
            {
                try
                {
                    var decoded = DecodeFrozenBitmap(pngBytes);
                    if (decoded != null && decoded.PixelWidth >= 64 && decoded.PixelHeight >= 32)
                        skin = decoded;
                }
                catch { skin = null; }
            }
            if (skin == null)
                skin = GetDefaultMajorCraftSkin();

            BitmapSource cape = null;
            if (capeBytes != null && capeBytes.Length > 32)
            {
                try
                {
                    var decodedCape = DecodeFrozenBitmap(capeBytes);
                    if (decodedCape != null && decodedCape.PixelWidth >= 64 && decodedCape.PixelHeight >= 32)
                        cape = decodedCape;
                }
                catch { cape = null; }
            }

            bool slim = string.Equals(model, "slim", StringComparison.OrdinalIgnoreCase);
            RebuildModel(skin, slim, cape);
        }

        private void AttachHostWindow()
        {
            var win = Window.GetWindow(this);
            if (ReferenceEquals(win, hostWindow)) return;
            DetachHostWindow();
            hostWindow = win;
            if (hostWindow != null) hostWindow.StateChanged += HostWindow_StateChanged;
        }

        private void DetachHostWindow()
        {
            if (hostWindow != null)
            {
                hostWindow.StateChanged -= HostWindow_StateChanged;
                hostWindow = null;
            }
        }

        private void HostWindow_StateChanged(object sender, EventArgs e) => RefreshAnimationState();

        public string CurrentPose => currentPose;

        private void SetTargetYawShortest(double desiredDegrees)
        {
            double delta = ((desiredDegrees - currentYaw) % 360.0 + 540.0) % 360.0 - 180.0;
            targetYaw = currentYaw + delta;
        }

        public void SetPose(string pose)
        {
            string norm = string.Equals(pose, "idle", StringComparison.OrdinalIgnoreCase)
                ? "idle"
                : (string.Equals(pose, "back", StringComparison.OrdinalIgnoreCase) ? "back" : "walk");
            currentPose = norm;
            if (norm == "back")
            {
                SetTargetYawShortest(158);
                targetPitch = 6;
            }
            else
            {
                SetTargetYawShortest(-22);
                targetPitch = 6;
            }
        }

        public void SetExternalPause(bool paused)
        {
            externallyPaused = paused;
            RefreshAnimationState();
        }

        private void RefreshAnimationState()
        {
            bool shouldRun = !externallyPaused && IsLoaded && IsVisible && (hostWindow == null || hostWindow.WindowState != WindowState.Minimized);
            if (shouldRun) StartAnimation();
            else StopAnimation();
        }

        private void StartAnimation()
        {
            if (animating) return;
            animating = true;
            frameClock.Restart();
            lastElapsedSec = 0;
            lastInactiveRenderSec = 0;
            CompositionTarget.Rendering += OnRenderFrame;
        }

        private void StopAnimation()
        {
            if (!animating) return;
            animating = false;
            frameClock.Stop();
            CompositionTarget.Rendering -= OnRenderFrame;
        }

        private void OnRenderFrame(object sender, EventArgs e)
        {
            if (!IsVisible || (hostWindow != null && hostWindow.WindowState == WindowState.Minimized))
            {
                StopAnimation();
                return;
            }
            double now = frameClock.Elapsed.TotalSeconds;
            if (hostWindow != null && !hostWindow.IsActive && !isDragging)
            {
                if (now - lastInactiveRenderSec < 0.12)
                    return;
                lastInactiveRenderSec = now;
            }
            double dt = Math.Max(0.001, Math.Min(0.05, now - lastElapsedSec));
            lastElapsedSec = now;

            // Framerate-independent animation (identical smoothness on 60Hz, 144Hz, 240Hz)
            animPhase += dt * (currentPose == "walk" ? 2.6 : 1.4);
            double lerp = 1.0 - Math.Exp(-dt * 9.5);

            if (!isDragging && currentPose == "walk")
            {
                targetYaw += dt * 9.0;
            }
            currentYaw += (targetYaw - currentYaw) * lerp;
            currentPitch += (targetPitch - currentPitch) * lerp;

            yawRotation.Angle = currentYaw;
            pitchRotation.Angle = currentPitch;
            if (currentPose == "idle" || currentPose == "back")
            {
                bobTransform.OffsetY = Math.Sin(animPhase) * 0.14;
                leftArmSwing.Angle = Math.Sin(animPhase * 0.7) * 1.6;
                rightArmSwing.Angle = -Math.Sin(animPhase * 0.7) * 1.6;
                leftLegSwing.Angle = 0;
                rightLegSwing.Angle = 0;
                headTurn.Angle = currentPose == "back" ? 0 : Math.Sin(animPhase * 0.5) * 3.0;
                capeTilt.Angle = 10.0 + Math.Sin(animPhase * 1.1) * 2.5;
            }
            else
            {
                bobTransform.OffsetY = Math.Sin(animPhase) * 0.28;
                double limb = Math.Sin(animPhase * 0.9) * 16.0;
                leftArmSwing.Angle = limb;
                rightArmSwing.Angle = -limb;
                leftLegSwing.Angle = -limb * 0.65;
                rightLegSwing.Angle = limb * 0.65;
                headTurn.Angle = Math.Sin(animPhase * 0.55) * 5.5;
                capeTilt.Angle = 13.5 + Math.Sin(animPhase * 1.35) * 4.5;
            }
        }

        private void RebuildModel(BitmapSource skin, bool slim, BitmapSource cape)
        {
            characterGroup.Children.Clear();
            bool modern64 = skin.PixelHeight >= skin.PixelWidth;
            int s = Math.Max(1, skin.PixelWidth / 64);

            // Build ONE crisp atlas material for the entire character (down from 72 separate textures/materials!)
            var skinMaterial = CreateAtlasMaterial(skin);
            byte[] skinPixels = ExtractBgraPixels(skin);

            // Coordinates: feet at Y = -14, head top at Y = +18 (centered around Y = +2)
            double armW = slim ? 3.0 : 4.0;
            double armCenterX = 4.0 + armW / 2.0;

            // HEAD (8x8x8) + HAT OVERLAY (8.75x8.75x8.75)
            var headGroup = new Model3DGroup { Transform = new RotateTransform3D(headTurn, 0, 10, 0) };
            AddPartBox(headGroup, skinMaterial, skin.PixelWidth, skin.PixelHeight, skinPixels, s, 0, 14, 0, 8, 8, 8, 0, 0, 8, 8, 8, false);
            AddPartBox(headGroup, skinMaterial, skin.PixelWidth, skin.PixelHeight, skinPixels, s, 0, 14, 0, 8.75, 8.75, 8.75, 32, 0, 8, 8, 8, true);
            characterGroup.Children.Add(headGroup);

            // TORSO (8x12x4) + JACKET OVERLAY
            AddPartBox(characterGroup, skinMaterial, skin.PixelWidth, skin.PixelHeight, skinPixels, s, 0, 4, 0, 8, 12, 4, 16, 16, 8, 12, 4, false);
            if (modern64)
                AddPartBox(characterGroup, skinMaterial, skin.PixelWidth, skin.PixelHeight, skinPixels, s, 0, 4, 0, 8.5, 12.5, 4.5, 16, 32, 8, 12, 4, true);

            // RIGHT ARM (viewer's left, X = -armCenterX)
            var rArmGroup = new Model3DGroup { Transform = new RotateTransform3D(rightArmSwing, -armCenterX, 9.5, 0) };
            AddPartBox(rArmGroup, skinMaterial, skin.PixelWidth, skin.PixelHeight, skinPixels, s, -armCenterX, 4, 0, armW, 12, 4, 40, 16, (int)armW, 12, 4, false);
            if (modern64)
                AddPartBox(rArmGroup, skinMaterial, skin.PixelWidth, skin.PixelHeight, skinPixels, s, -armCenterX, 4, 0, armW + 0.45, 12.45, 4.45, 40, 32, (int)armW, 12, 4, true);
            characterGroup.Children.Add(rArmGroup);

            // LEFT ARM (viewer's right, X = +armCenterX)
            var lArmGroup = new Model3DGroup { Transform = new RotateTransform3D(leftArmSwing, armCenterX, 9.5, 0) };
            int lArmU = modern64 ? 32 : 40;
            int lArmV = modern64 ? 48 : 16;
            AddPartBox(lArmGroup, skinMaterial, skin.PixelWidth, skin.PixelHeight, skinPixels, s, armCenterX, 4, 0, armW, 12, 4, lArmU, lArmV, (int)armW, 12, 4, false);
            if (modern64)
                AddPartBox(lArmGroup, skinMaterial, skin.PixelWidth, skin.PixelHeight, skinPixels, s, armCenterX, 4, 0, armW + 0.45, 12.45, 4.45, 48, 48, (int)armW, 12, 4, true);
            characterGroup.Children.Add(lArmGroup);

            // RIGHT LEG (X = -2)
            var rLegGroup = new Model3DGroup { Transform = new RotateTransform3D(rightLegSwing, -2, -2, 0) };
            AddPartBox(rLegGroup, skinMaterial, skin.PixelWidth, skin.PixelHeight, skinPixels, s, -2, -8, 0, 4, 12, 4, 0, 16, 4, 12, 4, false);
            if (modern64)
                AddPartBox(rLegGroup, skinMaterial, skin.PixelWidth, skin.PixelHeight, skinPixels, s, -2, -8, 0, 4.4, 12.4, 4.4, 0, 32, 4, 12, 4, true);
            characterGroup.Children.Add(rLegGroup);

            // LEFT LEG (X = +2)
            var lLegGroup = new Model3DGroup { Transform = new RotateTransform3D(leftLegSwing, 2, -2, 0) };
            int lLegU = modern64 ? 16 : 0;
            int lLegV = modern64 ? 48 : 16;
            AddPartBox(lLegGroup, skinMaterial, skin.PixelWidth, skin.PixelHeight, skinPixels, s, 2, -8, 0, 4, 12, 4, lLegU, lLegV, 4, 12, 4, false);
            if (modern64)
                AddPartBox(lLegGroup, skinMaterial, skin.PixelWidth, skin.PixelHeight, skinPixels, s, 2, -8, 0, 4.4, 12.4, 4.4, 0, 48, 4, 12, 4, true);
            characterGroup.Children.Add(lLegGroup);

            // OPTIONAL 3D CAPE (64x32 Minecraft cape sheet, single shared atlas material)
            if (cape != null && cape.PixelWidth >= 64 && cape.PixelHeight >= 32)
            {
                int cs = Math.Max(1, cape.PixelWidth / 64);
                var capeMaterial = CreateAtlasMaterial(cape);
                var capeGroup = new Model3DGroup();
                var capeTx = new Transform3DGroup();
                capeTx.Children.Add(new RotateTransform3D(new AxisAngleRotation3D(new Vector3D(0, 1, 0), 180), 0, 9.8, -2.75));
                capeTx.Children.Add(new RotateTransform3D(capeTilt, 0, 9.8, -2.75));
                capeGroup.Transform = capeTx;
                AddPartBox(capeGroup, capeMaterial, cape.PixelWidth, cape.PixelHeight, null, cs, 0, 1.8, -2.75, 10, 16, 1, 0, 0, 10, 16, 1, false);
                characterGroup.Children.Add(capeGroup);
            }
        }

        private static DiffuseMaterial CreateAtlasMaterial(BitmapSource sheet)
        {
            bool isHd = sheet.PixelWidth >= 256;
            int factor = isHd ? 1 : Math.Max(1, 256 / Math.Max(64, sheet.PixelWidth));
            BitmapSource prepared = factor > 1 ? UpscaleNearest(sheet, factor) : sheet;
            var brush = new ImageBrush(prepared)
            {
                Stretch = Stretch.Fill,
                TileMode = TileMode.None,
                ViewportUnits = BrushMappingMode.Absolute,
                Viewport = new Rect(0, 0, 1, 1)
            };
            RenderOptions.SetBitmapScalingMode(brush, isHd ? BitmapScalingMode.Fant : BitmapScalingMode.NearestNeighbor);
            brush.Freeze();
            var mat = new DiffuseMaterial(brush);
            mat.Freeze();
            return mat;
        }

        private static byte[] ExtractBgraPixels(BitmapSource bmp)
        {
            int stride = bmp.PixelWidth * 4;
            byte[] pixels = new byte[stride * bmp.PixelHeight];
            var conv = bmp.Format == PixelFormats.Bgra32 ? bmp : new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
            conv.CopyPixels(pixels, stride, 0);
            return pixels;
        }

        private static bool IsRegionFullyTransparent(byte[] pixels, int texW, int texH, int px, int py, int pw, int ph)
        {
            if (pixels == null) return false;
            int maxY = Math.Min(texH, py + ph);
            int maxX = Math.Min(texW, px + pw);
            for (int y = py; y < maxY; y++)
            {
                int row = y * texW * 4;
                for (int x = px; x < maxX; x++)
                {
                    if (pixels[row + x * 4 + 3] > 10) return false;
                }
            }
            return true;
        }

        private static void AddPartBox(
            Model3DGroup target,
            DiffuseMaterial material,
            int texW, int texH,
            byte[] bgraPixels,
            int scale,
            double cx, double cy, double cz,
            double w, double h, double d,
            int u, int v, int tw, int th, int td,
            bool isOverlay)
        {
            double hw = w / 2.0, hh = h / 2.0, hd = d / 2.0;
            var mesh = new MeshGeometry3D();

            // Front (+Z)
            AppendFace(mesh, texW, texH, bgraPixels, scale, u + td, v + td, tw, th, isOverlay,
                new Point3D(cx - hw, cy + hh, cz + hd),
                new Point3D(cx + hw, cy + hh, cz + hd),
                new Point3D(cx + hw, cy - hh, cz + hd),
                new Point3D(cx - hw, cy - hh, cz + hd));
            // Back (-Z)
            AppendFace(mesh, texW, texH, bgraPixels, scale, u + td + tw + td, v + td, tw, th, isOverlay,
                new Point3D(cx + hw, cy + hh, cz - hd),
                new Point3D(cx - hw, cy + hh, cz - hd),
                new Point3D(cx - hw, cy - hh, cz - hd),
                new Point3D(cx + hw, cy - hh, cz - hd));
            // Right (-X)
            AppendFace(mesh, texW, texH, bgraPixels, scale, u, v + td, td, th, isOverlay,
                new Point3D(cx - hw, cy + hh, cz - hd),
                new Point3D(cx - hw, cy + hh, cz + hd),
                new Point3D(cx - hw, cy - hh, cz + hd),
                new Point3D(cx - hw, cy - hh, cz - hd));
            // Left (+X)
            AppendFace(mesh, texW, texH, bgraPixels, scale, u + td + tw, v + td, td, th, isOverlay,
                new Point3D(cx + hw, cy + hh, cz + hd),
                new Point3D(cx + hw, cy + hh, cz - hd),
                new Point3D(cx + hw, cy - hh, cz - hd),
                new Point3D(cx + hw, cy - hh, cz + hd));
            // Top (+Y)
            AppendFace(mesh, texW, texH, bgraPixels, scale, u + td, v, tw, td, isOverlay,
                new Point3D(cx - hw, cy + hh, cz - hd),
                new Point3D(cx + hw, cy + hh, cz - hd),
                new Point3D(cx + hw, cy + hh, cz + hd),
                new Point3D(cx - hw, cy + hh, cz + hd));
            // Bottom (-Y)
            AppendFace(mesh, texW, texH, bgraPixels, scale, u + td + tw, v, tw, td, isOverlay,
                new Point3D(cx - hw, cy - hh, cz + hd),
                new Point3D(cx + hw, cy - hh, cz + hd),
                new Point3D(cx + hw, cy - hh, cz - hd),
                new Point3D(cx - hw, cy - hh, cz - hd));

            if (mesh.Positions.Count == 0) return;
            mesh.Freeze();
            var geo = new GeometryModel3D(mesh, material);
            if (isOverlay) geo.BackMaterial = material;
            geo.Freeze();
            target.Children.Add(geo);
        }

        private static void AppendFace(
            MeshGeometry3D mesh,
            int texW, int texH,
            byte[] bgraPixels,
            int scale,
            int u, int v, int tw, int th,
            bool isOverlay,
            Point3D tl, Point3D tr, Point3D br, Point3D bl)
        {
            int px = u * scale;
            int py = v * scale;
            int pw = tw * scale;
            int ph = th * scale;
            if (px < 0 || py < 0 || px + pw > texW || py + ph > texH) return;
            if (isOverlay && IsRegionFullyTransparent(bgraPixels, texW, texH, px, py, pw, ph)) return;

            double epsU = 0.015 / texW;
            double epsV = 0.015 / texH;
            double u0 = (double)px / texW + epsU;
            double v0 = (double)py / texH + epsV;
            double u1 = (double)(px + pw) / texW - epsU;
            double v1 = (double)(py + ph) / texH - epsV;

            int baseIdx = mesh.Positions.Count;
            mesh.Positions.Add(tl);
            mesh.Positions.Add(bl);
            mesh.Positions.Add(br);
            mesh.Positions.Add(tr);

            mesh.TextureCoordinates.Add(new System.Windows.Point(u0, v0));
            mesh.TextureCoordinates.Add(new System.Windows.Point(u0, v1));
            mesh.TextureCoordinates.Add(new System.Windows.Point(u1, v1));
            mesh.TextureCoordinates.Add(new System.Windows.Point(u1, v0));

            mesh.TriangleIndices.Add(baseIdx);
            mesh.TriangleIndices.Add(baseIdx + 1);
            mesh.TriangleIndices.Add(baseIdx + 2);
            mesh.TriangleIndices.Add(baseIdx);
            mesh.TriangleIndices.Add(baseIdx + 2);
            mesh.TriangleIndices.Add(baseIdx + 3);
        }

        private static BitmapSource UpscaleNearest(BitmapSource src, int factor)
        {
            int sw = src.PixelWidth;
            int sh = src.PixelHeight;
            int dw = sw * factor;
            int dh = sh * factor;
            var conv = src.Format == PixelFormats.Bgra32 ? src : new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
            byte[] sp = new byte[sw * 4 * sh];
            conv.CopyPixels(sp, sw * 4, 0);
            byte[] dp = new byte[dw * 4 * dh];

            for (int y = 0; y < sh; y++)
            {
                for (int x = 0; x < sw; x++)
                {
                    int si = (y * sw + x) * 4;
                    byte b = sp[si], g = sp[si + 1], r = sp[si + 2], a = sp[si + 3];
                    for (int dy = 0; dy < factor; dy++)
                    {
                        int row = (y * factor + dy) * dw;
                        for (int dx = 0; dx < factor; dx++)
                        {
                            int di = (row + x * factor + dx) * 4;
                            dp[di] = b;
                            dp[di + 1] = g;
                            dp[di + 2] = r;
                            dp[di + 3] = a;
                        }
                    }
                }
            }
            var wb = BitmapSource.Create(dw, dh, 96, 96, PixelFormats.Bgra32, null, dp, dw * 4);
            wb.Freeze();
            return wb;
        }

        private static BitmapSource DecodeFrozenBitmap(byte[] pngBytes)
        {
            using (var ms = new MemoryStream(pngBytes))
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.StreamSource = ms;
                bi.EndInit();
                bi.Freeze();
                return bi;
            }
        }

        private static BitmapSource GetDefaultMajorCraftSkin()
        {
            if (cachedDefaultSkin == null)
                cachedDefaultSkin = CreateDefaultMajorCraftSkin();
            return cachedDefaultSkin;
        }

        private static BitmapSource CreateDefaultMajorCraftSkin()
        {
            using (var bmp = new Bitmap(64, 64, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(System.Drawing.Color.Transparent);
                using (var skin = new SolidBrush(System.Drawing.Color.FromArgb(255, 226, 178, 139)))
                using (var navy = new SolidBrush(System.Drawing.Color.FromArgb(255, 24, 36, 66)))
                using (var navyDark = new SolidBrush(System.Drawing.Color.FromArgb(255, 15, 23, 42)))
                using (var crimson = new SolidBrush(System.Drawing.Color.FromArgb(255, 200, 30, 43)))
                using (var gold = new SolidBrush(System.Drawing.Color.FromArgb(255, 250, 204, 21)))
                using (var orange = new SolidBrush(System.Drawing.Color.FromArgb(255, 255, 107, 43)))
                using (var eyeW = new SolidBrush(System.Drawing.Color.White))
                using (var eyeB = new SolidBrush(System.Drawing.Color.FromArgb(255, 65, 38, 22)))
                using (var mouth = new SolidBrush(System.Drawing.Color.FromArgb(255, 156, 90, 68)))
                {
                    // Head base
                    g.FillRectangle(skin, 0, 8, 32, 8);
                    g.FillRectangle(navy, 8, 0, 8, 8);
                    g.FillRectangle(skin, 16, 0, 8, 8);
                    // Officer cap around top of head
                    g.FillRectangle(navy, 0, 8, 32, 2);
                    g.FillRectangle(crimson, 0, 10, 32, 1);
                    g.FillRectangle(gold, 11, 8, 2, 2);
                    g.FillRectangle(navyDark, 8, 11, 8, 1);
                    // Eyes & mouth on front face (8,8..16,16)
                    g.FillRectangle(eyeW, 9, 12, 1, 1);
                    g.FillRectangle(eyeB, 10, 12, 1, 1);
                    g.FillRectangle(eyeB, 13, 12, 1, 1);
                    g.FillRectangle(eyeW, 14, 12, 1, 1);
                    g.FillRectangle(mouth, 11, 14, 2, 1);

                    // Torso (16,16..40,32)
                    g.FillRectangle(navy, 16, 16, 24, 16);
                    g.FillRectangle(orange, 20, 20, 8, 2);
                    g.FillRectangle(gold, 23, 23, 2, 7);
                    g.FillRectangle(navyDark, 20, 29, 8, 3);

                    // Arms (right 40,16 + left 32,48)
                    g.FillRectangle(navy, 40, 16, 16, 16);
                    g.FillRectangle(skin, 40, 29, 16, 3);
                    g.FillRectangle(orange, 40, 20, 16, 1);
                    g.FillRectangle(navy, 32, 48, 16, 16);
                    g.FillRectangle(skin, 32, 61, 16, 3);
                    g.FillRectangle(orange, 32, 52, 16, 1);

                    // Legs (right 0,16 + left 16,48)
                    g.FillRectangle(navyDark, 0, 16, 16, 16);
                    g.FillRectangle(navyDark, 16, 48, 16, 16);
                }

                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, ImageFormat.Png);
                    return DecodeFrozenBitmap(ms.ToArray());
                }
            }
        }
    }
}
