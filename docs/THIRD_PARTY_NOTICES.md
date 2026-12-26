# LanShelf 第三方组件

- Windows 二维码读写使用 ZXing.Net 0.16.11，由 ZXing.Net 项目贡献者维护。许可为 Apache-2.0。[NuGet 包](https://www.nuget.org/packages/ZXing.Net/0.16.11)
- Android 二维码读写使用 ZXing Core 3.5.4，由 ZXing 项目贡献者维护。许可为 Apache-2.0。[ZXing 发布页](https://github.com/zxing/zxing/releases/tag/zxing-3.5.4)

两项组件的许可证全文见 [Apache License 2.0](licenses/Apache-2.0.txt)。构建及系统工具的许可见 [开发环境](DEVELOPMENT.md)。

Windows 包随附 Microsoft.NETCore.App 和 Microsoft.WindowsDesktop.App 10.0.16 win-x64 运行时，MIT 许可和随运行时提供的第三方声明位于安装目录 licenses/Dotnet.txt、Dotnet-notices.txt、WindowsDesktop.txt。[.NET 源码许可](https://github.com/dotnet/runtime/blob/main/LICENSE.TXT)。安装器使用 [Inno Setup](https://jrsoftware.org/isinfo.php) 7.1.1 生成，编译器不随应用分发。Android 只使用平台 API 和已列出的 ZXing，APK 内含 Apache 2.0 全文。
