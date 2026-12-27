"""35 骨高精度重建脚本（独立副本 hakimi-music-edition，只读原版 hakimi_apose_clean.glb）：
- 前 26 骨名称与索引 100% 兼容原版（Head 仍为索引 5）；
- 追加 9 根高表现力骨骼：Hand.L/R、Sleeve.L/R、Hair.L_2/R_2/Back_2、Ear.L_Tip/R_Tip；
- 精细拆分肘部/腕部/广袖垂摆权重，消除手掌焊死与广袖拉扯；
- 升级全部 11 套循环动作，重点重制王牌 `dj`（双手压掌搓盘 + 左手扶星空耳机监听两段式演出）；
- 输出模拟 DJ 台 + 模拟耳机 2x2 实拍验收图 tools/dj_35bone_check.png 与 sit_work 回归图。

执行方式：
  C:\\Users\\user\\Tools\\Blender\\blender.exe --background --python tools/rebuild_35bone_rig.py
"""

from __future__ import annotations

import math
import os
import struct
from pathlib import Path

import bpy
from mathutils import Euler, Matrix, Vector

ROOT = Path(__file__).resolve().parent.parent
INPUT_GLB = Path(os.environ.get("HAKIMI_APOSE_GLB", str(ROOT / "Assets" / "Model3D" / "hakimi_apose_clean.glb")))
OUT_BLEND = ROOT / "Assets" / "Model3D" / "hakimi_rigged_35.blend"
OUT_BIN = ROOT / "Assets" / "Model3D" / "hakimi_rigged.bin"
CHECK_DJ_IMG = ROOT / "tools" / "dj_35bone_check.png"
CHECK_SIT_IMG = ROOT / "tools" / "sit_work_35bone_check.png"

MAGIC_HMD4 = 0x34444D48  # "HMD4"

BONE_NAMES = [
    "Root",        # 0
    "Hips",        # 1
    "Spine",       # 2
    "Chest",       # 3
    "Neck",        # 4
    "Head",        # 5  (WPF 绑定耳机/墨镜依赖索引 5)
    "Ear.L",       # 6
    "Ear.R",       # 7
    "Hair.L",      # 8
    "Hair.R",      # 9
    "Hair.Back",   # 10
    "Shoulder.L",  # 11
    "UpperArm.L",  # 12
    "ForeArm.L",   # 13
    "Shoulder.R",  # 14
    "UpperArm.R",  # 15
    "ForeArm.R",   # 16
    "Thigh.L",     # 17
    "Shin.L",      # 18
    "Foot.L",      # 19
    "Thigh.R",     # 20
    "Shin.R",      # 21
    "Foot.R",      # 22
    "Tail_1",      # 23
    "Tail_2",      # 24
    "Tail_3",      # 25
    # === 新增 9 根高表现力骨骼 ===
    "Hand.L",      # 26
    "Hand.R",      # 27
    "Sleeve.L",    # 28
    "Sleeve.R",    # 29
    "Hair.L_2",    # 30
    "Hair.R_2",    # 31
    "Hair.Back_2", # 32
    "Ear.L_Tip",   # 33
    "Ear.R_Tip",   # 34
]

C_BL_TO_WPF = Matrix((
    (1.0, 0.0,  0.0, 0.0),
    (0.0, 0.0,  1.0, 0.0),
    (0.0, -1.0, 0.0, 0.0),
    (0.0, 0.0,  0.0, 1.0),
))
C_WPF_TO_BL = C_BL_TO_WPF.inverted()

# 与 MainWindow.xaml.cs DJ 模式 1:1 对齐
DJ_SCALE = 1.08
DJ_OFFSET_Y = -0.225
DJ_OFFSET_Z = 0.035


def wpf_dj_transform(p: Vector) -> Vector:
    return Vector((
        p.x * DJ_SCALE,
        0.5 + (p.y - 0.5) * DJ_SCALE + DJ_OFFSET_Y,
        p.z * DJ_SCALE + DJ_OFFSET_Z,
    ))


def clear_scene():
    bpy.ops.wm.read_factory_settings(use_empty=True)


def import_and_normalize_mesh() -> bpy.types.Object:
    bpy.ops.import_scene.gltf(filepath=str(INPUT_GLB))
    meshes = [o for o in bpy.context.scene.objects if o.type == "MESH"]
    bpy.ops.object.select_all(action="DESELECT")
    for m in meshes:
        m.select_set(True)
    bpy.context.view_layer.objects.active = meshes[0]
    bpy.ops.object.parent_clear(type="CLEAR_KEEP_TRANSFORM")
    if len(meshes) > 1:
        bpy.ops.object.join()
    obj = bpy.context.view_layer.objects.active
    obj.name = "HakimiMesh"
    bpy.ops.object.transform_apply(location=True, rotation=True, scale=True)

    for o in list(bpy.context.scene.objects):
        if o.type == "EMPTY":
            bpy.data.objects.remove(o, do_unlink=True)

    vs = [obj.matrix_world @ v.co for v in obj.data.vertices]
    mn_x = min(v.x for v in vs); mx_x = max(v.x for v in vs)
    mn_y = min(v.y for v in vs); mx_y = max(v.y for v in vs)
    mn_z = min(v.z for v in vs); mx_z = max(v.z for v in vs)
    scale = 1.0 / max(1e-6, mx_z - mn_z)
    cx, cy = (mn_x + mx_x) * 0.5, (mn_y + mx_y) * 0.5
    for v in obj.data.vertices:
        v.co.x = (v.co.x - cx) * scale
        v.co.y = (v.co.y - cy) * scale
        v.co.z = (v.co.z - mn_z) * scale
    obj.data.update()

    for mat in obj.data.materials:
        if mat is None:
            continue
        mat.use_backface_culling = False
        if mat.node_tree:
            bsdf = next((n for n in mat.node_tree.nodes if n.type == "BSDF_PRINCIPLED"), None)
            if bsdf:
                if "Roughness" in bsdf.inputs:
                    bsdf.inputs["Roughness"].default_value = 0.90
                if "Specular IOR Level" in bsdf.inputs:
                    bsdf.inputs["Specular IOR Level"].default_value = 0.05
    return obj


def measure_landmarks(obj: bpy.types.Object) -> dict:
    verts = [v.co.copy() for v in obj.data.vertices]

    def slice_pts(z_lo, z_hi, x_lo=-1.0, x_hi=1.0, y_lo=-1.0, y_hi=1.0):
        return [v for v in verts if z_lo <= v.z <= z_hi and x_lo <= v.x <= x_hi and y_lo <= v.y <= y_hi]

    tail_pts = slice_pts(0.14, 0.38, y_lo=0.055)
    if tail_pts:
        tail_tip = max(tail_pts, key=lambda v: v.y)
        if tail_tip.z > 0.32:
            tail_tip.z = 0.20
    else:
        tail_tip = Vector((-0.09, 0.16, 0.20))
    tail_root = Vector((0.0, 0.05, 0.44))
    tail_mid1 = tail_root.lerp(tail_tip, 0.35) + Vector((0.0, 0.025, 0.0))
    tail_mid2 = tail_root.lerp(tail_tip, 0.72) + Vector((0.0, 0.030, -0.02))

    # 实测指尖（A-Pose 双手外端）
    arm_l_pts = slice_pts(0.42, 0.62, x_lo=0.14, y_lo=-0.12, y_hi=0.06)
    arm_r_pts = slice_pts(0.42, 0.62, x_hi=-0.14, y_lo=-0.12, y_hi=0.06)
    tip_l = max(arm_l_pts, key=lambda v: v.x) if arm_l_pts else Vector((0.240, -0.094, 0.478))
    tip_r = min(arm_r_pts, key=lambda v: v.x) if arm_r_pts else Vector((-0.240, -0.096, 0.479))

    ear_l_pts = slice_pts(0.89, 1.0, x_lo=0.035)
    ear_r_pts = slice_pts(0.89, 1.0, x_hi=-0.035)
    ear_l_tip = max(ear_l_pts, key=lambda v: v.z + abs(v.x) * 0.4) if ear_l_pts else Vector((0.075, -0.02, 0.96))
    ear_r_tip = max(ear_r_pts, key=lambda v: v.z + abs(v.x) * 0.4) if ear_r_pts else Vector((-0.075, -0.02, 0.96))

    head_pts = slice_pts(0.79, 0.89, x_lo=-0.05, x_hi=0.05)
    head_y = (min(v.y for v in head_pts) + max(v.y for v in head_pts)) * 0.5 if head_pts else -0.035
    chest_pts = slice_pts(0.64, 0.74, x_lo=-0.06, x_hi=0.06)
    chest_y = (min(v.y for v in chest_pts) + max(v.y for v in chest_pts)) * 0.5 if chest_pts else -0.02
    hip_pts = slice_pts(0.42, 0.50, x_lo=-0.06, x_hi=0.06)
    hip_y = (min(v.y for v in hip_pts) + max(v.y for v in hip_pts)) * 0.5 if hip_pts else -0.02

    foot_l_pts = slice_pts(0.01, 0.08, x_lo=0.01)
    foot_r_pts = slice_pts(0.01, 0.08, x_hi=-0.01)
    fx_l = sum(v.x for v in foot_l_pts) / len(foot_l_pts) if foot_l_pts else 0.048
    fx_r = sum(v.x for v in foot_r_pts) / len(foot_r_pts) if foot_r_pts else -0.048

    return {
        "head_y": head_y, "chest_y": chest_y, "hip_y": hip_y,
        "tip_l": tip_l, "tip_r": tip_r,
        "ear_l_tip": ear_l_tip, "ear_r_tip": ear_r_tip,
        "tail_root": tail_root, "tail_mid1": tail_mid1, "tail_mid2": tail_mid2, "tail_tip": tail_tip,
        "fx_l": fx_l, "fx_r": fx_r, "fy": -0.055,
    }


