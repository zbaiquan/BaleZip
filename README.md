# BaleZip

干净、无广告的 Windows 压缩工具。WinUI 3 原生界面 + 7-Zip SDK 的 `7z.dll` **进程内调用**，
不启动 `7z.exe` 子进程、没有控制台闪框、没有后台常驻进程，装完也不需要再下载任何运行时。
默认不联网，仅在用户主动检查更新（或开启启动检查）时访问本项目发布页。

![BaleZip](assets/BaleZip-logo.png)

## 快速开始

到 [Releases](https://github.com/zbaiquan/BaleZip/releases) 下载两种形态之一：

| 形态 | 用法 |
|---|---|
| `BaleZip-<版本>-Setup.exe` | 图形安装向导，可选「仅为我安装 / 为所有用户安装」，开始菜单与桌面图标直达主程序 |
| `BaleZip-<版本>-Portable.zip` | 解压后双击文件夹里的 `BaleZip.exe`，不写注册表、不留开始菜单项 |

全自包含：自带 .NET 10 桌面运行时与 Windows App SDK 组件，换台 Windows 11 机器也能直接跑。
安装版开始菜单有「Uninstall BaleZip」：中文图形界面一键卸载，自动清理程序文件、快捷方式、卸载信息与临时文件；
安装版额外注册一个「显示更多选项」右键菜单扩展（便携版不写任何注册表）。

## 能做什么

- 打开 ZIP / 7z / TAR / GZ / XZ / 分卷 `.001`，列出名称、大小、压缩后、日期、CRC、加密标记；
  双击关联的文件或 `BaleZip.exe <压缩包路径>` 也能直接列包
- 新建压缩包：**默认 ZIP**、一次多选文件与文件夹（或直接拖进窗口）、压缩级别、AES 密码（确认与显示）、分卷；
  产物自动补 `.zip` / `.7z`（分卷 `.001`），名称清理非法字符与超长尾巴，同名不覆盖
- 解压：点「解压」选三条路径 —— **解压到同名文件夹**（推荐，智能判断避免多套一层）、
  **解压到当前文件夹**、**解压到…**（自选位置）；同名目录自动 `(2)(3)` 递增不覆盖；
  完成后可一键打开目标文件夹。勾选条目则只解压选中项，错密码 / 缺密码会温和提示并可重输
- **内容预览**：双击条目或点「预览」，文本 / 代码 / 图片在窗口内看，也能一键交给系统默认软件打开
- **解压密码**：工具栏「解压密码」只为本次会话指定读取密码（解压 / 完整性测试 / 预览用），
  已指定时按钮显示「解压密码 ✓」，留空可清除；**不会给压缩包加密码或改密码**。要加密请在「新建压缩包」里填密码
- 完整性测试（CRC）、包内搜索筛选、拖拽打开与打包、进度条、明暗主题、最近打开列表（悬浮「×」或右键单条移除、标题「清空」一键清空）、可左右拖动的侧栏分隔条
- 菜单栏与快捷键（Ctrl+O/N/W/F/T/E、F1/F4/F5、可配置 Esc 退出）、设置页（常规 / 查看 / 高级 / 文件关联）；设置含主题跟随系统、网格线、整行选择、单击打开、最近打开历史，并只读展示各扩展名当前默认应用、标出超出能力范围的误关联；配置写本地 `settings.json`，不写注册表
- **按需更新**：帮助菜单「检查更新」查询本项目最新 Release，用户确认后程序内下载并校验安装包，再引导进入安装向导；安装前会主动退出自身。启动检查默认关闭，不后台常驻、不自动下载、不上传任何文件
- **右键菜单**（仅安装版）：资源管理器「显示更多选项」里选中文件 / 文件夹 → `BaleZip` 分组，
  提供五项常用快速操作：压缩为"所在文件夹名.zip" / ".7z"、压缩为独立的压缩包、
  新建压缩包（预填选中项）、校验和信息。注册项随卸载自动清除，可逆

不支持创建 RAR；不做密码恢复、损坏包修复。Win11 **一级**右键菜单需要包身份与签名（见 `docs/一级菜单与包身份.md`），
当前只在「显示更多选项」里提供同名菜单。安装版会**声明**自己真实支持的 8 个后缀为默认应用候选（随卸载自动清除、可逆），
但不擅自替用户修改文件关联、不写 `UserChoice` 哈希绕过；是否设为默认由用户在系统设置里亲手选择。
升级安装不会自动结束资源管理器：若 shell 扩展正被占用，会在下次重启时完成替换，桌面不会中断。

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
├── assets/                   logo 原图与透明图标
├── Install-BaleZip.ps1       本地开发版安装（可选用户级 / 所有用户级）
├── Uninstall-BaleZip.ps1     对应卸载
├── LICENSE                    本项目许可（MIT，仅覆盖自有代码与文档）
├── LICENSE-7zip.txt / LICENSE-SevenZipSharp.txt
└── THIRD-PARTY-NOTICES.md     第三方许可与 LGPL 源码提供声明
```

## 构建与发布

本地编译：`dotnet build src/BaleZip.csproj -c Debug`（需 .NET 10 SDK）。
打 `v*` tag 或在 Actions 页 `Run workflow`（版本号留空自动递增 patch），云端会编译全自包含版本、
跑冒烟测试、打包 `Setup.exe` 与 `Portable.zip` 并发布 Release。详见 `docs/开发与环境.md`。

## 许可证

界面与交互代码为本仓库自有，采用 MIT 许可（见 `LICENSE`）；压缩内核依赖 LGPL 组件，
许可证全文见 `LICENSE-7zip.txt`、`LICENSE-SevenZipSharp.txt`，对应源码获取地址与
书面报价声明见 `THIRD-PARTY-NOTICES.md`。`tools\7z.dll` 为未修改的官方二进制，
动态加载、允许按 LGPL 条款替换。

仓库：<https://github.com/zbaiquan/BaleZip>
