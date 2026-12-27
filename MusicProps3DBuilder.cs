using System;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using WpfColor = System.Windows.Media.Color;

namespace HakimiPet;

/// <summary>
/// 纯原生 WPF 3D 音乐道具构建器（零外部依赖）：
/// 1. 发光星空头戴耳机（绑定头骨矩阵 HeadBoneMatrix3D，跨越双耳零穿模）
/// 2. 赛博霓虹墨镜（绑定头骨矩阵，入场丝滑下滑戴上演出感）
/// 3. 迷你双转盘 DJ 打碟台（旋转黑胶 + 7 段实时发光 EQ 频谱柱 + 2×4 RGB 打击垫）
/// </summary>
public sealed class MusicProps3D
{
    public Model3DGroup HeadPropsGroup { get; }
    public MatrixTransform3D HeadBoneTransform { get; }

    public Model3DGroup HeadphonesGroup { get; }
    public Model3DGroup SunglassesGroup { get; }

    public Model3DGroup DjDeckGroup { get; }
    public TranslateTransform3D DjDeckTranslate { get; }

    private readonly SolidColorBrush _hpGlowEmissive;
    private readonly SolidColorBrush _sgFrameEmissive;
    private readonly ScaleTransform3D _hpScale;
    private readonly ScaleTransform3D _sgScale;
    private readonly TranslateTransform3D _sgDrop;

    private readonly AxisAngleRotation3D _leftPlatterRot;
    private readonly AxisAngleRotation3D _rightPlatterRot;
    private readonly ScaleTransform3D[] _eqBarScales = new ScaleTransform3D[7];
    private readonly SolidColorBrush[] _eqBarEmissives = new SolidColorBrush[7];
    private readonly SolidColorBrush[] _padEmissives = new SolidColorBrush[8];
    private readonly SolidColorBrush _deckEdgeEmissive;

    private double _hpVisibleLerp;
    private double _sgVisibleLerp;
    private double _platterAngle;
    private double _scratchTime;
    private double _padCooldown;
    private readonly Random _rng = new();

    private static readonly WpfColor[] EqPalette =
    [
        WpfColor.FromRgb(45, 240, 232),   // 霓虹青
        WpfColor.FromRgb(70, 200, 255),   // 冰蓝
        WpfColor.FromRgb(115, 165, 255),  // 星蓝
        WpfColor.FromRgb(165, 130, 255),  // 极光紫
        WpfColor.FromRgb(215, 118, 255),  // 电光紫
        WpfColor.FromRgb(255, 118, 210),  // 樱花粉
        WpfColor.FromRgb(255, 150, 185),  // 霓虹粉
    ];

