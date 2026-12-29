# PRO2 手柄助手 / PRO2 Controller Assistant v4.5.2

[简体中文](#简体中文) · [English](#english)

## 简体中文

**修复主机模式重启后无法按键重连的问题。** 旧版启动后约 5 分钟没找到手柄就会停止搜索。现在助手会继续等待已保存的无线 Pro2，按键时再尝试连接。每只手柄独立等待，电脑从睡眠恢复、取消手动扫描或完成蓝牙恢复后也会重新监听。

1. 从托盘退出旧版，运行 `PRO2ControllerAssistant-v4.5.2-win-x64.exe`。原有设置沿用。
2. 选择无线 Pro2 和本机电脑，开启「主机模式」。若希望登录 Windows 后自动等待，请在设置中勾选「登录 Windows 时启动到托盘」和「启动后自动进入上次使用的模式」。
3. 已在这台电脑自动休眠过的手柄，看到「等待唤醒」时先按任意键。首次使用请先连接，让手柄自动休眠一次，完成唤醒登记。

启动监听不会改写配对记录。首次休眠登记可能占用 Switch 2 的配对记录，若主机无法连接，请重新与主机配对。换过蓝牙适配器或按键没有广播时，可按住配对键直到灯滚动，再连接。

适用于 Windows 10 2004 及以上和 Windows 11 x64。已通过离线回归、模拟重启和待机恢复测试。尚未用实体手柄做 Windows 冷启动验收。

## English

**Console mode now keeps listening for saved wireless Pro2 controllers after a restart.** Previously, startup discovery stopped after about five minutes. Each saved controller now has its own listener. Listening also resumes after Windows wakes, you cancel a manual scan, or Bluetooth recovery succeeds.

1. Quit the previous version from the system tray and run `PRO2ControllerAssistant-v4.5.2-win-x64.exe`. Your settings carry over.
2. Select a wireless Pro2 for local play and turn on **主机模式** (Console mode). For automatic listening after sign-in, enable **登录 Windows 时启动到托盘** (Launch at sign-in) and **启动后自动进入上次使用的模式** (Resume the last mode) in Settings.
3. If the controller has already slept automatically on this PC, press any button when you see **等待唤醒** (Waiting for wake). For first use, connect and let the controller sleep automatically once to register this PC.

Listening at startup leaves pairing records untouched. Initial wake registration may replace a Switch 2 pairing. Pair with the console again if needed. If you changed Bluetooth adapters or a button press produces no signal, hold the pairing button until the lights cycle and reconnect.

Requires 64-bit Windows 10 version 2004 or later, or Windows 11. Offline regression tests included simulated restarts and standby recovery. A Windows cold boot with a physical controller still needs verification.
