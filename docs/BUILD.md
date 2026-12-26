# 验证版本构建

参见 [开发环境](DEVELOPMENT.md) 安装工具。项目根目录执行：

```powershell
./scripts/build-windows.ps1
./scripts/build-android.ps1 -SdkRoot $env:ANDROID_HOME -JavaHome $env:JAVA_HOME
./scripts/test-all.ps1
```

- Windows 产物为 `dist/validation/windows/LanShelf.Windows.exe`，同目录 DLL 和运行时描述文件随程序一起保留。启动需 .NET 10 Desktop Runtime。正式 Windows 安装程序安排在阶段 8。
- Android 产物为 `dist/validation/android/LanShelf-validation.apk`，可用 `adb install -r` 安装，经 `apksigner verify --verbose` 验签。构建不依赖本机 NDK 或特定 ABI。验证签名与正式发布签名不同，升级必须使用相同包名及相同签名，验证包使用独立包名。
- 构建系统分享样本时传入 `-TestSender` 生成 `LanShelf-test-sender.apk`。安装后运行 `adb shell am start -W -n org.lanshelf.sender/.ShareFixture --ez multiple true` 调用系统分享面板。设为 `false` 只分享 PNG。
- `dist/validation/checksums.txt` 记录本次 Windows 验证程序和 Android 验证 APK 的 SHA-256。
- 在受限工作环境中，可将 `DOTNET_CLI_HOME` 指向可写临时目录。TLS 测试需要 Schannel 在当前用户的密钥存储中创建测试证书关联的私钥，完成后释放。

## 阶段 1 局域网验证

两端进入「局域网」页面后会发送单跳 IPv4 组播发现报文。设备列表仅用于填充地址。手动比对两台设备屏幕上的证书 SHA-256 指纹，在两端填写对端的完整值。接收方点「授权并监听」，发送方选择已加入中转栏的文件，然后在局域网页面点击发送。

验证端监听 TCP 48234，发现使用 UDP 48235。遇到访客网络或 AP 隔离，可将两台设备接入允许设备互访的网段。使用公网格式 IPv4 的设备还需处于直连网段内。使用 ADB 端口转发只验证 Windows 与 Android 的协议和字节一致性，不能用于局域网、断公网或双 Android 验收。

## 阶段 2 验证版本

```powershell
./scripts/build-windows.ps1 -Output ./dist/validation/windows-stage2
./scripts/build-android.ps1 -SdkRoot $env:ANDROID_HOME -JavaHome $env:JAVA_HOME -Output ./dist/validation/android-stage2
./scripts/test-all.ps1
```

在两端打开局域网窗口。首次配对时，分别输入从对端屏幕核对的完整证书指纹。接收端选择「允许本次配对」，再由发起端选择「发起配对」。双方保存可信设备后可选择设备和本地条目并发送。验证运行期间保持局域网窗口打开。两端均使用 0.2 验证版本进行本阶段联测。

### 0.2.1 二维码配对

在一端点击「显示二维码」并选择对端能连到的本机地址。在另一端读入二维码图片，Android 也可拍摄二维码。另一端的指纹可通过相同方式导入，也可从设备屏幕手工核对并输入。接收端点击「允许本次配对」，发起端再使用「发起配对」。二维码图片在本机处理。

Windows 构建锁定 ZXing.Net 0.16.11，可以通过 `-RestoreSource` 指定本地 NuGet 源。Android 构建默认从 Maven Central 下载并校验 ZXing Core 3.5.4，也支持 `-QrLibrary` 指定相同的本地 JAR。两端二维码 PNG 互操作测试使用 `scripts/test-qr.ps1 -QrLibrary <JAR路径>`。

0.2.1 产物目录为 `dist/validation/windows-0.2.1` 和 `dist/validation/android-0.2.1`，校验值见 `dist/validation/0.2.1-checksums.txt`。

## 阶段 3 验证版本

```powershell
./scripts/build-windows.ps1 -Output ./dist/validation/windows-0.3.0
./scripts/build-android.ps1 -SdkRoot $env:ANDROID_HOME -JavaHome $env:JAVA_HOME -Output ./dist/validation/android-0.3.0
./scripts/test-all.ps1
```

两个设备均运行 0.3.0 并按阶段 2 的方法配对后，可关闭局域网窗口。Windows 用「添加文件」或拖入添加，Android 选择系统「分享」中的 LanShelf。已配对的在线设备会拉取内容，暂离网络的设备恢复连接后可补齐到期前仍有可信副本的内容。第一次配对之前新增的条目只授权给本机，可在配对后重新添加以共享。

Windows 在中转栏右键添加文本、复制、共享删除或更改同步与缓存设置。Android 长按条目可执行共享删除。「同步与缓存设置」可以调整后续新增条目的保留时间、单文件和缓存容量上限。关闭自动补齐会暂停本机主动拉取。

0.3.0 产物校验值见 `dist/validation/0.3.0-checksums.txt`。Windows 输出是带相邻依赖文件的验证程序，Android 输出用现有测试签名，可按相同包名和签名升级 0.2.1。

## 阶段 4 Windows 验证版本

```powershell
./scripts/build-windows.ps1 -Output ./dist/validation/windows-0.4.0
./scripts/test-all.ps1
```