    public MusicProps3D()
    {
        // ==================== 1. 头骨绑定根组 ====================
        HeadPropsGroup = new Model3DGroup();
        HeadBoneTransform = new MatrixTransform3D(Matrix3D.Identity);
        HeadPropsGroup.Transform = HeadBoneTransform;

        // ==================== 1A. 发光星空头戴耳机 ====================
        HeadphonesGroup = new Model3DGroup();
        _hpScale = new ScaleTransform3D(0, 0, 0, 0, 0.87, 0.058);
        HeadphonesGroup.Transform = _hpScale;

        var hpBodyMat = MakeMat(WpfColor.FromRgb(36, 41, 74), WpfColor.FromRgb(10, 12, 26));
        var hpCushionMat = MakeMat(WpfColor.FromRgb(26, 29, 50), WpfColor.FromRgb(6, 7, 14));
        var hpSilverMat = MakeMat(WpfColor.FromRgb(210, 218, 238), WpfColor.FromRgb(26, 30, 48));
        _hpGlowEmissive = new SolidColorBrush(WpfColor.FromRgb(90, 205, 255));
        var hpGlowMat = MakeDynamicMat(WpfColor.FromRgb(125, 215, 255), _hpGlowEmissive);

        // 基于实测 HeadBone(5) AABB：X∈[-0.121,0.113], Y∈[0.796,1.000], Z∈[-0.015,0.145]
        const double earY = 0.852;
        const double earZ = 0.058;
        const double earX = 0.122;

        BuildEarCup(HeadphonesGroup, -earX, earY, earZ, outwardSign: -1, hpCushionMat, hpBodyMat, hpSilverMat, hpGlowMat);
        BuildEarCup(HeadphonesGroup, +earX, earY, earZ, outwardSign: +1, hpCushionMat, hpBodyMat, hpSilverMat, hpGlowMat);

        // 14 段光滑拱形头梁：从左耳罩跨过头顶（Y=0.968）到右耳罩，巧妙从猫耳之间穿过
        const int archSegs = 14;
        const double archRx = 0.122;
        const double archRy = 0.118;
        for (int i = 0; i < archSegs; i++)
        {
            double a0 = Math.PI * i / archSegs;
            double a1 = Math.PI * (i + 1) / archSegs;
            double am = (a0 + a1) * 0.5;
            double x = Math.Cos(am) * archRx;
            double y = earY + Math.Sin(am) * archRy;
            double dx = (Math.Cos(a1) - Math.Cos(a0)) * archRx;
            double dy = (Math.Sin(a1) - Math.Sin(a0)) * archRy;
            double segLen = Math.Sqrt(dx * dx + dy * dy) + 0.008;
            double tiltDeg = Math.Atan2(dy, dx) * 180.0 / Math.PI;

            var segGrp = new Model3DGroup();
            AddBox(segGrp, 0, 0, 0, segLen, 0.016, 0.026, hpBodyMat);
            // 头梁外侧细发光饰带
            AddBox(segGrp, 0, 0.009, 0, segLen * 0.96, 0.004, 0.012, hpGlowMat);
            var xf = new Transform3DGroup();
            xf.Children.Add(new RotateTransform3D(new AxisAngleRotation3D(new Vector3D(0, 0, 1), tiltDeg)));
            xf.Children.Add(new TranslateTransform3D(x, y, earZ));
            segGrp.Transform = xf;
            HeadphonesGroup.Children.Add(segGrp);
        }
        HeadPropsGroup.Children.Add(HeadphonesGroup);

        // ==================== 1B. 赛博霓虹墨镜 ====================
        SunglassesGroup = new Model3DGroup();
        _sgScale = new ScaleTransform3D(0, 0, 0, 0, 0.854, 0.143);
        _sgDrop = new TranslateTransform3D(0, 0.08, 0);
        var sgXf = new Transform3DGroup();
        sgXf.Children.Add(_sgScale);
        sgXf.Children.Add(_sgDrop);
        SunglassesGroup.Transform = sgXf;

        _sgFrameEmissive = new SolidColorBrush(WpfColor.FromRgb(75, 225, 255));
        var sgFrameMat = MakeDynamicMat(WpfColor.FromRgb(120, 232, 255), _sgFrameEmissive);
        var sgLensMat = MakeMat(WpfColor.FromArgb(228, 22, 16, 46), WpfColor.FromRgb(22, 10, 48));
        var sgHighlightMat = MakeMat(WpfColor.FromArgb(190, 220, 240, 255), WpfColor.FromRgb(110, 185, 255));
        var sgTempleMat = MakeMat(WpfColor.FromRgb(32, 36, 66), WpfColor.FromRgb(24, 52, 86));

        // 对齐双眼坐标 EYE_R=(-0.0315, 0.8535), EYE_L=(+0.0308, 0.8535), 前脸 Z≈0.130
        const double sgY = 0.854;
        const double sgZ = 0.146;
        // 棱角双镜片 + 霓虹发光外框
        foreach (double side in new[] { -1.0, 1.0 })
        {
            double cx = side * 0.034;
            // 发光边框（微大于镜片）
            AddBox(SunglassesGroup, cx, sgY, sgZ - 0.001, 0.056, 0.031, 0.005, sgFrameMat);
            // 深色镜片主体
            AddBox(SunglassesGroup, cx, sgY, sgZ + 0.0015, 0.049, 0.025, 0.003, sgLensMat);
            // 赛博斜向高光条
            var hiGrp = new Model3DGroup();
            AddBox(hiGrp, 0, 0, 0, 0.007, 0.022, 0.0015, sgHighlightMat);
            var hiXf = new Transform3DGroup();
            hiXf.Children.Add(new RotateTransform3D(new AxisAngleRotation3D(new Vector3D(0, 0, 1), -28.0)));
            hiXf.Children.Add(new TranslateTransform3D(cx - 0.009, sgY + 0.001, sgZ + 0.0036));
            hiGrp.Transform = hiXf;
            SunglassesGroup.Children.Add(hiGrp);

            // 两侧镜腿：从外框向耳侧后方延伸
            double tx0 = side * 0.062;
            double tz0 = sgZ - 0.002;
            double tx1 = side * 0.106;
            double tz1 = 0.066;
            double tdx = tx1 - tx0;
            double tdz = tz1 - tz0;
            double tlen = Math.Sqrt(tdx * tdx + tdz * tdz);
            double yaw = Math.Atan2(tdx, -tdz) * 180.0 / Math.PI;
            var templeGrp = new Model3DGroup();
            AddBox(templeGrp, 0, 0, 0, 0.005, 0.007, tlen, sgTempleMat);
            var tXf = new Transform3DGroup();
            tXf.Children.Add(new RotateTransform3D(new AxisAngleRotation3D(new Vector3D(0, 1, 0), -yaw)));
            tXf.Children.Add(new TranslateTransform3D((tx0 + tx1) * 0.5, sgY + 0.006, (tz0 + tz1) * 0.5));
            templeGrp.Transform = tXf;
            SunglassesGroup.Children.Add(templeGrp);
        }
        // 中央鼻梁发光桥 + 上眉连杆
        AddBox(SunglassesGroup, 0, sgY + 0.006, sgZ + 0.001, 0.022, 0.007, 0.005, sgFrameMat);
        AddBox(SunglassesGroup, 0, sgY + 0.014, sgZ + 0.001, 0.124, 0.005, 0.005, sgFrameMat);
        HeadPropsGroup.Children.Add(SunglassesGroup);

        // ==================== 2. 独立舞台：迷你发光双转盘 DJ 打碟台 ====================
        DjDeckGroup = new Model3DGroup();
        DjDeckTranslate = new TranslateTransform3D(0, -0.78, 0);
        DjDeckGroup.Transform = DjDeckTranslate;

        var deckBodyMat = MakeMat(WpfColor.FromRgb(20, 22, 42), WpfColor.FromRgb(6, 7, 16));
        var deckTopMat = MakeMat(WpfColor.FromRgb(30, 34, 62), WpfColor.FromRgb(12, 14, 28));
        _deckEdgeEmissive = new SolidColorBrush(WpfColor.FromRgb(85, 220, 255));
        var deckEdgeMat = MakeDynamicMat(WpfColor.FromRgb(125, 230, 255), _deckEdgeEmissive);
        var silverMat = MakeMat(WpfColor.FromRgb(208, 216, 236), WpfColor.FromRgb(24, 28, 42));
        var vinylMat = MakeMat(WpfColor.FromRgb(18, 19, 30), WpfColor.FromRgb(5, 6, 12));
        var cyanMarkerMat = MakeMat(WpfColor.FromRgb(60, 245, 235), WpfColor.FromRgb(45, 220, 210));
        var pinkMarkerMat = MakeMat(WpfColor.FromRgb(255, 110, 215), WpfColor.FromRgb(220, 70, 180));
        var purpleHubMat = MakeMat(WpfColor.FromRgb(190, 140, 255), WpfColor.FromRgb(110, 70, 185));

        // 零穿模台面（对齐 WorkDesk3D：顶面 Y≈0.272，挡板遮住腿部）
        AddBox(DjDeckGroup, 0, 0.258, 0.305, 0.72, 0.028, 0.28, deckTopMat);
        // 前缘霓虹呼吸灯条
        AddBox(DjDeckGroup, 0, 0.258, 0.448, 0.72, 0.014, 0.010, deckEdgeMat);
        // 左右两侧竖向装饰光柱
        AddBox(DjDeckGroup, -0.355, 0.258, 0.305, 0.012, 0.032, 0.286, deckEdgeMat);
        AddBox(DjDeckGroup, +0.355, 0.258, 0.305, 0.012, 0.032, 0.286, deckEdgeMat);
        // 桌下挡板（自然遮挡双腿）
        AddBox(DjDeckGroup, 0, -0.055, 0.395, 0.68, 0.60, 0.09, deckBodyMat);
        // 前板霓虹音浪横条
        AddBox(DjDeckGroup, 0, 0.145, 0.443, 0.56, 0.010, 0.008, deckEdgeMat);

        // 左右双黑胶打碟转盘（绕 Y 轴自转）
        _leftPlatterRot = new AxisAngleRotation3D(new Vector3D(0, 1, 0), 0);
        _rightPlatterRot = new AxisAngleRotation3D(new Vector3D(0, 1, 0), 0);
        BuildPlatter(DjDeckGroup, -0.205, 0.272, 0.300, _leftPlatterRot, silverMat, vinylMat, cyanMarkerMat, purpleHubMat);
        BuildPlatter(DjDeckGroup, +0.205, 0.272, 0.300, _rightPlatterRot, silverMat, vinylMat, pinkMarkerMat, purpleHubMat);

        // 中央混音器推子面板
        AddBox(DjDeckGroup, 0, 0.275, 0.300, 0.165, 0.008, 0.20, deckBodyMat);
        for (int f = -1; f <= 1; f++)
        {
            double fx = f * 0.032;
            AddBox(DjDeckGroup, fx, 0.280, 0.268, 0.005, 0.004, 0.056, silverMat);
            AddBox(DjDeckGroup, fx, 0.284, 0.262 + f * 0.010, 0.016, 0.009, 0.010, f == 0 ? purpleHubMat : cyanMarkerMat);
        }

        // 2×4 RGB 打击垫（面向观众的前景台面）
        for (int row = 0; row < 2; row++)
        {
            for (int col = 0; col < 4; col++)
            {
                int idx = row * 4 + col;
                double px = -0.054 + col * 0.036;
                double pz = 0.335 + row * 0.034;
                var padColor = EqPalette[(idx * 2) % EqPalette.Length];
                var emBrush = new SolidColorBrush(ScaleColor(padColor, 0.28));
                _padEmissives[idx] = emBrush;
                var padMat = MakeDynamicMat(ScaleColor(padColor, 0.65), emBrush);
                AddBox(DjDeckGroup, px, 0.281, pz, 0.028, 0.007, 0.026, padMat);
            }
        }

        // 7 段实时 3D 发光 EQ 频谱柱（矗立在台面后中央，正面朝向用户超级吸睛）
        AddBox(DjDeckGroup, 0, 0.288, 0.212, 0.186, 0.030, 0.022, deckBodyMat);
        for (int i = 0; i < 7; i++)
        {
            double bx = -0.072 + i * 0.024;
            var barColor = EqPalette[i];
            var emBrush = new SolidColorBrush(ScaleColor(barColor, 0.68));
            _eqBarEmissives[i] = emBrush;
            var barMat = MakeDynamicMat(barColor, emBrush);

            var barGrp = new Model3DGroup();
            AddBox(barGrp, 0, 0.045, 0, 0.015, 0.090, 0.014, barMat);
            var barScale = new ScaleTransform3D(1, 0.18, 1, 0, 0, 0);
            _eqBarScales[i] = barScale;
            var barXf = new Transform3DGroup();
            barXf.Children.Add(barScale);
            barXf.Children.Add(new TranslateTransform3D(bx, 0.296, 0.212));
            barGrp.Transform = barXf;
            DjDeckGroup.Children.Add(barGrp);
        }
    }

