# C# UGUI、SDF 文本与矢量绘图

游戏 UI 使用独立的 `dev.blade.ui` 包，规范源码位于 `Editor/SourcePackages/dev.blade.ui`，随 Editor 分发到 `Packages/dev.blade.ui`，编译为 `BladeEngine.UI.dll`。控件、布局、事件、文字、字体、矢量绘图、渲染数据和传输按目录归类；Scripting 接线源码位于包内 `Integrations/Scripting`，由运行时工程引用。World 不包含 UI 实现，也不反向依赖 UI 包。

`UiSystem.Build` 负责布局、Canvas 排序、输入命中和绘制快照；原生 `UiPass` 在场景管线与后处理之后绘制独立叠加层。Screen Space Overlay 不测试场景深度；Screen Space Camera 和 World Space 在可用时测试场景深度，不写深度。UI 不经过场景材质、灯光或后处理，也不依赖 Unity 或 AppGraph。

## 运行时覆盖层的复用边界

同一渲染流应持续使用一个 `UiSystem`。对仅含 Screen Space Overlay 的运行时画面，`Build` 会检查当前场景的可见性、层级顺序、几何输入和交互状态。每次调用后可读取 `LastBuildStatistics`，用 `LayoutGroupsReused`、`GraphicsReused`、`GraphicsBuilt`、`DrawBuffersReused` 区分布局命中、图元复用、实际绘制和整帧缓冲复用。

- 水平、垂直和网格布局按配置及有序子项尺寸复用测量结果，父矩形变化时重新排列。未由布局控制的尺寸也参与比较。
- Image、没有自定义回调的 RawImage、VectorGraphic 和使用系统字形布局的 Text 可复用上次提交的顶点范围。局部变化时按绘制顺序拼接，重新绑定纹理并合批。路径命令和精灵像素允许原地编辑，检查这些可变数据仍会产生扫描开销。
- 射线命中和交互状态每次更新。自定义绘制、原生 TMP 重建和动态控件仍执行回调。输出相同时可共享不可变缓冲，场景传输会跳过重复的 UI 消息。重连后首帧重新发送。
- 相机、世界空间、混合投影和 Scene 预览使用完整构建路径。缓存不跨场景共享。构建失败时保留上一帧已完成的绘制范围。

## 屏幕图层合成

需要直接呈现时，复用 `UiComposition` 和不可变的 `UiTexture`，每帧只记录当前变换、裁剪、颜色和顺序。目标矩形及裁剪使用左下原点的像素坐标，纹理 UV 为归一化坐标。下面的 `viewport` 是已绑定窗口的 `GameViewport`，`overlay` 是不含深度前缀的 `UiFrame`。

```csharp
var layers = new UiComposition(width, height);
void Present(float x, float opacity)
{
    layers.Begin(width, height);
    layers.Draw(background, new(0, 0, width, height));
    layers.Draw(image, new(0, 0, 320, 180),
        transform: System.Numerics.Matrix3x2.CreateTranslation(x, 20),
        clip: new(0, 0, width, height), tint: new(1, 1, 1, opacity));
    layers.Draw(overlay, new(0, 0, width, height));
    viewport.QueueUi(layers);
}
```

纹理按 ID 和修订号驻留，内容改变时使用 `WithPixels` 创建新版本。GLY1 轮廓直接交给 GPU，未采样图集不进入纹理缓存。几何不变时复用顶点缓冲，纹理绑定和绘制仍正常执行。仅有一个完整画布时可直接调用 `viewport.QueueUi(frame)`，省去图层转换。CPU 数组接口 `UiImageBlitter.Composite` 保留返回时可读的同步语义。

## 动画工作预算

`BladeEngine.Looping.FrameWorkPlan` 为每条动画流独立维护预算。宿主传入可用核心数、内存、显示器实际刷新率和处理像素数。每帧在完成绘制后调用 `Observe`，统计调度、计算与显示开销，排除主动限帧等待。仅实际并行分行时传入 `parallel: true`。等待下一帧的周期由当前 `FrameRate` 决定。

