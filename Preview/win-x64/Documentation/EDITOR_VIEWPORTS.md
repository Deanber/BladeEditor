# Game 输出与 Scene UI 编辑

Game 顶栏提供 Display、输出预设、显示缩放和 Size 面板。Free Aspect 随可用视口变化；固定分辨率使用所选像素尺寸；宽高比模式在可用区域内保持指定比例。Size 支持自定义分辨率或比例，Fit 与倍率只控制编辑器里的显示大小，超出空间时自动限制显示倍率，周围保留黑边。

输出设置按项目保存到用户 EditorPrefs。调整窗口大小不会覆盖固定分辨率。Game 相机比例、UI 布局、原生输出尺寸和运行时输入使用同一套逻辑尺寸；物理鼠标位置映射到该输出，黑边不参与游戏输入。固定分辨率在原生渲染服务使用缓存的独立颜色/深度目标，完成场景与 UI 后缩放呈现，不会把显示窗口宽高冒充所选分辨率。

Scene 顶栏右侧的 `UI` 开关控制编辑预览，位于 Camera 左侧。无需启动 Play：

- Screen Space Canvas 的设计框固定居中于 Scene 世界原点 `(0, 0, 0)`。框的比例由 Game 输出决定，逻辑尺寸由该输出和 CanvasScaler 决定，使用 Canvas 的 WorldUnitsPerCanvasUnit 映射到同一 XY 平面。调整 Scene 窗口不会改变设计框或 UI 布局。
- 在 Scene 中，设计框只标示输出范围。可以看见、选中并拖动框外的 UI，也可以把它拖回框内。Game 窗口和打包后的 Player 只显示框内部分。`RectMask2D` 和 `ScrollRect` 的局部裁剪在 Scene 中仍然生效。
- 点击顶栏 `2D` 锁定 XY 正交视角，保留当前观察中心、缩放和 UI 预览状态。中键平移、滚轮缩放，`F` 聚焦选中对象。退出 2D 会恢复进入前的 3D 视角。
- 选定 Game 分辨率后，可用 CanvasScaler 的 ReferenceResolution 设计尺寸，配合 RectTransform 锚点铺满设计框。在 Scene 中编辑同一组锚点、位置和尺寸后，Game 直接按同一布局显示，两个窗口不必等大。
- World Space Canvas 使用独立 Scene 相机投影和场景深度。
- 点击预览选择对应对象，空 Canvas 也可点击设计框边线选中，不执行运行时按钮或输入事件。编辑拾取不受运行时 RaycastTarget、GraphicRaycaster 或交互开关限制。
- Move、Rect 和 Transform 工具可对 UI 使用矩形拖动及角点调整；释放后提交一次 Undo/Redo，Esc 取消。由布局组驱动的尺寸仍由布局系统决定。
- Game 与 Scene 共用当前 Display 选择，Scene 图层过滤也作用于 UI；隐藏预览后可继续选择场景几何。

预览使用真实 UI 几何、字体图集、材质与原生 UiPass。场景绘制顺序为物体/网格、UI 预览、编辑手柄；Game 仍使用自己的 UI 帧。Scene 预览不会写回 Game 的 Canvas 像素矩形、缩放、Rect 布局缓存或滚动范围。

Scene 会根据可见的 Image 和 RawImage 在视口中的像素尺寸，通过 UiSprite.AssetId 从项目或包中读取更清晰的图片。缩放或裁剪时按实际 UV 范围计算所需分辨率，同一资源在一帧内共享纹理。预览纹理长边最多 2048 像素。若整帧超过 16 MiB 传输上限，编辑器会逐档降低预览分辨率。原图不可用时沿用场景内嵌的缩略图。预览不会替换场景或预制体里保存的图片数据。
