using System;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using WpfColor = System.Windows.Media.Color;

namespace HakimiPet;

/// <summary>
/// 纯原生 WPF 3D 迷你星空办公桌 + 发光薄型笔记本 + 桌角小马克杯构建器。
/// 使用真实 Z-Buffer 深度遮挡角色下半身，让工作状态优雅呈现“只露上半身打字”。
/// </summary>
public sealed class WorkDesk3D
{
    public Model3DGroup ModelGroup { get; }
    public TranslateTransform3D DeskTranslate { get; }

    public WorkDesk3D()
    {
        ModelGroup = new Model3DGroup();
        DeskTranslate = new TranslateTransform3D(0, -0.75, 0);
        ModelGroup.Transform = DeskTranslate;

        // 1. 材质（清透星空深蓝紫哑光 + 柔光银边 + 屏幕微蓝发光）
        var deskTopMat = MakeMat(WpfColor.FromRgb(30, 34, 62), emissive: WpfColor.FromRgb(10, 12, 24));
        var deskBodyMat = MakeMat(WpfColor.FromRgb(22, 25, 48), emissive: WpfColor.FromRgb(6, 8, 18));
        var edgeGlowMat = MakeMat(WpfColor.FromRgb(140, 165, 255), emissive: WpfColor.FromRgb(68, 78, 145));
        var laptopSilverMat = MakeMat(WpfColor.FromRgb(210, 216, 232), emissive: WpfColor.FromRgb(28, 30, 42));
        var laptopKeyMat = MakeMat(WpfColor.FromRgb(62, 68, 98), emissive: WpfColor.FromRgb(20, 24, 48));
        var screenBackStarMat = MakeMat(WpfColor.FromRgb(178, 198, 255), emissive: WpfColor.FromRgb(95, 110, 195));
        var cupMat = MakeMat(WpfColor.FromRgb(186, 162, 236), emissive: WpfColor.FromRgb(28, 20, 44));
        var cupRimMat = MakeMat(WpfColor.FromRgb(242, 240, 252), emissive: WpfColor.FromRgb(35, 32, 48));

        // 坐标对齐说明（已由 Python 精确验证全 36 帧手臂/腿部/头部 AABB 交集为 0）：
        // 角色坐姿时 scale=1.14, OffsetY=-0.23, OffsetZ=-0.04
        // 头部 Y∈[0.585,0.817] | 双手/袖口 Y∈[0.291,0.531], Z∈[-0.052,0.264] | 双腿 Y≤0.237, Z≤0.308
        // 桌面顶板顶面 Y=0.278（低于手尖≥0.013，高于大腿≥0.041），挡板前缘 Z=0.340 完全遮住双腿
        // 桌面顶板
        AddBox(ModelGroup, centerX: 0, centerY: 0.264, centerZ: 0.300, sizeX: 0.68, sizeY: 0.028, sizeZ: 0.28, deskTopMat);
        // 桌面发光前缘饰条
        AddBox(ModelGroup, centerX: 0, centerY: 0.264, centerZ: 0.443, sizeX: 0.68, sizeY: 0.012, sizeZ: 0.010, edgeGlowMat);
        // 桌下挡板（自然遮挡桌面以下腿部）
        AddBox(ModelGroup, centerX: 0, centerY: -0.050, centerZ: 0.390, sizeX: 0.64, sizeY: 0.600, sizeZ: 0.10, deskBodyMat);

        // 2. 迷你银白 14 寸薄型笔记本电脑（加宽屏背完全挡住双手，零穿手指）
        // 底座
        AddBox(ModelGroup, centerX: 0, centerY: 0.283, centerZ: 0.305, sizeX: 0.30, sizeY: 0.010, sizeZ: 0.13, laptopSilverMat);
        // 键盘区（面向角色侧）
        AddBox(ModelGroup, centerX: 0, centerY: 0.289, centerZ: 0.295, sizeX: 0.25, sizeY: 0.003, sizeZ: 0.080, laptopKeyMat);

        // 笔记本屏幕盖（微微张开 106°，A面朝用户 +Z）
        var lidGroup = new Model3DGroup();
        AddBox(lidGroup, centerX: 0, centerY: 0.075, centerZ: 0.0, sizeX: 0.30, sizeY: 0.15, sizeZ: 0.010, laptopSilverMat);
        // A面发光四角星徽章（面向用户）
        AddDiamond(lidGroup, centerX: 0, centerY: 0.076, centerZ: 0.0065, radiusX: 0.019, radiusY: 0.028, screenBackStarMat);
        AddDiamond(lidGroup, centerX: 0, centerY: 0.076, centerZ: 0.0070, radiusX: 0.028, radiusY: 0.015, screenBackStarMat);

        var lidXf = new Transform3DGroup();
        lidXf.Children.Add(new RotateTransform3D(new AxisAngleRotation3D(new Vector3D(1, 0, 0), 16.0)));
        lidXf.Children.Add(new TranslateTransform3D(0, 0.283, 0.365));
        lidGroup.Transform = lidXf;
        ModelGroup.Children.Add(lidGroup);

        // 3. 右侧桌角可爱小马克杯
        AddCylinder(ModelGroup, centerX: 0.255, bottomY: 0.278, centerZ: 0.28, radius: 0.032, height: 0.068, segments: 18, cupMat);
        AddCylinder(ModelGroup, centerX: 0.255, bottomY: 0.342, centerZ: 0.28, radius: 0.033, height: 0.008, segments: 18, cupRimMat);
    }