    public void UpdateHeadTransform(Matrix3D headBoneMatrix)
    {
        HeadBoneTransform.Matrix = headBoneMatrix;
    }

    public void SetDeckProgress(double t)
    {
        double clamped = Math.Clamp(t, 0.0, 1.0);
        DjDeckTranslate.OffsetY = (clamped - 1.0) * 0.78;
    }

    public void UpdateAudioVisuals(
        double dt,
        bool showHeadphones,
        bool showSunglasses,
        float[] bands7,
        double beatPulse,
        double energy,
        bool isPlaying)
    {
        // 平滑展开/收起耳机
        double hpTarget = showHeadphones ? 1.0 : 0.0;
        _hpVisibleLerp += (hpTarget - _hpVisibleLerp) * Math.Min(1.0, dt * 10.0);
        double hpS = _hpVisibleLerp < 0.01 ? 0.0 : _hpVisibleLerp;
        _hpScale.ScaleX = hpS;
        _hpScale.ScaleY = hpS;
        _hpScale.ScaleZ = hpS;

        // 耳机灯环呼吸亮度
        double hpGlow = 0.42 + Math.Clamp(energy * 0.8 + beatPulse * 0.5, 0.0, 0.9);
        _hpGlowEmissive.Color = BlendColor(
            WpfColor.FromRgb(75, 195, 255),
            WpfColor.FromRgb(255, 125, 225),
            Math.Clamp(beatPulse, 0.0, 1.0),
            hpGlow);

        // 平滑下滑戴上/收起赛博墨镜
        double sgTarget = showSunglasses ? 1.0 : 0.0;
        _sgVisibleLerp += (sgTarget - _sgVisibleLerp) * Math.Min(1.0, dt * 9.0);
        double sgS = _sgVisibleLerp < 0.01 ? 0.0 : Math.Min(1.0, _sgVisibleLerp * 1.15);
        _sgScale.ScaleX = sgS;
        _sgScale.ScaleY = sgS;
        _sgScale.ScaleZ = sgS;
        _sgDrop.OffsetY = (1.0 - _sgVisibleLerp) * 0.085;

        double sgGlow = 0.48 + Math.Clamp(beatPulse * 0.52, 0.0, 0.7);
        _sgFrameEmissive.Color = BlendColor(
            WpfColor.FromRgb(55, 235, 255),
            WpfColor.FromRgb(245, 115, 255),
            Math.Clamp(beatPulse * 0.85, 0.0, 1.0),
            sgGlow);

        // 转盘旋转：右盘顺滑自转，左盘叠加真实搓盘往复回拉（Scratch）配合右手动作！
        if (isPlaying)
        {
            double rpmDeg = 95.0 + Math.Clamp(energy, 0.0, 1.0) * 190.0 + beatPulse * 85.0;
            _platterAngle = (_platterAngle + rpmDeg * dt) % 360.0;
            _scratchTime += dt;
            double scratchOsc = Math.Sin(_scratchTime * 12.5) * 42.0 * Math.Clamp(0.45 + beatPulse * 0.65, 0.0, 1.0)
                + Math.Sin(_scratchTime * 4.2) * 28.0;
            _leftPlatterRot.Angle = _platterAngle * 0.35 + scratchOsc;
            _rightPlatterRot.Angle = -_platterAngle * 0.92;
        }

        // 打碟台前缘灯条
        _deckEdgeEmissive.Color = BlendColor(
            WpfColor.FromRgb(65, 225, 255),
            WpfColor.FromRgb(255, 115, 220),
            Math.Clamp(beatPulse * 0.9, 0.0, 1.0),
            0.45 + Math.Clamp(energy * 0.65 + beatPulse * 0.35, 0.0, 0.8));

        // 7 段 3D EQ 频谱柱
        for (int i = 0; i < 7; i++)
        {
            float v = (bands7 != null && i < bands7.Length) ? Math.Clamp(bands7[i], 0.0f, 1.0f) : 0.08f;
            double targetH = 0.14 + v * 1.65;
            double curH = _eqBarScales[i].ScaleY;
            double nextH = targetH > curH
                ? curH + (targetH - curH) * Math.Min(1.0, dt * 26.0)
                : curH + (targetH - curH) * Math.Min(1.0, dt * 8.5);
            _eqBarScales[i].ScaleY = nextH;
            _eqBarEmissives[i].Color = ScaleColor(EqPalette[i], 0.35 + v * 0.85);
        }

        // 2×4 RGB 打击垫鼓点闪烁
        _padCooldown = Math.Max(0, _padCooldown - dt);
        if (beatPulse > 0.62 && _padCooldown <= 0)
        {
            _padCooldown = 0.16;
            int litA = _rng.Next(8);
            int litB = (litA + 1 + _rng.Next(3)) % 8;
            _padEmissives[litA].Color = ScaleColor(EqPalette[litA % EqPalette.Length], 1.15);
            _padEmissives[litB].Color = ScaleColor(EqPalette[litB % EqPalette.Length], 1.05);
        }
        for (int i = 0; i < 8; i++)
        {
            var target = ScaleColor(EqPalette[(i * 2) % EqPalette.Length], isPlaying ? 0.28 : 0.12);
            var cur = _padEmissives[i].Color;
            double k = Math.Min(1.0, dt * 7.0);
            _padEmissives[i].Color = WpfColor.FromRgb(
                (byte)Math.Clamp(cur.R + (target.R - cur.R) * k, 0, 255),
                (byte)Math.Clamp(cur.G + (target.G - cur.G) * k, 0, 255),
                (byte)Math.Clamp(cur.B + (target.B - cur.B) * k, 0, 255));
        }
    }

