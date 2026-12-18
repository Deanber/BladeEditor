# Editor Web 覆盖层

在 Blade Editor 的 **Window → Web Preview** 打开或关闭 Chromium 预览。网页容器是编辑器窗口客户区里的 Win32 子窗口，可覆盖场景和面板，并接收鼠标、键盘和输入法。覆盖区域通过四边内缩控制，单位为 96 DPI 下的逻辑像素。窗口缩放或移动到不同 DPI 的显示器时，覆盖区域会重新计算。

## 模块接口

在编辑器 UI 线程调用 `IEditorHost.CreateWebOverlay`。默认覆盖整个客户区，可留出菜单或工具栏。模块卸载时会释放它创建的覆盖层，也可以通过 `Dispose()` 提前关闭。

```csharp
// host 来自 IEditorModule.Initialize(IEditorHost host)。
var overlay = host.CreateWebOverlay(new BladeEditor.Extensibility.EditorWebOverlayInsets(8, 56, 8, 28));
await overlay.LoadHtmlAsync("<main><h1>项目概览</h1></main>");
await overlay.SetStyleSheetAsync("body { background: #202226; color: white; padding: 20px; }");
await overlay.SetZoomAsync(1.1);
```

| 接口 | 用途 |
| --- | --- |
| `Insets` | 更新客户区的左、上、右、下留白。 |
| `Visible` | 临时隐藏或重新显示已有网页。 |
| `NavigateAsync(Uri)` | 加载可信 HTTP 或 HTTPS 页面，等待导航完成。 |
| `LoadHtmlAsync(string)` | 加载内联 UTF-8 HTML。引用外部资源时使用绝对 URL。 |
| `SetStyleSheetAsync(string)` | 修改当前文档的 CSS。新页面需要重新应用样式，页面的安全策略可能限制内联样式。 |
| `SetZoomAsync(double)` | 设置浏览器缩放，`1` 表示 100%。 |
| `EvaluateJavaScriptAsync(string)` | 在当前主文档中计算表达式并获取结果。 |

按顺序等待每次导航完成，再修改新文档。原生子窗口以矩形区域绘制，区域内由 Chromium 接收输入。编辑器绘制自身菜单或文本对话框时会暂时隐藏覆盖层。
