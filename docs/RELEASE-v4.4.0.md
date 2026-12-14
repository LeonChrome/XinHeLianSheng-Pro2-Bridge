# PRO2 手柄助手 · PRO2 Controller Assistant v4.4.0 Ultra

[简体中文](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/blob/main/docs/RELEASE-v4.4.0.md#简体中文)　|　[English](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/blob/main/docs/RELEASE-v4.4.0.md#english)

**[下载 Windows x64 版 · Download for Windows x64](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/releases/download/pro2-v4.4.0/PRO2ControllerAssistant-v4.4.0-win-x64.exe)**　·　[源码与依赖 · Source & dependencies](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/releases/download/pro2-v4.4.0/PRO2ControllerAssistant-v4.4.0-source.zip)　·　[SHA-256](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/releases/download/pro2-v4.4.0/SHA256SUMS.txt)

用 Switch 2 Pro 或初代 Switch Pro 手柄玩 PC 游戏。新版可分别调节左右握把的震动，并为不同手柄模式保存预设。

Play PC games with your Switch 2 Pro or original Switch Pro Controller. This release lets you tune each grip independently and save presets for each output mode.

## 简体中文

**安装与升级**　支持 Windows 10 2004 及以上版本和 Windows 11 x64。下载上方 EXE 即可。升级前请从托盘退出旧版。已有预设会保留，新增参数默认不改变震动强度。

### HD 震动调校

在「震动」页展开「HD 震动调校」。左右握把各有四项设置，自动保存到当前输出模式的预设。

- 低频和高频力度可分别调到 0–200%。轻微震动难以察觉时，增加「弱震补偿」。打击感过重时，增加「强震柔化」。后两项默认为 0%。
- 选中已连接的手柄编号和对应输出模式，可分别测试左右握把的低频和高频。双侧扫频约 1.8 秒，可随时停止。
- 「重置调校」只重置八项高级参数。「左右复位」恢复握把强度。要保留原生 Pro2 震动数据，重置高级参数，并将总强度和左右强度都设为 100%。

本机 PS5 触觉音频转换与 Pro1 震动转换采用相同的对数音高编码。实际震感因游戏和手柄而异。Xbox 模式和蓝牙转发的 PS5 使用普通震动。

### 从 v4.0 升级还会看到

- 首页先选连接方式，再选手柄型号和使用设备。有线可选本机电脑或蓝牙转发。无线默认在本机使用，双适配器用户可展开「双蓝牙」。
- Pro2 无线的「主机模式」移到首页，闲置时间仍在设置里修改。启用后可能需要重新与 Switch 2 主机配对。
- 「键位映射」统一管理常规键、背键和 C 键。四种输出模式分别保存键位和震动预设。
- PS5 模式的 18 个常规按键可映射触控板点击、轻触、四向滑动或双向画圈。Pro2 模式可映射原生 GL、GR 和 C。
- 「输入测试」可以逐只检查手柄。

[使用说明](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/blob/main/README.md#简体中文) · [构建方法](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/blob/main/source/final-three-in-one/README.md) · [许可与依赖](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/blob/main/NOTICE.md)

![左右握把独立调校与试震 · Independent grip controls and rumble tests](https://raw.githubusercontent.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/pro2-v4.4.0/docs/images/v4.4-hd-rumble.png)

## English

**Install or upgrade.** Download the [Windows x64 EXE](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/releases/download/pro2-v4.4.0/PRO2ControllerAssistant-v4.4.0-win-x64.exe) for 64-bit Windows 10 version 2004 or later, or Windows 11. Quit the previous version from the system tray before upgrading. Your existing presets carry over. The new controls start at neutral settings.

### HD rumble tuning

Open **震动** (Rumble) and expand **HD 震动调校** (HD rumble tuning). The app saves four settings per grip to the current output mode's preset.

- Adjust low- and high-frequency strength independently from 0 to 200%. Raise **弱震补偿** to bring out subtle effects or **强震柔化** to soften heavy impacts. Both start at 0%.
- Select the connected controller and its output mode. Test each grip at low or high frequency, or run a 1.8-second sweep on both grips. You can stop at any time.
- **重置调校** resets only the eight advanced settings. **左右复位** resets grip strength. To pass native Pro2 rumble data through unchanged, reset the advanced settings and set the master and both grips to 100%.

Local PS5 haptic audio conversion now uses the same logarithmic pitch encoding as Pro1 rumble conversion. The effect varies by game and controller. Xbox mode and PS5 over Bluetooth relay use standard rumble.

### Also new since v4.0

- Choose the connection, controller model and destination in order. USB lets you play on this PC or relay via Bluetooth. Wireless defaults to local play. Expand **双蓝牙** if you use two adapters.
- **主机模式** (Console mode) for wireless Pro2 is on the home screen. Set the idle timeout in Settings. You may need to pair the controller with your Switch 2 again after enabling it.
- **键位映射** (Button mapping) now brings standard buttons, back buttons and C together. Each of the four output modes keeps its own mapping and rumble presets.
- In PS5 mode, any of 18 standard buttons can trigger a touchpad click, tap, swipe in four directions or circle in either direction. Pro2 mode also supports native GL, GR and C assignments.
- **输入测试** (Input test) lets you check each controller separately.

[Getting started](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/blob/main/README.md#english) · [Build from source](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/blob/main/source/final-three-in-one/README.en.md) · [Licenses and dependencies](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/blob/main/NOTICE.md#english)

完整构建仅供个人非商业使用。 · The full build is for personal, non-commercial use only.