    private static void BuildEarCup(
        Model3DGroup parent,
        double cx, double cy, double cz,
        double outwardSign,
        Material cushionMat,
        Material shellMat,
        Material silverMat,
        Material glowMat)
    {
        // 内层耳垫（贴脸侧）
        AddCylinderX(parent, cx - outwardSign * 0.012, cx + outwardSign * 0.004, cy, cz, 0.044, 18, cushionMat);
        // 银色衔接环
        AddCylinderX(parent, cx + outwardSign * 0.004, cx + outwardSign * 0.010, cy, cz, 0.046, 18, silverMat);
        // 外耳罩主体
        AddCylinderX(parent, cx + outwardSign * 0.010, cx + outwardSign * 0.028, cy, cz, 0.041, 18, shellMat);
        // 发光霓虹光环
        AddCylinderX(parent, cx + outwardSign * 0.028, cx + outwardSign * 0.034, cy, cz, 0.034, 18, glowMat);
        // 中心深色盖板
        AddCylinderX(parent, cx + outwardSign * 0.034, cx + outwardSign * 0.037, cy, cz, 0.022, 16, shellMat);
        // 外侧四角星发光徽章
        AddDiamondYZ(parent, cx + outwardSign * 0.0385, cy, cz, 0.012, 0.016, glowMat);
        AddDiamondYZ(parent, cx + outwardSign * 0.0390, cy, cz, 0.016, 0.010, glowMat);
    }

