# OmniPortal（全能性能与屏幕中枢）

一个**零 NuGet 依赖、零 WMI、零驱动、0 MB 显存占用**的 Windows 10/11 原生系统与游戏性能中枢。  
用 **1 个 ~4–10 MB 内存的原生单文件进程**，同时替代 **飞智空间站（165 MB RAM + 119 MB VRAM + 虚拟键盘驱动）** + **Twinkle Tray（117 MB 多屏调光）** + **Mem Reduct（内核深度内存清理）** + **双模式进程 EcoQoS 压制与电源切换门户**。

## 核心亮点

- **按需开启的 TUN 转发雷达（原生 `iphlpapi.dll`，替代 70 MB PowerShell 监控窗口）**
  - **默认关闭、零轮询开销**：底栏自带 `TUN 守护` 开关与 `TUN 雷达` 按钮，关闭时零线程零内存占用
  - 开启后每 `1s` 直调 `GetIpInterfaceEntry` 检测物理网卡 IPv4 转发是否被 `O+Connect` 等程序篡改为 `Enabled`，一旦捕获立即记录嫌疑进程现场日志（`tun_incidents/`）并秒级压回 `Disabled`（管理员模式下免弹窗）；弹窗关闭即释放全部 UI 内存
- **飞智 BS1 压风式散热底座原生 BLE 控制（替代飞智空间站）**
  - 基于 Windows 原生 WinRT BLE GATT（`0xFFF0` / `0xFFF2` / `0xFFF1`），**零额外驱动、零虚拟键盘**，自动扫描并记忆蓝牙地址
  - 支持 **停 / 1档 / 2档 / 3档 / 超频** 手动切换、**GPU 温度联动智能温控（1300~3000 RPM）**、**通电自启**开关、**灯效**开关与实时转速回读
  - *(注：BS1 蓝牙仅支持单客户端独占连接，使用前请退出飞智空间站)*
- **零 WMI 多显示器亮度与刷新率直控（原生替代 Twinkle Tray）**
  - **笔记本内置屏幕**：直连内核 `\\.\LCD`（`IOCTL_VIDEO_QUERY/SET_DISPLAY_BRIGHTNESS`，延迟 `< 0.2 ms`，不拉起 `WmiPrvSE.exe`）
  - **外接显示器**：直连 `dxva2.dll` DDC/CI 硬件总线（VCP `0x10`），配合**异步防抖合并写入队列**，拖拽亮度滑块保持 240 FPS 丝滑不卡 UI
  - **真实型号识别、刷新率与 HDR 独立开关**：直接解析注册表 EDID `0xFC` 描述符展示真实显示器型号（如 `TL160ADMP11-0`、`G72plus`），支持各屏幕独立一键切换刷新率（如 `60Hz / 120Hz / 144Hz / 240Hz`）与 **Windows HDR 独立开关**（直调 `DisplayConfigSetDeviceInfo`），以及**双屏同步调光**，悬停滚轮即可 `±5%` 微调亮度
  - **内置双屏色差对比校准器（按需加载，关闭零残留）**：一键在全部显示器上同步弹出 6 合 1 校准卡（纯白白点 / 灰阶阶梯 / 黑白电平 / 24 色标准色卡与肤色 / 冷暖白对比 / Gamma 2.2 条纹），内置单屏实时亮度滑块与 `1-6` 快捷键同步切卡，`Esc` 退出即刻释放全部内存
- **托盘左键快捷悬浮窗（G-Helper / Twinkle Tray 级直觉交互）**
  - **左键单击托盘图标**：在任务栏上方弹出 Per-Monitor V2 DPI 自适应的圆角快捷悬浮窗（多屏亮度滑块 + 刷新率切换 + 实时功耗/显存/内存 + 一键游戏模式/清内存），失焦自动销毁窗口回归 **0 MB 显存**
  - **中键单击托盘图标**：一键秒切「游戏模式 / 日常模式」
  - **右键托盘图标**：原生 Win32 菜单（打开主控制台 / 快捷悬浮窗 / 切换模式 / 清内存 / 彻底退出）
