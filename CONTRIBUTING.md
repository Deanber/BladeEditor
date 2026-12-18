# 开发 Blade Editor

在 Windows x64 上安装 .NET 9 SDK 与桌面运行时。默认使用 [Preview/win-x64](Preview/win-x64) 中配套的预编译内核。编辑器源码可以单独修改和编译，运行时需要有效的内核许可。试用期结束后可用匹配的正式安装目录替换依赖。

## 从源码构建

在仓库根目录运行 PowerShell。首次构建需要从 NuGet 还原依赖。完整构建包含 Chromium 网页预览。随仓库提供的轻量试用版省略了该功能。

```powershell
dotnet build Editor/BladeEditor.Native/BladeEditor.csproj -c Release -o out/Editor
.\out\Editor\BladeEditor.exe --check-license
.\out\Editor\BladeEditor.exe
```

- **轻量构建**　在构建命令末尾加 `-p:BladeWebViewEnabled=false`，另选一个空输出目录。
- **使用已安装内核**　构建前设置 `$env:BLADE_KERNEL_DIR = 'D:\Apps\BladeEngine'`。它优先于仓库内的试用版，目录中应有 `BladeEditor.RenderCore.dll`、`BladeEngine.World.dll`、配套资源和有效授权。切换版本时用新的输出目录，避免混用文件。构建输出会包含本地许可，请勿提交或分享。
- **打开项目**　启动时可传入 `--project <目录或清单>` 和 `--backend dx11|dx12|vulkan`。编译项目 C# 脚本需要 .NET 9 SDK。预编译内核不包含 C++ Player SDK 或工程模板。

## 修改代码

| 模块 | 入口 |
| --- | --- |
| 窗口、项目管理器、面板与 EditorUI | [BladeEditor.Native](Editor/BladeEditor.Native) |
| 停靠布局、项目表、扩展接口 | [BladeEditor](Editor/BladeEditor) |
| 场景、工作区、脚本和运行会话 | [FullEditor](Editor/ProjectTemplates/FullEditor) |
| 导入器、创建菜单与脚本模板 | [SourcePackages](Editor/SourcePackages) |

只开发项目扩展时，把 C# 文件放在项目的 `Assets/Editor` 下，然后选择 **Assets → Compile C# Scripts**。

[面板与设置](Editor/docs/EDITOR_PANELS.md) · [对象创建](Editor/docs/EDITOR_OBJECT_CREATION.md) · [Gizmos](Editor/docs/EDITOR_GIZMOS.md) · [计算着色器](Editor/docs/EDITOR_COMPUTE_SHADER.md) · [Web 覆盖层](Editor/docs/EDITOR_WEB_OVERLAY.md)

## 验证

仅需 .NET 9 SDK 即可运行项目列表测试。它使用临时目录，不修改已有工程。

```powershell
dotnet run --project Tools/Editor/ProjectCatalogChecks -c Release
```

授权检查退出码 0 表示有效，20 表示缺少许可证，21 表示无效签名或格式，22 表示尚未生效，23 表示已过期，24 表示账户不匹配，25 表示内核文件不匹配或授权服务不可用。

## 许可范围

[MIT 许可](LICENSE)适用于本仓库的自有编辑器源码。内核、渲染桥和相关运行库受[内核许可](Preview/win-x64/licenses/BladeEngine/LICENSE)约束。第三方依赖保留各自的许可，包括 [Mono.Cecil](LICENSES/Mono.Cecil.txt)、[Jolt Web](Editor/ProjectTemplates/WebPlayer/Jolt/LICENSE.txt)、[TextMeshPro](Preview/win-x64/Packages/dev.blade.ui/TextMeshPro/LICENSE.md) 以及完整构建使用的 CefSharp 和 Chromium。