    private static void BuildPlatter(
        Model3DGroup parent,
        double cx, double topY, double cz,
        AxisAngleRotation3D rot,
        Material silverMat,
        Material vinylMat,
        Material markerMat,
        Material hubMat)
    {
        var grp = new Model3DGroup();
        AddCylinderY(grp, 0, 0.0, 0, 0.103, 0.009, 24, silverMat);
        AddCylinderY(grp, 0, 0.009, 0, 0.095, 0.004, 24, vinylMat);
        // 发光转速指针条（旋转时肉眼可见搓盘感！）
        AddBox(grp, 0.052, 0.0145, 0, 0.068, 0.003, 0.011, markerMat);
        AddCylinderY(grp, 0, 0.013, 0, 0.026, 0.005, 16, hubMat);

        var xf = new Transform3DGroup();
        xf.Children.Add(new RotateTransform3D(rot));
        xf.Children.Add(new TranslateTransform3D(cx, topY, cz));
        grp.Transform = xf;
        parent.Children.Add(grp);
    }

    private static MaterialGroup MakeMat(WpfColor diffuse, WpfColor emissive)
    {
        var grp = new MaterialGroup();
        grp.Children.Add(new DiffuseMaterial(new SolidColorBrush(diffuse)));
        grp.Children.Add(new EmissiveMaterial(new SolidColorBrush(emissive)));
        grp.Freeze();
        return grp;
    }

