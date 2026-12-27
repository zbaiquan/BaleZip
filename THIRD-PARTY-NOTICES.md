# 第三方组件与许可声明

BaleZip 的压缩内核来自 7-Zip 开源方案，通过 **7-Zip SDK 的 COM 接口进程内调用**，
不再启动 `7z.exe` 子进程。随发布包分发的第三方组件如下：

| 组件 | 版本 | 位置 | 许可 | 来源 |
|---|---|---|---|---|
| 7-Zip 原生库 `7z.dll` | 26.06 | `tools\7z.dll` | LGPL-2.1-or-later（部分代码 BSD/公有领域） | https://www.7-zip.org/ |
| Squid-Box.SevenZipSharp.Lite | 1.6.3.25 | `SevenZipSharp.dll` | LGPL-3.0-only | https://github.com/squid-box/SevenZipSharp |
| Microsoft.WindowsAppSDK | 2.7.2 | 随 .NET 自包含发布 | Microsoft 许可 | https://github.com/microsoft/WindowsAppSDK |
| .NET 10 桌面运行时 | 自包含 | 随程序发布 | MIT | https://github.com/dotnet/runtime |
| Inno Setup 简体中文语言文件 | 6.7.1（`is-6_7_1`） | `packaging/Languages/ChineseSimplified.isl` | Inno Setup 许可（允许随安装程序再分发） | https://github.com/jrsoftware/issrc |

许可证全文：`LICENSE-7zip.txt`（LGPL-2.1）、`LICENSE-SevenZipSharp.txt`（LGPL-3.0）。

LGPL 相关说明：

- `tools\7z.dll` 是**未修改的官方二进制**，以动态库形式随包分发，程序运行时通过
  `SevenZipBase.SetLibraryPath` 加载，未静态链接到 BaleZip 主程序。
- 你可以用兼容版本的 `7z.dll` 替换 `tools\7z.dll`，程序仍可正常工作。
- `Squid-Box.SevenZipSharp.Lite` 为动态引用的托管库，可按 LGPL-3.0 条款替换。
- 本仓库未包含 7-Zip 的 C++ 源码；如需源码请到 https://www.7-zip.org/ 下载，
  也可直接用兼容版本替换 `tools\7z.dll`（LGPL 要求的可替换性）。
- `packaging/Languages/ChineseSimplified.isl` 取自 Inno Setup 官方源码仓库的 `is-6_7_1` 标签，
  文件头保留社区维护者的公开署名；它只在云端编译安装向导时使用，不会复制到安装后的程序目录。
- 本项目不支持创建 RAR，未使用带额外限制的 unRAR 代码。

BaleZip 默认不联网；仅在用户主动检查更新时访问本项目发布页下载安装程序，不上传任何文件。
上述第三方组件仅在本地被调用。
