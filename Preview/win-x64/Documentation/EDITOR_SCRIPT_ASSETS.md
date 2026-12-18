# Editor 脚本、引用与特殊目录

引擎 API 的根命名空间为 `BladeEngine`，编辑器为 `BladeEditor`；宿主扩展接口在 `BladeEditor.Extensibility`。用户脚本可自行声明命名空间。内置模板通过 `using BladeEngine;` 引用引擎，基类写作 `BladeEngine.MonoBehaviour`、`BladeEngine.Component` 或 `BladeEngine.Camera`，不再使用 `global::`。Behaviour 默认包含真正覆盖基类的 `Start()` 和 `Update(float deltaTime)`。

新项目在 Assets 下创建 Editor、Plugins、StreamingAssets、Resources 文件夹。目录名称忽略大小写，Plugin 作为 Plugins 的兼容写法。

| 目录/文件 | 编译与部署 |
| --- | --- |
| 普通 `.cs`，包括 Resources、Plugin/Plugins 内的源码 | 编译至 `BladeProject.Scripts.dll`，引用引擎与项目 Runtime，不引用 Editor |
| 任意 Editor 子目录中的 `.cs` | 单独编译至 `BladeProject.Editor.dll`，引用运行时脚本、引擎和 Editor；定义 `BLADE_EDITOR` 与 `BLADE_NATIVE_EDITOR` |
| Plugin/Plugins 内的托管 DLL | 加入相应工程引用并复制依赖；运行时插件组件可挂接到场景，Editor 插件不注册为运行时组件 |
| Plugin/Plugins 内的原生 DLL | 作为原生依赖复制，不传给 C# 编译器 |
| StreamingAssets | 原始文件，不参与 C# 编译；里面的 Editor、Resources 等名称视作普通数据路径 |
| Resources | 多个 Resources 根合并；以第一个 Resources 目录之后的相对路径读取，源码及插件二进制不作为资源部署 |
| 隐藏目录、bin、obj、Library、生成的 `.g.cs` 等 | 不加入用户脚本编译 |

Editor 中的代码可继承运行时脚本、实现运行时或插件接口。运行时脚本无法反向引用 Editor 类型。`BLADE_EDITOR` 和 `BLADE_NATIVE_EDITOR` 只定义在项目的 Editor 程序集。Editor 程序集与运行时程序集在同一脚本加载上下文中共享类型身份。Play 创建独立运行时上下文，不加载 Editor 脚本。宿主加载项目 Editor 程序集后，自动注册菜单和 Gizmo 回调，并调用 `IEditorModule.Initialize`。注册面板与设置的示例见 [面板扩展](EDITOR_PANELS.md)。

`BladeProject.Scripts.sln` 包含 Runtime 脚本、Editor 脚本和 Shader 三个工程。C# 源文件与引用规则和实际编译一致；Shader 工程链接原始 shader／HLSL 文件，并提供独立的编译验证。双击脚本或 shader 共用 Visual Studio 打开流程；ShaderLab 语法、语言扩展和 Error List 见 随内核提供的 ShaderLab 文档。增加、删除、移动源码或修改插件 DLL 后会使脚本编译状态失效。编译失败保留现有组件和场景；成功后再交换注册与场景实例。重复插件程序集身份、输出文件名冲突会给出诊断。

## 程序集定义与重载锁

没有 `.asmdef` 的项目沿用上表。需要拆分模块时，在 Project 中进入目标目录，使用 **Create → C# → Assembly Definition…**。每个目录只能放一个定义，子目录优先使用最近的定义。普通程序集里的 Editor 子目录仍归默认 Editor 工程，也可以在该子目录新建独立定义。StreamingAssets 和生成目录中的定义不会参与编译。

例如在 Core 和 Gameplay 目录分别创建 `Game.Core`、`Game.Play`。选中 `Game.Play.asmdef`，在 Inspector 的 **Add Reference** 选择或拖入 `Game.Core`，点击 **Apply**。**Referenced By** 显示直接使用方。点击现有引用行的程序集名称可以移除引用，**Revert** 放弃修改。面板优先保存资产 GUID，手写 JSON 也可以用名称。

```json
{
  "name": "Game.Play",
  "references": ["Game.Core"],
  "autoReferenced": true
}
```

- **Auto Referenced** 控制默认工程是否能直接使用该程序集。关闭后仍编译并注册运行时组件。自定义程序集之间需要显式引用，不能反向引用默认工程。
- **Editor Only** 对应 `"includePlatforms": ["Editor"]`。Editor 文件夹强制此选项。Editor 工程可以依赖 Runtime，反方向会被拒绝。当前只支持全平台和 Editor。
- **Override References** 可从兼容的托管插件 DLL 中显式选择引用。默认引用全部兼容插件。原生 DLL 不参与 C# 类型引用。
- 保存、生成 IDE 和编译都检查缺失、重名、重复、自引用、循环依赖及平台冲突。按名称引用的程序集改名时，先将引用移除再通过面板重新添加为 GUID。外部修改导致错误时查看 Console，或修正 JSON 后刷新。

**Assets → Lock Assembly Reload** 暂停脚本重载。锁定期间请求编译会排队，最后一把锁释放后按最新文件合并编译。需要新脚本的 Play 和 Page 应在解锁后启动。扩展可以嵌套调用以下 API，菜单锁独立计数。