    private static MaterialGroup MakeDynamicMat(WpfColor diffuse, SolidColorBrush emissiveBrush)
    {
        var grp = new MaterialGroup();
        grp.Children.Add(new DiffuseMaterial(new SolidColorBrush(diffuse)));
        grp.Children.Add(new EmissiveMaterial(emissiveBrush));
        return grp;
    }

    private static WpfColor ScaleColor(WpfColor c, double factor) => WpfColor.FromRgb(
        (byte)Math.Clamp(c.R * factor, 0, 255),
        (byte)Math.Clamp(c.G * factor, 0, 255),
        (byte)Math.Clamp(c.B * factor, 0, 255));

    private static WpfColor BlendColor(WpfColor a, WpfColor b, double t, double brightness)
    {
        double k = Math.Clamp(t, 0.0, 1.0);
        return WpfColor.FromRgb(
            (byte)Math.Clamp((a.R + (b.R - a.R) * k) * brightness, 0, 255),
            (byte)Math.Clamp((a.G + (b.G - a.G) * k) * brightness, 0, 255),
            (byte)Math.Clamp((a.B + (b.B - a.B) * k) * brightness, 0, 255));
    }

    private static void AddBox(Model3DGroup parent, double centerX, double centerY, double centerZ, double sizeX, double sizeY, double sizeZ, Material mat)
    {
        double hx = sizeX * 0.5, hy = sizeY * 0.5, hz = sizeZ * 0.5;
        double x0 = centerX - hx, x1 = centerX + hx;
        double y0 = centerY - hy, y1 = centerY + hy;
        double z0 = centerZ - hz, z1 = centerZ + hz;

        var mesh = new MeshGeometry3D();
        AddQuad(mesh, (x0, y0, z1), (x1, y0, z1), (x1, y1, z1), (x0, y1, z1));
        AddQuad(mesh, (x1, y0, z0), (x0, y0, z0), (x0, y1, z0), (x1, y1, z0));
        AddQuad(mesh, (x0, y1, z1), (x1, y1, z1), (x1, y1, z0), (x0, y1, z0));
        AddQuad(mesh, (x0, y0, z0), (x1, y0, z0), (x1, y0, z1), (x0, y0, z1));
        AddQuad(mesh, (x1, y0, z1), (x1, y0, z0), (x1, y1, z0), (x1, y1, z1));
        AddQuad(mesh, (x0, y0, z0), (x0, y0, z1), (x0, y1, z1), (x0, y1, z0));
        mesh.Freeze();

        parent.Children.Add(new GeometryModel3D(mesh, mat) { BackMaterial = mat });
    }

