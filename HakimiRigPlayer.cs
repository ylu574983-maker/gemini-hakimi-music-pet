using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using WpfPoint = System.Windows.Point;

namespace HakimiPet;

/// <summary>
/// 高性能 C# 3D 实时线性骨骼蒙皮（LBS）播放器 + 动作平滑 Cross-Fade 融合 + 7 套真 3D 表情贴图自动眨眼。
/// 读取 Blender 导出的 HMD4 二进制包（hakimi_rigged.bin）。
/// </summary>
public sealed class HakimiRigPlayer
{
    private const uint MagicHmd4 = 0x34444D48u; // "HMD4"

    private sealed class AnimClip
    {
        public string Name = string.Empty;
        public int FrameCount;
        public float Fps;
        public Matrix4x4[] Matrices = []; // [frame * boneCount + bone]
    }

    private readonly int _vertCount;
    private readonly int _boneCount;
    private readonly Vector3[] _restPos;
    private readonly byte[] _boneIdx;   // 4 per vertex
    private readonly float[] _boneWt;   // 4 per vertex
    private readonly Point3D[] _deformedPos;
    private readonly Matrix4x4[] _curMats;
    private readonly Matrix4x4[] _targetMats;
    private readonly Matrix4x4[] _prevMats;

    private readonly Dictionary<string, AnimClip> _clips = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ImageBrush> _exprBrushes = new(StringComparer.OrdinalIgnoreCase);

    public MeshGeometry3D Mesh { get; }
    public DiffuseMaterial FrontMaterial { get; }
    public GeometryModel3D Model { get; }
    public Matrix3D HeadBoneMatrix3D { get; private set; } = Matrix3D.Identity;

    public Matrix3D GetBoneMatrix3D(int boneIndex)
    {
        if (boneIndex < 0 || boneIndex >= _curMats.Length) return Matrix3D.Identity;
        return ToMatrix3D(_curMats[boneIndex]);
    }

    private static Matrix3D ToMatrix3D(Matrix4x4 m) => new(
        m.M11, m.M12, m.M13, m.M14,
        m.M21, m.M22, m.M23, m.M24,
        m.M31, m.M32, m.M33, m.M34,
        m.M41, m.M42, m.M43, m.M44);

    private string _currentClip = "idle";
    private string _prevClip = "idle";
    private double _clipTime;
    private double _prevClipTime;
    private double _blendTime = 1.0;
    private const double BlendDuration = 0.22;

    private string _currentExpr = "neutral";
    private double _blinkTimer = 3.2;
    private double _blinkLeft;
    private bool _pendingDoubleBlink;
    private readonly Random _rng = new();

    private double _skinAccum;
    private const double SkinInterval = 1.0 / 32.0; // ~32fps 实时骨骼蒙皮，CPU 占用极低且顺滑

    public IReadOnlyCollection<string> ClipNames => _clips.Keys;
    public IReadOnlyCollection<string> ExpressionNames => _exprBrushes.Keys;

    private HakimiRigPlayer(
        int vertCount,
        int boneCount,
        Vector3[] restPos,
        byte[] boneIdx,
        float[] boneWt,
        MeshGeometry3D mesh,
        Dictionary<string, AnimClip> clips,
        Dictionary<string, ImageBrush> exprBrushes)
    {
        _vertCount = vertCount;
        _boneCount = boneCount;
        _restPos = restPos;
        _boneIdx = boneIdx;
        _boneWt = boneWt;
        _deformedPos = new Point3D[vertCount];
        _curMats = new Matrix4x4[boneCount];
        _targetMats = new Matrix4x4[boneCount];
        _prevMats = new Matrix4x4[boneCount];
        for (int i = 0; i < boneCount; i++)
        {
            _curMats[i] = Matrix4x4.Identity;
            _targetMats[i] = Matrix4x4.Identity;
            _prevMats[i] = Matrix4x4.Identity;
        }

        _clips = clips;
        _exprBrushes = exprBrushes;
        Mesh = mesh;

        ImageBrush? initBrush = null;
        if (_exprBrushes.TryGetValue("neutral", out var nb)) initBrush = nb;
        else
        {
            foreach (var v in _exprBrushes.Values) { initBrush = v; break; }
        }

        FrontMaterial = new DiffuseMaterial((System.Windows.Media.Brush?)initBrush ?? System.Windows.Media.Brushes.White);
        Model = new GeometryModel3D(Mesh, FrontMaterial)
        {
            BackMaterial = FrontMaterial
        };
    }