def build_armature_35(lm: dict) -> bpy.types.Object:
    arm_data = bpy.data.armatures.new("HakimiArmature35")
    arm_obj = bpy.data.objects.new("HakimiRig", arm_data)
    bpy.context.scene.collection.objects.link(arm_obj)
    bpy.ops.object.select_all(action="DESELECT")
    arm_obj.select_set(True)
    bpy.context.view_layer.objects.active = arm_obj
    bpy.ops.object.mode_set(mode="EDIT")
    eb = arm_data.edit_bones

    hy, cy, py = lm["head_y"], lm["chest_y"], lm["hip_y"]
    tip_l, tip_r = lm["tip_l"], lm["tip_r"]
    fx_l, fx_r, fy = lm["fx_l"], lm["fx_r"], lm["fy"]

    def add_bone(name, head, tail, parent=None, connect=False):
        b = eb.new(name)
        b.head = Vector(head)
        b.tail = Vector(tail)
        if parent is not None:
            b.parent = eb[parent]
            b.use_connect = connect
        return b

    # 躯干与头部
    add_bone("Root",  (0, 0, 0.0),     (0, py, 0.14))
    add_bone("Hips",  (0, py, 0.45),   (0, py, 0.56),   "Root")
    add_bone("Spine", (0, py, 0.56),   (0, cy, 0.65),   "Hips", True)
    add_bone("Chest", (0, cy, 0.65),   (0, cy, 0.745),  "Spine", True)
    add_bone("Neck",  (0, cy, 0.745),  (0, hy, 0.785),  "Chest", True)
    add_bone("Head",  (0, hy, 0.785),  (0, hy, 0.915),  "Neck", True)

    # 猫耳两段（Ear + Ear_Tip）
    el_base = Vector((0.042, hy - 0.005, 0.89))
    er_base = Vector((-0.042, hy - 0.005, 0.89))
    el_mid = el_base.lerp(lm["ear_l_tip"], 0.55)
    er_mid = er_base.lerp(lm["ear_r_tip"], 0.55)
    add_bone("Ear.L", el_base, el_mid, "Head")
    add_bone("Ear.R", er_base, er_mid, "Head")

    # 长发主段
    add_bone("Hair.L",    (0.095, hy + 0.02, 0.77),  (0.142, 0.032, 0.55), "Head")
    add_bone("Hair.R",    (-0.095, hy + 0.02, 0.77), (-0.142, 0.032, 0.55), "Head")
    add_bone("Hair.Back", (0.0, 0.055, 0.75),        (0.0, 0.088, 0.51),    "Chest")

    # 三段手臂 + 独立腕部手掌骨（Shoulder -> UpperArm -> ForeArm -> Hand）
    sh_l = Vector((0.072, cy, 0.715))
    sh_r = Vector((-0.072, cy, 0.715))
    el_l = sh_l.lerp(tip_l, 0.44)
    el_r = sh_r.lerp(tip_r, 0.44)
    wr_l = sh_l.lerp(tip_l, 0.77)
    wr_r = sh_r.lerp(tip_r, 0.77)

    add_bone("Shoulder.L", (0.028, cy, 0.72), sh_l, "Chest")
    add_bone("UpperArm.L", sh_l, el_l, "Shoulder.L", True)
    add_bone("ForeArm.L",  el_l, wr_l, "UpperArm.L", True)

    add_bone("Shoulder.R", (-0.028, cy, 0.72), sh_r, "Chest")
    add_bone("UpperArm.R", sh_r, el_r, "Shoulder.R", True)
    add_bone("ForeArm.R",  el_r, wr_r, "UpperArm.R", True)

    # 双腿双脚
    add_bone("Thigh.L", (fx_l * 0.92, fy * 0.65, 0.44), (fx_l, fy * 0.85, 0.25), "Hips")
    add_bone("Shin.L",  (fx_l, fy * 0.85, 0.25),        (fx_l, fy, 0.055),       "Thigh.L", True)
    add_bone("Foot.L",  (fx_l, fy, 0.055),              (fx_l, fy - 0.055, 0.015), "Shin.L", True)

    add_bone("Thigh.R", (fx_r * 0.92, fy * 0.65, 0.44), (fx_r, fy * 0.85, 0.25), "Hips")
    add_bone("Shin.R",  (fx_r, fy * 0.85, 0.25),        (fx_r, fy, 0.055),       "Thigh.R", True)
    add_bone("Foot.R",  (fx_r, fy, 0.055),              (fx_r, fy - 0.055, 0.015), "Shin.R", True)

    # 3 节大猫尾
    add_bone("Tail_1", lm["tail_root"], lm["tail_mid1"], "Hips")
    add_bone("Tail_2", lm["tail_mid1"], lm["tail_mid2"], "Tail_1", True)
    add_bone("Tail_3", lm["tail_mid2"], lm["tail_tip"],  "Tail_2", True)

    # === 追加 9 根新骨（26..34） ===
    add_bone("Hand.L", wr_l, tip_l, "ForeArm.L", True)
    add_bone("Hand.R", wr_r, tip_r, "ForeArm.R", True)
    add_bone("Sleeve.L", el_l + Vector((0.012, 0.0, -0.028)), Vector((el_l.x + 0.032, el_l.y, 0.39)), "ForeArm.L")
    add_bone("Sleeve.R", el_r + Vector((-0.012, 0.0, -0.028)), Vector((el_r.x - 0.032, el_r.y, 0.39)), "ForeArm.R")
    add_bone("Hair.L_2",    (0.142, 0.032, 0.55),  (0.165, 0.042, 0.38),  "Hair.L", True)
    add_bone("Hair.R_2",    (-0.142, 0.032, 0.55), (-0.165, 0.042, 0.38), "Hair.R", True)
    add_bone("Hair.Back_2", (0.0, 0.088, 0.51),    (0.0, 0.108, 0.34),    "Hair.Back", True)
    add_bone("Ear.L_Tip",   el_mid, lm["ear_l_tip"], "Ear.L", True)
    add_bone("Ear.R_Tip",   er_mid, lm["ear_r_tip"], "Ear.R", True)

    bpy.ops.object.mode_set(mode="OBJECT")
    print(f"Built 35-bone armature | wrist_L=({wr_l.x:.3f},{wr_l.y:.3f},{wr_l.z:.3f}) tip_L=({tip_l.x:.3f},{tip_l.y:.3f},{tip_l.z:.3f})")
    return arm_obj


def seg_dist_sq(p: Vector, a: Vector, b: Vector) -> float:
    ab = b - a
    denom = ab.length_squared
    if denom < 1e-9:
        return (p - a).length_squared
    t = max(0.0, min(1.0, (p - a).dot(ab) / denom))
    return (p - (a + ab * t)).length_squared


