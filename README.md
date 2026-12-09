# Secret

Secret 是一款运行在 Windows 上的离线保险箱，用于在本地加密保存备忘录、图片和附件。

## 功能

- **加密工作区：** 使用自设主密码解锁，目录、标题、正文和文件内容以密文保存。
- **备忘录：** 编辑段落、项目符号和待办事项，支持缩进、置顶及自动保存。
- **文件管理：** 导入图片、文档或文件夹，使用目录、多选、拖动排序和回收站整理内容。
- **本地预览：** 查看图片、Markdown、文本和 PDF；Office 文件可导出原件。
- **名称搜索：** 按 `Ctrl+F` 搜索备忘录标题、附件名称或原文件名。
- **备份与恢复：** 将工作区导出为加密的 `.secretbackup` 文件，并使用原主密码恢复。

## 下载和启动

1. 从 [GitHub Releases](https://github.com/xwbperson/Secret/releases/latest) 下载 Windows x64 便携包。
2. 解压整个压缩包，打开其中的 `Secret-win-x64` 文件夹，双击 `Secret.exe`。
3. 首次使用时选择「新建工作区」，指定一个空目录并设置主密码；已有工作区可选择「打开已有工作区」。

便携包内含 .NET 运行时和所需原生库。移动程序时请移动整个 `Secret-win-x64` 文件夹，不要只复制 `Secret.exe`。程序目前未进行数字签名，Windows 可能显示提示。

## 日常使用

- **编辑和整理：** 在左侧选择目录，新建备忘录或导入文件；编辑会自动保存，保存失败时可重试。
- **导出单项：** 从条目的操作区导出。备忘录导出为 Markdown，图片和附件导出原件；导出的单项文件是可直接读取的副本。
- **锁定：** 点击「锁定」回到密码页；再次打开工作区需要输入主密码。
- **备份：** 解锁后点击「导出备份」。恢复时在启动页或密码页选择「从备份恢复」，指定备份文件和一个新目录或空目录。

请妥善保管主密码和备份文件：解锁工作区和恢复备份都需要对应的主密码。

## 本地项目中的程序

| 版本 | 启动文件 | 用途 |
| --- | --- | --- |
| Release | `artifacts/Secret-win-x64/Secret.exe` | 日常使用 |
| Debug | `artifacts/Secret-win-x64-debug/Secret.exe` | 调试和排查问题 |

`artifacts` 是本机生成目录，不包含在 Git 仓库中。克隆源码后可下载 Release 便携包，或按下方步骤生成程序目录。

## 从源码构建

需要 Windows x64、.NET 10 SDK，以及还原项目依赖所需的 NuGet 访问。仓库的 `native` 目录包含构建和发布所需的 x64 原生库。

在项目根目录打开 PowerShell：

```powershell
# 构建 Release 版本
.\build.ps1

# 生成包含运行时的 Release 便携目录并启动
.\build.ps1 -Publish
.\artifacts\Secret-win-x64\Secret.exe

# 生成带调试符号的 Debug 便携目录
.\build.ps1 -Configuration Debug -Publish
```

发布脚本在 `artifacts` 下生成对应目录，并写入记录文件 SHA-256 的 `release-manifest.json`。源码工程包括 WPF 界面 `Secret.App`、核心逻辑 `Secret.Core`、Windows 适配层 `Secret.Windows` 和验证程序 `Secret.Checks`。

## 文档与许可

功能、数据格式和使用方法详见[设计文档](设计文档.md)。仓库尚未提供项目自身的许可证声明；第三方组件的许可文件位于 [native](native/) 目录。
