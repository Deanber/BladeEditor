# Blade Editor

Blade Editor 是面向 Windows x64 的场景与资源编辑器，支持停靠面板、C# 扩展、Scene 与 Game 视口、脚本编译和 Play 模式。项目管理器支持搜索、收藏、拖入清单和手动维护项目列表。

## 构建和启动

安装 .NET 9 SDK、Windows 桌面运行时，以及与本版本匹配的 BladeEngine Windows x64 内核。将 `BLADE_KERNEL_DIR` 指向已安装的目录，其中应包含 `BladeEngine.World.dll`、`BladeEditor.RenderCore.dll`、插件及运行资源。内核由发行方单独提供。编译不需要引擎源码，运行需要该用户的有效授权。

在仓库根目录打开 PowerShell，按本机安装位置修改第一行。

```powershell
$env:BLADE_KERNEL_DIR = 'D:\Apps\BladeEngine'
dotnet build Editor/BladeEditor.Native/BladeEditor.csproj -c Release -o out/Editor
.\out\Editor\BladeEditor.exe --check-license
.\out\Editor\BladeEditor.exe
```

授权检查成功的退出码为 0。直接启动会打开[项目管理器](Editor/docs/PROJECT_MANAGER.md)，也可以传入 `--project <路径>` 和 `--backend dx11|dx12|vulkan`。构建会把依赖和本地授权复制到输出目录，请勿上传或分享该目录。更换内核版本时选用新的输出目录，避免残留旧文件。此工作流不含 C++ Player SDK 或其工程模板。

## 参与开发

| 目录 | 用途 |
| --- | --- |
| [BladeEditor.Native](Editor/BladeEditor.Native) | 启动、窗口、项目管理器、面板和 EditorUI |
| [BladeEditor](Editor/BladeEditor) | 停靠布局、项目表、扩展契约和原生服务适配 |
| [FullEditor](Editor/ProjectTemplates/FullEditor) | 工作区、资源、脚本、场景、构建和运行会话 |
| [SourcePackages](Editor/SourcePackages) | 导入器、创建菜单、资产模板 |

只需 .NET 9 SDK 就可以运行项目表测试，不需要安装内核。

```powershell
dotnet run --project Tools/Editor/ProjectCatalogChecks -c Release
```

- **日常编辑**　[脚本与资源](Editor/docs/EDITOR_SCRIPT_ASSETS.md) · [视口](Editor/docs/EDITOR_VIEWPORTS.md) · [Play 模式](Editor/docs/EDITOR_PLAY_MODE.md) · [计算着色器](Editor/docs/EDITOR_COMPUTE_SHADER.md)
- **编写扩展**　[面板和设置](Editor/docs/EDITOR_PANELS.md) · [对象创建](Editor/docs/EDITOR_OBJECT_CREATION.md) · [Gizmos](Editor/docs/EDITOR_GIZMOS.md) · [Web 覆盖层](Editor/docs/EDITOR_WEB_OVERLAY.md) · [调试](Editor/docs/EDITOR_DEBUG.md)

## 许可范围

本仓库自有编辑器源码采用 [MIT 许可](LICENSE)。BladeEngine 内核、原生渲染桥接库和相关运行库由发行方另行授权。第三方依赖沿用各自许可，包括 [Mono.Cecil](LICENSES/Mono.Cecil.txt)、[Jolt Web](Editor/ProjectTemplates/WebPlayer/Jolt/LICENSE.txt) 和通过 NuGet 获取的 CefSharp 及 Chromium 运行时。