def bind_weights_35(mesh_obj: bpy.types.Object, arm_obj: bpy.types.Object):
    bpy.ops.object.select_all(action="DESELECT")
    mesh_obj.select_set(True)
    arm_obj.select_set(True)
    bpy.context.view_layer.objects.active = arm_obj
    bpy.ops.object.parent_set(type="ARMATURE_NAME")

    vg_map = {bn: (mesh_obj.vertex_groups.get(bn) or mesh_obj.vertex_groups.new(name=bn)) for bn in BONE_NAMES}
    bone_segs = {bn: (arm_obj.data.bones[bn].head_local.copy(), arm_obj.data.bones[bn].tail_local.copy()) for bn in BONE_NAMES[1:]}

    wr_l_x = arm_obj.data.bones["Hand.L"].head_local.x
    wr_r_x = arm_obj.data.bones["Hand.R"].head_local.x
    el_l = arm_obj.data.bones["ForeArm.L"].head_local
    wr_l = arm_obj.data.bones["ForeArm.L"].tail_local
    el_r = arm_obj.data.bones["ForeArm.R"].head_local
    wr_r = arm_obj.data.bones["ForeArm.R"].tail_local

    def smooth01(x: float) -> float:
        t = max(0.0, min(1.0, x))
        return t * t * (3.0 - 2.0 * t)

    def add_seg_w(wdict, bn, p, sigma=0.055, gain=1.0):
        ha, hb = bone_segs[bn]
        d2 = seg_dist_sq(p, ha, hb)
        wdict[bn] = wdict.get(bn, 0.0) + gain * math.exp(-d2 / (2.0 * sigma * sigma))

    def arm_line_z(px: float, ea: Vector, wa: Vector) -> float:
        denom = wa.x - ea.x
        t = max(0.0, min(1.0, (px - ea.x) / denom)) if abs(denom) > 1e-5 else 0.5
        return ea.z + (wa.z - ea.z) * t

    for v in mesh_obj.data.vertices:
        p = v.co
        wdict = {}

        # 1) 头部与两段猫耳 (Z >= 0.775)
        if p.z >= 0.775:
            head_blend = smooth01((p.z - 0.775) / 0.045)
            wdict["Head"] = head_blend * 2.0
            if p.z < 0.82:
                wdict["Neck"] = (1.0 - head_blend) * 1.6
            if p.z > 0.895 and abs(p.x) > 0.036:
                ear_base_t = smooth01((p.z - 0.895) / 0.040) * smooth01((abs(p.x) - 0.036) / 0.028)
                tip_t = smooth01((p.z - 0.935) / 0.035)
                if ear_base_t > 0.05:
                    if p.x > 0:
                        wdict["Ear.L"] = ear_base_t * (1.0 - tip_t * 0.75) * 3.5
                        if tip_t > 0.05:
                            wdict["Ear.L_Tip"] = ear_base_t * tip_t * 4.0
                    else:
                        wdict["Ear.R"] = ear_base_t * (1.0 - tip_t * 0.75) * 3.5
                        if tip_t > 0.05:
                            wdict["Ear.R_Tip"] = ear_base_t * tip_t * 4.0

        # 2) 后方猫尾
        elif p.y > 0.065 and p.z < 0.435:
            for tn in ("Tail_1", "Tail_2", "Tail_3"):
                add_seg_w(wdict, tn, p, sigma=0.065, gain=2.2)

        # 3) 双腿与裙摆下段 (Z < 0.44) —— 不再混入 Sleeve 避免裙摆飘带跟着手臂翘起！
        elif p.z < 0.44:
            if p.x >= 0.0:
                add_seg_w(wdict, "Thigh.L", p, sigma=0.075, gain=1.6)
                add_seg_w(wdict, "Shin.L", p, sigma=0.065, gain=1.6)
                add_seg_w(wdict, "Foot.L", p, sigma=0.055, gain=1.8)
            else:
                add_seg_w(wdict, "Thigh.R", p, sigma=0.075, gain=1.6)
                add_seg_w(wdict, "Shin.R", p, sigma=0.065, gain=1.6)
                add_seg_w(wdict, "Foot.R", p, sigma=0.055, gain=1.8)
            if p.z > 0.34:
                wdict["Hips"] = smooth01((p.z - 0.34) / 0.10) * 1.4

        # 4) 躯干、三段手臂 + 手掌 + 广袖 + 二级飘发
        else:
            if p.z < 0.56:
                add_seg_w(wdict, "Hips", p, sigma=0.10, gain=1.2)
                add_seg_w(wdict, "Spine", p, sigma=0.10, gain=0.9)
            elif p.z < 0.66:
                add_seg_w(wdict, "Spine", p, sigma=0.10, gain=1.2)
                add_seg_w(wdict, "Chest", p, sigma=0.10, gain=1.1)
            else:
                add_seg_w(wdict, "Chest", p, sigma=0.095, gain=1.4)
                add_seg_w(wdict, "Neck", p, sigma=0.065, gain=0.8)

            # 肩 / 臂 / 手掌 / 广袖
            if p.y < 0.035 and 0.44 <= p.z <= 0.74:
                if p.x > 0.080:
                    arm_segs = ("UpperArm.L", "ForeArm.L", "Hand.L")
                    d_min = min(math.sqrt(seg_dist_sq(p, *bone_segs[n])) for n in arm_segs)
                    if d_min < 0.085:
                        arm_mask = smooth01((0.085 - d_min) / 0.042) * smooth01((p.x - 0.080) / 0.042)
                        add_seg_w(wdict, "UpperArm.L", p, sigma=0.052, gain=2.6 * arm_mask)
                        add_seg_w(wdict, "ForeArm.L", p, sigma=0.046, gain=2.8 * arm_mask)
                        # 手掌区：越过腕关节外侧
                        if p.x > wr_l_x - 0.022:
                            hand_t = smooth01((p.x - (wr_l_x - 0.022)) / 0.032)
                            add_seg_w(wdict, "Hand.L", p, sigma=0.045, gain=4.5 * arm_mask * hand_t)
                        # 广袖垂摆区：前臂下方明显悬垂布料
                        lz = arm_line_z(p.x, el_l, wr_l)
                        if p.z < lz - 0.022 and p.x < wr_l_x + 0.005:
                            slv_t = smooth01(((lz - 0.022) - p.z) / 0.045) * arm_mask
                            wdict["Sleeve.L"] = wdict.get("Sleeve.L", 0.0) + 3.2 * slv_t
                elif p.x < -0.080:
                    arm_segs = ("UpperArm.R", "ForeArm.R", "Hand.R")
                    d_min = min(math.sqrt(seg_dist_sq(p, *bone_segs[n])) for n in arm_segs)
                    if d_min < 0.085:
                        arm_mask = smooth01((0.085 - d_min) / 0.042) * smooth01((-p.x - 0.080) / 0.042)
                        add_seg_w(wdict, "UpperArm.R", p, sigma=0.052, gain=2.6 * arm_mask)
                        add_seg_w(wdict, "ForeArm.R", p, sigma=0.046, gain=2.8 * arm_mask)
                        if p.x < wr_r_x + 0.022:
                            hand_t = smooth01(((wr_r_x + 0.022) - p.x) / 0.032)
                            add_seg_w(wdict, "Hand.R", p, sigma=0.045, gain=4.5 * arm_mask * hand_t)
                        lz = arm_line_z(p.x, el_r, wr_r)
                        if p.z < lz - 0.022 and p.x > wr_r_x - 0.005:
                            slv_t = smooth01(((lz - 0.022) - p.z) / 0.045) * arm_mask
                            wdict["Sleeve.R"] = wdict.get("Sleeve.R", 0.0) + 3.2 * slv_t

            # 后背两段飘发
            if p.y >= 0.035 and p.z < 0.75:
                hair_mask = smooth01((p.y - 0.035) / 0.045)
                tip_t = smooth01((0.57 - p.z) / 0.09)
                if p.x > 0.07:
                    wdict["Hair.L"] = hair_mask * (1.0 - tip_t * 0.7) * 1.4
                    if tip_t > 0.05:
                        wdict["Hair.L_2"] = hair_mask * tip_t * 1.7
                elif p.x < -0.07:
                    wdict["Hair.R"] = hair_mask * (1.0 - tip_t * 0.7) * 1.4
                    if tip_t > 0.05:
                        wdict["Hair.R_2"] = hair_mask * tip_t * 1.7
                else:
                    wdict["Hair.Back"] = hair_mask * (1.0 - tip_t * 0.7) * 1.5
                    if tip_t > 0.05:
                        wdict["Hair.Back_2"] = hair_mask * tip_t * 1.8

        if not wdict:
            wdict["Hips"] = 1.0

        top4 = sorted(wdict.items(), key=lambda kv: kv[1], reverse=True)[:4]
        tot = sum(val for _, val in top4)
        if tot <= 1e-8:
            top4 = [("Hips", 1.0)]
            tot = 1.0
        for bn, val in top4:
            vg_map[bn].add([v.index], val / tot, "REPLACE")

    print(f"35-bone smooth weights bound for {len(mesh_obj.data.vertices):,} verts!")