高刷新设备可从高刷新档启动。每八帧剔除最快和最慢样本，再根据负载回落到能维持的档位。持续有余量时逐档上探，最高到显示器刷新率。240 Hz 设备可使用 60、80、120、240 Hz，持续超载时还可降为 30 Hz。目标档位只决定调度预算，实际流畅度应以帧间隔分位数、首帧等待及显示提交记录验证。

## 组件与场景

现有 RectTransform、CanvasScaler、CanvasGroup、RectMask2D、布局组、ContentSizeFitter、Image、RawImage、Button、Toggle、Slider、Scrollbar、ScrollRect、InputField 和 EventSystem 继续使用同一条链路。新文字与矢量 Graphic 自动参与 Canvas 排序、变换、遮罩、拾取和场景序列化。

每个 EObject 内建基础 Transform 数据，新空物体默认拥有一个 Transform 组件视图。UI 包的 RectTransform 继承 Transform，自动添加 UI 时原位升级这个视图，保持同一实体、空间 pose 与父子关系，不会并存第二个 Transform。锚点、尺寸、pivot 等 UI 扩展留在 UI 包；旧 2D `LocalScale` 和 `Rotation` 属性直接映射基础 scale 的 XY 与局部旋转 Z。Transform 家族不可移除；解除 UI 组件依赖后，可用 `ReplaceTransform<Transform>()` 换回普通视图。v7 场景分别保存共享空间 pose 和 UI 扩展，并继续读取旧场景。

Scene 中的 Screen Space Canvas 是位于场景 XY 平面、中心固定在世界原点的设计画布。设计尺寸由 Game 输出区域与 CanvasScaler 计算，再按 `WorldUnitsPerCanvasUnit` 统一转换为世界单位。Scene 窗口的宽高比不会改变设计尺寸。根 RectTransform 的二维缩放与旋转作用于内容，设计边框保持 Game 区域的比例。World Space Canvas 则继续使用完整空间 TRS。

`UiSystem.BuildPreview` 按 Canvas 设计矩形计算布局，允许在 Scene 视口内显示和拾取超出设计框的内容。`RectMask2D` 和 `ScrollRect` 仍按各自的范围裁剪。Game 窗口和打包后的 Player 使用 `UiSystem.Build`，绘制与输入命中都受 Canvas 根矩形限制。

`UiCanvasPreviewPlane.TryCreate` 提供这一个共享设计面：逻辑矩形、世界 bounds/center/normal/corners、正向投影与射线反算供预览、拾取和 Rect 手柄共用。空 Canvas 也绘制细设计框；框不产生 Graphic 输入命中，编辑预览不改写 Game 的 Canvas、RectTransform 或 ScrollRect 派生缓存。

2D 模式提供正交平移、缩放及 F 聚焦，修改直接映射到 Game 的同一份 RectTransform 数据。操作见 [Game 输出与 Scene UI 编辑](../Editor/docs/EDITOR_VIEWPORTS.md)。

`dev.blade.ui/Editor/UiCreationMenus.cs` 将 Canvas、控件、TMP 文本、矢量图形和 EventSystem 注册到统一的 GameObject 创建目录，Hierarchy Create、右键与顶栏共用。控件创建自动选择有效 UI 父级、补齐 Canvas/EventSystem，并以一次场景修改参与 Undo/Redo；公开注册接口见 [对象创建菜单](../Editor/docs/EDITOR_OBJECT_CREATION.md)。

## RenderCore 与 GPU 绘制

`dev.blade.ui` 管理 C# 控件、事件、布局、轮廓和几何数据。游戏与 Scene 预览由 `Renderer/UiPass` 消费 UI 帧。编辑器与独立 Page 使用 `RenderCore/Drawing/DrawService`。两者都使用所属渲染设备上的 `GlyphAtlasPass`，按需生成距离场图集并缓存。编辑器圆角、三角和折叠箭头使用像素着色器计算覆盖率。

Windows 默认单行文字通过包内 `Native/Text.cpp` 获取 DirectWrite 布局和轮廓。自定义字体、换行和富文本使用 TMP 路径。动态字形按图集页提交，每个字形以一个四边形采样图集。SDF 边缘宽度采用物理像素，保留小数字号、字距和 DPI 缩放。静态图片和预烘焙字体仍支持 RGBA8。

