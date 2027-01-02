# BaleZip

![BaleZip 界面](assets/BaleZip-screenshot.png)

免费、无广告、默认不联网的 Windows 压缩工具 —— 像系统自带的一样安静，比系统自带的好看。

## 下载

免费下载 · 不捆绑 · 装完即用

[→ 获取最新版本](https://github.com/zbaiquan/BaleZip/releases/latest)

| 形态 | 适合谁 | 用法 |
|---|---|---|
| `BaleZip-<版本>-Setup.exe` | 想要开始菜单、桌面图标与资源管理器右键菜单 | 双击安装，可选「仅为我安装 / 为所有用户安装」；附带中文图形卸载界面 |
| `BaleZip-<版本>-Portable.zip` | 不想写注册表、拷走就用 | 解压后双击文件夹里的 `BaleZip.exe` |

两种形态都是**全自包含**的：自带 .NET 10 桌面运行时与 Windows App SDK 组件，换台 Windows 11 机器也能直接跑。

## 为什么选 BaleZip

- **不开黑框**：进程内调用官方 `7z.dll`，不拉起 `7z.exe` 子进程
- **不常驻**：关掉窗口就退干净，任务管理器里没有后台项、没有开机自启
- **不擅自动系统**：文件关联与右键能力只声明不抢占，卸载时一并撤回
- **不偷跑网络**：不上传文件、不报活，只在你主动点「检查更新」时请求发布页
- **装完就能用**：全自包含安装包自带桌面运行时，装完不弹「请下载 .NET」；要开始菜单和右键菜单用 Setup.exe，不想写注册表就拷走 Portable.zip；安装可选仅为我 / 所有用户，卸载也带中文界面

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
- **右键菜单**（安装版）：按选中项自动切换 —— 常规文件 / 文件夹显示压缩为「选中项名.zip / .7z」
  （多选时取所在文件夹名）、逐个独立压缩、新建压缩包、校验和信息；选中支持的压缩包时切换为解压菜单
  （解压到此处、智能解压、解压到同名文件夹、解压到其他文件夹、使用 BaleZip 打开、校验和信息），
  无需先猜菜单；8 个后缀另有同名独立「使用 BaleZip 打开」右键项
  - 升级 / 重装后请**重启一次电脑**：`BaleZipShell.dll` 被 explorer.exe 占用时安装器不会强杀资源管理器，
    而是排进系统重启替换队列（`PendingFileRenameOperations`，安装目录可见 `is-*.tmp`），重启后才换上新的右键菜单逻辑
- **大包友好**：ZIP / ZIP64 列包走只读中央目录的快速通道（一次读末尾目录即可列出数万条目，
  不惊动 7-Zip 逐条目 COM 属性调用）；数万条目一次批量刷新列表，「压缩后」列能读 ZIP64 真实值，
  打开前状态栏提示条目数、大包有独立进度窗且可取消
  - **打开入口**：点「打开压缩包」默认弹自己的路径输入框（可粘贴路径、自动读剪贴板），
    「浏览…」才调系统文件对话框。因为 `FileOpenPicker` 属于 Explorer 的 shell 命名空间，
    选中超大 ZIP64 时会同步读取属性 / 缩略图 / 预览处理器，实测能把资源管理器卡几分钟；
    命令行 `BaleZip.exe "路径"`、拖进窗口、右键「使用 BaleZip 打开」同样绕开这一层
  - **右键入口（v1.0.47）**：顶层右键项由 COM `ExplorerCommandHandler` 直接 `CreateProcessW`
    启动 `--open`，不走 `ShellExecuteEx`。带 Mark-of-the-Web（`Zone.Identifier`，`ZoneId=3`，
    从 NAS / 网络下载的文件会有）的包若走 `ShellExecuteEx`，Windows 附件管理器会弹出
    「打开文件 - 安全警告」并在 Explorer 的 UI 线程上同步等待点击（勾选「打开此文件前
    总是询问」时每次都弹），而且弹窗前附件管理器还会按 `ScanWithAntiVirus` 策略让已注册的
    杀软先扫一遍该文件——包越大弹窗出现越慢、确认后也越拖。这个「总是询问」按文件独立：
    取消勾选并打开后 Windows 会清掉该文件的 `Zone.Identifier`，其它下载文件仍各自带着。
    通过 COM 扩展直接启动的右键项从不经过附件管理器，所以不弹也不慢；
    BaleZip 的右键入口也是同一机制。走 `ShellExecuteEx` 的「双击 / 打开方式」无法由应用绕开，
    请用右键 BaleZip 入口、拖进窗口，或对信任的文件执行 `Unblock-File` 去掉 MOTW
  - 边界：加密包、非 ZIP 格式、特殊压缩方法、多卷与全量解压仍由 7-Zip 内核处理；
    Windows shell 层（zipfldr / 属性 handler / 第三方扩展 / 实时防护）自身造成的卡顿
    不在本项目可修范围，只能靠上面的入口绕开；`.zip/.7z` 上第三方 WPS 的缩略图处理器
    （`wpscompresspv.dll`）也会让 Explorer 读大包时变慢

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

自有代码 MIT 开源，没有账号、订阅、解锁码或功能阉割；压缩内核走 LGPL，许可证与源码获取方式随包附带，随包 `7z.dll` 也可按许可自行替换升级。

纯本地运行，不上传任何文件；偏好设置写本地 `settings.json`，不写注册表。许可证全文与第三方声明见 `LICENSE-7zip.txt`、`LICENSE-SevenZipSharp.txt`、`THIRD-PARTY-NOTICES.md`。

源码、问题反馈与新版本：<https://github.com/zbaiquan/BaleZip>