    private static void AddDiamondYZ(Model3DGroup parent, double x, double cy, double cz, double radiusZ, double radiusY, Material mat)
    {
        var mesh = new MeshGeometry3D();
        mesh.Positions.Add(new Point3D(x, cy + radiusY, cz));
        mesh.Positions.Add(new Point3D(x, cy, cz - radiusZ));
        mesh.Positions.Add(new Point3D(x, cy - radiusY, cz));
        mesh.Positions.Add(new Point3D(x, cy, cz + radiusZ));
        mesh.TriangleIndices.Add(0); mesh.TriangleIndices.Add(1); mesh.TriangleIndices.Add(2);
        mesh.TriangleIndices.Add(0); mesh.TriangleIndices.Add(2); mesh.TriangleIndices.Add(3);
        mesh.Freeze();

        parent.Children.Add(new GeometryModel3D(mesh, mat) { BackMaterial = mat });
    }

    private static void AddCylinderY(Model3DGroup parent, double cx, double bottomY, double cz, double radius, double height, int segments, Material mat)
    {
        var mesh = new MeshGeometry3D();
        double topY = bottomY + height;
        int topCenterIdx = segments * 2;
        int botCenterIdx = topCenterIdx + 1;
        for (int i = 0; i < segments; i++)
        {
            double a = (i / (double)segments) * Math.PI * 2.0;
            double px = cx + Math.Cos(a) * radius;
            double pz = cz + Math.Sin(a) * radius;
            mesh.Positions.Add(new Point3D(px, bottomY, pz));
            mesh.Positions.Add(new Point3D(px, topY, pz));
        }
        mesh.Positions.Add(new Point3D(cx, topY, cz));
        mesh.Positions.Add(new Point3D(cx, bottomY, cz));

        for (int i = 0; i < segments; i++)
        {
            int next = (i + 1) % segments;
            int b0 = i * 2, t0 = b0 + 1;
            int b1 = next * 2, t1 = b1 + 1;
            mesh.TriangleIndices.Add(b0); mesh.TriangleIndices.Add(b1); mesh.TriangleIndices.Add(t1);
            mesh.TriangleIndices.Add(b0); mesh.TriangleIndices.Add(t1); mesh.TriangleIndices.Add(t0);
            mesh.TriangleIndices.Add(topCenterIdx); mesh.TriangleIndices.Add(t1); mesh.TriangleIndices.Add(t0);
            mesh.TriangleIndices.Add(botCenterIdx); mesh.TriangleIndices.Add(b0); mesh.TriangleIndices.Add(b1);
        }
        mesh.Freeze();
        parent.Children.Add(new GeometryModel3D(mesh, mat) { BackMaterial = mat });
    }