    public static HakimiRigPlayer? TryLoad(string modelDir)
    {
        string binPath = Path.Combine(modelDir, "hakimi_rigged.bin");
        if (!File.Exists(binPath)) return null;

        using var fs = File.OpenRead(binPath);
        using var br = new BinaryReader(fs);
        uint magic = br.ReadUInt32();
        if (magic != MagicHmd4)
        {
            throw new InvalidDataException($"Invalid HMD4 magic: 0x{magic:X8}");
        }

        int vertCount = br.ReadInt32();
        int triCount = br.ReadInt32();
        int boneCount = br.ReadInt32();
        int clipCount = br.ReadInt32();

        var restPos = new Vector3[vertCount];
        var positions = new Point3DCollection(vertCount);
        for (int i = 0; i < vertCount; i++)
        {
            float x = br.ReadSingle(), y = br.ReadSingle(), z = br.ReadSingle();
            restPos[i] = new Vector3(x, y, z);
            positions.Add(new Point3D(x, y, z));
        }

        var normals = new Vector3DCollection(vertCount);
        for (int i = 0; i < vertCount; i++)
        {
            normals.Add(new Vector3D(br.ReadSingle(), br.ReadSingle(), br.ReadSingle()));
        }

        var uvs = new PointCollection(vertCount);
        for (int i = 0; i < vertCount; i++)
        {
            uvs.Add(new WpfPoint(br.ReadSingle(), br.ReadSingle()));
        }

        var boneIdx = br.ReadBytes(vertCount * 4);
        var boneWt = new float[vertCount * 4];
        for (int i = 0; i < vertCount * 4; i++)
        {
            boneWt[i] = br.ReadSingle();
        }

        var indices = new Int32Collection(triCount * 3);
        for (int i = 0; i < triCount * 3; i++)
        {
            indices.Add(br.ReadInt32());
        }
        normals.Freeze();
        uvs.Freeze();
        indices.Freeze();

        var clips = new Dictionary<string, AnimClip>(StringComparer.OrdinalIgnoreCase);
        for (int ci = 0; ci < clipCount; ci++)
        {
            byte nameLen = br.ReadByte();
            string cname = System.Text.Encoding.UTF8.GetString(br.ReadBytes(nameLen));
            int frameCount = br.ReadInt32();
            float fps = br.ReadSingle();
            int totalMats = frameCount * boneCount;
            var mats = new Matrix4x4[totalMats];
            for (int mi = 0; mi < totalMats; mi++)
            {
                // 文件内为 row-major 矩阵（列向量乘法 x' = M * x），转置为 System.Numerics 行向量布局
                float m00 = br.ReadSingle(), m01 = br.ReadSingle(), m02 = br.ReadSingle(), m03 = br.ReadSingle();
                float m10 = br.ReadSingle(), m11 = br.ReadSingle(), m12 = br.ReadSingle(), m13 = br.ReadSingle();
                float m20 = br.ReadSingle(), m21 = br.ReadSingle(), m22 = br.ReadSingle(), m23 = br.ReadSingle();
                float m30 = br.ReadSingle(), m31 = br.ReadSingle(), m32 = br.ReadSingle(), m33 = br.ReadSingle();
                mats[mi] = new Matrix4x4(
                    m00, m10, m20, m30,
                    m01, m11, m21, m31,
                    m02, m12, m22, m32,
                    m03, m13, m23, m33);
            }
            clips[cname] = new AnimClip
            {
                Name = cname,
                FrameCount = frameCount,
                Fps = fps,
                Matrices = mats
            };
        }

        // 加载全部 7 套表情贴图（若缺则回退主贴图 hakimi_albedo.jpg）
        var exprBrushes = new Dictionary<string, ImageBrush>(StringComparer.OrdinalIgnoreCase);
        string exprDir = Path.Combine(modelDir, "expressions");
        if (Directory.Exists(exprDir))
        {
            foreach (string jpg in Directory.GetFiles(exprDir, "albedo_*.jpg"))
            {
                string key = Path.GetFileNameWithoutExtension(jpg)["albedo_".Length..];
                exprBrushes[key] = LoadBrush(jpg);
            }
        }
        string fallbackMain = Path.Combine(modelDir, "hakimi_albedo.jpg");
        if (!exprBrushes.ContainsKey("neutral") && File.Exists(fallbackMain))
        {
            exprBrushes["neutral"] = LoadBrush(fallbackMain);
        }

        var mesh = new MeshGeometry3D
        {
            Positions = positions,
            Normals = normals,
            TextureCoordinates = uvs,
            TriangleIndices = indices
        };

        return new HakimiRigPlayer(vertCount, boneCount, restPos, boneIdx, boneWt, mesh, clips, exprBrushes);
    }

    private static ImageBrush LoadBrush(string filePath)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.UriSource = new Uri(filePath, UriKind.Absolute);
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.EndInit();
        bmp.Freeze();

