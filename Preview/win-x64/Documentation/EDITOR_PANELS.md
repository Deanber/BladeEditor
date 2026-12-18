# 编辑器面板与设置

将 C# 扩展放在项目的 `Assets/Editor` 目录，选择 **Assets → Compile C# Scripts**。宿主在 UI 线程自动注册带有 `[SettingsProvider]` 或 `[SettingsProviderGroup]` 特性的方法返回的设置页，再初始化项目的 `IEditorModule` 模块。编译与注册错误可在 **Window → Console** 查看。

## 内置入口

**Edit → Project Settings…** 打开项目设置，**Edit → Preferences…** 打开个人偏好。两个窗口可独立停靠。左侧按注册路径分层显示页面按钮，右侧显示选中页面的表单。窗口较窄时，点击 **Categories** 返回页面列表。**Layout** 菜单可保存和恢复停靠布局。

在列表上方点击 **Search settings…** 或按 `Ctrl+F` 搜索。搜索默认匹配路径、按钮名称和关键词，忽略大小写。用空格分隔多个词时，每个词都要匹配。例如输入 `graphics native aa` 可找到 **Graphics → AMD FSR**。点击 **×** 清空搜索。

打开项目后，在编辑模式下修改项目设置。Play 和脚本编译期间暂停修改，仍可查看 AMD FSR 和全局光照的视口诊断。下列文件均位于项目的 `ProjectSettings` 目录。

| 项目设置页面 | 可调整的内容 | 保存方式 |
| --- | --- | --- |
| Player | Play 运行时、新场景精度和目标帧率 | 修改后写入 `Editor.json` |
| Tags and Layers | 标签和 32 个图层名称 | 修改后写入 `Editor.json` |
| Graphics | 视口渲染质量、缩放、MSAA、HDR、调色和 Bloom | 应用后写入 `RenderPipeline.json` |
| Graphics → AMD FSR | FSR 模式，查看 Scene 和 Game 的实际渲染路径和回退原因 | 与 Graphics 共用 `RenderPipeline.json` |
| Graphics → Global Illumination | 探针间距、追踪距离、质量、刷新和调试视图 | 点击 **Save** 写入 `GlobalIllumination.json`，**Revert Changes** 放弃尚未保存的修改 |
| Graphics APIs | Windows 图形后端的尝试顺序 | 手动顺序写入 `WindowsGraphicsApis.txt`，恢复自动模式会删除该文件。下次启动生效 |

**Preferences** 中的 **General** 控制资源自动刷新，**Appearance** 调整界面缩放和字号，**External Tools** 选择 C# 和着色器共用的外部编辑器。修改后通过 `EditorPrefs` 保存，供当前用户在不同项目中使用。

在 **Edit → Preferences… → Appearance → Font Size (pt)** 输入基础字号并按 Enter，范围为 7.5–12.0 磅，精度为 0.1 磅。默认 10.0 pt 在 96 DPI、100% UI 缩放时约为 13.3 像素。标题和正文保留各自与基础字号的磅数差。**UI Scale (%)** 同时缩放文字和控件。原生编辑器使用 DirectWrite 排版和 SDF 字形图集绘制，字号设置不影响游戏内的字体。

## 预制体和场景实例

把 Hierarchy 中的物体拖到 Project 文件夹即可创建 `.bladeprefab`，原物体会关联到新资源。把资源拖回 Scene 或 Hierarchy，或选择 **Instantiate in Scene**，可以创建更多实例。Hierarchy 中关联的物体显示为蓝色，来源丢失时显示为红色。旧版场景中已经展开为普通物体的副本没有来源标识，编辑器会保留它们的原始数据。

双击 Project 里的预制体、点击 Hierarchy 实例右侧的箭头，或点击 Inspector 的 **Open**，即可在 Scene 视口中单独编辑源资源。选中关联的子物体后点击 **Open** 会定位到对应子物体。**Select** 会在 Project 中定位源资源。隔离编辑有独立的撤销历史。按 `Ctrl+S` 保存，点击顶部的场景名称或按 `Esc` 保存并返回，点击 **Discard** 放弃上次保存后的修改。返回后会恢复原场景的选择和视角。

