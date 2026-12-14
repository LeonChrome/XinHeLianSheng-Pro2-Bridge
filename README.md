# PRO2 手柄助手 · PRO2 Controller Assistant

[简体中文](#简体中文)　|　[English](#english)　·　[v4.4.0 Ultra 更新说明 · Release notes](docs/RELEASE-v4.4.0.md)

在 Windows 上用 Switch 2 Pro 或初代 Switch Pro 手柄玩 Steam 和其他 PC 游戏。游戏只支持 Xbox 或 PS5 手柄？在助手里切换模式，继续用你熟悉的手柄。

Use your Switch 2 Pro or original Switch Pro Controller on Windows. Play on Steam, or switch to Xbox or PS5 mode for games that expect those controllers.

**[下载 v4.4.0 · Download for Windows x64](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/releases/download/pro2-v4.4.0/PRO2ControllerAssistant-v4.4.0-win-x64.exe)**　·　[源码与依赖 · Source & dependencies](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/releases/download/pro2-v4.4.0/PRO2ControllerAssistant-v4.4.0-source.zip)　·　[SHA-256](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/releases/download/pro2-v4.4.0/SHA256SUMS.txt)

![首页依次选择连接方式、手柄和使用设备 · Choose a connection, controller and destination](docs/images/v4.4-home.png)

## 简体中文

支持 Windows 10 2004 及以上版本和 Windows 11，均需 x64。EXE 已包含 .NET。升级时先从托盘退出旧版。首次使用本机模式时，按提示安装 USBIP 驱动。

### 在电脑上玩

1. **连接手柄**　先选 USB 有线或蓝牙，再选 Pro2 或 Pro1。有线请使用数据线。无线 Pro2 按住配对键，等指示灯滚动后在助手连接。无线 Pro1 先在 Windows 中配对。
2. **选择模式**　选「本机电脑」，再选游戏需要的手柄身份并连接。Pro2 有线连接成功后再打开 Steam。
3. **检查输入**　点「输入测试」查看按键、摇杆和体感。「多手柄」最多连接四只手柄，每只可单独选择模式。

| 输出模式 | 适合的场景 |
| --- | --- |
| Steam / Pro2 | 在 Steam 中使用原生 Pro2 布局和体感 |
| Pro1 | 兼容初代 Switch Pro 手柄的游戏和模拟器 |
| Xbox | 使用 Xbox 键位和双马达震动的 PC 游戏，不含体感 |
| PS5 | 支持 DualSense 的游戏，可映射触控板手势。触觉效果取决于游戏提供的反馈 |

### 调整手感

- **震动**　展开「HD 震动调校」，分别调整左右握把的低频、高频、弱震补偿和强震柔化。选手柄编号可试震或扫频。想保留原生 Pro2 震动数据，把总强度与两侧强度都设为 100%，再点「重置调校」。[查看调校界面](docs/images/v4.4-hd-rumble.png)
- **键位映射**　默认按位置对应。实体 B 在下方，对应 Xbox A 或 PS5 ×。可调整常规键、背键和 C 键，PS5 模式还支持触控板点击、轻触、滑动和画圈。四种模式分别保存震动和键位预设，可另存、重命名和切换。

### 转发给一代 Switch

用 USB 数据线把手柄接到电脑，选「蓝牙转发」和 Pro1，保留「一代 Switch 模式」。选择发射器后点「连接并转发」。在 Switch 上打开「手柄 → 更改握法／顺序」，用接电脑的手柄按 L＋R，再按 A。

- 准备发射器会暂时断开该适配器原有的蓝牙连接。USB 输入需要一只兼容的发射器。无线输入需要两只适配器，可在首页展开「双蓝牙」。一次转发一只手柄。其他接收设备还可尝试 Xbox 或 PS5 模式。
- Pro2 有线转发时可在游戏提示扫描时贴上实体 amiibo。Pro1 有线请载入已有的 540 或 572 字节 NTAG215 文件。转发仅支持读取。适配器兼容性和游戏支持情况见[转发与驱动恢复指南](source/final-three-in-one/experiments/windows-wireless-pro1/INTEGRATED.md)。

**窗口与托盘**　最小化保留任务栏入口，点关闭收起到托盘。开启登录自启后，助手直接进入托盘。要完全退出，请右键托盘图标选择「退出」。

[输入与 NFC](docs/physical-inputs.md) · [源码构建](source/final-three-in-one/README.md) · [反馈问题](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/issues) · [历史版本](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/releases) · [致谢](ACKNOWLEDGEMENTS.md)

项目自有代码采用 Apache-2.0。含 BTstack 和 btkeyLib 的完整构建限个人非商业用途。第三方组件各自保留原许可。[许可与依赖](NOTICE.md)

---

## English

**[Download v4.4.0 Ultra for Windows x64](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/releases/download/pro2-v4.4.0/PRO2ControllerAssistant-v4.4.0-win-x64.exe)** · [What's new](docs/RELEASE-v4.4.0.md#english) · [简体中文](#简体中文)

Requires 64-bit Windows 10 version 2004 or later, or Windows 11. The EXE includes .NET. If you're upgrading, quit the previous version from the system tray first. Install the USBIP driver when prompted for local play.

The app uses Chinese labels. The steps below include the exact labels to look for. **Pro2** means the Nintendo Switch 2 Pro Controller. **Pro1** means the original Nintendo Switch Pro Controller.

### Play on your PC

1. **Connect your controller.** Select USB (USB 有线) or Bluetooth (蓝牙), then Pro2 or Pro1. For USB, use a data cable. For wireless Pro2, hold the pairing button until the lights start cycling, then connect in the app. For wireless Pro1, pair in Windows first.
2. **Choose how the game sees your controller.** Select **本机电脑** (This PC), choose an output mode below, then connect. When using Pro2 over USB, open Steam after the app connects.
3. **Check your inputs.** Open **输入测试** to check buttons, sticks and motion. Use **多手柄** to connect up to four controllers, each with its own output mode.

| Output mode | When to use it |
| --- | --- |
| Steam / Pro2 | Use the Pro2 layout and motion controls in Steam |
| Pro1 | Play games or use emulators that support the original Switch Pro Controller |
| Xbox | Use Xbox controls and dual-motor rumble in PC games. This mode has no gyro input |
| PS5 | Play games with DualSense support and map touchpad gestures. Haptics depend on the feedback the game sends |

### Tune rumble and buttons

- **Rumble (震动).** Open **HD 震动调校** to adjust low and high frequencies, boost subtle effects or soften heavy impacts for each grip. Select a controller to test either grip or run a sweep. To preserve native Pro2 rumble data, set the master and both grips to 100% and select **重置调校** (Reset tuning). [See the controls](docs/images/v4.4-hd-rumble.png)
- **Button mapping (键位映射).** Buttons follow their physical positions by default. The bottom button, B, maps to Xbox A or PS5 ×. Remap standard buttons, back buttons and C. PS5 mode also supports touchpad clicks, taps, swipes and circles. Each output mode remembers its own rumble and button presets. You can save copies, rename them and switch between them.

### Play on an original Nintendo Switch

Connect the controller to your PC by USB. Choose **蓝牙转发** (Bluetooth relay) and **Pro1**. Leave **一代 Switch 模式** enabled. Select a Bluetooth adapter and click **连接并转发** (Connect and relay). On the Switch, open **Controllers → Change Grip/Order**. On the controller connected to your PC, press L + R together, then A.

- Preparing the selected adapter temporarily disconnects its other Bluetooth devices. USB input needs one compatible transmitter. Wireless input needs two adapters. Expand **双蓝牙** for that option. Relay supports one controller at a time. For other receiving devices, you can also try Xbox or PS5 relay mode.
- With Pro2 over USB, place your amiibo on the NFC reader when the game asks. With Pro1 over USB, load an existing 540- or 572-byte NTAG215 file. Relay supports reading only. See the [relay and driver recovery guide](source/final-three-in-one/experiments/windows-wireless-pro1/INTEGRATED.en.md) for compatibility details.

**Window and system tray.** Minimize to keep the app on the taskbar. Close the window to keep it running in the system tray. If you enable launch at sign-in, it starts in the tray. To quit, right-click the tray icon and select **退出**.

[Inputs and NFC](docs/physical-inputs.en.md) · [Build from source](source/final-three-in-one/README.en.md) · [Report an issue](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/issues) · [All releases](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/releases) · [Credits](ACKNOWLEDGEMENTS.md#english)

The project's own code uses Apache-2.0. The full build includes BTstack and btkeyLib and is for personal, non-commercial use only. Third-party components retain their own licenses. [Licenses and dependencies](NOTICE.md#english)
