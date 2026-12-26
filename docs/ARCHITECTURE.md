# 架构与技术选型

## 阶段 0 决策

- Windows 首先验证 .NET 10 和 WPF。WPF 的 `DragDrop.DoDragDrop` 可把已落盘文件路径通过 Windows OLE 的 FileDrop 格式交给目标进程。它也提供无边框置顶窗口。阶段 1 通过后再确认是否采用为正式技术栈。[Microsoft WPF 拖拽文档](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/drag-and-drop)
- Android 首先使用 Java 与系统 SDK，验证分享 Intent、临时 URI 授权和跨窗口拖拽。Android 10 为初始测试下限。验证程序无 JNI ABI 依赖，编译、打包和验签使用标准 Android SDK 工具。正式 UI 可在同一平台层上评估 Kotlin 和 Compose。[Android 接收分享文档](https://developer.android.com/training/sharing/receive)
- Windows 与 Android 都保留完整的发现、监听、发起连接和同步能力。两个平台首先用各自的 TLS 实现验证同一线协议，再根据实测决定是否引入共享 Rust 库。同步逻辑需要共用协议样例和跨端测试向量。
- 支持矩阵初始目标为 Windows 10 22H2 / Windows 11 x64 与 Android 10 及以上。发布支持范围由安装和真机验收决定。

```mermaid
flowchart LR
  Win["Windows 悬浮栏与系统托盘"] --> WinPeer["Windows 同步节点"]
  Mobile["Android 分享入口与中转栏"] --> MobilePeer["Android 同步节点"]
  Tablet["Android 平板中转栏"] --> TabletPeer["Android 同步节点"]
  WinPeer <-->|"已授权的 TLS 通信"| MobilePeer
  WinPeer <-->|"已授权的 TLS 通信"| TabletPeer
  MobilePeer <-->|"已授权的 TLS 通信"| TabletPeer
  WinPeer --> WinDisk["本地数据库与文件"]
  MobilePeer --> MobileDisk["本地数据库与文件"]
  TabletPeer --> TabletDisk["本地数据库与文件"]
```

## 阶段规划

1. 阶段 0 盘点环境、写明架构选型、协议草案、威胁模型和验收计划。
2. 阶段 1 实测原生交互、自动发现及 Windows ↔ Android 和 Android ↔ Android 双向链路。
3. 阶段 2 实现身份、配对、加密传输、访问撤销和重连。
4. 阶段 3 实现持久化中转栏、可信副本补齐、删除与过期，联测三个节点。
5. 阶段 4 和 5 完成 Windows 与 Android 正式客户端。
6. 阶段 6 完善交互、诊断、国际化与无障碍。
7. 阶段 7 执行稳定性、安全性与性能验收。
8. 阶段 8 生成正式安装包、校验值、兼容性矩阵和用户文档，验证安装、升级与卸载。

## 1.0 实施结果

保留两套原生应用，使用跨端协议和二维码样例保持互操作。Windows 的 ShelfSession 管理异步监听、发现和 1–4 台并行探测，DesktopPreferences 持久化交互策略。采用小面积 WPF 软件渲染降低图形工作集。原生 OLE 仅交出独立副本。

Android 使用 Java、Activity 和系统控件。ShelfApp 在进程内协调导入队列、网络和 UI 的生命周期。ShelfService 只在用户开启时以 connectedDevice 类型保持与外部设备的网络连接，依赖应用实际使用的 Wi-Fi 组播权限。详情见 [Android 前台服务类型](https://developer.android.com/develop/background-work/services/fgs/service-types) 和 [系统超时](https://developer.android.com/develop/background-work/services/fgs/timeout)。没有常驻保活或定时唤醒。ExportProvider 仅接受不可预测的副本标识，系统通过只读 URI 临时授权。Android SQLite v2 在事务中新增本地固定和隐藏列。

维护时优先复跑双端二维码和三节点协议测试，更新 SDK 与自包含运行时安全补丁。新增协议字段时保留针对旧数据的解析和迁移测试。