    private static void AddCylinderX(Model3DGroup parent, double x0, double x1, double cy, double cz, double radius, int segments, Material mat)
    {
        var mesh = new MeshGeometry3D();
        int c0Idx = segments * 2;
        int c1Idx = c0Idx + 1;
        for (int i = 0; i < segments; i++)
        {
            double a = (i / (double)segments) * Math.PI * 2.0;
            double py = cy + Math.Cos(a) * radius;
            double pz = cz + Math.Sin(a) * radius;
            mesh.Positions.Add(new Point3D(x0, py, pz));
            mesh.Positions.Add(new Point3D(x1, py, pz));
        }
        mesh.Positions.Add(new Point3D(x0, cy, cz));
        mesh.Positions.Add(new Point3D(x1, cy, cz));

        for (int i = 0; i < segments; i++)
        {
            int next = (i + 1) % segments;
            int p0 = i * 2, q0 = p0 + 1;
            int p1 = next * 2, q1 = p1 + 1;
            mesh.TriangleIndices.Add(p0); mesh.TriangleIndices.Add(p1); mesh.TriangleIndices.Add(q1);
            mesh.TriangleIndices.Add(p0); mesh.TriangleIndices.Add(q1); mesh.TriangleIndices.Add(q0);
            mesh.TriangleIndices.Add(c0Idx); mesh.TriangleIndices.Add(p1); mesh.TriangleIndices.Add(p0);
            mesh.TriangleIndices.Add(c1Idx); mesh.TriangleIndices.Add(q0); mesh.TriangleIndices.Add(q1);
        }
        mesh.Freeze();
        parent.Children.Add(new GeometryModel3D(mesh, mat) { BackMaterial = mat });
    }

    private static void AddQuad(
        MeshGeometry3D mesh,
        (double x, double y, double z) p0,
        (double x, double y, double z) p1,
        (double x, double y, double z) p2,
        (double x, double y, double z) p3)
    {
        int i = mesh.Positions.Count;
        mesh.Positions.Add(new Point3D(p0.x, p0.y, p0.z));
        mesh.Positions.Add(new Point3D(p1.x, p1.y, p1.z));
        mesh.Positions.Add(new Point3D(p2.x, p2.y, p2.z));
        mesh.Positions.Add(new Point3D(p3.x, p3.y, p3.z));
        mesh.TriangleIndices.Add(i); mesh.TriangleIndices.Add(i + 1); mesh.TriangleIndices.Add(i + 2);
        mesh.TriangleIndices.Add(i); mesh.TriangleIndices.Add(i + 2); mesh.TriangleIndices.Add(i + 3);
    }
}