- Windows 0.4.0 沿用 Android 0.3.0 的共享协议。启动同目录的 `LanShelf.Windows.exe`，继续使用原有验证数据目录。窗口关闭到系统托盘后，仍可通过托盘菜单退出应用。先退出旧版本再运行新版，以释放 TCP 48234 和原数据目录锁。
- 系统托盘菜单可切换灵动岛、顶部栏、左右侧栏和桌面托盘。桌面托盘长按标题区域可拖动，位置按目标显示器工作区记忆。设置中可选显示器、主题、不透明度、展开收起延迟、收到文件时展开和避让全屏。
- `Ctrl+Alt+空格` 打开中转栏，`Ctrl+Alt+V` 主动添加剪贴板内容。启用登录启动时在设置中点击「授权此程序随 Windows 登录启动」并保存；该操作仅注册当前账户。
- 右键条目可预览、复制、另存、固定副本、在本机隐藏或删除共享条目。固定保护有效副本免于容量清理。对方接受拖放后默认保留条目，可在设置中选择其他行为。已导出的文件独立保留 24 小时。
- `--data-dir <专用目录>` 可运行隔离验证，禁用登录启动项的写入。Windows 0.4.0 与沿用的 Android 0.3.0 产物校验值见 `dist/validation/0.4.0-checksums.txt`。

## 1.0.0 离线运行包

在 Windows 11 x64 使用 PowerShell 7、.NET SDK 11.0.101（目标 net10.0-windows）、JDK 21、Android SDK Platform 34 和 Build Tools 35.0.0、Inno Setup 7.1.1。Windows 编译器可从 [Inno Setup 官网](https://jrsoftware.org/isdl.php) 获取，按[官方便携模式说明](https://jrsoftware.org/inno-setup/documentation/topic_technotes.htm)可安装到项目 build 目录，核实签名发布者 Pyrsys B.V.。安装器显式指定 [SetupArchitecture=x64](https://jrsoftware.org/inno-setup/documentation/topic_64bit.htm)。

新环境中指定 ANDROID_HOME、JAVA_HOME，安装 Platform 36 或用 -Platform 34 指定现有平台。首次需要 NuGet 和 Maven Central，运行软件不需要。正式签名由调用方提供，默认生成或复用仅供本地测试的 validation.keystore。

```powershell
./scripts/build-all.ps1 -Platform 34 -Iscc 'C:/Tools/Inno Setup 7/ISCC.exe'
./scripts/test-all.ps1
./scripts/test-qr.ps1 -QrLibrary ./apps/android/build/zxing-core-3.5.4.jar
./scripts/test-release.ps1 -ToolsPath "$env:ANDROID_HOME/build-tools/35.0.0"
```

本次构建机从项目根执行以下命令。项目 build 缓存已包含运行时 NuGet 包、ZXing 和编译器。删除缓存前请单独备份签名文件。MSBuild 服务不可连接时 SDK 会回退到进程内，检查最终退出状态。

```powershell
$env:DOTNET_CLI_HOME="$pwd/apps/windows/build/home"
$env:NUGET_PACKAGES="$pwd/apps/windows/build/packages"
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$src="$pwd/apps/android/build/deps"
$jdk='D:/Program Files/tools/jdk21/jdk-21.0.13+9'
$tools="$src/tools/android-15"
./scripts/build-all.ps1 -SdkRoot D:/android-tools/sdk -Platform 34 -ToolsPath $tools -JavaHome $jdk -QrLibrary "$src/core.jar" -RestoreSource $src
./scripts/test-all.ps1 -RestoreSource $src
./scripts/test-qr.ps1 -JavaHome $jdk -QrLibrary "$src/core.jar" -RestoreSource $src
./scripts/test-release.ps1 -ToolsPath $tools -JavaHome $jdk -UpgradeFrom ./dist/validation/android-0.3.0/LanShelf-validation.apk
./scripts/test-installer.ps1
```

使用本机缓存的前提是已还原 win-x64 自包含包。缺失时去掉 -RestoreSource 以从正常 NuGet 源恢复。安装测试会短暂注册当用户的卸载项，使用隔离目录，若已有安装或启动项则停止。自动安装禁用自启和快捷方式，结束后卸载，仅清理测试身份。脚本保留隔离测试目录用于诊断。

需要自己的 APK 签名时，使用 JDK keytool 交互式创建 PKCS12 密钥库并放在工作树外。让系统凭据工具向构建进程注入 LANSHELF_SIGN_PASSWORD，密钥口令与库口令一致。构建增加 -SigningKeystore 和 -SigningAlias 参数。签名口令通过环境变量交给 apksigner，不写入脚本。修改签名后无法直接覆盖安装之前的本地测试包。新版本须递增 versionCode 并同步更新发包校验脚本。Windows EXE 暂无 Authenticode 签名，签名后须重新生成校验值。

### 可选复验

单独重建 Windows 执行 `./scripts/build-installer.ps1 -RestoreSource $src`，重新分发前同步更新 dist/checksums.txt。完整构建脚本会同时生成两包和两个校验值。

在专用空白 Android 14 AVD 已完成启动后执行 `./scripts/test-android-emulator.ps1 -Serial emulator-5588 -ServerPort 5091 -SdkRoot D:/android-tools/sdk`，按实际测试端口调整。仅在一次性环境使用，此脚本执行 0.3.0 导入、升级、重启、卸载、全新安装。若使用 -ResumeOldTest，须为上一条测试中断后保留的旧版样本。

Windows 测试工程的 `--emulator-pair <adb.exe路径> emulator-5588 5091` 仅适用于临时模拟器，要求已打开设备页、两个输入框为空、Windows TCP 48234 未被占用。它仅将临时测试身份加入该模拟器。通过系统 UI 获取和比较当前配对码，不记录确认码。
