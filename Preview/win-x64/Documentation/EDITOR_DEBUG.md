# Editor C# Debug 与 Console

Editor 扩展可通过宿主程序集中的 `BladeEditor.Diagnostics.EditorDebug` 输出普通日志、警告、错误和异常。接口在 Release 构建中同样生效，宿主与可卸载的项目 Editor 模块共享最近 1000 条记录。

```csharp
using Debug = BladeEditor.Diagnostics.EditorDebug;

Debug.Log("Asset import started");
Debug.LogWarning("The asset has no material");
Debug.LogError("The shader could not be compiled");

try
{
    ImportAsset();
}
catch (Exception error)
{
    Debug.LogException(error);
}
```

这是 Editor C# 接口。项目的 Editor 脚本工程已引用宿主程序集；游戏 Runtime 脚本不依赖 Editor。

## 控制台

从 **Window → Console** 打开面板。普通日志默认浅灰，警告黄色，错误红色；三个开关显示当前保留记录的分类计数。支持按类别筛选、搜索消息或堆栈、清空共享记录和自动滚动。

选中记录后，下方显示完整消息、记录时间、线程编号与堆栈；拖动分隔线可调整详情高度。在列表中按 Ctrl+C 可复制整条记录和堆栈，详情区也可选中文字复制。面板关闭后日志继续收集，重新打开可以查看保留记录。

**Settings** 分别设置三类日志的 RGB 颜色、`#RRGGBB` 色值与堆栈模式，可恢复默认值。Save 写入当前项目 `.blade/console-settings.json`，Cancel 放弃修改。颜色更改会更新已保留的记录。

## 堆栈与线程

默认三类都使用 `Full`：在调用日志接口的线程上立即采集托管调用堆栈，再交给 Console 显示。有匹配 PDB 时包含源文件与行号。后台线程可直接调用，无需切换到 Editor UI 线程。

可针对某一类关闭普通日志的堆栈采集，以减少高频日志的开销：

```csharp
using BladeEditor.Diagnostics;

EditorDebug.SetStackTraceMode(EditorLogLevel.Log, EditorStackTraceMode.None);
```

`LogException` 始终保留异常类型、消息、内部异常链、原始异常堆栈及记录位置；即使 Error 类的模式为 `None`，原始异常信息也不会丢失。Play 的运行、控制与清理失败同样保留完整异常详情。这里收集的是托管调用堆栈；原生 C++ 调用栈不在本接口范围内。

外部已有堆栈时，可以直接传入，避免把界面转发位置当成异常来源：

```csharp
EditorDebug.Write("Script failed", EditorLogLevel.Error, externalStackTrace);
```

Console 的 Clear 清空内存记录。缓冲只存字符串与不可变记录，不持有项目异常对象或反射帧，避免日志历史阻止扩展卸载。

通知积压也限制为 1000 条。订阅者持续跟不上时，最旧的待通知记录会被丢弃，`EditorDebug.DroppedNotificationCount` 提供累计数量；Console 的最近记录缓冲独立保留。扩展订阅 `EntryAdded` 后，应在卸载时取消订阅。