        var brush = new ImageBrush(bmp)
        {
            ViewportUnits = BrushMappingMode.Absolute,
            TileMode = TileMode.None,
            Stretch = Stretch.Fill
        };
        RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.HighQuality);
        brush.Freeze();
        return brush;
    }

    public void Update(double dt, string targetClip, string targetExpr, double speedMultiplier = 1.0)
    {
        if (!_clips.ContainsKey(targetClip))
        {
            targetClip = _clips.ContainsKey("idle") ? "idle" : _currentClip;
        }

        if (!string.Equals(targetClip, _currentClip, StringComparison.OrdinalIgnoreCase))
        {
            _prevClip = _currentClip;
            _prevClipTime = _clipTime;
            _currentClip = targetClip;
            _clipTime = 0;
            _blendTime = 0;
        }

        double scaledDt = dt * Math.Clamp(speedMultiplier, 0.25, 2.5);
        _clipTime += scaledDt;
        _prevClipTime += scaledDt;
        if (_blendTime < BlendDuration)
        {
            _blendTime = Math.Min(BlendDuration, _blendTime + dt);
        }

        // 自然随机眨眼（仅在睁眼类表情 neutral / work 下触发）
        string finalExpr = targetExpr;
        if (finalExpr == "neutral")
        {
            if (_blinkLeft > 0)
            {
                _blinkLeft -= dt;
                finalExpr = "blink";
                if (_blinkLeft <= 0)
                {
                    if (_pendingDoubleBlink)
                    {
                        _pendingDoubleBlink = false;
                        _blinkTimer = 0.14;
                    }
                    else
                    {
                        _blinkTimer = 2.8 + _rng.NextDouble() * 2.6;
                    }
                }
            }
            else
            {
                _blinkTimer -= dt;
                if (_blinkTimer <= 0)
                {
                    _blinkLeft = 0.15;
                    _pendingDoubleBlink = _rng.NextDouble() < 0.25;
                    finalExpr = "blink";
                }
            }
        }
        else
        {
            _blinkLeft = 0;
            _pendingDoubleBlink = false;
        }

        SetExpression(finalExpr);

        // 节流蒙皮计算，保持 32fps 丝滑且 CPU 轻盈
        _skinAccum += dt;
        if (_skinAccum < SkinInterval) return;
        _skinAccum = 0;

        SampleClip(_currentClip, _clipTime, _targetMats);
        if (_blendTime < BlendDuration && _clips.ContainsKey(_prevClip))
        {
            SampleClip(_prevClip, _prevClipTime, _prevMats);
            float w = (float)(_blendTime / BlendDuration);
            float smooth = w * w * (3f - 2f * w);
            for (int i = 0; i < _boneCount; i++)
            {
                _curMats[i] = Matrix4x4.Lerp(_prevMats[i], _targetMats[i], smooth);
            }
        }
        else
        {
            Array.Copy(_targetMats, _curMats, _boneCount);
        }

        ApplySkinning();
    }

    private void SetExpression(string exprKey)
    {
        if (string.Equals(_currentExpr, exprKey, StringComparison.OrdinalIgnoreCase)) return;
        if (_exprBrushes.TryGetValue(exprKey, out var brush))
        {
            FrontMaterial.Brush = brush;
            _currentExpr = exprKey;
        }
        else if (_exprBrushes.TryGetValue("neutral", out var nb))
        {
            FrontMaterial.Brush = nb;
            _currentExpr = "neutral";
        }
    }

    private void SampleClip(string clipName, double timeSec, Matrix4x4[] dst)
    {
        var clip = _clips[clipName];
        if (clip.FrameCount <= 1)
        {
            Array.Copy(clip.Matrices, 0, dst, 0, _boneCount);
            return;
        }
        double fPos = (timeSec * clip.Fps) % clip.FrameCount;
        if (fPos < 0) fPos += clip.FrameCount;
        int f0 = (int)fPos;
        int f1 = (f0 + 1) % clip.FrameCount;
        float t = (float)(fPos - f0);
        int off0 = f0 * _boneCount;
        int off1 = f1 * _boneCount;

        for (int b = 0; b < _boneCount; b++)
        {
            dst[b] = Matrix4x4.Lerp(clip.Matrices[off0 + b], clip.Matrices[off1 + b], t);
        }
    }

    private void ApplySkinning()
    {
        var rest = _restPos;
        var bIdx = _boneIdx;
        var bWt = _boneWt;
        var mats = _curMats;
        var dst = _deformedPos;

        Parallel.For(0, _vertCount, i =>
        {
            Vector3 p = rest[i];
            int k = i * 4;
            float w0 = bWt[k], w1 = bWt[k + 1], w2 = bWt[k + 2], w3 = bWt[k + 3];
            Vector3 acc = Vector3.Transform(p, mats[bIdx[k]]) * w0;
            if (w1 > 0.0001f) acc += Vector3.Transform(p, mats[bIdx[k + 1]]) * w1;
            if (w2 > 0.0001f) acc += Vector3.Transform(p, mats[bIdx[k + 2]]) * w2;
            if (w3 > 0.0001f) acc += Vector3.Transform(p, mats[bIdx[k + 3]]) * w3;
            dst[i] = new Point3D(acc.X, acc.Y, acc.Z);
        });

        // 直接替换集合引用避免 26k 次逐元素通知，性能提升数十倍
        Mesh.Positions = new Point3DCollection(_deformedPos);

        // 实时同步头骨（索引 5：Head）局部变换矩阵，供 3D 耳机/墨镜精准随动
        if (_boneCount > 5)
        {
            HeadBoneMatrix3D = ToMatrix3D(_curMats[5]);
        }
    }
}
