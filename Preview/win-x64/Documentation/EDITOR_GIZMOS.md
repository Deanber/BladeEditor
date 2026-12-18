# Scene Gizmos 开发

BladeEditor 的 Gizmos 使用独立的 Editor C# 数据和回调，输出线段命令，再由原生 Editor 渲染管线绘制到 Scene。Game 不接收这些绘制命令。组件可视化分类与 Runtime 的 32 个 Layer、对象 Tag、场景资产分开管理。

接口名称和组织方式参考 Unity 的 [Gizmos](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/Gizmos.html)、[DrawGizmo](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/DrawGizmo.html) 与 [GizmoType](https://docs.unity3d.com/6000.0/Documentation/ScriptReference/GizmoType.html)。这里使用 `BladeEditor`、`BladeEngine` 和 `System.Numerics` 类型；下文说明 BladeEditor 实际实现的行为，没有提供完整 Unity API 或程序集兼容。

## 创建组件线框

将以下代码保存到 `Assets/Editor/SelectedTransformGizmos.cs`，选择 **Assets → Compile C# Scripts**。选中带有 `Transform` 的对象时，回调绘制 12 条立方体边和 1 条 +Z 射线。该回调只注册线框，组件图标可另行注册。

```csharp
using System.Numerics;
using BladeEditor;
using BladeEngine;

public static class SelectedTransformGizmos
{
    [DrawGizmo(GizmoType.Selected)]
    private static void Draw(Transform component, EditorGizmoContext gizmos)
    {
        gizmos.PackedColor = 0xff63d4ff;
        gizmos.DrawWireCube(Vector3.Zero, Vector3.One);
        gizmos.DrawRay(Vector3.Zero, Vector3.UnitZ * 2);
    }
}
```

项目 Editor 脚本编译后自动发现 `[DrawGizmo]`。方法必须是同步、非泛型的 `static void`，参数为组件和 `EditorGizmoContext`，或者下文的组件和 `GizmoType`。回调不要保留借用的 context，也不要启动异步绘制；下一次调用会复用并清空它。

## 显式注册 typed callback

工具可以从 `IEditorHost.Layers` 注册回调，也可以在所属编辑器上下文使用 `EditorLayers.RegisterComponent<T>`。以下辅助类可由工具初始化时 `Register(host)`、关闭时 `Dispose()`：

```csharp
using System;
using System.Numerics;
using BladeEditor;
using BladeEditor.Extensibility;
using BladeEngine;

public sealed class TransformWireRegistration : IDisposable
{
    private IDisposable? _lease;

    public void Register(IEditorHost host)
    {
        Dispose();
        if (host.Layers is { } layers)
            _lease = layers.RegisterComponent<Transform>(
                "Transform Wire", Draw,
                GizmoType.Selected | GizmoType.NonSelected);
    }

    private static void Draw(Transform component, EditorGizmoContext gizmos)
    {
        gizmos.Color = new Vector4(0.2f, 0.8f, 1, 1);
        gizmos.WidthPixels = 1.5f;
        gizmos.DrawWireSphere(Vector3.Zero, 0.5f);
    }

    public void Dispose()
    {
        _lease?.Dispose();
        _lease = null;
    }
}
```

公开注册入口包括：

```csharp
IDisposable RegisterComponent<T>(string displayName,
    Action<T, EditorGizmoContext> drawer, GizmoType gizmoType,
    EditorGizmoIcon? icon = null);

// IEditorLayerService 的非泛型入口：
IDisposable RegisterComponent(Type componentType, string displayName,
    Action<object, EditorGizmoContext> drawer, GizmoType gizmoType,
    EditorGizmoIcon? icon = null);

IDisposable RegisterAttributed(System.Reflection.Assembly assembly);
```

drawer overload 的 `gizmoType` 必须显式传入，保留现有 `RegisterComponent(type, name, null)` 图标注册代码的含义。Host 不依赖 World 程序集；Scene 实际只向匹配类别的活动、启用组件调用 drawer。

## `[DrawGizmo]` 与静态 `Gizmos`

也支持 Unity 常见的 `(组件, GizmoType)` 方法形状，通过当前 drawer 的静态 `Gizmos` 门面输出命令：

```csharp
using System.Numerics;
using BladeEditor;
using BladeEngine;

public static class TransformAxesGizmos
{
    [DrawGizmo(GizmoType.Selected)]
    private static void Draw(Transform component, GizmoType state)
    {
        Gizmos.color = new Vector4(1, 0.7f, 0.2f, 1);
        Gizmos.widthPixels = 2;
        Gizmos.DrawRay(Vector3.Zero, Vector3.UnitZ * 2);
    }
}
```

第二个参数提供当前真实选择状态的 flags。`Gizmos.color`、`matrix`、`widthPixels`、`depthTest` 和 `useTransformScale` 映射到当前 context；静态绘制方法对应下表。静态门面只在同步 drawer 回调中可用，离开回调使用会报错。

`[DrawGizmo(flags, typeof(SomeComponent))]` 可显式指定类别类型；方法第一个参数必须能够接收这个类型。发现阶段完成签名验证和委托绑定，每帧不再反射调用方法。无效声明或重复注册会使该批注册失败并回滚。

## 坐标与绘制状态

**端点默认处于组件 Transform 的局部空间。** Unity 代码里常见的世界坐标绘制需要适配；这里不要把组件世界位置再加到端点，否则会重复应用位移。

端点按以下顺序处理：`context.Matrix` → 可选的组件世界 scale → 组件世界 rotation → 双精度组件世界 position。`Matrix` 是额外的局部变换，默认单位矩阵。C# Scene 聚合保留双精度世界原点，生成三角形时先减去双精度相机原点，再转换为 float。

双精度原点保留到 C# 几何与协议传输；原生 Scene 相机和 GPU 的大坐标精度仍受现有后端约束，当前没有完成端到端大世界精度验证。

```csharp
gizmos.Matrix = Matrix4x4.CreateTranslation(0, 1, 0);
gizmos.DrawWireCube(Vector3.Zero, Vector3.One);

// 距离表示世界单位，忽略对象缩放；仍继承组件位置和旋转。
gizmos.UseTransformScale = false;
gizmos.DrawCircle(Vector3.Zero, Vector3.UnitZ, 3);
```

| 状态 | 默认值与含义 |
|---|---|
| `Color` | `Vector4.One`；RGBA 四个有限分量均在 `[0, 1]` |
| `PackedColor` | 同一颜色的 packed ABGR；最低字节为 R，最高字节为 A，例如不透明红色为 `0xff0000ff` |
| `Matrix` | `Matrix4x4.Identity`；必须全部为有限数值 |
| `WidthPixels` | `1.5f`，正的有限逻辑像素宽度；几何生成时乘一次 DPI scale，得到物理像素宽度 |
| `DepthTest` | `true`；与 Scene 深度比较，关闭后可穿过遮挡显示；线框不写入深度 |
| `UseTransformScale` | `true`；每条命令捕获该值，可在一次 drawer 中切换 |
| `GameViewportWidth/Height` | 当前 Game 输出尺寸，用于 camera 输出比例；不是 Scene 窗口尺寸 |
| `IsSelected` / `IsInSelectionHierarchy` / `IsActive` | 当前组件所属对象的选择状态，只读 |

`EditorGizmoContext` 提供 `DrawLine(from, to)`、`DrawRay(origin, direction)`、`DrawWireCube(center, size)`、`DrawWireSphere(center, radius, segments = 32)`、`DrawCircle(center, normal, radius, segments = 32)` 和 `DrawFrustum(center, fieldOfView, maxRange, minRange, aspect)`。`DrawFrustum` 朝局部 +Z，FOV 使用角度；它是通用透视辅助形状，内置 Camera drawer 另按相机真实镜头生成角点。

context 可以通过 `Reset(isSelected, gameViewportWidth, gameViewportHeight, isInSelectionHierarchy, isActive)` 复用；尺寸必须大于零。Reset 清空线段并恢复所有绘制状态。Scene 在每次 drawer 前复位；drawer 内禁止 Reset。每条 `EditorGizmoLine` 保存已应用额外 Matrix 的 `From/To`、packed ABGR `Color`、逻辑 `WidthPixels`、`DepthTest` 和 `UseTransformScale`。

## 选择规则与显隐

各个受支持的 flag 用 `|` 组合，命中任一条件即调用：

| `GizmoType` | 条件 |
|---|---|
| `Selected` | 组件所属对象就是当前选中对象 |
| `NonSelected` | 组件所属对象未被直接选中 |
| `InSelectionHierarchy` | 对象本身或其真实 parent 链中的某个祖先被选中 |
| `NotInSelectionHierarchy` | 对象未选中，且没有被选中的祖先 |
| `Active` | 当前在 Inspector 中激活；本编辑器单选模式下对应选中对象 |

`Pickable` 线框尚未实现，注册时会明确抛出 `NotSupportedException`。组件图标已有单独的拾取路径，不会使这些线框自动可拾取。

Scene 的 `Gizmos` 下拉菜单控制组件分类。ID 为 `component:{Type.FullName}`，显隐保存在项目 `.blade/editor-layers.json`。类别关闭时同时停止该类别的图标和线框；Runtime 的 Scene 图层过滤、对象活动状态及组件启用状态也会先行过滤。编辑器显隐不修改 Runtime Layer 或 camera culling mask。

## 图标、内置 drawer 与重载

图标注册与线框注册是独立 lease，可以针对同一组件类型合并。原 `RegisterComponent<T>(displayName, icon)` 保留图标行为；icon 为 null 时使用通用几何标记。drawer overload 未传显式 icon 时只贡献线框，`EditorLayer.HasIcon` 为 false；后来添加或移除图标 lease，会相应更新该值。不同 drawer 可以共用一个组件类别，完全相同的重复 drawer 会被拒绝。

Editor 为 Camera 和 Light 分别保留图标 lease，并注册 `Selected` drawer。Camera 线框使用实际透视/正交投影、物理镜头与 lens shift、near/far，以及 Game 输出和 ViewportRect 的比例；使用有效 TargetTexture 时按其完整尺寸计算。Light 绘制 Directional 方向标记、Point 范围球、Spot 内外锥与实际径向衰减范围。两者都设置 `UseTransformScale = false`，保持镜头距离和灯光范围的世界单位。

宿主在加载项目 Editor 脚本时调用 `Layers.RegisterAttributed(assembly)`，卸载时释放对应图层作用域中的 drawer、类型、委托和事件引用。旧的 `EditorGizmoDrawer` 引用会变成不可执行状态。扩展仍应及时释放手工注册返回的 lease；释放线框 lease 不会删除其他扩展持有的图标，释放图标 lease 也不影响独立线框。

## 数据管线与预算

```text
EditorLayer.Drawers
  → SceneComponentGizmos（调用回调，局部端点转双精度世界端点）
  → SceneGizmoLines（视锥裁剪、DPI 线宽、三角形条带和批处理）
  → SceneToolMesh（携带 DepthTest）
  → EditorRenderPublisher（DrawSceneToolOnly = 2）
  → 原生 Editor 的 Scene pass
```

这条链路使用 Editor C# 独立数据和原生 Scene 绘制，仅向 Scene pass 发布 Gizmos。绘制侧按颜色和 DepthTest 分批；相同结果会复用快照，注册快照也只在类别变化时重建。

默认每个 drawer 最多输出 **8192 条线**。超出预算、非法端点/矩阵/颜色等错误或回调抛出异常，会回滚当前 drawer 的全部输出，保留其他 drawer 的结果；绘制状态也会恢复。场景侧对同一 drawer 的持续错误限频记录，恢复后再次出错可以重新报告。

`SceneGizmoLines` 每帧最多尝试 **16384 条线、256 个批次**，达到预算后省略剩余输出并限频报告。近远平面与侧面裁剪在生成条带前进行；不可见、无效或屏幕长度为零的线不产生三角形。多个复杂 drawer 应控制分段数，避免长期占满场景预算。

Scene 相机与被选中 Camera 具有独立的裁剪距离。基础 Scene Far 默认为1000；开启自动扩展时，以选中相机真实镜头的完整远平面半径加上观察位置距离计算保守范围，使用带余量的二次幂桶（默认 Game Camera Far1000 会得到 Scene Far4096）。计算包含透视/正交、物理镜头、Lens Shift、Game输出/ViewportRect与RenderTexture比例，不继承物体scale，也不改写被选相机的Far/FOV。选择变化、属性修改、相机运动和场景替换都会刷新范围；离开相机选择后回到用户设置的基础Far。

靠近 Scene 相机 near/far 平面的线段还保留 float 精度裕量，防止 double 裁剪后经过 float GPU 投影又落到视锥外。far 裕量由实际float投影反解，保证Z/W不会舍入为清空深度1而被Less测试丢弃。透视端点同时按深度缩放XY，保持屏幕位置和像素线宽；不会通过关闭深度测试或放大相机框绕过裁剪。恰好在平面上的端点也容忍 world/view 双精度往返的数个ULP。真实超出Scene视野的边仍按视锥剔除，天空不写depth。

## Scene 相机设置

从 Scene 工具栏的 **Camera** 菜单调整视场角、近裁剪、基础远裁剪、移动速度和旋转灵敏度。**Auto Extend Selected Camera** 控制是否为选中相机自动扩展裁剪范围。也可从 **Scene → Viewport Settings** 打开面板，关闭 **Game Settings** 后修改 Scene 参数。

Near 必须为正数，Far 必须大于 Near。设置通过校验后按项目路径保存到 `EditorPrefs`。**Reset Camera Settings** 恢复参数默认值，工具栏的 **Reset** 负责复位观察姿态。Scene 观察参数独立于游戏相机和场景资产。
