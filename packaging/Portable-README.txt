BaleZip 便携版使用说明

直接双击本文件夹里的 BaleZip.exe 即可打开，无需安装、无需联网、无需额外下载运行时。
不要把 exe 单独拷走，请整个文件夹一起移动（tools\7z.dll 与运行所需组件都在文件夹内）。

本版本为全自包含：自带 .NET 10 桌面运行时与 Windows App SDK 组件，
通过 7-Zip SDK 的 COM 接口进程内调用 tools\7z.dll 完成压缩解压，
不会启动 7z.exe 子进程，也不会出现控制台黑框。

便携版不写任何注册表，因此没有资源管理器右键菜单、开始菜单与卸载入口；
需要右键菜单请使用 Setup.exe 安装版（卸载时注册项自动清除）。

第三方许可见 LICENSE-7zip.txt、LICENSE-SevenZipSharp.txt 与 THIRD-PARTY-NOTICES.md。
