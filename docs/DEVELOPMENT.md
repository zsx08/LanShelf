# 开发环境与构建

阶段 1 的 Windows 验证程序只需 Windows x64 和 .NET 10 SDK，使用框架依赖构建。Android 验证程序使用 JDK 17 或以上以及 SDK Platform 36 和 Build Tools 35.0.0。NDK、Rust、Node、Gradle 和第三方运行库均无需参与本阶段构建。

| 依赖 | 用途 | 许可来源 |
| --- | --- | --- |
| .NET / WPF | Windows 构建与原生窗口、拖拽 | [.NET](https://github.com/dotnet/runtime/blob/main/LICENSE.TXT)、[WPF](https://github.com/dotnet/wpf/blob/main/LICENSE.TXT) |
| Android SDK Platform / Build Tools | 编译接口、APK 打包与验签 | [Android SDK 许可](https://developer.android.com/studio/terms) |
| OpenJDK | Java 编译 | [OpenJDK 许可](https://openjdk.org/legal/gplv2+ce.html) |
| ZXing.Net 0.16.11 / ZXing Core 3.5.4 | 0.2.1 验证版在本机生成和读取 QR 配对图片 | [第三方许可清单](THIRD_PARTY_NOTICES.md) |

通过 [Android SDK 工具](https://developer.android.com/tools/sdkmanager) 安装 `platform-tools`、`platforms;android-36`、`build-tools;35.0.0`。设置 `JAVA_HOME` 并用 `-SdkRoot` 指定 SDK 目录。安装工具链需要互联网。

在项目根目录运行以下命令。

```powershell
.\scripts\build-windows.ps1
.\scripts\build-android.ps1 -SdkRoot <SDK目录>
```

验证产物放在 `dist/validation/`。Android 脚本用本机临时测试签名构建可安装 APK，签名存放于脚本指定的构建目录。正式发布签名须单独配置。

## 1.0.0 构建机变化

实际构建使用 .NET SDK 11.0.101 与 .NET 10.0.16 win-x64 运行时。Android 编译 API 34、目标 35、最低 29。Build Tools 34 的 D8 在 ZXing 上内部报错，改用 Google 官方索引校验的 Build Tools 35.0.0，Windows 包 SHA-1 为 af059bb67cf7786f45ee0db85e2d24985df1b4b6。Inno Setup 7.1.1 x64 的安装文件已通过 Authenticode 验证。详细缓存位置和命令见 [构建说明](BUILD.md)。