def set_world_rot(arm_obj: bpy.types.Object, bn: str, wx_deg: float, wy_deg: float, wz_deg: float, frame: int):
    pb = arm_obj.pose.bones[bn]
    pb.rotation_mode = "QUATERNION"
    r_world = Euler((math.radians(wx_deg), math.radians(wy_deg), math.radians(wz_deg)), "XYZ").to_matrix()
    b_rest_3 = pb.bone.matrix_local.to_3x3()
    pb.rotation_quaternion = (b_rest_3.inverted() @ r_world @ b_rest_3).to_quaternion()
    pb.keyframe_insert(data_path="rotation_quaternion", frame=frame)


def set_bone_loc(arm_obj: bpy.types.Object, bn: str, x: float, y: float, z: float, frame: int):
    pb = arm_obj.pose.bones[bn]
    pb.location = Vector((x, y, z))
    pb.keyframe_insert(data_path="location", frame=frame)


def reset_pose(arm_obj: bpy.types.Object):
    for pb in arm_obj.pose.bones:
        pb.rotation_mode = "QUATERNION"
        pb.rotation_quaternion = (1.0, 0.0, 0.0, 0.0)
        pb.location = (0.0, 0.0, 0.0)


def smooth01_py(x: float) -> float:
    t = max(0.0, min(1.0, x))
    return t * t * (3.0 - 2.0 * t)


