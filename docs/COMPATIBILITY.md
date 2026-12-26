# 阶段 1 兼容性

- Windows 11 x64 构建 26300：WPF 无边框窗口、本地 TLS 1.3 和向资源管理器拖出实际文件已验证。微信、QQ、浏览器和 Office 的拖出尚待验。使用 [浏览器拖放验收页](../tests/compatibility/browser-drop.html) 验证文件接口及 SHA-256。
- Windows 10 22H2：尚未在目标系统上测试。验证版网络使用 Windows Schannel，TLS 1.3 的系统支持从 Windows 11 开始。正式 Windows 10 支持需要另行验证 TLS 提供程序。[Microsoft 支持的 Schannel TLS 版本](https://learn.microsoft.com/en-us/windows/win32/secauthn/protocols-in-tls-ssl--schannel-ssp-)
- Android 16 手机、HyperOS：通过 ADB 安装及升级验证 APK，系统分享面板接收 PNG 和普通文件，拒绝悬浮窗权限时仍可导入。在手机热点上通过与 Windows 的自动发现和双向 TLS 传输。后台、悬浮窗开启和多窗口拖拽另行实测。
- Android 10 至 15、Android 平板：当前 APK 的最低 SDK 是 29。具体设备与系统版本尚未实测。

## 1.0.0 候选版

| 平台 | 已验证 | 未验证或限制 |
| --- | --- | --- |
| Windows 11 x64 | 安装器 PE x64、离线运行时文件、首次启动、旧配置复用、原位重装、卸载 | 新装系统、开机登录、混合 DPI 双屏 |
| Windows 10 | 无 | 依赖 Schannel TLS 1.3，安装器最低构建为 22000 |
| Android API 29+ | 通用 APK，无本地 ABI 库，v3 验签、包名和升级签名检查 | 新版物理手机、平板、电量与厂商后台行为 |
| 浏览器和资源管理器 | 历史版本 Firefox PDF 及资源管理器文件拖出 | 新版回归、Edge、Chrome、ChatGPT 网页附件 |
| 微信、QQ、Office | 未验收 | 支持范围取决于目标窗口与文件类型 |

1.0 采用 LSV3 名称发现，两端使用相同 TCP 端口。旧验证版本缺少新版六位确认，需同时更新后建立新信任。

Android 14 x86_64 临时 AVD 已通过新版安装、旧版升级、重启、卸载、文本分享、前台连接与通知、六位确认和双向同步。该测试单独列于[报告](TEST_REPORT.md)，不覆盖实体手机和平板。
