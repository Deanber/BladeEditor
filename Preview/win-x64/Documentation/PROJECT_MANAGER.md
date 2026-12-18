# 项目管理器

直接启动 BladeEditor，或在编辑器里选择 **File → Project Manager…**。双击项目或选中后按 Enter 打开。按 Ctrl+F 可以搜索项目名和路径，Esc 清空搜索。用星标收藏项目，可以按名称或上次打开时间排序。

- 首次启动或从仅保存目录的旧版本升级时，编辑器扫描一次当前根目录。切换根目录后，只扫描新目录一次，并替换上个目录自动发现的项目。手动添加、新建或收藏的项目会保留。
- 以后启动直接读取 `%LOCALAPPDATA%\BladeEngine\Editor\projects.json` 中的项目表。即使移除了全部项目，空列表也会保存。首次扫描中断时，下次打开会继续初始化。
- 通过 **Add existing** 选择 `.bladeproject` 文件或所在目录，也可以把多个文件或目录拖进窗口。手动添加目录只读取该层的清单。移动项目后，可先移除失效记录，再从新位置添加。
- 从列表移除项目只更新本机记录，磁盘上的工程文件会保留。

在仓库根目录运行 `dotnet run --project Tools/Editor/ProjectCatalogChecks -c Release` 可用临时目录验证迁移、扫描条件和列表持久化。