编辑器、Page 和屏幕叠加 UI 的不透明 SDF 文字支持 RGB/BGR 子像素抗锯齿。创建窗口渲染服务时读取 Windows ClearType 开关和排列，X11 读取 `Xft.rgba`。DX11、DX12 和支持 `dualSrcBlend` 的 Vulkan 设备在水平方向按三个子像素的位置采样距离场，做覆盖率 Gamma 补偿后使用双源混合。一个字形批次仍只绘制一次。

子像素模式要求最终输出与屏幕物理像素一一对应。半透明文字、旋转文字、世界和相机空间 Canvas、缩放的 Game 视图以及普通离屏绘制使用灰度抗锯齿。设备缺少双源混合能力或系统未提供水平子像素排列时也使用灰度。调整系统字体平滑设置后，重新打开窗口即可应用。

新版本在 BUI3 的绘制命令中以模式位 `0x100` 表示轮廓输入，低字节仍为图片或 SDF。对应纹理槽携带按 256 个 uint32 对齐的 GLY1 数据，包含实际页尺寸、字形区域、扩散范围、覆盖模式和轮廓线段。旧渲染器会拒绝新增的模式位。分发时请同时更新 UI 包、Windows 文字桥、原生 Runtime 和 Rendering。

仅在显式读取字形 `UiTexture.Pixels` 或调用 `UiImageBlitter.Composite` 时使用同步离屏 GPU 读回。这两个数组接口要求部署原生 Rendering，Windows 使用独立 DX11 上下文，Linux 使用 Vulkan。正常 UI 提交直接使用当前设备，避免同步读回。通用 TextCore 的离线字体像素访问和非 UI 的 3D 材质快照仍可独立生成 CPU 像素。

`UiImageBlitter.Composite` 的裁剪参数采用目标像素坐标，左、上边界包含在内，右、下边界排除在外。拖动或旋转时应传入覆盖此次绘制的最小矩形。RenderCore 按目标数组的原始行跨度上传这个区域，在同一次提交中绘制和记录读回，只把结果写回区域内。逆变换仍接收整张目标画布的绝对坐标。源图保留完整的双线性采样范围，引擎按尺寸和像素内容复用近期的不可变源图，因此原地修改源数组也能生效。

