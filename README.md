# Lumine2 原神一键包

在 Windows 本机用 NVIDIA CUDA 运行 Lumine2。通过 Pudding UI 准备运行环境、下载或导入模型、启动游戏控制。

**[下载 Windows x64 EXE（v1.0.5 预览版）](https://github.com/zaodonganqi/Lumine2-desktop/releases/download/v1.0.5/Lumine2-Desktop-1.0.5-windows-x64.exe)** · [发布说明与校验值](https://github.com/zaodonganqi/Lumine2-desktop/releases/tag/v1.0.5) · [构建指南](docs/build-windows.md)

![Lumine2 桌面端的环境与模型面板](docs/windows-desktop.png)

## 开始使用

1. 把 EXE 放在可写入的目录后双击。已有权重可在「环境与模型」中导入原目录。
2. 点击「一键启动」。首次联网准备约 **2.1 GB** 的推理依赖，未导入的模型另需约 **19.3 GB**。
3. 打开游戏并进入可操作画面。模型就绪后，在「游戏控制」选择游戏、输入任务，点击「开始」后切回游戏。切出时会暂停，可按 **Ctrl+F12** 停止。

**连续画面与前置帧。** 模型使用连续实机画面积累上下文。开局可能先返回几轮空动作，保持游戏在前台，让模型继续观察。出键所需的前置帧随场景和任务而变。

**更新。** 关闭旧窗口，把新版 EXE 放在原安装旁边双击。覆盖升级会保留模型和设置。

## 配置

- Windows 10 2004 或更新版本，或 Windows 11，均需 x64。
- 支持 FP8 的 NVIDIA 显卡，例如 RTX 40／50 系列，驱动 R580 或更新。CUDA 运行库随推理依赖准备。
- 建议 32 GB 内存、12 GB 显存和 30 GB 可用磁盘空间。

## 源码与许可

Lumine2 上游代码使用 [Apache-2.0](LICENSE)。带 GPL 声明的面板与构建脚本使用 [GPL-3.0-only](panel/LICENSE)。EXE 内含 Pudding UI 对应源码和第三方许可。

[Lumine2 上游](https://github.com/LumineResearch/Lumine2) · [模型权重](https://huggingface.co/LumineResearch/Lumine2) · [Pudding UI](https://github.com/Pudding-Player/Pudding-UI)
