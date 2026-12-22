PP Auto Fish 自用版 · 基于上游 [XXB](https://github.com/mywen35-beep/XXB) v1.2.7

本项目基于 [XXB](https://github.com/mywen35-beep/XXB)（作者 [mywen35-beep](https://github.com/mywen35-beep)，GNU GPL-3.0-only）修改而来，为个人自用版本；原项目的功能设计与代码版权归原作者所有，本项目依同一 GPL-3.0-only 许可发布。完整功能、最新版本与问题反馈请访问上游仓库。

## 下载

- **PP Auto Fish-win-x64-portable.zip**：Windows x64 便携版，自带 .NET 运行时，解压即用（无需安装任何环境），运行 `app/PP Auto Fish.exe`。
- 覆盖更新：关闭程序后把 zip 解压覆盖到旧文件夹即可，包根 `data/` 目录（设置与运行记录）不受影响。
- 附件含 SHA-256 校验文件。

## 本版内容（相对上游 v1.2.7）

- 更名为 PP Auto Fish 并更换应用图标
- 禁用自动更新，移除更新与分发相关内容
- 自动钓鱼新增目标鱼数量设置，钓获达标后自动停止；运行浮窗显示「当前/目标」进度
- 获取统计按运行次数保存到本地，可在统计页「运行记录」段回看每次运行
- 默认截图方法改为 WGC（WindowsGraphicsCapture）
