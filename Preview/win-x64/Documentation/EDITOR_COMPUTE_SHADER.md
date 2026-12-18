# Editor Compute Shader

## 创建和导入

- 在 BladeEditor 主菜单选择 **Assets → Create → Rendering → Shader → Compute Shader…**，将 `.compute` 保存到项目的 Assets 目录。模板声明 `Fill` 和 `Clear` 两个 kernel，并为纹理和 buffer 写入可核对的值。
- 选择 **Assets → Import…**，把独立的 `.compute` 源文件复制到项目。源文件以 `#pragma kernel EntryName` 声明每个入口，入口函数使用 HLSL `[numthreads(x, y, z)]`。
- 对带 include 的资源，把源目录拖入 Project 面板以保留文件布局，或把引用文件放到目标目录下相应的位置。引号中的 include 路径相对于声明它的文件。已有 `.compute` 放入 Assets 后可以直接打开预览。

## 运行和检查

1. 从 **Assets → Compute Preview** 打开面板，点击 **Choose Compute Shader…** 选择项目中的 `.compute`，或选中资产后点击 Inspector 的 **Compute Preview**。
2. 选择 **Backend**、**Kernel** 和可写的 **Output**。窗口显示编译器实际反射出的线程组大小、资源类型、绑定位置和相关尺寸。默认使用当前 Editor 的图形后端，预览使用所选后端的独立 GPU 请求。
3. 将 **Extent** 设为 `257 145`，选择 `Fill` 和 `OutputTexture`，点击 **Run Preview on GPU**。应得到 33 × 19 × 1 个工作组和 257 × 145 的渐变。在 **Inspect Element** 输入元素编号可检查实际 RGBA 字节。左上和右下像素的红、绿通道分别为 0 和 255。
4. 选择 `OutputBuffer` 重新运行。首元素的十六进制字节应为 `01000000`，第 37264 个元素（从 0 起算）应为 `91910000`。切换 `Clear`，应显示 17 × 37 × 1，重新运行后各元素均为零。
5. 修改主文件或被引用的 include 并保存。点击 **Reimport** 重新编译。编译错误会保留当前 Editor 会话中同一文件和后端的最后一次成功产物。可暂时写错 include 路径查看诊断，再恢复文件并重新运行。

预览的逻辑深度为 1，宽和高各支持 1–2048，所选输出的读回上限为 32 MiB。预览为反射资源创建临时输入和输出。名为 `BladePreview` 的常量缓冲区前四个 `uint` 接收宽、高、深度和保留字段。其他常量和输入缓冲区使用初始值。工作组向上取整，kernel 需要在读写资源前检查线程索引。