- **极致轻量遥测（1:1 对齐任务管理器，零子进程轮询）**
  - **GPU 遥测**：进程内直连 `nvml.dll` 读取显卡显存、实时功耗、温度与核心负载
  - **全机进程扫描**：单次 `NtQuerySystemInformation(5)` 读取 `WorkingSetPrivateSize`（偏移 `0x08`，与任务管理器「专用工作集」1:1 一致，彻底消除共享 DLL 重复统计）+ 内核 `D3DKMTQueryStatistics(Type=9)` 独立显存
  - **电源方案切换**：直连 `powrprof.dll` 秒切系统电源方案
- **双模式进程压制（游戏压制 + 日常压制）**
  - 左右穿梭框设计（支持搜索、右键/双击秒移、系统关键进程保护），施加 `BelowNormal` 优先级 + Windows 11 效率模式（`EcoQoS`）
  - 支持智能显卡功耗阈值（如 `> 35W` 持续 `10s`）自动进出游戏模式
- **内置 NT 内核级深度内存清理（原生替代 Mem Reduct）**
  - 直调 `NtSetSystemInformation`（清空系统文件缓存、进程工作集、修改页列表、普通及低优先级备用列表）
- **智能静默开机自启 & 5 套动态主题**
  - 支持 `--tray` 静默开机自启（管理员模式下自动注册最高权限计划任务，开机免 UAC 弹窗直入托盘）
  - 内置 **曜石深黑（Obsidian）**、**晨光浅白（Daylight）**、**极光深蓝（Nord）**、**赛博霓虹（Cyber）**、**暖沙护眼（Paper）** 5 套主题，联动 Windows 11 DWM 原生圆角与深浅标题栏

## 环境要求

- Windows 10 / Windows 11 (x64，推荐 Windows 11 以获得原生 DWM 圆角与完整 `EcoQoS` 支持)
- [.NET 8.0 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)

## 编译打包

```powershell
dotnet publish OmniPortal.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o ./publish
```

## 模块化目录结构

```text
OmniPortal/
├── Assets/
│   └── app.ico                          # 16~256px 多分辨率极光环闪电图标
├── Core/
│   ├── AppConfig.cs                     # JSON 配置持久化与互斥校验
│   ├── AutoStartService.cs              # 静默托盘开机自启（管理员免 UAC 计划任务 / HKCU Run）
│   ├── PortalEngine.cs                  # 心跳协调器与显卡功耗回差状态机
│   ├── Cooler/
│   │   └── Bs1CoolerService.cs          # 飞智 BS1 原生 WinRT BLE 控制（档位/智能温控/通电自启/灯效）
│   ├── Display/
│   │   ├── DisplayControlService.cs     # 零 WMI 内屏 \\.\LCD + 外屏 DDC/CI + EDID + 刷新率控制
│   │   └── HdrControlService.cs         # DisplayConfig 每屏独立 HDR 开关
│   ├── Memory/
│   │   └── NativeMemoryCleaner.cs       # NT 内核级深度内存清理（替代 Mem Reduct）
│   ├── Power/
│   │   └── PowerPlanService.cs          # powrprof.dll 原生电源方案枚举与切换
│   ├── Telemetry/
│   │   ├── NvmlMonitor.cs               # nvml.dll 显卡功耗/显存/温度遥测
│   │   └── ProcessScanner.cs            # WorkingSetPrivateSize + D3DKMT 进程显存扫描
│   └── Throttle/
│       └── ProcessThrottler.cs          # BelowNormal + Win11 EcoQoS 双模压制
├── UI/
│   ├── DisplayMonitorVm.cs              # 多显示器亮度与刷新率响应式视图模型
│   ├── NativeWindowHelper.cs            # Win11 DWM 主题边框 + Per-Monitor DPI 托盘悬浮窗定位
│   ├── ThemeManager.cs                  # 5 套深浅主题动态配色引擎
│   ├── Win32TrayIcon.cs                 # 纯 Win32 Shell_NotifyIconW 托盘宿主
│   ├── TrayFlyoutWindow.xaml / .cs      # 托盘左键快捷亮度与控制悬浮窗
│   └── MainWindow.xaml / .cs            # 完整双栏主控制台
└── App.xaml / App.xaml.cs               # SoftwareOnly 0 显存渲染、单实例 IPC 与生命周期管理
```

## License

[MIT](LICENSE)