def author_all_11_actions(arm_obj: bpy.types.Object) -> list[tuple[str, bpy.types.Action, int]]:
    specs = [
        ("idle", 36), ("walk", 24), ("happy", 24), ("work", 24),
        ("sit_work", 36), ("chill", 36), ("angry", 24), ("sleep", 48),
        ("drag", 24), ("dj", 48), ("music_chill", 36),
    ]
    arm_obj.animation_data_create()
    results = []

    for cname, n_frames in specs:
        act = bpy.data.actions.new(name=cname)
        act.use_fake_user = True
        arm_obj.animation_data.action = act
        reset_pose(arm_obj)

        for fi in range(n_frames):
            f = fi + 1
            t = (fi / n_frames) * 2.0 * math.pi
            s1, c1 = math.sin(t), math.cos(t)
            s2, s4, c4 = math.sin(2.0 * t), math.sin(4.0 * t), math.cos(4.0 * t)
            beat = max(0.0, s2) ** 2

            for bn in BONE_NAMES:
                set_world_rot(arm_obj, bn, 0.0, 0.0, 0.0, f)
            set_bone_loc(arm_obj, "Hips", 0.0, 0.0, 0.0, f)

            if cname == "idle":
                set_bone_loc(arm_obj, "Hips", 0.0, 0.0, 0.005 * s1, f)
                set_world_rot(arm_obj, "Spine", 1.2 * s1, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Chest", 1.5 * s1, 1.0 * c1, 0.0, f)
                set_world_rot(arm_obj, "Head", 1.5 * s1, 2.2 * s1, 3.0 * c1, f)
                set_world_rot(arm_obj, "UpperArm.L", 0.0, 4.0 + 4.0 * s1, 0.0, f)
                set_world_rot(arm_obj, "ForeArm.L", 6.0 * s1, 6.0 * s1, 0.0, f)
                set_world_rot(arm_obj, "Hand.L", 0.0, 4.0 * c1, 0.0, f)
                set_world_rot(arm_obj, "UpperArm.R", 0.0, -4.0 - 3.0 * s1, 0.0, f)
                set_world_rot(arm_obj, "ForeArm.R", 4.0 * c1, -4.0 * s1, 0.0, f)
                set_world_rot(arm_obj, "Hand.R", 0.0, -4.0 * s1, 0.0, f)
                tw = 10.0 * max(0.0, math.sin(3.0 * t)) ** 3
                set_world_rot(arm_obj, "Ear.L", 0.0, tw, 3.0 * s1, f)
                set_world_rot(arm_obj, "Ear.L_Tip", 0.0, tw * 0.8, 0.0, f)
                set_world_rot(arm_obj, "Ear.R", 0.0, -2.0 * s1, -3.0 * s1, f)
                set_world_rot(arm_obj, "Tail_1", 0.0, 4.0 * s1, 14.0 * s1, f)
                set_world_rot(arm_obj, "Tail_2", 0.0, 5.0 * s1, 18.0 * math.sin(t - 0.8), f)
                set_world_rot(arm_obj, "Tail_3", 0.0, 6.0 * s1, 20.0 * math.sin(t - 1.5), f)
                set_world_rot(arm_obj, "Hair.L", 1.5 * s1, 2.0 * c1, 0.0, f)
                set_world_rot(arm_obj, "Hair.L_2", 2.0 * math.sin(t - 0.8), 2.5 * math.cos(t - 0.8), 0.0, f)
                set_world_rot(arm_obj, "Hair.R", 1.5 * c1, -2.0 * s1, 0.0, f)
                set_world_rot(arm_obj, "Hair.R_2", 2.0 * math.cos(t - 0.8), -2.5 * math.sin(t - 0.8), 0.0, f)
                set_world_rot(arm_obj, "Hair.Back", 2.5 * s1, 2.0 * c1, 0.0, f)
                set_world_rot(arm_obj, "Hair.Back_2", 3.2 * math.sin(t - 0.9), 2.5 * math.cos(t - 0.9), 0.0, f)

            elif cname == "walk":
                set_bone_loc(arm_obj, "Hips", 0.0, 0.0, abs(s1) * 0.014, f)
                set_world_rot(arm_obj, "Hips", 2.5, 0.0, 4.0 * s1, f)
                set_world_rot(arm_obj, "Chest", 3.0, 0.0, -4.0 * s1, f)
                set_world_rot(arm_obj, "Head", -2.0, 2.0 * c1, 2.0 * c1, f)
                set_world_rot(arm_obj, "Thigh.L", 18.0 * s1, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Shin.L", -max(0.0, -s1) * 20.0, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Thigh.R", -18.0 * s1, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Shin.R", -max(0.0, s1) * 20.0, 0.0, 0.0, f)
                set_world_rot(arm_obj, "UpperArm.L", -16.0 * s1, 0.0, 0.0, f)
                set_world_rot(arm_obj, "ForeArm.L", -8.0 * max(0.0, s1), 0.0, 0.0, f)
                set_world_rot(arm_obj, "UpperArm.R", 16.0 * s1, 0.0, 0.0, f)
                set_world_rot(arm_obj, "ForeArm.R", -8.0 * max(0.0, -s1), 0.0, 0.0, f)
                set_world_rot(arm_obj, "Sleeve.L", 10.0 * s1, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Sleeve.R", -10.0 * s1, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Tail_1", 0.0, 0.0, 18.0 * c1, f)
                set_world_rot(arm_obj, "Tail_2", 0.0, 0.0, 20.0 * math.sin(t - 0.9), f)
                set_world_rot(arm_obj, "Tail_3", 0.0, 0.0, 22.0 * math.sin(t - 1.6), f)
                set_world_rot(arm_obj, "Hair.Back", 5.0 + 4.0 * abs(s1), 0.0, 3.0 * s1, f)
                set_world_rot(arm_obj, "Hair.Back_2", 7.0 + 5.0 * abs(c1), 0.0, 4.0 * math.sin(t - 0.8), f)

            elif cname == "happy":
                set_bone_loc(arm_obj, "Hips", 0.0, 0.0, abs(s1) * 0.032, f)
                set_world_rot(arm_obj, "Chest", -3.0 + 2.5 * s2, 0.0, 4.5 * s1, f)
                set_world_rot(arm_obj, "Head", -3.0 + 3.0 * s2, 5.0 * s1, 5.0 * c1, f)
                set_world_rot(arm_obj, "UpperArm.L", -10.0, -24.0 - 12.0 * s1, 0.0, f)
                set_world_rot(arm_obj, "ForeArm.L", -14.0, -16.0 - 10.0 * c1, 0.0, f)
                set_world_rot(arm_obj, "Hand.L", 0.0, -10.0 * s1, 0.0, f)
                set_world_rot(arm_obj, "UpperArm.R", -10.0, 24.0 + 12.0 * s1, 0.0, f)
                set_world_rot(arm_obj, "ForeArm.R", -14.0, 16.0 + 10.0 * c1, 0.0, f)
                set_world_rot(arm_obj, "Hand.R", 0.0, 10.0 * s1, 0.0, f)
                set_world_rot(arm_obj, "Sleeve.L", 0.0, 22.0 + 8.0 * s1, 0.0, f)
                set_world_rot(arm_obj, "Sleeve.R", 0.0, -22.0 - 8.0 * s1, 0.0, f)
                set_world_rot(arm_obj, "Thigh.L", 8.0 * abs(s1), 0.0, 0.0, f)
                set_world_rot(arm_obj, "Shin.L", -12.0 * abs(s1), 0.0, 0.0, f)
                set_world_rot(arm_obj, "Thigh.R", 8.0 * abs(c1), 0.0, 0.0, f)
                set_world_rot(arm_obj, "Shin.R", -12.0 * abs(c1), 0.0, 0.0, f)
                set_world_rot(arm_obj, "Ear.L", 0.0, 12.0 * abs(s2), 5.0 * s1, f)
                set_world_rot(arm_obj, "Ear.L_Tip", 0.0, 10.0 * abs(c1), 0.0, f)
                set_world_rot(arm_obj, "Ear.R", 0.0, -12.0 * abs(s2), -5.0 * s1, f)
                set_world_rot(arm_obj, "Ear.R_Tip", 0.0, -10.0 * abs(c1), 0.0, f)
                set_world_rot(arm_obj, "Tail_1", -14.0, 0.0, 24.0 * s1, f)
                set_world_rot(arm_obj, "Tail_2", -10.0, 0.0, 26.0 * math.sin(t - 0.6), f)
                set_world_rot(arm_obj, "Tail_3", -8.0, 0.0, 26.0 * math.sin(t - 1.2), f)

            elif cname == "work":
                set_bone_loc(arm_obj, "Hips", 0.0, 0.0, 0.004 * s1, f)
                set_world_rot(arm_obj, "Spine", 3.0 + 1.0 * s1, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Chest", 4.0 + 1.2 * s1, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Head", 6.5 + 4.0 * beat, 2.0 * s1, 7.0 * c1, f)
                set_world_rot(arm_obj, "UpperArm.L", -4.0 - 1.2 * s1, 10.0, 0.0, f)
                set_world_rot(arm_obj, "ForeArm.L", -8.0, 6.0 + 1.5 * s1, 0.0, f)
                set_world_rot(arm_obj, "UpperArm.R", -4.0 - 1.2 * s1, -10.0, 0.0, f)
                set_world_rot(arm_obj, "ForeArm.R", -8.0, -6.0 - 1.5 * s1, 0.0, f)
                set_world_rot(arm_obj, "Tail_1", 2.0, 0.0, 10.0 * s1, f)
                set_world_rot(arm_obj, "Tail_2", 2.0, 0.0, 12.0 * math.sin(t - 0.8), f)
                set_world_rot(arm_obj, "Tail_3", 2.0, 0.0, 14.0 * math.sin(t - 1.4), f)

            elif cname == "sit_work":
                set_bone_loc(arm_obj, "Hips", 0.0, 0.0, -0.020 + 0.003 * s1, f)
                set_world_rot(arm_obj, "Thigh.L", -70.0, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Shin.L", 70.0, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Thigh.R", -70.0, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Shin.R", 70.0, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Spine", 4.5 + 0.8 * s1, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Chest", 5.5 + 1.0 * s1, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Head", 9.0 + 3.0 * beat, 2.0 * s1, 5.0 * c1, f)
                tl_k = math.sin(4.0 * t)
                tr_k = math.sin(4.0 * t + math.pi * 0.85)
                set_world_rot(arm_obj, "UpperArm.L", -42.0 - 1.5 * tl_k, 24.0, -18.0, f)
                set_world_rot(arm_obj, "ForeArm.L", -26.0 - 3.0 * tl_k, 20.0, -28.0, f)
                set_world_rot(arm_obj, "Hand.L", -4.0 - 4.0 * tl_k, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Sleeve.L", 30.0, 0.0, 0.0, f)
                set_world_rot(arm_obj, "UpperArm.R", -42.0 - 1.5 * tr_k, -24.0, 18.0, f)
                set_world_rot(arm_obj, "ForeArm.R", -26.0 - 3.0 * tr_k, -20.0, 28.0, f)
                set_world_rot(arm_obj, "Hand.R", -4.0 - 4.0 * tr_k, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Sleeve.R", 30.0, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Tail_1", -8.0, 0.0, 12.0 * s1, f)
                set_world_rot(arm_obj, "Tail_2", -4.0, 0.0, 14.0 * math.sin(t - 0.8), f)
                set_world_rot(arm_obj, "Tail_3", 0.0, 0.0, 16.0 * math.sin(t - 1.5), f)

            elif cname == "chill":
                set_bone_loc(arm_obj, "Hips", 0.010 * s1, 0.0, 0.004 * c1, f)
                set_world_rot(arm_obj, "Hips", 0.0, 3.5 * s1, 4.0 * s1, f)
                set_world_rot(arm_obj, "Chest", -2.0, -3.5 * s1, -3.0 * s1, f)
                set_world_rot(arm_obj, "Head", 2.0 * s1, -6.0 * s1, -6.0 * c1, f)
                set_world_rot(arm_obj, "UpperArm.L", -6.0, 6.0 * s1, 0.0, f)
                set_world_rot(arm_obj, "ForeArm.L", -12.0 * c1, 8.0 * s1, 0.0, f)
                set_world_rot(arm_obj, "UpperArm.R", -6.0, -6.0 * s1, 0.0, f)
                set_world_rot(arm_obj, "ForeArm.R", -12.0 * s1, -8.0 * c1, 0.0, f)
                set_world_rot(arm_obj, "Tail_1", -6.0, 0.0, 24.0 * s1, f)
                set_world_rot(arm_obj, "Tail_2", -4.0, 0.0, 28.0 * math.sin(t - 0.8), f)
                set_world_rot(arm_obj, "Tail_3", 0.0, 0.0, 30.0 * math.sin(t - 1.5), f)

            elif cname == "angry":
                set_bone_loc(arm_obj, "Hips", 0.0, 0.0, 0.004 * abs(s2), f)
                set_world_rot(arm_obj, "Chest", -4.0, 0.0, 3.0 * s2, f)
                set_world_rot(arm_obj, "Head", 4.0, 3.0 * s2, 9.0 * s2, f)
                set_world_rot(arm_obj, "Ear.L", 0.0, 30.0, -20.0, f)
                set_world_rot(arm_obj, "Ear.L_Tip", 0.0, 14.0, -8.0, f)
                set_world_rot(arm_obj, "Ear.R", 0.0, -30.0, 20.0, f)
                set_world_rot(arm_obj, "Ear.R_Tip", 0.0, -14.0, 8.0, f)
                set_world_rot(arm_obj, "UpperArm.L", -6.0, 12.0, 0.0, f)
                set_world_rot(arm_obj, "ForeArm.L", -10.0, 8.0, 0.0, f)
                set_world_rot(arm_obj, "UpperArm.R", -6.0, -12.0, 0.0, f)
                set_world_rot(arm_obj, "ForeArm.R", -10.0, -8.0, 0.0, f)
                set_world_rot(arm_obj, "Tail_1", -24.0, 0.0, 8.0 * s4, f)
                set_world_rot(arm_obj, "Tail_2", -16.0, 0.0, 10.0 * math.sin(4.0 * t - 0.5), f)
                set_world_rot(arm_obj, "Tail_3", -10.0, 0.0, 12.0 * math.sin(4.0 * t - 1.0), f)

            elif cname == "sleep":
                set_bone_loc(arm_obj, "Hips", 0.0, 0.0, -0.008 + 0.006 * s1, f)
                set_world_rot(arm_obj, "Spine", 4.0 + 2.0 * s1, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Chest", 6.0 + 2.5 * s1, 2.0 * c1, 0.0, f)
                set_world_rot(arm_obj, "Head", 12.0 + 3.0 * s1, 10.0 + 2.5 * c1, 8.0, f)
                set_world_rot(arm_obj, "Ear.L", 0.0, 18.0, -10.0, f)
                set_world_rot(arm_obj, "Ear.R", 0.0, -18.0, 10.0, f)
                set_world_rot(arm_obj, "UpperArm.L", -6.0, 10.0, 0.0, f)
                set_world_rot(arm_obj, "ForeArm.L", -10.0, 8.0, 0.0, f)
                set_world_rot(arm_obj, "UpperArm.R", -6.0, -10.0, 0.0, f)
                set_world_rot(arm_obj, "ForeArm.R", -10.0, -8.0, 0.0, f)
                set_world_rot(arm_obj, "Tail_1", 4.0, 0.0, 8.0 * s1, f)
                set_world_rot(arm_obj, "Tail_2", 3.0, 0.0, 10.0 * math.sin(t - 0.8), f)
                set_world_rot(arm_obj, "Tail_3", 2.0, 0.0, 10.0 * math.sin(t - 1.4), f)

            elif cname == "drag":
                set_bone_loc(arm_obj, "Hips", 0.0, 0.0, 0.015 + 0.004 * s1, f)
                set_world_rot(arm_obj, "Hips", 0.0, 2.5 * s1, 0.0, f)
                set_world_rot(arm_obj, "Spine", 4.0, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Chest", 6.0, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Head", 9.0, 3.0 * s1, 4.0 * c1, f)
                set_world_rot(arm_obj, "Ear.L", 0.0, 32.0, -18.0, f)
                set_world_rot(arm_obj, "Ear.L_Tip", 0.0, 16.0, -8.0, f)
                set_world_rot(arm_obj, "Ear.R", 0.0, -32.0, 18.0, f)
                set_world_rot(arm_obj, "Ear.R_Tip", 0.0, -16.0, 8.0, f)
                set_world_rot(arm_obj, "UpperArm.L", -22.0, 24.0, -12.0, f)
                set_world_rot(arm_obj, "ForeArm.L", -40.0 + 3.0 * s1, 16.0, -18.0, f)
                set_world_rot(arm_obj, "Hand.L", 22.0, 0.0, 0.0, f)
                set_world_rot(arm_obj, "UpperArm.R", -22.0, -24.0, 12.0, f)
                set_world_rot(arm_obj, "ForeArm.R", -40.0 + 3.0 * c1, -16.0, 18.0, f)
                set_world_rot(arm_obj, "Hand.R", 22.0, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Thigh.L", -26.0 + 4.0 * s1, 6.0, 0.0, f)
                set_world_rot(arm_obj, "Shin.L", 52.0 + 5.0 * s1, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Foot.L", 18.0, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Thigh.R", -26.0 + 4.0 * c1, -6.0, 0.0, f)
                set_world_rot(arm_obj, "Shin.R", 52.0 + 5.0 * c1, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Foot.R", 18.0, 0.0, 0.0, f)
                set_world_rot(arm_obj, "Tail_1", 18.0, 0.0, 10.0 * s1, f)
                set_world_rot(arm_obj, "Tail_2", 14.0, 0.0, 12.0 * math.sin(t - 0.7), f)
                set_world_rot(arm_obj, "Tail_3", 10.0, 0.0, 14.0 * math.sin(t - 1.3), f)

            elif cname == "dj":
                # === 35 骨两段式王牌 DJ 演出（48 帧 = 2 秒 4 拍）===
                # 前半周期（f=1..24）：双手压掌搓双盘 + 切中央推子/拍击打击垫
                # 后半周期（f=25..48）：右手稳压左盘高频搓碟 + 左手优雅抬起轻扶星空耳机监听！
                u = fi / n_frames
                if u < 0.45:
                    w_ear = 0.0
                elif u < 0.58:
                    w_ear = smooth01_py((u - 0.45) / 0.13)
                elif u < 0.84:
                    w_ear = 1.0
                else:
                    w_ear = 1.0 - smooth01_py((u - 0.84) / 0.16)

                # 踩 4 拍弹跳 + 屈膝立式 DJ 帅姿
                set_bone_loc(arm_obj, "Hips", 0.0, 0.0, -0.028 + 0.015 * abs(s2), f)
                set_world_rot(arm_obj, "Hips", 2.0, 2.5 * s1, 3.0 * s1, f)
                set_world_rot(arm_obj, "Thigh.L", -18.0 + 4.0 * abs(s2), 2.0, 0.0, f)
                set_world_rot(arm_obj, "Shin.L", 28.0 - 5.0 * abs(s2), 0.0, 0.0, f)
                set_world_rot(arm_obj, "Thigh.R", -18.0 + 4.0 * abs(s2), -2.0, 0.0, f)
                set_world_rot(arm_obj, "Shin.R", 28.0 - 5.0 * abs(s2), 0.0, 0.0, f)

                # 躯干前倾压台 + 肩膀交替耸肩律动
                set_world_rot(arm_obj, "Spine", 7.0 + 2.5 * s2, 1.5 * s1, 2.0 * s1, f)
                set_world_rot(arm_obj, "Chest", 8.5 + 3.0 * s2, 4.0 * s1, 4.5 * s1, f)
                set_world_rot(arm_obj, "Shoulder.L", 0.0, -4.0 * beat - 3.0 * w_ear, 0.0, f)
                set_world_rot(arm_obj, "Shoulder.R", 0.0, 4.0 * max(0.0, -s2) ** 2, 0.0, f)
                # 扶耳机时微微侧耳倾听 + 4 拍点头
                set_world_rot(arm_obj, "Head", 8.0 + 8.0 * beat, 5.0 * c1 - 7.0 * w_ear, 5.0 * s1 + 8.0 * w_ear, f)

                # --- 右手（画面左侧）：全程压稳左黑胶转盘 + Hand.R 折腕掌心向下高频搓碟 ---
                set_world_rot(arm_obj, "UpperArm.R", -55.0 - 4.0 * s4, 5.0 + 4.0 * c4, 5.0 + 6.0 * s2, f)
                set_world_rot(arm_obj, "ForeArm.R", -12.0 - 7.0 * s4, 5.0 + 5.0 * s4, 10.0 + 16.0 * c4, f)
                # 手腕折下让掌心稳贴黑胶盘面 + 高频搓碟扫动！
                set_world_rot(arm_obj, "Hand.R", 22.0 + 8.0 * s4, -8.0 + 14.0 * c4, 6.0 + 14.0 * s4, f)
                # 广袖反向自然垂落，不戳穿台面！
                set_world_rot(arm_obj, "Sleeve.R", 38.0 + 5.0 * s2, -6.0 * c4, -8.0 * s2, f)

                # --- 左手（画面右侧）：前半拍切推子/按右盘 ⇄ 后半拍向左侧优雅屈肘抬手扣住左耳耳罩 ---
                ua_l_x = (-54.0 - 4.0 * s2) * (1.0 - w_ear) + (-24.0) * w_ear
                ua_l_y = (-4.0 + 8.0 * s1) * (1.0 - w_ear) + (-62.0) * w_ear
                ua_l_z = (-6.0 - 6.0 * c1) * (1.0 - w_ear) + (-10.0) * w_ear
                fa_l_x = (-14.0 - 10.0 * beat) * (1.0 - w_ear) + (-14.0) * w_ear
                fa_l_y = (-2.0 + 6.0 * math.cos(2.0 * t)) * (1.0 - w_ear) + (-132.0) * w_ear
                fa_l_z = (-8.0 - 12.0 * s2) * (1.0 - w_ear) + (8.0) * w_ear
                hd_l_x = (24.0 + 10.0 * beat) * (1.0 - w_ear) + (-4.0) * w_ear
                hd_l_y = (6.0 - 12.0 * s2) * (1.0 - w_ear) + (-112.0) * w_ear
                hd_l_z = (-6.0 - 10.0 * math.cos(2.0 * t)) * (1.0 - w_ear) + (0.0) * w_ear
                # 广袖受重力自然垂落，不要往外上方翘起！
                sl_l_x = (36.0 + 6.0 * s2) * (1.0 - w_ear) + (18.0) * w_ear
                sl_l_y = (4.0 * s2) * (1.0 - w_ear) + (18.0) * w_ear

                set_world_rot(arm_obj, "UpperArm.L", ua_l_x, ua_l_y, ua_l_z, f)
                set_world_rot(arm_obj, "ForeArm.L", fa_l_x, fa_l_y, fa_l_z, f)
                set_world_rot(arm_obj, "Hand.L", hd_l_x, hd_l_y, hd_l_z, f)
                set_world_rot(arm_obj, "Sleeve.L", sl_l_x, sl_l_y, 6.0 * s2, f)

                # 猫耳两段、长发二级波浪、大猫尾踩 4 拍甩动（收柔后发幅度防起飞）
                set_world_rot(arm_obj, "Ear.L", 0.0, 10.0 * beat, 4.0 * s1, f)
                set_world_rot(arm_obj, "Ear.L_Tip", 0.0, 14.0 * max(0.0, math.sin(2.0 * t - 0.5)) ** 2, 0.0, f)
                set_world_rot(arm_obj, "Ear.R", 0.0, -10.0 * beat, -4.0 * s1, f)
                set_world_rot(arm_obj, "Ear.R_Tip", 0.0, -14.0 * max(0.0, math.sin(2.0 * t - 0.5)) ** 2, 0.0, f)
                set_world_rot(arm_obj, "Hair.L", 2.0 + 3.0 * s2, 3.0 * s1, 0.0, f)
                set_world_rot(arm_obj, "Hair.L_2", 3.0 + 4.5 * math.sin(2.0 * t - 0.7), 4.0 * math.sin(t - 0.6), 0.0, f)
                set_world_rot(arm_obj, "Hair.R", 2.0 + 3.0 * s2, -3.0 * s1, 0.0, f)
                set_world_rot(arm_obj, "Hair.R_2", 3.0 + 4.5 * math.sin(2.0 * t - 0.7), -4.0 * math.sin(t - 0.6), 0.0, f)
                set_world_rot(arm_obj, "Hair.Back", 3.0 + 3.5 * abs(s2), 3.0 * s1, 0.0, f)
                set_world_rot(arm_obj, "Hair.Back_2", 4.0 + 5.0 * abs(math.sin(2.0 * t - 0.7)), 4.0 * math.sin(t - 0.7), 0.0, f)
                set_world_rot(arm_obj, "Tail_1", -12.0, 0.0, 22.0 * s1, f)
                set_world_rot(arm_obj, "Tail_2", -8.0, 0.0, 26.0 * math.sin(t - 0.6), f)
                set_world_rot(arm_obj, "Tail_3", -6.0, 0.0, 28.0 * math.sin(t - 1.2), f)

            elif cname == "music_chill":
                set_bone_loc(arm_obj, "Hips", 0.008 * s1, 0.0, -0.004 + 0.005 * abs(s1), f)
                set_world_rot(arm_obj, "Hips", 0.0, 3.5 * s1, 3.5 * s1, f)
                set_world_rot(arm_obj, "Spine", 1.5, 2.5 * s1, 2.0 * c1, f)
                set_world_rot(arm_obj, "Chest", 2.0, 3.0 * s1, 2.5 * s1, f)
                set_world_rot(arm_obj, "Head", 3.5 + 3.0 * s2, -6.0 * s1, -5.0 * c1, f)
                set_world_rot(arm_obj, "UpperArm.L", -14.0 - 3.0 * s2, 16.0 + 3.0 * s1, -6.0, f)
                set_world_rot(arm_obj, "ForeArm.L", -20.0 - 4.0 * c1, 14.0 + 4.0 * s1, -12.0, f)
                set_world_rot(arm_obj, "Hand.L", 10.0 + 6.0 * s2, 4.0 * s1, 0.0, f)
                set_world_rot(arm_obj, "Sleeve.L", 12.0, 4.0 * s1, 0.0, f)
                set_world_rot(arm_obj, "UpperArm.R", -14.0 - 3.0 * s2, -16.0 + 3.0 * s1, 6.0, f)
                set_world_rot(arm_obj, "ForeArm.R", -20.0 - 4.0 * c1, -14.0 + 4.0 * s1, 12.0, f)
                set_world_rot(arm_obj, "Hand.R", 10.0 + 6.0 * s2, -4.0 * s1, 0.0, f)
                set_world_rot(arm_obj, "Sleeve.R", 12.0, -4.0 * s1, 0.0, f)
                set_world_rot(arm_obj, "Ear.L", 0.0, 5.0 * beat, 3.0 * s1, f)
                set_world_rot(arm_obj, "Ear.L_Tip", 0.0, 7.0 * max(0.0, math.sin(2.0 * t - 0.5)) ** 2, 0.0, f)
                set_world_rot(arm_obj, "Ear.R", 0.0, -5.0 * max(0.0, -s2) ** 2, -3.0 * s1, f)
                set_world_rot(arm_obj, "Ear.R_Tip", 0.0, -7.0 * max(0.0, math.sin(2.0 * t + 0.5)) ** 2, 0.0, f)
                set_world_rot(arm_obj, "Hair.L_2", 4.0 * math.sin(t - 0.6), 4.0 * s1, 0.0, f)
                set_world_rot(arm_obj, "Hair.R_2", 4.0 * math.sin(t - 0.6), -4.0 * s1, 0.0, f)
                set_world_rot(arm_obj, "Hair.Back_2", 5.0 * math.sin(t - 0.7), 4.0 * c1, 0.0, f)
                set_world_rot(arm_obj, "Tail_1", -4.0, 0.0, 20.0 * s1, f)
                set_world_rot(arm_obj, "Tail_2", -2.0, 0.0, 24.0 * math.sin(t - 0.7), f)
                set_world_rot(arm_obj, "Tail_3", 0.0, 0.0, 26.0 * math.sin(t - 1.3), f)

        results.append((cname, act, n_frames))
        tr = arm_obj.animation_data.nla_tracks.new()
        tr.name = cname
        st = tr.strips.new(cname, 1, act)
        st.action_frame_start = 1
        st.action_frame_end = n_frames

    arm_obj.animation_data.action = results[0][1]
    bpy.context.scene.frame_set(1)
    return results


def export_hmd4_binary(mesh_obj, arm_obj, actions_list, out_path: Path):
    mesh = mesh_obj.data
    mesh.calc_loop_triangles()
    uv_layer = mesh.uv_layers.active
    vg_idx_to_bone = {mesh_obj.vertex_groups[bn].index: i for i, bn in enumerate(BONE_NAMES) if bn in mesh_obj.vertex_groups}

    orig_bi, orig_bw = [], []
    for v in mesh.vertices:
        pairs = sorted(((vg_idx_to_bone[g.group], float(g.weight)) for g in v.groups if g.group in vg_idx_to_bone and g.weight > 1e-5), key=lambda t: t[1], reverse=True)[:4]
        if not pairs:
            pairs = [(1, 1.0)]
        tot = sum(w for _, w in pairs)
        orig_bi.append([b for b, _ in pairs] + [0] * (4 - len(pairs)))
        orig_bw.append([w / tot for _, w in pairs] + [0.0] * (4 - len(pairs)))

    split_map = {}
    positions, normals, uvs, b_idx, b_wt, tri_idx = [], [], [], [], [], []
    for tri in mesh.loop_triangles:
        for li in tri.loops:
            loop = mesh.loops[li]
            vi = loop.vertex_index
            uv_co = uv_layer.data[li].uv
            u, v_wpf = float(uv_co.x), 1.0 - float(uv_co.y)
            key = (vi, round(u * 100000), round(v_wpf * 100000))
            si = split_map.get(key)
            if si is None:
                si = len(positions)
                split_map[key] = si
                p_w = C_BL_TO_WPF @ mesh.vertices[vi].co
                n_w = (C_BL_TO_WPF.to_3x3() @ mesh.vertices[vi].normal).normalized()
                positions.append((float(p_w.x), float(p_w.y), float(p_w.z)))
                normals.append((float(n_w.x), float(n_w.y), float(n_w.z)))
                uvs.append((u, v_wpf))
                b_idx.append(tuple(orig_bi[vi]))
                b_wt.append(tuple(orig_bw[vi]))
            tri_idx.append(si)

    rest_inv = {bn: (C_BL_TO_WPF @ (arm_obj.matrix_world @ arm_obj.data.bones[bn].matrix_local) @ C_WPF_TO_BL).inverted() for bn in BONE_NAMES}
    for tr in arm_obj.animation_data.nla_tracks:
        tr.mute = True

    clip_blobs = []
    for cname, act, n_frames in actions_list:
        arm_obj.animation_data.action = act
        blob = bytearray()
        for fi in range(n_frames):
            bpy.context.scene.frame_set(fi + 1)
            for bn in BONE_NAMES:
                pose_w = C_BL_TO_WPF @ (arm_obj.matrix_world @ arm_obj.pose.bones[bn].matrix) @ C_WPF_TO_BL
                sm = pose_w @ rest_inv[bn]
                for r in range(4):
                    for c in range(4):
                        blob += struct.pack("<f", float(sm[r][c]))
        clip_blobs.append((cname, n_frames, 24.0, bytes(blob)))

    out_path.parent.mkdir(parents=True, exist_ok=True)
    with out_path.open("wb") as f:
        f.write(struct.pack("<Iiiii", MAGIC_HMD4, len(positions), len(tri_idx) // 3, len(BONE_NAMES), len(clip_blobs)))
        for x, y, z in positions: f.write(struct.pack("<fff", x, y, z))
        for nx, ny, nz in normals: f.write(struct.pack("<fff", nx, ny, nz))
        for u, v in uvs: f.write(struct.pack("<ff", u, v))
        for i0, i1, i2, i3 in b_idx: f.write(struct.pack("<BBBB", i0, i1, i2, i3))
        for w0, w1, w2, w3 in b_wt: f.write(struct.pack("<ffff", w0, w1, w2, w3))
        for idx in tri_idx: f.write(struct.pack("<i", idx))
        for cname, n_frames, fps, blob in clip_blobs:
            nb = cname.encode("utf-8")
            f.write(struct.pack("<B", len(nb)))
            f.write(nb)
            f.write(struct.pack("<if", n_frames, fps))
            f.write(blob)

    print(f"Exported 35-bone HMD4: {out_path} ({out_path.stat().st_size/(1024*1024):.2f} MB) | bones={len(BONE_NAMES)} | clips={len(clip_blobs)}")


def add_sim_box_wpf(name, cx, cy, cz, sx, sy, sz, color):
    bpy.ops.mesh.primitive_cube_add(size=1.0, location=Vector((cx, -cz, cy)))
    o = bpy.context.active_object
    o.name = name
    o.scale = (sx, sz, sy)
    m = bpy.data.materials.new(name + "_M")
    m.diffuse_color = (*color, 1.0)
    o.data.materials.append(m)
    return o


def add_sim_cyl_wpf(name, cx, bottom_y, cz, r, h, color):
    bpy.ops.mesh.primitive_cylinder_add(vertices=28, radius=r, depth=h, location=Vector((cx, -cz, bottom_y + h * 0.5)))
    o = bpy.context.active_object
    o.name = name
    m = bpy.data.materials.new(name + "_M")
    m.diffuse_color = (*color, 1.0)
    o.data.materials.append(m)
    return o


def render_checks(arm_obj, actions_list):
    act_map = {n: a for n, a, _ in actions_list}
    scene = bpy.context.scene
    scene.render.engine = "BLENDER_WORKBENCH"
    scene.display.shading.light = "FLAT"
    scene.display.shading.color_type = "TEXTURE"
    scene.render.resolution_x = 420
    scene.render.resolution_y = 420
    scene.world = bpy.data.worlds.new("W35")
    scene.world.color = (0.14, 0.16, 0.28)

    # 在 Blender 中 打印 dj 关键帧手掌/耳机距离
    for tr in arm_obj.animation_data.nla_tracks:
        tr.mute = True
    arm_obj.animation_data.action = act_map["dj"]
    for fr in (1, 13, 28, 34, 42):
        scene.frame_set(fr)
        hr = wpf_dj_transform(C_BL_TO_WPF @ (arm_obj.matrix_world @ arm_obj.pose.bones["Hand.R"].tail))
        hl = wpf_dj_transform(C_BL_TO_WPF @ (arm_obj.matrix_world @ arm_obj.pose.bones["Hand.L"].tail))
        # 计算 Head 骨挂载后的左耳罩中心 WPF 坐标（Rest 局部 (+0.122, 0.852, 0.058)）
        hd_rest_inv = (C_BL_TO_WPF @ (arm_obj.matrix_world @ arm_obj.data.bones["Head"].matrix_local) @ C_WPF_TO_BL).inverted()
        hd_pose_w = C_BL_TO_WPF @ (arm_obj.matrix_world @ arm_obj.pose.bones["Head"].matrix) @ C_WPF_TO_BL
        ear_l_pos = wpf_dj_transform((hd_pose_w @ hd_rest_inv) @ Vector((0.122, 0.852, 0.058)))
        print(f"  DJ f={fr:2d}: HandR=({hr.x:+.3f},{hr.y:+.3f},{hr.z:+.3f}) | HandL=({hl.x:+.3f},{hl.y:+.3f},{hl.z:+.3f}) | EarCupL=({ear_l_pos.x:+.3f},{ear_l_pos.y:+.3f},{ear_l_pos.z:+.3f}) distL={((hl - ear_l_pos).length):.3f}")

    # 临时叠加模拟 DJ 台 + 套上 DJ 变换
    orig_loc, orig_scl = arm_obj.location.copy(), arm_obj.scale.copy()
    pivot_bl = Vector((0.0, 0.0, 0.5))
    arm_obj.scale = (DJ_SCALE, DJ_SCALE, DJ_SCALE)
    arm_obj.location = pivot_bl * (1.0 - DJ_SCALE) + Vector((0.0, -DJ_OFFSET_Z, DJ_OFFSET_Y))

    sim_objs = [
        add_sim_box_wpf("SimDeckTop", 0.0, 0.258, 0.305, 0.72, 0.028, 0.28, (0.12, 0.13, 0.25)),
        add_sim_box_wpf("SimDeckEdge", 0.0, 0.258, 0.448, 0.72, 0.014, 0.010, (0.33, 0.88, 1.0)),
        add_sim_box_wpf("SimDeckBody", 0.0, -0.055, 0.395, 0.68, 0.60, 0.09, (0.08, 0.09, 0.18)),
        add_sim_cyl_wpf("SimPlL", -0.205, 0.272, 0.300, 0.102, 0.013, (0.07, 0.08, 0.12)),
        add_sim_cyl_wpf("SimPlR", +0.205, 0.272, 0.300, 0.102, 0.013, (0.07, 0.08, 0.12)),
        add_sim_box_wpf("SimEQ", 0.0, 0.330, 0.212, 0.17, 0.095, 0.02, (0.72, 0.45, 1.0)),
    ]

    cam_d = bpy.data.cameras.new("C35")
    cam_d.sensor_fit = "VERTICAL"
    cam_d.angle_y = math.radians(30.0)
    cam_o = bpy.data.objects.new("C35", cam_d)
    scene.collection.objects.link(cam_o)
    scene.camera = cam_o

    tmp = ROOT / "tools" / "_dj35_renders"
    tmp.mkdir(parents=True, exist_ok=True)
    shots = [
        (1,  Vector((0.0, -2.38, 0.52)),  Vector((0.0, 0.0, 0.472)), "f01.png"),
        (13, Vector((0.0, -2.38, 0.52)),  Vector((0.0, 0.0, 0.472)), "f13.png"),
        (34, Vector((0.0, -2.38, 0.52)),  Vector((0.0, 0.0, 0.472)), "f34.png"),
        (34, Vector((1.05, -1.35, 0.92)), Vector((0.0, -0.22, 0.42)), "f34_iso.png"),
    ]
    files = []
    for fr, loc, tgt, fn in shots:
        cam_o.location = loc
        cam_o.rotation_euler = (tgt - loc).to_track_quat("-Z", "Y").to_euler()
        scene.frame_set(fr)
        fp = tmp / fn
        scene.render.filepath = str(fp)
        bpy.ops.render.render(write_still=True)
        files.append(fp)

    cw, ch = 420, 420
    sheet = bpy.data.images.new("S35", width=cw * 2, height=ch * 2, alpha=False)
    buf = [0.14, 0.16, 0.28, 1.0] * (cw * 2 * ch * 2)
    for idx, fp in enumerate(files):
        im = bpy.data.images.load(str(fp), check_existing=False)
        col, row = idx % 2, 1 - (idx // 2)
        px = list(im.pixels)
        for y in range(ch):
            so = y * cw * 4
            do = ((row * ch + y) * (cw * 2) + col * cw) * 4
            buf[do : do + cw * 4] = px[so : so + cw * 4]
        bpy.data.images.remove(im)
    sheet.pixels = buf
    sheet.filepath_raw = str(CHECK_DJ_IMG)
    sheet.file_format = "PNG"
    sheet.save()
    bpy.data.images.remove(sheet)

    # 额外渲染 1 张 sit_work 回归图
    arm_obj.scale = (1.14, 1.14, 1.14)
    arm_obj.location = pivot_bl * (1.0 - 1.14) + Vector((0.0, 0.04, -0.23))
    arm_obj.animation_data.action = act_map["sit_work"]
    scene.frame_set(10)
    cam_o.location = Vector((1.25, -1.10, 0.62))
    cam_o.rotation_euler = (Vector((0.0, 0.0, 0.45)) - cam_o.location).to_track_quat("-Z", "Y").to_euler()
    scene.render.filepath = str(CHECK_SIT_IMG)
    bpy.ops.render.render(write_still=True)

    for o in sim_objs:
        bpy.data.objects.remove(o, do_unlink=True)
    bpy.data.objects.remove(cam_o, do_unlink=True)
    arm_obj.location, arm_obj.scale = orig_loc, orig_scl
    print(f"Saved checks: {CHECK_DJ_IMG}, {CHECK_SIT_IMG}")


def main():
    if not INPUT_GLB.exists():
        raise FileNotFoundError(
            f"未找到基础 A-Pose 模型: {INPUT_GLB}\n"
            "请从原版仓库 Assets/Model3D/ 获取 hakimi_apose_clean.glb 放入 Assets/Model3D/，"
            "或通过环境变量 HAKIMI_APOSE_GLB 指定路径。"
        )
    clear_scene()
    mesh_obj = import_and_normalize_mesh()
    lm = measure_landmarks(mesh_obj)
    arm_obj = build_armature_35(lm)
    bind_weights_35(mesh_obj, arm_obj)
    actions_list = author_all_11_actions(arm_obj)
    export_hmd4_binary(mesh_obj, arm_obj, actions_list, OUT_BIN)
    bpy.ops.wm.save_as_mainfile(filepath=str(OUT_BLEND))
    render_checks(arm_obj, actions_list)


if __name__ == "__main__":
    main()
