# GameObject 与 Hierarchy 创建菜单

Hierarchy 的 Create 按钮、右键菜单与顶栏 GameObject 使用同一份 `IEditorMenuRegistry`。Hierarchy 每次打开时读取 `GameObject/` 子树；3D Object、Camera、Light 和 UI 都由 provider 注册，没有另一份面板内置对象列表。

宿主公开 `GameObjectCreationMenu.Register`，路径相对于 GameObject。返回的 lease 控制菜单的生命周期：

```csharp
IDisposable registration = GameObjectCreationMenu.Register(
    host,
    "Custom/My Object",
    () => CreateMyObject(),
    priority: 300,
    canCreate: () => CanEditScene());

// 扩展卸载时释放；Hierarchy 和顶栏同时移除该项。
registration.Dispose();
```

底层也可直接调用 `host.Menus.Register("GameObject/Custom/My Object", ...)`。项目 Editor 脚本中的 `[MenuItem("GameObject/Custom/My Object")]` 及对应 validation 方法沿用现有自动发现机制，重新编译/卸载时由程序集 lease 一起清理。路径冲突、排序、执行时验证与失效处理均由同一 registry 负责。

注册回调负责实际创建，registry 不持有 World 或 Scene 类型，也不依赖 UI 包。默认 provider 使用 EditorScene 的创建操作，在执行时获取当前场景和选择，遵守停止 Play、脚本编译结束后才可编辑的条件。UI provider 位于 `dev.blade.ui/Editor/UiCreationMenus.cs`，由工作区编译，不进入游戏运行时 UI 程序集。

UI 菜单包括 Canvas、Panel、Image、Raw Image、Text、TextMeshPro、Button、Toggle、Slider、Scrollbar、Scroll View、Input Field、Vector Graphic 和 Event System。创建控件时优先使用选中的有效 UI 父级，否则复用可用 Canvas，没有 Canvas 时自动创建；需要时补 EventSystem。新对象自动选中并使用不重名的名称。自动 Canvas、EventSystem 和复合控件属于同一次场景修改，一次 Undo/Redo 可整体撤销/恢复；创建失败时回收本次新增对象。

仅注册菜单不会创建场景对象。Hierarchy 与顶栏均在执行时重新验证；旧弹出菜单或已移除的 `EditorMenuEntry` 无法再执行已卸载回调。