场景中的属性、组件和子物体可以单独修改。Inspector 中带星号的实例有本地修改。编辑源资源会更新未覆盖的内容，实例根节点的位置和旋转随场景保留。**Overrides → Revert All** 还原该实例，**Apply All** 把修改应用到源资源，**Unpack Prefab** 解除关联并保留当前内容。源文件暂时不可用时，场景仍可加载上次保存的实例。若要把一个已关联的实例保存进另一个预制体，先解除该实例的关联。

## 注册设置页面

每个页面由一个 `SettingsProvider` 描述。`SettingsScope.Project` 对应项目设置，`SettingsScope.User` 对应个人偏好。路径用 `/` 划分层级，同一作用域内的完整路径必须唯一。页面按钮默认使用最后一段路径作为名称，可通过 `label` 覆盖。仅用于分组的中间路径无需单独注册。

在 `Assets/Editor/CaptureSettings.cs` 中加入以下代码。编译后，**Project Settings → Graphics** 下会出现 **Capture** 子页，Graphics 表单也会自动生成通往这个子页的按钮。示例将截图工具的输出目录保存在当前项目中。

```csharp
using System.IO;
using BladeEditor;

public static class CaptureSettings
{
    [SettingsProvider]
    private static SettingsProvider CreatePage()
    {
        string directory = Path.Combine(EditorContext.CurrentHost!.ProjectDirectory, "ProjectSettings");
        string file = Path.Combine(directory, "CaptureFolder.txt");
        string folder = "Captures";
        return new SettingsProvider("Project/Graphics/Capture", SettingsScope.Project, ["screenshot", "output"])
        {
            activateHandler = _ => folder = File.Exists(file) ? File.ReadAllText(file) : "Captures",
            drawHandler = fields => fields.Text("Output Folder", () => folder, value =>
            {
                if (string.IsNullOrWhiteSpace(value)) return false;
                Directory.CreateDirectory(directory);
                File.WriteAllText(file, value.Trim());
                folder = value.Trim();
                return true;
            }, "Enter an output folder.")
        };
    }
}
```

`[SettingsProvider]` 标记返回单个页面的静态无参方法。`[SettingsProviderGroup]` 可一次返回 `IEnumerable<SettingsProvider>`。宿主加载项目 Editor 程序集时自动注册这些页面。使用 [SettingsProvider 脚本模板](../SourcePackages/dev.blade.core/Templates/SettingsProvider.cs.txt) 可创建一个保存个人偏好的开关。

- `activateHandler` 在页面激活时接收当前搜索文本。可在这里读取配置，在 `deactivateHandler` 中解除订阅。
- 每次重绘都会调用 `drawHandler` 构建表单。将状态保存在回调之外，在用户提交修改时校验并保存。扩展自行选择配置文件或 `EditorPrefs`。
- 项目设置暂时禁止修改时，宿主只调用可选的 `drawReadOnlyHandler`。此回调用于显示诊断信息，避免在其中写入项目配置。
- 用 `keywords` 补充搜索词，或通过 `hasSearchInterestHandler` 自定义匹配规则。外部数据变化时可调用页面的 `Repaint()`。

## 从模块注册面板和设置

需要在模块中动态注册页面时，实现 `BladeEditor.Extensibility.IEditorModule`，提供公共无参构造函数和 `Dispose()`。`IEditorHost.Settings` 提供当前模块可用的 `IEditorSettingsService`。调用 `Register(provider)` 注册页面，已通过特性注册的页面无需再次注册。可用 `Providers` 枚举页面，用 `Exists` 查询路径，再调用 `OpenProjectSettings` 或 `OpenUserPreferences` 打开页面。

在 `Initialize(IEditorHost host)` 中加入以下代码，可为前面的 Capture 页面添加菜单入口。

```csharp
if (host.Settings is { } settings && settings.Exists("Project/Graphics/Capture", SettingsScope.Project))
    host.Menus.Register("Tools/Capture Settings", () => settings.OpenProjectSettings("Project/Graphics/Capture"));
```

在编辑器回调中，也可通过 `SettingsService.OpenProjectSettings("Project/Graphics")` 或 `SettingsService.OpenUserPreferences("Preferences/Appearance")` 打开指定页面。

以下示例沿用 `RegisterSettings` 快捷入口。保存到 `Assets/Editor/ProjectTools.cs` 并编译后，从 **Window → Project Tools** 打开面板，从 **Preferences → Tools → General** 或 **Edit → Settings → Preferences → Tools → General** 修改个人偏好。

