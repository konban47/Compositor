# Windows 1.9.3.0 Preview

2026-12-12 · [Windows 构建记录](https://github.com/konban47/Compositor/actions/workflows/windows.yml?query=branch%3Awindows-port) · [操作速查](QUICK-REFERENCE.md)

从上次同步的 `02e5398` 到 [上游 1.9.3](https://github.com/robbietilton/Compositor/releases/tag/v1.9.3) 共合并 146 个提交，含更新源提交 [`4ffa04028b776874ca5fbce546d8237c5c20fad0`](https://github.com/robbietilton/Compositor/commit/4ffa04028b776874ca5fbce546d8237c5c20fad0)。这些提交保留 macOS 源码和历史。下表列出本次在 Windows 端实现的操作。

## 上游 1.9.3 对应项

| 使用场景 | Windows 操作与结果 |
| --- | --- |
| 输入数值 | 滤镜数值可直接输入。常规字段用 ↑、↓ 调整 1，Shift 调整 10。窄范围小数框如伽马和偏移分别步进 0.1 和 0.01。网格、画布、图像大小和 Camera Raw 等共用对应控件。 |
| 撤销面板设置 | 滤镜和色相／饱和度分别保留最多 100 步。Ctrl+Z 撤销，Ctrl+Shift+Z 或 Ctrl+Y 重做。一次拖动算一步。切换颜色范围不增加撤销步骤。取消关闭后文档历史不变。 |
| 预览 | 关闭预览后继续调节不会重新启用预览。回到无变化状态时清除过时的预览。 |
| 在画布定位 | 体积光、RGB 分离用十字光标设置中心，RGB 分离同时启用径向。渐进模糊可拖出起终点。Esc 放弃本次定位。 |
| 按住 Shift 绘画 | 笔画沿水平或垂直方向结束，松开指针时不再画出偏离轴线的线段。 |

## 一并移植

- [图层操作](LAYER-MENU.md)支持 Alt+方向键复制微移，剪贴组保留底层和子层的内部关联。单层导出保留剪贴范围。
- [笔刷](PAINTING-AND-GIF.md)增加墨水笔和石墨，支持切换抗锯齿。拾色器预览有效的三位或六位十六进制输入，Enter 确认。未保存提示显示文档名。
- [文件工作流](FILE-WORKFLOWS.md)新增 WebP，品质 100 为无损。分层 PSD 可从“导出为”或“存储副本”写出，逐层暂存通道并逐行写合成图。需预留临时磁盘空间。读取支持 16 位 RGB PSD／PSB、独立填充透明度和六种基础纯色样式。

## 兼容范围

- Windows `.comp` 仍按[扩展 v36](../../docs/project-format.md#windows-extension-version-36)及所需最低版本写入。上游 macOS 格式 v24 和 Windows 同号字段并非全部互通。
- 16 位 PSD 蒙版转为 8 位。32 位 PSD 导入、PSB 写出及完全可编辑的文字、调整和图层样式往返未实现。请保留原工程。
- 上游链接视频图层、MCP 服务、Metal 加速与系统主题相关功能未移植。Windows 继续使用现有视频帧、时间轴、插件及 CPU 渲染功能。笔刷和效果不保证逐像素等同于 macOS。
- 未做 Windows 10、多显示器不同缩放、实体压感笔或超大 PSD 实机验收。打包与安装状态以该提交对应的 GitHub Actions 为准。

## 验证与来源

Release 构建将警告视为错误。本地默认核心测试通过 1,709 项。另设 COMPOSITOR_SPIKE=1 重跑，含 30,000 × 8,000 分块导出的 1,710 项均通过。CI 缺少 FFmpeg 时会跳过真实视频导入测试。英语和简体中文分别用独立设置目录运行 `--interaction-checks`、`--windows-checks`、`--panel-checks`、`--file-workflow-checks`、`--painting-checks`、`--tool-options-checks`、`--image-workspace-checks` 和 `--color-checks`。扩展了面板编辑、定位手势、笔触、分层导出、剪贴关系和深度解码的回归测试。

沿用 32 DIP 标题栏和既有浮窗规范。菜单与提示显示同一实际快捷键，跨面板交互取消滚动冲突。imagegen 图标参考稿保留作历史记录。上游界面文件指纹见 [UPSTREAM-UI.json](../UPSTREAM-UI.json)，运行时保留 Windows 图标与布局。

Camera Raw 参考数据未变。各表的 SHA-256 如下。

| 数据 | SHA-256 |
| --- | --- |
| 上游表 | `e67ff4dbcce35cb7765752acff4405be5c934d913ef1396b2ca3fc6dc8a85190` |
| Windows 转换表 | `bc1f99628beadb07f50ddee1fc50de719b97c6e417e47d30b079532395e81034` |
| Shadows | `76578539bc45a32817aff669c4e41523d7040f3c691ad35adf0723a70a89a705` |