    public void SetProgress(double t)
    {
        // t ∈ [0, 1]，0=完全沉下隐藏，1=完全升起就位
        double clamped = Math.Clamp(t, 0.0, 1.0);
        DeskTranslate.OffsetY = (clamped - 1.0) * 0.72;
    }

    private static MaterialGroup MakeMat(WpfColor diffuse, WpfColor emissive)
    {
        var grp = new MaterialGroup();
        grp.Children.Add(new DiffuseMaterial(new SolidColorBrush(diffuse)));
        grp.Children.Add(new EmissiveMaterial(new SolidColorBrush(emissive)));
        grp.Freeze();
        return grp;
    }

    private static void AddBox(Model3DGroup parent, double centerX, double centerY, double centerZ, double sizeX, double sizeY, double sizeZ, Material mat)
    {
        double hx = sizeX * 0.5, hy = sizeY * 0.5, hz = sizeZ * 0.5;
        double x0 = centerX - hx, x1 = centerX + hx;
        double y0 = centerY - hy, y1 = centerY + hy;
        double z0 = centerZ - hz, z1 = centerZ + hz;

        var mesh = new MeshGeometry3D();
        // 6 faces * 4 verts
        AddQuad(mesh, (x0, y0, z1), (x1, y0, z1), (x1, y1, z1), (x0, y1, z1)); // +Z
        AddQuad(mesh, (x1, y0, z0), (x0, y0, z0), (x0, y1, z0), (x1, y1, z0)); // -Z
        AddQuad(mesh, (x0, y1, z1), (x1, y1, z1), (x1, y1, z0), (x0, y1, z0)); // +Y
        AddQuad(mesh, (x0, y0, z0), (x1, y0, z0), (x1, y0, z1), (x0, y0, z1)); // -Y
        AddQuad(mesh, (x1, y0, z1), (x1, y0, z0), (x1, y1, z0), (x1, y1, z1)); // +X
        AddQuad(mesh, (x0, y0, z0), (x0, y0, z1), (x0, y1, z1), (x0, y1, z0)); // -X
        mesh.Freeze();

        var gm = new GeometryModel3D(mesh, mat) { BackMaterial = mat };
        gm.Freeze();
        parent.Children.Add(gm);
    }

    private static void AddDiamond(Model3DGroup parent, double centerX, double centerY, double centerZ, double radiusX, double radiusY, Material mat)
    {
        var mesh = new MeshGeometry3D();
        mesh.Positions.Add(new Point3D(centerX, centerY + radiusY, centerZ));
        mesh.Positions.Add(new Point3D(centerX - radiusX, centerY, centerZ));
        mesh.Positions.Add(new Point3D(centerX, centerY - radiusY, centerZ));
        mesh.Positions.Add(new Point3D(centerX + radiusX, centerY, centerZ));
        mesh.TriangleIndices.Add(0); mesh.TriangleIndices.Add(1); mesh.TriangleIndices.Add(2);
        mesh.TriangleIndices.Add(0); mesh.TriangleIndices.Add(2); mesh.TriangleIndices.Add(3);
        mesh.Freeze();

        var gm = new GeometryModel3D(mesh, mat) { BackMaterial = mat };
        gm.Freeze();
        parent.Children.Add(gm);
    }

    private static void AddCylinder(Model3DGroup parent, double centerX, double bottomY, double centerZ, double radius, double height, int segments, Material mat)
    {
        var mesh = new MeshGeometry3D();
        double topY = bottomY + height;
        int topCenterIdx = segments * 2;
        for (int i = 0; i < segments; i++)
        {
            double a = (i / (double)segments) * Math.PI * 2.0;
            double px = centerX + Math.Cos(a) * radius;
            double pz = centerZ + Math.Sin(a) * radius;
            mesh.Positions.Add(new Point3D(px, bottomY, pz));
            mesh.Positions.Add(new Point3D(px, topY, pz));
        }
        mesh.Positions.Add(new Point3D(centerX, topY, centerZ));

        for (int i = 0; i < segments; i++)
        {
            int next = (i + 1) % segments;
            int b0 = i * 2, t0 = b0 + 1;
            int b1 = next * 2, t1 = b1 + 1;
            mesh.TriangleIndices.Add(b0); mesh.TriangleIndices.Add(b1); mesh.TriangleIndices.Add(t1);
            mesh.TriangleIndices.Add(b0); mesh.TriangleIndices.Add(t1); mesh.TriangleIndices.Add(t0);
            mesh.TriangleIndices.Add(topCenterIdx); mesh.TriangleIndices.Add(t1); mesh.TriangleIndices.Add(t0);
        }
        mesh.Freeze();

        var gm = new GeometryModel3D(mesh, mat) { BackMaterial = mat };
        gm.Freeze();
        parent.Children.Add(gm);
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
