# 反重力哈基米 · 音乐律动版 (Hakimi Music Edition)

[![.NET 10](https://img.shields.io/badge/.NET-10.0--windows10.0.19041.0-512BD4?logo=dotnet)](https://dotnet.microsoft.com/)
[![WPF](https://img.shields.io/badge/UI-WPF%20Native-0078D4?logo=windows)](https://learn.microsoft.com/dotnet/desktop/wpf/)
[![Blender](https://img.shields.io/badge/3D%20Rig-Blender%205.3%20%7C%2035%20Bones-F5792A?logo=blender)](https://www.blender.org/)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](./LICENSE)

在原版 [反重力哈基米桌面宠物](https://github.com/ylu574983-maker/gemini-hakimi-desktop-pet) 基础上深度进化的 **「音乐律动 × DJ 搓盘 × 独立大字扫光桌面歌词」** Windows 原生 .NET 10 WPF 桌面宠物。

> An enhanced native Windows WPF 3D/2D desktop pet upgraded with a 35-bone real-time skinned rig (including wrists, sleeves, secondary hair & ear tips), native 3D starlight headphones / cyber sunglasses / dual-turntable EQ DJ deck, zero-dependency WASAPI loopback beat detection, WinRT SMTC multi-player sync, and a standalone transparent sweep-lit desktop lyrics overlay.

---

## ✨ 预览

| 35 骨两段式 DJ 搓盘 & 单手扶耳机监听实拍（Blender 1:1 模拟台） |
| :---: |
| ![35-bone DJ rig showcase](docs/images/dj_35bone_showcase.png) |

---

## 🚀 核心功能

### 1. 35 骨高精度实时 3D 骨骼与王牌 DJ 演出
- **从 26 骨升级至 35 骨**（前 26 骨索引 100% 兼容，`Head` 仍为索引 5），新增：
  - `Hand.L / Hand.R`：独立手腕与手掌骨，折腕压平掌心搓黑胶、敲打击垫；
  - `Sleeve.L / Sleeve.R`：广袖重力垂摆骨（清除裙摆误绑定，抬手不翘角）；
  - `Hair.L_2 / Hair.R_2 / Hair.Back_2`：二级发梢波浪；
  - `Ear.L_Tip / Ear.R_Tip`：猫耳尖 Q 弹抖动。
- **11 套无缝循环骨骼动作**：保留原版 9 套（`idle` / `walk` / `happy` / `work` / `sit_work` / `chill` / `angry` / `sleep` / `drag`），新增王牌 **`dj`（48 帧：前半周期双手压掌搓双盘切推子，后半周期右手稳搓左盘 + 左手优雅扶星空耳机监听）** 与 **`music_chill`（36 帧：慢歌戴耳机轻摇）**。

### 2. 原生 WPF 3D 动态音乐道具（零 WebView / 零外部依赖）
- **发光星空头戴耳机**：实时绑定 `HeadBoneMatrix3D`，跨猫耳零穿模，耳罩光环随音频能量呼吸。
- **赛博霓虹墨镜**：燃曲时从额前丝滑下滑戴上，镜框随重低音闪烁青 / 粉紫光。
- **迷你双转盘 DJ 打碟台**：燃曲/演示模式下升起，左黑胶盘带周期性 **真实搓盘往复回拉（Scratch）**，右盘顺滑自转，配 **7 段实时发光 EQ 频谱柱** 与 **2×4 RGB 鼓点打击垫**；坐桌办公时自动保留耳机敲代码、不升起打碟台避免冲突。

### 3. 零依赖 WASAPI Loopback 节拍与频谱引擎
- 纯原生 COM P/Invoke 捕获系统默认音频输出（停播 3 秒自动释放 COM，0% CPU）。
- 7 段二阶 Biquad 带通滤波 + 动态阈值鼓点脉冲检测 + 施密特触发器防抖区分 **慢歌（耳机）** / **燃曲（墨镜 + DJ 台）**。
- 内置 **128 BPM 赛博 DJ / 78 BPM 慢歌演示波形合成器**，不开播放器也能右键一键试玩！

### 4. WinRT SMTC 多播放器监听 + 独立大字扫光桌面歌词
- **多播放器智能优先级**：正在播放的 Apple Music > 任意正在播放的系统媒体（网易云 / QQ音乐 / Spotify / PotPlayer / 浏览器等）> 暂停的 Apple Music > 系统默认会话。
- **三级实时歌词引擎（纯只读）**：Apple Music `INetCache` 本地 TTML → LRCLIB → 网易云公开歌词（自动对齐 `tlyric` 中文翻译）。
- **独立无边框「哈基米大字桌面歌词浮窗」**：
  - 平时全透明无底框，仅显示 **28px 粗体主行（可调 18~44px）+ 副行（译文或下一句预告）**，配高对比柔光阴影；
  - **60fps 逐行渐变扫光**（慢歌冰青白 / 燃曲粉紫白）+ 切行 200ms 上浮淡入动画；
  - 鼠标悬停浮现暗紫毛玻璃控制条，支持拖拽记忆位置、`A-/A+` 调字号、`-0.5s / 0.0s / +0.5s` 单曲偏移微调（按歌持久化）、切歌暂停与 **`🔓/🔒` Win32 鼠标点击穿透锁定**（桌宠右键或托盘可随时解锁）。
- **底部悬浮迷你曲目歌词胶囊**：自转圆形专辑封面、歌名、Vibe/BPM 徽章、2px 细进度条、上下首、播放暂停、一键切 Vibe 与 `词` 快捷开关。
- **智能防打断**：放歌/打碟/演示期间禁止随机打盹、键鼠闲置休眠与扛着 DJ 台乱飘。

### 5. 完整继承原版核心体验
- 2D / 3D 无缝切换、8 套 2K 表情贴图 + 自动眨眼、拎后脖颈单摆物理、反重力双池（Gemini / Claude）Token 与配额监控 HUD、番茄钟与喝水提醒。
- **独立隔离运行**：互斥锁与配置目录为 `%LOCALAPPDATA%\HakimiMusicEdition\`（首次运行若无配置会只读迁移原版 `state.json`），可与原版和平共存。

---

## 📦 下载与运行

前往 [GitHub Releases](https://github.com/ylu574983-maker/gemini-hakimi-music-pet/releases/tag/v1.0.1) 下载：

1. **`HakimiMusicPet-v1.0.1-win-x64-portable.zip`** — **免安装自包含便携版**（内置运行时，解压后双击 `HakimiMusicPet.exe` 即可运行）。
2. **`HakimiMusicPet-v1.0.1-win-x64-framework-dependent.zip`** — **轻量框架依赖版**（需安装 [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)）。
3. **`HakimiMusicPet-v1.0.0-35Bone-Blend-Assets.zip`** — **35 骨 3D 二创资产包**（位于 `v1.0.0` Release，含 `hakimi_rigged_35.blend`、贴图及 `rebuild_35bone_rig.py` 重建脚本）。
4. **`SHA256SUMS.txt`** — 以上压缩包的 SHA-256 校验值。

### 从源码编译
需要 Windows 10/11 与 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)：

```powershell
git clone https://github.com/ylu574983-maker/gemini-hakimi-music-pet.git
cd gemini-hakimi-music-pet
dotnet build -c Release
.\bin\Release\net10.0-windows10.0.19041.0\HakimiMusicPet.exe
```
或直接双击 `启动哈基米音乐律动版.bat`。

---

## 🖱️ 快捷操作
- **左键单击**：弹出 / 收起 反重力实时监控 HUD
- **左键拖拽**：拎起后脖颈移动（单摆物理反馈）
- **右键 → `🎵 音乐律动与歌词`**：
  - 一键试玩 **`🎉 试玩演示：赛博 DJ 蹦迪 (128 BPM)`** / **`🎧 试玩演示：慢歌星空耳机`**
  - 开关独立大字桌面歌词、穿透锁定、调字号（22 / 28 / 34 / 40px）、重置到底部居中
  - 切换 Vibe 偏好（自动感知 / 锁定星空耳机 / 锁定赛博 DJ 打碟台）
- **大字歌词浮窗**：悬停显示控制栏并可拖拽；锁住点击穿透后可通过 **桌宠右键菜单** 或 **系统托盘菜单** 一键解锁。

---

## 🔒 隐私与致谢
- **零凭据读取与零遥测**：WASAPI 音频分析与 Antigravity 日志监控均 100% 在本机完成，不上传任何音频流、对话正文或凭据；仅在启用在线歌词匹配时向 LRCLIB / 网易云公开接口查询歌曲标题与歌手。
- **开源协议**：[MIT License](./LICENSE)。角色为中文互联网社区二创的「反重力哈基米 / Gemini」同人风格形象，二创设定致敬原画设 ZipZipPipe，仅作学习与个人桌面陪伴用途。