```csharp
using BladeEditor;
using BladeEditor.EditorUI;
using BladeEditor.Extensibility;

public sealed class ProjectTools : IEditorModule
{
    public void Initialize(IEditorHost host)
    {
        var root = new Stack { Padding = 8 };
        root.Add(new Label("Project Tools") { Style = LabelStyle.Heading });
        root.Add(new Button("Log project path", () => host.Log(host.ProjectDirectory)));
        host.RegisterEditorPanel("my-tools", "Project Tools", root);

        host.RegisterSettings("Preferences/Tools/General", fields =>
            fields.Toggle("Verbose", () => EditorPrefs.GetBool("MyTools.Verbose", false),
                value => EditorPrefs.SetBool("MyTools.Verbose", value)));

        host.Menus.Register("Tools/Open Project Tools", () => host.ShowPanel("my-tools"));
    }

    public void Dispose() { }
}
```

`RegisterEditorPanel` 接受一棵尚未挂载的 `EditorUI.Element` 控件树。`Stack` 可按垂直或水平方向排列 `Label`、`Button`、`Toggle`、`TextField`、`Divider` 和嵌套容器。修改控件的文本、值、可见性等属性会通知宿主重新绘制。

`RegisterSettings(path, draw)` 会注册页面，并在 **Edit → Settings** 下按完整路径生成快捷菜单。如果菜单路径与已有命令冲突，页面仍可从设置窗口打开。`Preferences/` 和 `User/` 开头的路径归入个人偏好，其余路径归入项目设置。释放返回的 `IDisposable` 会同时移除页面和快捷菜单。

`RegisterPanel`、`RegisterSettings` 和 `SettingsProvider.drawHandler` 都使用 `IInspectorFields` 描述表单，支持分组、文本、数值、枚举、开关、滑块、图片预览和按钮。

```csharp
host.RegisterPanel("project-info", "Project Info", fields =>
{
    fields.ReadOnlyText("Manifest", host.ProjectManifestPath);
    fields.Button("Tools", "Open", () => host.ShowPanel("my-tools"));
});
```

面板 ID 必须唯一。`ShowPanel(id)` 打开或激活面板，`ClosePanel(id)` 关闭当前面板并保留注册。释放注册返回的 `IDisposable` 会移除面板和菜单项。扩展还可使用 `RegisterComponentInspector<T>`、`RegisterImporter` 和 `RegisterImporterInspector`，以及 [Web 覆盖层](EDITOR_WEB_OVERLAY.md)。

## Scene 组件图标与 Editor Layers

Scene 顶栏的 **Gizmos** 菜单可按类别切换组件图标和线框。`Layers` 面板控制 Transform Handles、Runtime 的 32 个图层名称和 Scene 显隐。组件可视化分类使用字符串 ID，不占用 Runtime 图层槽。图标与线框只绘制在 Scene。回调示例和选择规则见 [Scene Gizmos 开发](EDITOR_GIZMOS.md)。

```csharp
// MyComponent 是项目 Runtime 脚本中定义的组件类型。
IDisposable category = EditorLayers.RegisterComponent<MyComponent>("My Component");
string id = EditorLayers.GetComponentId(typeof(MyComponent));
EditorLayers.SetVisible(id, false);
// 扩展关闭时释放；模块和程序集重载也会清理其注册。
category.Dispose();
```

可通过 `IEditorHost.Layers` 取得 `IEditorLayerService`，或在编辑器上下文使用 `EditorLayers`。支持 `GetLayers()`、`Ids`、`IsVisible/SetVisible`、`Changed`、组件注册、`RegisterAssembly` 和 `CreateScope()`。普通 `Register(id, displayName)` 仅注册由扩展自行消费的可视化分类；自动组件图标需使用 `RegisterComponent`。组件 ID 为 `component:{Type.FullName}`。注册和事件订阅随所属模块或程序集清理，手工注册的 lease 仍应及时释放。

显隐偏好保存在项目的 `.blade/editor-layers.json`。

## 扩展生命周期

每次加载项目 Editor 程序集时，宿主创建独立的菜单、设置和图层作用域。初始化失败、重新编译或关闭项目时，宿主释放本次加载跟踪的注册和模块。需要提前撤销设置页时，释放 `Register` 返回的 `IDisposable`，也可用 `CreateScope()` 管理一组页面。扩展自行订阅的外部事件、计时器及其他资源需要在 `Dispose()` 中释放。