```csharp
BladeEditor.EditorApplication.LockReloadAssemblies();
try
{
    // 批量生成或修改项目脚本。
}
finally
{
    BladeEditor.EditorApplication.UnlockReloadAssemblies();
}
```

## 资源读取

每个 `World` 的 `AssetFiles` 保存自己的资源路径。Editor 和 Play 自动使用项目 Assets；独立托管宿主可设置 `world.AssetFiles = AssetFiles.ForProject(projectDirectory)`，部署后使用 `AssetFiles.ForPlayer(playerDirectory)`。静态资源 API 通过 `World.Current` 查找，宿主直接执行用户代码时应先进入 `world.EnterScope()`。没有 World 上下文时使用 `AppContext.BaseDirectory` 的 Player 数据。

```csharp
using BladeEngine;

// Assets/Resources/Settings/game.json，也可位于 Assets/Feature/Resources/Settings/game.json。
string settings = Resources.LoadText("Settings/game");
byte[] bytes = Resources.LoadBytes("Settings/game.json");
Shader shader = Resources.LoadShader("Shaders/Unlit.shader");

// 流式文件保留扩展名，OpenStreamingAsset 同样支持合并嵌套 StreamingAssets 根。
using Stream video = AssetFiles.Current.OpenStreamingAsset("Movies/intro.mp4");
string standardStreamingFolder = AssetFiles.Current.StreamingAssetsPath;
```

Resources 支持带扩展名或省略最后一个扩展名的键。缺失资源抛出 `FileNotFoundException`，歧义键抛出 `InvalidDataException`；Player 部署会拒绝重复的无扩展名键。读取接口目前覆盖文本、字节、流和 Shader 定义；场景与 Prefab 的 GUID 引用仍由现有资产库和 SceneTransfer 处理。

## Mesh 引用和导入插件

MeshFilter 的 Shared Mesh 使用资源引用选择器，支持拖入模型、选择具体子网格，以及共享已有 Mesh 或 MeshFilter 的网格。程序生成的网格保持普通共享对象引用，不会因为赋值而复制。Mesh 的 `AssetId` 与 `AssetLocalId` 随场景和 Prefab 保存，内嵌几何保留为源文件暂时不可用时的备用数据。模型重导入按稳定子资源键匹配 `.meta` 中的 Local ID；源文件重命名或移动时资产 GUID 不变。

`GameObject → 3D Object` 提供 Cube、Sphere、Capsule、Cylinder、Plane、Quad。对应基础网格位于共享引擎包 `Packages/dev.blade.core/Meshes`，每个项目直接引用该包，不向 Assets 复制六份网格文件。包内网格使用只读的稳定 GUID，程序仍可通过 `Mesh.CreatePrimitive` 创建独立网格。

FBX 插件源码位于 `thirdParty/FBX`。FBX 解析器单独构建为 `Plugins/Editor/FBX/BladeFbxImporter.dll`，基于 OpenFBX，不编入 Editor 宿主或运行时 DLL。它提取静态基础几何，三角化并烘焙节点/几何变换和单位轴转换；动画、蒙皮变形和材质贴图执行不属于 MeshFilter 的导入输出。

要创建完整的模型实例，从 Project 面板把 FBX 拖到 Hierarchy。导入器在同一个 `.fbx.meta` 中为节点、网格分区、骨架和动画片段分配稳定的 LocalID，并记录父节点和网格引用。Hierarchy 根据这些关系恢复模型和局部变换。删除的子件保留原 LocalID，避免旧引用指到别的子件。

带动画或蒙皮的实例有 **Model Animation** 组件。可在 Inspector 按名称选择片段并设置循环，进入 Play 后应用动画和 CPU 蒙皮。建议在 DCC 导出前把动画层烘焙为单层，当前导入按 30 Hz 重采样线性曲线，每个顶点最多保留四个权重。场景保存实例的动画和蒙皮数据，运行时可直接播放。

`BladeEditor.Extensibility.ModelImporters` 按 `*.meshimporter.json` 发现导入插件，优先查找项目 Assets/Plugins、Assets/Plugin，再查找编辑器 Plugins。插件通过版本化 C ABI 返回带稳定键的 position3/UV2 和三角形数据，宿主复制后释放原生场景；宿主接口不依赖 World。插件目录随 Editor 分发，保留其第三方许可文件。

## Add Component 菜单

Inspector 的 **Add Component** 可以按类别浏览，也可以按组件名称、类型名或菜单路径搜索。没有声明菜单路径的项目组件自动出现在 **Scripts** 下。

使用 BladeEngine 的 `AddComponentMenu` 特性为组件指定位置。路径以 `/` 分隔，最后一段为菜单标题。可选的顺序值越小，同级组件越靠前。

```csharp
using BladeEngine;

[AddComponentMenu("Gameplay/Movement/Follow Target", -10)]
public sealed class FollowTarget : MonoBehaviour
{
}
```

脚本成功编译后菜单自动更新。空路径或以 `/` 开头的路径可隐藏仅供代码添加的组件。改变菜单路径只会移动菜单项，场景和 Prefab 继续通过组件原来的序列化 ID 加载。Unity 的对应入口见 [AddComponentMenu](https://docs.unity3d.com/cn/6000.0/ScriptReference/AddComponentMenu.html)。
