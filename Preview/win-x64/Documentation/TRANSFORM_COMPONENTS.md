# EObject 内建 Transform 与 RectTransform

每个活 EObject 从创建起就拥有唯一的基础位置、旋转和缩放。基础数据属于 native World 的实体存储，随 EObject 创建/销毁；EObject 的 64 位句柄保持不变，数据由其唯一的 SoA 行持有。原生 AddTransform 保留为兼容的 pose 写入口，不会追加第二行；活对象不能移除基础 Transform。

C# 空 GameObject 默认带 Transform，`gameObject.Transform` 始终指向当前空间组件。`AddComponent<Transform>()` 复用现有组件，Transform 派生类型在同一对象上不能并存。`ReplaceTransform` 在同一 EObject 上转移组件包装，保留基础数据、父子关系与空间姿态，不重新创建实体。

RectTransform 位于 `dev.blade.ui`，继承 Transform。锚点、Pivot、SizeDelta 等 UI 扩展留在 UI 包中，不写入 EObject 的基础数据。其二维缩放与旋转接口是基础 TRS 的兼容视图，没有第二份缩放/旋转存储。挂接 UI 组件会把普通 Transform 升级为 RectTransform，而不是额外添加一个空间组件；仍有 UI 依赖时不能降级为普通 Transform。

```csharp
var owner = scene.CreateGameObject("Panel"); // 已有基础 Transform
var rect = owner.AddComponent<BladeEngine.UI.RectTransform>();
// owner.Transform 与 rect 是同一空间组件，EObject 和基础 pose 保留。
```

SceneTransfer v7 同时保存共享空间 pose 和已注册 UI 扩展，读取时以共享 pose 为准。旧文件场景仍可读取：缺少空间组件的旧空对象补 identity，旧 Canvas 的双份空间/UI 变换迁移后只应用一次。原生 opaque 内存快照用于当前版本、当前 World；保存文件通过 versioned SceneTransfer 迁移。

[Transform 回归检查](../Tools/UI/TransformChecks/README.md) 包含默认空物体、唯一性、升级/替换、依赖保护、原生行数与旧场景迁移。2026-11-26 实际 native Runtime 下 52 项通过；UI 96 项、包边界 90 项与冷启动 10 项也通过。
