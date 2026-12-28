# 第三方组件与许可声明

BaleZip 的压缩内核来自 7-Zip 开源方案，通过 **7-Zip SDK 的 COM 接口进程内调用**，
不再启动 `7z.exe` 子进程。随发布包分发的第三方组件如下：

| 组件 | 版本 | 位置 | 许可 | 来源 |
|---|---|---|---|---|
| 7-Zip 原生库 `7z.dll` | 26.06 | `tools\7z.dll` | LGPL-2.1-or-later（部分代码 BSD/公有领域） | https://www.7-zip.org/ 、https://github.com/ip7z/7zip |
| Squid-Box.SevenZipSharp.Lite | 1.6.3.25 | `SevenZipSharp.dll` | LGPL-3.0-only | https://github.com/squid-box/SevenZipSharp |
| Microsoft.WindowsAppSDK | 2.7.2 | 随 .NET 自包含发布 | Microsoft 许可 | https://github.com/microsoft/WindowsAppSDK |
| .NET 10 桌面运行时 | 自包含 | 随程序发布 | MIT | https://github.com/dotnet/runtime |
| Inno Setup 简体中文语言文件 | 6.7.1（`is-6_7_1`） | `packaging/Languages/ChineseSimplified.isl` | Inno Setup 许可（允许随安装程序再分发） | https://github.com/jrsoftware/issrc |

本项目自身代码与文档见 `LICENSE`（MIT）；第三方许可证全文见
`LICENSE-7zip.txt`（LGPL-2.1）与 `LICENSE-SevenZipSharp.txt`（LGPL-3.0）。

## LGPL 组件的使用方式与源码提供声明（Written Offer）

- `tools\7z.dll` 是**未修改的 7-Zip 26.06 官方二进制**（文件版本 26.06），
  以动态库形式随包分发，程序运行时通过 `SevenZipBase.SetLibraryPath` 加载，
  未静态链接到 BaleZip 主程序。你可以用兼容版本的 `7z.dll` 替换 `tools\7z.dll`，
  程序仍可正常工作。
- `Squid-Box.SevenZipSharp.Lite` 1.6.3.25 为动态引用的独立托管程序集
  （`SevenZipSharp.dll`），可按 LGPL-3.0 条款替换为兼容版本。
- BaleZip **未修改**上述两个二进制，也未将其源码并入本仓库。为履行 LGPL-2.1
  第 6 条与 LGPL-3.0 第 4 条的源码提供义务，随发布包提供以下对应源码获取途径
  （免费、无需注册）：

| 组件 | 对应源码 | 获取地址 |
|---|---|---|
| 7-Zip 26.06 (`7z.dll`) | 官方 26.06 完整源码包 `7z2606-src.tar.xz`（另有 `7z2606-src.7z`） | https://github.com/ip7z/7zip/releases/download/26.06/7z2606-src.tar.xz |
| Squid-Box.SevenZipSharp.Lite 1.6.3.25 (`SevenZipSharp.dll`) | 与 NuGet 包内 PDB/SourceLink 对应的上游提交 `b74534452604ed6e0c64c7e1d3021208460bc8bb` | https://github.com/squid-box/SevenZipSharp/archive/b74534452604ed6e0c64c7e1d3021208460bc8bb.zip |

- **书面报价**：自对应版本公开发布之日起至少 3 年内，或至 BaleZip 停止分发该版本之日
  （以较晚者为准），若上述网络地址不可用、或你需要对应源码的物理副本，可通过本项目
  仓库 <https://github.com/zbaiquan/BaleZip> 的 Issue 联系作者，作者将以不高于实际分发
  成本的价格提供上述 LGPL 组件的对应源码，或提供同等可用的免费网络获取途径。

其余说明：

- `packaging/Languages/ChineseSimplified.isl` 取自 Inno Setup 官方源码仓库的 `is-6_7_1` 标签，
  文件头保留社区维护者的公开署名；它只在云端编译安装向导时使用，不会复制到安装后的程序目录。
- 本项目不支持创建 RAR，未使用带额外限制的 unRAR 代码。

BaleZip 默认不联网；仅在用户主动检查更新时访问本项目发布页下载安装程序，不上传任何文件。
上述第三方组件仅在本地被调用。
