![Blade Editor · Windows x64 · .NET 9 · C#](Editor/docs/media/blade-editor.svg)

<p align="center">
  <a href="Preview/win-x64"><strong> Windows 试用版 </strong></a>　·　
  <a href="Editor/docs/PROJECT_MANAGER.md">项目管理器</a>　·　
  <a href="Editor/docs/EDITOR_PANELS.md">扩展开发</a>　·　
  <a href="CONTRIBUTING.md">源码构建</a>
</p>

**Blade Editor** 是 BladeEngine 的场景与 UI 编辑器。在 Scene 里布置物体、调整光照和界面，切到 Game 查看效果。用 C# 可以添加自己的菜单、面板和编辑工具。

## 打开编辑器

在 Windows x64 上安装 **.NET 9 桌面运行时**，下载并解压完整仓库，双击 [Preview/win-x64](Preview/win-x64) 里的 **BladeEditor.exe**。请保留同目录下的 DLL 和资源文件。

> 试用版已带内核和一个月的离线许可。所有副本共用[同一到期时间](Preview/README.md)。编辑器源码采用 [MIT 许可](LICENSE)，[内核二进制](Preview/win-x64/licenses/BladeEngine/LICENSE)单独授权。

## 第一个场景

1. 在项目管理器选择 **New project**，或拖入已有的 `.bladeproject` 文件。
2. 选择 **GameObject → 3D Object → Cube**，在 Inspector 中调整位置和缩放。
3. 点击 **Play** 运行。停止后回到播放前的编辑状态。

[场景与视口](Editor/docs/EDITOR_VIEWPORTS.md)　·　[脚本与资源](Editor/docs/EDITOR_SCRIPT_ASSETS.md)　·　[播放模式](Editor/docs/EDITOR_PLAY_MODE.md)　·　[调试](Editor/docs/EDITOR_DEBUG.md)