该接口返回时像素必须已经可读，调用线程仍需等待 GPU。如果后续只需要在屏幕上显示结果，优先将纹理和变换交给 `UiGeometry.DrawTexture` 或 `GameViewport.QueueUi`，让渲染器直接合成。需要性能对照时可运行 [局部合成基准](../Tools/UI/Checks/README.md#局部合成基准)。

## 文本

`Text`、控件内的标签和 `TextMeshProUGUI` 共用字体布局和绘制实现。`TextMeshProUGUI` 是 Blade 的 TMP 风格组件，使用自己的字体资源和 GPU SDF shader；它不加载 Unity 的 TMPro 程序集或 TMP 字体资产格式。

```csharp
using BladeEngine.UI;

// 使用项目自带且允许分发的字体；路径以应用当前工作目录解析。
var latin = UiFontAsset.Load("Assets/Fonts/Regular.ttf");
var chinese = UiFontAsset.Load("Assets/Fonts/Chinese.ttc");
latin.Fallbacks.Add(chinese);
UiFontAsset.Default = latin;
// 可分别注册 regular/bold/italic 的真实字体文件。
UiFonts.Register("Project Font", latin);

var canvas = UiFactory.CreateCanvas(scene);
canvas.GetComponent<Canvas>()!.RenderMode = CanvasRenderMode.ScreenSpaceOverlay;
var label = UiFactory.CreateElement(scene, canvas, UiElement.TextMeshProUGUI);
var text = label.GetComponent<TextMeshProUGUI>()!;
text.FontAsset = latin;
text.Value = "Blade UI — <color=#60CFFF>矢量字体</color>";
text.FontSize = 32;
text.Alignment = TextAlignment.MiddleCenter;
label.GetComponent<RectTransform>()!.SizeDelta = new(600, 80);
```

`FontAssetPath` 是可保存的字体文件路径；`FontAsset` 是进程内显式引用，不作为字体文件数据写入场景。未指定字体时，可解析常见系统字体；Windows 自动路径包含 Segoe UI 和微软雅黑回退。跨机器分发时应显式提供项目字体。`UiFonts.Register` 可以为 family 和 FontStyle 注册独立资源。

TrueType 读取器支持 TTF 和 TTC 首个 face、cmap format 4/12、水平度量、简单与复合 glyf、二次贝塞尔轮廓和传统 kern 表。距离场直接从轮廓生成；采样默认 48、spread 默认 6，按需分配 512×512 图集页。图集有页数上限，旧帧保留不可变轮廓快照，新字形发布同 ID 的新 revision。`Prewarm` 批量生成字形，测量只读取度量，不创建图集。

支持 Unicode scalar、中文回退、换行、空白处自动折行、九宫格对齐、行距、字符间距、kerning，以及 `<color=#RRGGBB>` / `<color=#RRGGBBAA>` / `<size=32>` 富文本。单次布局最多 8192 个 scalar。SDF 在 GPU 以导数计算边缘过渡，每个可见字形通常输出一个 quad，相邻同图集/材质合批。

```csharp
// 同一文字控件也可直接填充 TrueType 轮廓，不经过位图图集。
text.RenderMode = UiTextRenderMode.Vector;
```

当前没有 OpenType GSUB/GPOS shaping、双向文字排版、彩色 emoji、CFF/OTF、可变字体轴或完整 TMP 富文本/材质兼容。InputField 沿用当前输入事件，不包含平台 IME 组合窗口、剪贴板和完整选择编辑。SDF 支持抗锯齿；直接轮廓模式使用普通三角形填充，未实现独立的解析边缘抗锯齿。

## 矢量绘图

`UiPath` 保存 Move/Line/Quadratic/Cubic/Close 命令，`UiDrawingContext` 提供填充、描边、矩形、圆角矩形、椭圆与矩阵栈。填充支持 Nonzero/EvenOdd、多个轮廓、孔洞和自交；描边支持 miter/bevel/round join 与 butt/square/round cap。曲线按误差自适应细分，路径和细分均有复杂度上限。

```csharp
var icon = UiFactory.CreateElement(scene, canvas, UiElement.VectorGraphic);
var graphic = icon.GetComponent<VectorGraphic>()!;
graphic.ViewBox = new(0, 0, 100, 100);
graphic.Path = new UiPath().MoveTo(50, 95).LineTo(95, 5).LineTo(5, 5).Close();
graphic.Fill = new UiBrush(new UiColor(0.2f, 0.7f, 1));
graphic.Stroke = new UiBrush(UiColor.White);
graphic.StrokeThickness = 2;
```

自定义 `Graphic.BuildGeometry` 内可直接创建 `UiDrawingContext(geometry)`，或调用 `DrawTriangle`、`DrawTexture`；所有命令保持透明元素的画家顺序。`UiDrawingContext(geometry, localClip)` 可额外限制局部绘制矩形。

这一层提供 DrawingML 类绘图系统所需的保留路径与绘制原语。Office Open XML DrawingML 文档解析、预置形状公式、主题、图表、样式/模板、数据绑定和完整文档兼容尚未实现；不把原语支持称为完整 DrawingML 框架。

## 帧和原生叠加层

`UiVertex` 仍为 16 字节 XY/Depth/RGBA。`UiFrame` 增加一一对应的 float2 UV、有序 `UiDrawCommand` 和不可变 `UiTexture`。材质模式为 Solid=0、Image=1、SignedDistanceField=2；命令连续覆盖顶点，并在深度 UI 与 Overlay 的分界处分批。图片直接生成带 UV 的 quad，不再扫描像素拆分矩形。

有纹理时 `UiWire` 使用 BUI3：24 字节 header（magic/version/vertexCount/depthVertexCount/commandCount/textureCount），随后 vertices、UV、commands，以及每张图的 ID/revision/width/height/RGBA8。像素 row 0 和 UV 原点均位于底部。纯色帧继续使用旧格式。单条传输上限 16 MiB；帧纹理数量上限 128，原生资源预算 64 MiB。

`BladeRenderFrameView` v3 在 v2 尾部追加 UV/commands/textures。Runtime 快照与 Rendering 分别拥有自己的 CPU 数据，提交返回后不借用 C# 像素。v1/v2 调用方继续使用旧纯色 UI；大小按各版本边界读取。GPU 图集缓存按 `(id, revision)` 索引，稳定帧复用纹理和顶点容量；资源通过 Core context 租约退休，沿用宿主的真实 GPU 完成点，不增加稳定帧 WaitIdle。

World Space 延续现有 CPU 投影后提交屏幕三角形的方式；当前 UV 在屏幕空间线性插值，尚未加入强透视变形所需的透视校正属性。Screen Space Overlay 是本次独立叠加层的主要验证路径。

独立 C++ AppGraph UI 继续采用自己的事件驱动刷新，见 [App UI 架构](APP_UI_ARCHITECTURE.md)。两者复用 Core/RHI 资源能力，拥有各自的 UI 树和调度方式。

## 构建与验证

```powershell
dotnet build Runtime/BladeEngine.Runtime/BladeEngine.Runtime.csproj -c Release --artifacts-path out/ugui-managed-build
dotnet run --project Tools/UI/Checks/BladeUiChecks.csproj -c Release --artifacts-path out/ugui-managed-build -- --emit-payload out/ugui-overlay-frame.bin
cmake -S . -B out/ugui-checks-clean -DBLADE_BUILD_EDITOR=OFF -DBUILD_TESTING=OFF -DBLADE_BUILD_UI_CHECKS=ON
cmake --build out/ugui-checks-clean --config Release --target BladeUiProtocolTests BladeUiOverlaySmoke --parallel 4
ctest --test-dir out/ugui-checks-clean -C Release -R "^BladeUi" --output-on-failure
```

持续回归与演示帧生成代码位于 [Tools/UI/Checks](../Tools/UI/Checks/README.md)，原生协议与像素检查位于 [Tools/UI/NativeChecks](../Tools/UI/NativeChecks/README.md)。它们随仓库分发；`BLADE_BUILD_UI_CHECKS` 可独立开启，不依赖本地、未分发的 `Tests/` 套件。验证范围包括真实字体轮廓、中文 fallback、图集版本、布局与 UV 裁剪、命令顺序、深度分界和场景字段往返；原生验证覆盖 BUI3 深拷贝、旧版本兼容、非法输入和 GPU 像素。

独立包迁移另见 [包边界与冷启动检查](../Tools/UI/PackageChecks/README.md) 和 [Editor 源码包检查](../Tools/EditorPackages/Checks/README.md)。2026-11-26 拆包验证：UI 96 项、冷启动 10 项、组件依赖、旧场景与 UI 工厂创建边界 90 项、分发与脚本集成 146 项通过；内置/嵌入 framework 与 UI 的四种组合均实际构建并确认引用同一 World。工厂检查包含 Canvas/EventSystem 唯一命名、活动系统复用和生命周期回调失败后的完整新增层级清理。拆包前后导出的 UI 帧 SHA256 相同，实际 DX12 Editor 编译、启动、提交和关闭正常，退出码为 0。

统一空间组件的持续回归见 [TransformChecks](../Tools/UI/TransformChecks/README.md)：52 项通过；完整原生 Runtime 上的 UI 96 项、包边界 90 项和冷启动 10 项复测通过。实际内置 WorldPipeline 的 GPU 分层检查验证世界 → Scene UI → 工具的像素顺序及 Game 隔离，DX11、DX12、Vulkan 三种后端全部通过。

Scene 设计画布的布局、拾取与预览检查见 [SceneUiPreviewChecks](../Tools/Editor/SceneUiPreviewChecks/README.md)。

2026-11-26 Windows x64 验证：C# 集成 89 项、原生协议与所有权 279 项、独立 CTest 4/4 通过；Runtime/Protocol/Editor 构建无警告或错误。DX11、DX12、Vulkan 的图片方向、SDF、矢量文字、遮挡顺序、纹理修订与稳定帧 GPU 分配检查通过。真实 C# 演示帧为 640×360、1,587 顶点、6 条命令、3 张纹理；截图位于 `out/ugui-validation`。Linux 源码路径保留，本次未进行 Linux 实机验证。
