# PlayDock

Windows 64 位游戏启动器。将不同作者在 GitHub Releases 发布的游戏收进一个游戏库，按名称或作者搜索，在同一处安装、启动和检查更新。

**[下载 PlayDock v1.0.0](https://github.com/QiYe0426/PlayDock/releases/download/v1.0.0/PlayDock-Windows-x64.zip)** · [发行说明](https://github.com/QiYe0426/PlayDock/releases/tag/v1.0.0) · [使用说明](说明.txt)

请先完整解压，保留 `Games` 文件夹，再双击 `PlayDock.exe`。压缩包内置 [疯狂 emoji 乱斗 v1.6.0](https://github.com/QiYe0426/EmojiRumble/releases/tag/v1.6.0)，支持单人乱斗和 2 到 6 人好友联机。

![PlayDock 游戏库](启动器预览.png)

## 添加游戏

1. 选择左下角「添加 GitHub 游戏」，输入公开仓库地址或 `作者/仓库名`，点「读取版本」。
2. 核对作者和附件，选择 Windows ZIP、独立 EXE 或单文件 HTML，点「下载并安装」。
3. 选择游戏的主程序或网页入口，保存到游戏库。选中游戏，点击「开始游戏」。
4. 通过「检查更新」选择新版。安装并保存新条目后才会切换版本。

启动器读取公开仓库的最新正式发行版。只有源码、没有可用附件的仓库，以及私有仓库和仅有预发布的项目，暂不支持直接安装。单个附件最大 1 GiB，解压后最多 4 GiB、2 万项。

若发布页提供 SHA-256，启动器会核对下载文件。校验结果只能说明文件与发布内容是否一致，请只运行信任的程序。启动器不会在下载后自动运行附件。

## 本地文件

- 游戏清单保存在 `%LOCALAPPDATA%\PlayDock\library.json`，下载内容在同级的 `Games` 目录。
- 管理游戏时可以重命名、切换启动文件或移出游戏库。移除条目和安装更新都会保留原文件，清理前请备份存档。
- 随包内置的游戏位于启动器旁边的 `Games\EmojiRumble`。游戏仓库提供[源代码及服务器说明](https://github.com/QiYe0426/EmojiRumble)。

## 从源码构建

在 Windows x64 上使用 PowerShell 和 .NET Framework 4.8 的 C# 编译器、WPF 程序集。先下载并解压 [EmojiRumble-Windows.zip](https://github.com/QiYe0426/EmojiRumble/releases/download/v1.6.0/EmojiRumble-Windows.zip)，在启动器源码目录运行以下命令，将示例路径替换为游戏解压目录。

```powershell
.\build.ps1 -GameDir 'D:\Games\EmojiRumble' -Test
```

构建结果为 `dist\PlayDock\PlayDock.exe` 和 `dist\PlayDock-Windows-x64.zip`。测试使用隔离目录和模拟下载，检查安装、校验、游戏库保存与更新，并离屏渲染界面。
