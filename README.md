# PRO2 手柄助手 · PRO2 Controller Assistant

[简体中文](#简体中文)　|　[English](#english)　·　[v4.6.0 更新说明 · Release notes](docs/RELEASE-v4.6.0.md)

在 Windows 上用 Switch 2 Pro 或初代 Switch Pro 手柄玩 Steam 和其他 PC 游戏。游戏只支持 Xbox 或 PS5 手柄？在助手里切换模式，继续用你熟悉的手柄。

Use your Switch 2 Pro or original Switch Pro Controller on Windows. Play on Steam, or switch to Xbox or PS5 mode for games that expect those controllers.

**[下载 v4.6.0 · Download for Windows x64](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/releases/download/pro2-v4.6.0/PRO2ControllerAssistant-v4.6.0-win-x64.exe)**　·　[源码与依赖 · Source & dependencies](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/releases/download/pro2-v4.6.0/PRO2ControllerAssistant-v4.6.0-source.zip)　·　[SHA-256](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/releases/download/pro2-v4.6.0/SHA256SUMS.txt)

![首次查找手柄 · 界面示例 / First-run discovery preview](docs/images/v4.5-discovery.png)

## 简体中文

**v4.6.0 精简优化版** 减少多手柄后台查询和休眠期间的内存占用。无线 Pro2 收到第一份有效输入就开始转发，测速继续在后台进行。升级后可在「设置 → 高级设置与诊断 → 清理旧版缓存」查看可释放空间。

支持 Windows 10 2004 及以上版本和 Windows 11，均需 x64。EXE 已包含 .NET。升级时先从托盘退出旧版。本机游玩需要 USBIP。若检查未通过，在「设置」选择已有的 `usbip.exe`，或点「修复 USBIP 驱动」并按提示操作。

### 在电脑上玩

1. **准备手柄**　有线请接好数据线。无线 Pro2 按住配对键直到灯滚动。无线 Pro1 请先在 Windows 中配对。
2. **勾选手柄**　首次没有匹配记录时，助手依次查找 USB 和蓝牙。只发现一只会预选，多只可勾选 1–4 只。Pro2 蓝牙候选在连接时验证。漏掉了某只？唤醒后点「重新扫描」。已有配置可从首页点「查找手柄」。
3. **选择本机电脑并连接**　按游戏选择输出模式，多只手柄可分别设置。等输入与虚拟输出都就绪后再打开 Steam。用「输入测试」检查按键、摇杆和体感。

**重启后按键连接**　无线 Pro2 在首页开启「主机模式」，在设置勾选「登录 Windows 时启动到托盘」和「启动后自动进入上次使用的模式」。首次连接后让手柄自动休眠一次，完成本机唤醒登记。以后登录 Windows，看到「等待唤醒」时按任意键即可。登记可能占用 Switch 2 的配对记录，必要时请与主机重新配对。

有线连接提示共享冲突时，请正常退出可能占用手柄的程序再试。仅检测到 Steam 运行无法确定它占用了手柄。

| 输出模式 | 适合的场景 |
| --- | --- |
| Steam / Pro2 | 在 Steam 中使用原生 Pro2 布局和体感 |
| Pro1 | 兼容初代 Switch Pro 手柄的游戏和模拟器 |
| Xbox | 使用 Xbox 键位和双马达震动的 PC 游戏，不含体感 |
| PS5 | 支持 DualSense 的游戏，可映射触控板手势。触觉效果取决于游戏提供的反馈 |

### 调整手感

- **摇杆**　在「键位映射」分开调左右摇杆。中心漂移时略增死区，轻推无反应时先减小死区，再少量增加反死区。可选线性、精准或灵敏响应，保存后生效。
- **震动**　展开「HD 震动调校」，分别调整左右握把的低频、高频、弱震补偿和强震柔化。选手柄编号可试震或扫频。想保留原生 Pro2 震动数据，把总强度与两侧强度都设为 100%，再点「重置调校」。[查看调校界面](docs/images/v4.4-hd-rumble.png)
- **键位映射**　默认按位置对应。实体 B 在下方，对应 Xbox A 或 PS5 ×。可调整常规键、背键和 C 键，PS5 模式还支持触控板点击、轻触、滑动和画圈。四种模式分别保存震动和键位预设，可另存、重命名和切换。

感谢 [W4014](https://github.com/W4014) 在[社区分支 v4.5.2-mod.6](https://github.com/W4014/XinHeLianSheng-Pro2-Bridge/releases/tag/pro2-v4.5.2-mod.6) 中探索左右摇杆独立调校。主线 v4.5.0 的反死区和响应曲线设计参考了这项工作。

### 转发给一代 Switch

用 USB 数据线把手柄接到电脑，选「蓝牙转发」和 Pro1，保留「一代 Switch 模式」。选择发射器后点「连接并转发」。在 Switch 上打开「手柄 → 更改握法／顺序」，用接电脑的手柄按 L＋R，再按 A。

- 若需临时切换驱动，确认前请核对发射器。切换会中断这只适配器原有的蓝牙连接，停止转发时助手会尝试恢复并核对结果。USB 输入需要一只兼容的发射器。无线输入需要两只适配器，可在首页展开「双蓝牙」。一次转发一只手柄。其他接收设备还可尝试 Xbox 或 PS5 模式。
- Pro2 有线转发时可在游戏提示扫描时贴上实体 amiibo。Pro1 有线请载入已有的 540 或 572 字节 NTAG215 文件。转发仅支持读取。适配器兼容性和游戏支持情况见[转发与驱动恢复指南](source/final-three-in-one/experiments/windows-wireless-pro1/INTEGRATED.md)。

**窗口与托盘**　最小化保留任务栏入口，点关闭收起到托盘。开启登录自启后，助手直接进入托盘。要完全退出，请右键托盘图标选择「退出」。

[输入与 NFC](docs/physical-inputs.md) · [源码构建](source/final-three-in-one/README.md) · [反馈问题](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/issues) · [历史版本](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/releases) · [致谢](ACKNOWLEDGEMENTS.md)

项目自有代码采用 Apache-2.0。含 BTstack 和 btkeyLib 的完整构建限个人非商业用途。第三方组件各自保留原许可。[许可与依赖](NOTICE.md)

---

## English

**[Download v4.6.0 for Windows x64](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/releases/download/pro2-v4.6.0/PRO2ControllerAssistant-v4.6.0-win-x64.exe)** · [What's new](docs/RELEASE-v4.6.0.md#english) · [简体中文](#简体中文)

**v4.6.0** reduces repeated device checks and keeps memory use bounded during sleep. Wireless Pro2 input still starts with the first valid report while rate checks run in the background. To review old caches, open **设置 → 高级设置与诊断 → 清理旧版缓存** (Settings → Advanced settings and diagnostics → Clean old caches).

Requires 64-bit Windows 10 version 2004 or later, or Windows 11. The EXE includes .NET. If you're upgrading, quit the previous version from the system tray first. Local play requires USBIP. In **设置** (Settings), select an existing `usbip.exe` or choose **修复 USBIP 驱动** to start the installer.

The app uses Chinese labels. The steps below include the exact labels to look for. **Pro2** means the Nintendo Switch 2 Pro Controller. **Pro1** means the original Nintendo Switch Pro Controller.

### Play on your PC

1. **Prepare your controllers.** Connect a USB data cable, put Pro2 into pairing mode until its lights cycle, or pair Pro1 in Windows.
2. **Select controllers.** With no saved controller, the app checks USB first, then Bluetooth. It preselects a single result. Select one to four if several appear. Pro2 Bluetooth candidates are verified on connection. Wake a missing controller and click **重新扫描** (Rescan). Use **查找手柄** to scan again from the home screen.
3. **Select 本机电脑 (This PC) and connect.** Each controller can have its own output mode. Open Steam once both input and virtual output are ready. Check buttons, sticks and motion under **输入测试**.

**Reconnect after a restart.** For a wireless Pro2, turn on **主机模式** (Console mode) on the home screen. In Settings, enable **登录 Windows 时启动到托盘** (Launch at sign-in) and **启动后自动进入上次使用的模式** (Resume the last mode). Let the controller sleep automatically once to register this PC. After signing in, press any button when the app shows **等待唤醒**. Registration may replace a Switch 2 pairing. Pair with the console again if needed.

If Windows reports a USB sharing conflict, exit other controller tools and retry. Seeing Steam running does not establish which application holds the interface.

| Output mode | When to use it |
| --- | --- |
| Steam / Pro2 | Use the Pro2 layout and motion controls in Steam |
| Pro1 | Play games or use emulators that support the original Switch Pro Controller |
| Xbox | Use Xbox controls and dual-motor rumble in PC games. This mode has no gyro input |
| PS5 | Play games with DualSense support and map touchpad gestures. Haptics depend on the feedback the game sends |

### Tune sticks, rumble and buttons

- **Sticks.** In **键位映射**, adjust each stick separately. Increase the center deadzone slightly for drift. If small movements go unnoticed, reduce it before adding a little anti-deadzone. Choose Linear, Precision or Responsive and save.

- **Rumble (震动).** Open **HD 震动调校** to adjust low and high frequencies, boost subtle effects or soften heavy impacts for each grip. Select a controller to test either grip or run a sweep. To preserve native Pro2 rumble data, set the master and both grips to 100% and select **重置调校** (Reset tuning). [See the controls](docs/images/v4.4-hd-rumble.png)
- **Button mapping (键位映射).** Buttons follow their physical positions by default. The bottom button, B, maps to Xbox A or PS5 ×. Remap standard buttons, back buttons and C. PS5 mode also supports touchpad clicks, taps, swipes and circles. Each output mode remembers its own rumble and button presets. You can save copies, rename them and switch between them.

Thanks to [W4014](https://github.com/W4014) for exploring independent stick tuning in the [v4.5.2-mod.6 community fork](https://github.com/W4014/XinHeLianSheng-Pro2-Bridge/releases/tag/pro2-v4.5.2-mod.6). That work inspired the anti-deadzone and response curve controls in v4.5.0.

### Play on an original Nintendo Switch

Connect the controller to your PC by USB. Choose **蓝牙转发** (Bluetooth relay) and **Pro1**. Leave **一代 Switch 模式** enabled. Select a Bluetooth adapter and click **连接并转发** (Connect and relay). On the Switch, open **Controllers → Change Grip/Order**. On the controller connected to your PC, press L + R together, then A.

- Check the selected adapter before confirming a temporary driver change. Switching drivers disconnects its other Bluetooth devices. On stop, the app attempts to restore the driver and checks the result. USB input needs one compatible transmitter. Wireless input needs two adapters. Expand **双蓝牙** for that option. Relay supports one controller at a time. For other receiving devices, you can also try Xbox or PS5 relay mode.
- With Pro2 over USB, place your amiibo on the NFC reader when the game asks. With Pro1 over USB, load an existing 540- or 572-byte NTAG215 file. Relay supports reading only. See the [relay and driver recovery guide](source/final-three-in-one/experiments/windows-wireless-pro1/INTEGRATED.en.md) for compatibility details.

**Window and system tray.** Minimize to keep the app on the taskbar. Close the window to keep it running in the system tray. If you enable launch at sign-in, it starts in the tray. To quit, right-click the tray icon and select **退出**.

[Inputs and NFC](docs/physical-inputs.en.md) · [Build from source](source/final-three-in-one/README.en.md) · [Report an issue](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/issues) · [All releases](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/releases) · [Credits](ACKNOWLEDGEMENTS.md#english)

The project's own code uses Apache-2.0. The full build includes BTstack and btkeyLib and is for personal, non-commercial use only. Third-party components retain their own licenses. [Licenses and dependencies](NOTICE.md#english)
