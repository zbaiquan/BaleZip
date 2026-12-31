# BaleZip

![BaleZip 界面](assets/BaleZip-screenshot.png)

**轻量、干净、默认不联网的 Windows 压缩工具。**
WinUI 3 原生界面 + 7-Zip SDK 进程内调用：无广告、无控制台黑框、无后台常驻，装完不用再下载任何运行时。

## 下载

[→ 获取最新版本](https://github.com/zbaiquan/BaleZip/releases/latest)

| 形态 | 适合谁 | 用法 |
|---|---|---|
| `BaleZip-<版本>-Setup.exe` | 想要开始菜单、桌面图标与资源管理器右键菜单 | 双击安装，可选「仅为我安装 / 为所有用户安装」；附带中文图形卸载界面 |
| `BaleZip-<版本>-Portable.zip` | 不想写注册表、拷走就用 | 解压后双击文件夹里的 `BaleZip.exe` |

两种形态都是**全自包含**的：自带 .NET 10 桌面运行时与 Windows App SDK 组件，换台 Windows 11 机器也能直接跑。

## 为什么选 BaleZip

- **真干净**：无广告、无弹窗、默认不联网；只在主动点「检查更新」时才访问项目发布页
- **原生好看**：WinUI 3 / Fluent / Mica，跟随系统明暗主题，中文路径不乱码
- **快而稳**：直接调用 7-Zip 26.06 官方 `7z.dll`（进程内），不启动 `7z.exe`、不闪黑框
- **尊重你的系统**：不擅自改文件关联、不抢默认应用；安装版声明的能力与右键菜单随卸载自动清除、可逆

## 能做什么

- **压缩**：默认 ZIP，支持 7z；一次多选文件或文件夹、直接拖进窗口、压缩级别、AES-256 密码（确认与显示）、分卷；
  可排除 `Thumbs.db` 与自定义文件类型、单文件夹不建根、压缩后 CRC 校验、记住上次保存位置；同名不覆盖
- **解压**：三条路径 —— 解压到同名文件夹（推荐，智能解压不套娃）、解压到当前文件夹、解压到自选位置；
  同名目录自动 `(2)(3)` 递增不覆盖；目标文件已存在时按主流习惯弹窗确认「覆盖 / 跳过 / 重命名」（可应用到全部冲突），
  勾选条目只解选中项，错密码温和提示可重输，解压后自动打开文件夹（可选）
- **浏览与预览**：包内搜索与分类筛选、可勾选列（原始大小 / 压缩后 / 修改日期 / CRC / 文件类型 / 属性 / 压缩方式）；
  双击条目即可在窗口内预览文本、代码、图片，或一键交给系统默认程序
- **顺手的小工具**：CRC 完整性测试、多算法校验和（CRC32 / SHA-1 / SHA-256 / MD5，双击哈希值即复制）、
  最近打开、明暗主题、快捷键、设置页（常规 / 解压 / 压缩 / 查看 / 高级 / 文件关联）、按需检查更新
- **右键菜单**（安装版）：压缩为「选中项名.zip / .7z」（多选时取所在文件夹名）、逐个独立压缩、新建压缩包、校验和信息

## 能力与边界

**可创建**：`.7z` / `.zip`（含分卷 `.001`）。
**可打开 / 解压**：`.zip .7z .tar .gz .xz .bz2 .wim .001` 及 `.tar.gz` / `.tar.xz`。

工具栏的「解压密码」只为本次会话指定读取密码（解压 / 完整性测试 / 预览用），不会给压缩包加密码或改密码；
要加密请在「新建压缩包」里填写。不支持创建 RAR，不做密码恢复与损坏包修复。

Win11 **一级**右键菜单需要包身份与签名（见 `docs/一级菜单与包身份.md`），当前只在「显示更多选项」里提供同名菜单。
安装版会**声明**自己真实支持的 8 个后缀为默认应用候选（随卸载自动清除、可逆），但不擅自替用户修改文件关联、
不写 `UserChoice` 哈希绕过；是否设为默认由用户在系统设置里亲手选择。升级安装不会自动结束资源管理器：
若 shell 扩展正被占用，会在下次重启时完成替换，桌面不会中断。

## 目录结构

```
BaleZip/
├── README.md                 项目首页
├── docs/                     项目文档（大纲、使用说明、架构、开发环境、变更记录）
├── src/                      WinUI 3 工程（BaleZip.csproj、主界面、卸载界面、SevenZipRunner.cs）
│   ├── UninstallWindow.xaml 友好卸载 UI（`BaleZip.exe --uninstall`）
│   ├── Assets/BaleZip.ico    程序图标（10 种尺寸）
│   └── tools/7z.dll          7-Zip 26.06 官方原生库（LGPL，可替换）
├── shell/                    IExplorerCommand COM 扩展源码（C++，CI 用 MSVC 编译成 BaleZipShell.dll）
├── packaging/                Inno Setup 安装脚本、安装图标、简体中文语言文件、便携说明、MSIX 资料
├── .github/workflows/        打 tag / 手动触发的云端构建与发布
├── assets/                   logo 原图、透明图标与应用界面截图
├── Install-BaleZip.ps1       本地开发版安装（可选用户级 / 所有用户级）
├── Uninstall-BaleZip.ps1     对应卸载
├── LICENSE                    本项目许可（MIT，仅覆盖自有代码与文档）
├── LICENSE-7zip.txt / LICENSE-SevenZipSharp.txt
└── THIRD-PARTY-NOTICES.md     第三方许可与 LGPL 源码提供声明
```

## 隐私与许可

纯本地运行，不上传任何文件；偏好设置写本地 `settings.json`，不写注册表。
界面与交互代码采用 MIT 许可；压缩内核使用 LGPL 组件，许可证全文与源码提供声明见
`LICENSE-7zip.txt`、`LICENSE-SevenZipSharp.txt`、`THIRD-PARTY-NOTICES.md`。

源码、问题反馈与新版本：<https://github.com/zbaiquan/BaleZip>
