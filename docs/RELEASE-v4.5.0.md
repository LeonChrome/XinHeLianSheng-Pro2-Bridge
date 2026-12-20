# PRO2 手柄助手 v4.5.0 · PRO2 Controller Assistant

[简体中文](#简体中文) · [English](#english)

## 简体中文

Windows 10 2004 及以上版本、Windows 11，x64。请从托盘退出旧版，再运行 `PRO2ControllerAssistant-v4.5.0-win-x64.exe`。

- **先找到手柄，再选用途。** 没有匹配记录时，助手先查 USB，再查蓝牙。只发现一只会预选，本机可勾选 1–4 只，分别设置输出模式。Pro2 广播先标为候选，连接时验证。已有配置可沿用。
- **更清楚的连接提示。** 本机游玩会检查 USBIP、地址和端口。有线共享冲突与权限不足分别提示。仅发现 Steam 正在运行时，只提示可能占用。等输入和虚拟输出都就绪后再打开 Steam。
- **转发前核对设备。** 每次转发一只手柄。USB 输入需一只兼容发射器，无线输入还要另一只可接收的系统蓝牙适配器。设备被拔出、忙碌或状态变化时，按提示刷新、重选再试。连接一代 Switch 请使用 USB 输入和 Pro1 输出。
- **左右摇杆分别调。** 在「键位映射」调整中心死区、反死区和响应曲线。修正持续轻推可能被当成中心的问题，按校准范围处理方向。保留旧死区设置，新增项默认反死区 0%、线性响应。

**社区致谢**　感谢 [W4014](https://github.com/W4014) 在[社区分支 v4.5.2-mod.6](https://github.com/W4014/XinHeLianSheng-Pro2-Bridge/releases/tag/pro2-v4.5.2-mod.6) 中探索左右摇杆独立调校。主线 v4.5.0 的反死区和响应曲线设计参考了这项工作。

本机游玩需要 USBIP。未找到时在「设置」选择已有的 `usbip.exe` 或主动启动安装器。蓝牙转发无需 USBIP。如需临时切换驱动，确认后会中断所选适配器上的连接。停止转发后会尝试恢复并核对结果。若未确认恢复，请查本轮备份中的 `driver.log`，核对实例后使用同目录的 `Restore-Bluetooth.cmd`。

本版进行了离线协议回放、本机回环和界面预览测试。尚未在真实多手柄、Steam 独占、不同蓝牙适配器及驱动切换环境下完成本版实测。实际输入频率取决于手柄与链路。

## English

For Windows 10 version 2004 or later and Windows 11, x64. Quit the previous app from the system tray before running `PRO2ControllerAssistant-v4.5.0-win-x64.exe`.

- **Find controllers first.** With no saved match, the app checks USB before Bluetooth. It preselects a single result. Choose one to four for local play and set each output separately. Pro2 advertisements remain candidates until the connection is verified. Saved setups still work.
- **Connection checks.** Local play checks USBIP, the address and ports. The app separates sharing conflicts from access errors. A running Steam process is only a possible cause. Open Steam after input and virtual output are both ready.
- **Relay checks.** Relay supports one controller. USB input needs one compatible transmitter. Wireless input also needs a separate Windows Bluetooth receiver. If an adapter disappears, is busy or changes state, refresh the list and confirm the device before retrying. Use USB input and Pro1 output for the original Switch.
- **Stick response.** Set each stick’s center deadzone, anti-deadzone and curve under **键位映射**. This fixes unintended recentering during a gentle sustained push and uses calibrated directional ranges. Existing deadzones carry over. New settings default to 0% anti-deadzone and linear response.

**Community credit**　Thanks to [W4014](https://github.com/W4014) for exploring independent stick tuning in the [v4.5.2-mod.6 community fork](https://github.com/W4014/XinHeLianSheng-Pro2-Bridge/releases/tag/pro2-v4.5.2-mod.6). That work inspired the anti-deadzone and response curve controls in v4.5.0.

Local play requires USBIP. In **设置**, select your existing `usbip.exe` or start the installer manually. Bluetooth relay works without USBIP. Confirming a temporary driver change disconnects other devices on that adapter. On stop, the app attempts to restore the driver and checks the result. If restoration is unconfirmed, review `driver.log`, verify the device instance and use `Restore-Bluetooth.cmd` from the same backup.

This build was tested with offline report replay, local loopback and UI previews. Physical multi-controller setups, Steam exclusive access, different Bluetooth adapters and driver switching still require hardware checks. Actual input rates depend on the controller and connection.

## SHA-256

使用下载目录中的清单核对文件。Compare the results with `SHA256SUMS.txt` in the release assets.

```powershell
Get-FileHash .\PRO2ControllerAssistant-v4.5.0-* -Algorithm SHA256
```
