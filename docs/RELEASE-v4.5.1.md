# PRO2 手柄助手 / PRO2 Controller Assistant v4.5.1

[简体中文](#简体中文) · [English](#english)

## 简体中文

本版重点修复 PS5 模式下按键仍然正常，震动却在游玩中消失的问题。

- **虚拟手柄重连**　恢复连接后继续接收游戏反馈，旧连接退出时不会清除新连接的震动回调。
- **USB 有线**　遇到临时写入失败或超时，助手会尝试停震并等待新指令，跳过已过期的效果。若设备已关闭，需要重新连接。
- **Pro2 蓝牙**　调整强度时，迟到的停止指令回执不会再打断新长震。PS5 和 Xbox 模式均适用。
- **PS5 普通震动与 HD 切换**　普通震动仍在持续，或游戏明确关闭 HD 时，触觉音频不会抢占。若游戏只把普通马达归零，助手会过滤 120 毫秒内的旧音频，再根据新触觉信号恢复 HD。扬声器声音不会触发震动。

**升级**　从系统托盘退出旧助手，再运行 `PRO2ControllerAssistant-v4.5.1-win-x64.exe`。支持 Windows 10 2004 及以上版本和 Windows 11 x64。原有设置保留。

**排查**　若仍然无震动，先在「震动 → HD 震动调校」点「双侧扫频」。反馈问题时请附上试震结果、游戏名、连接方式和 Steam Input 状态。可在「设置」导出诊断包，分享前检查设备标识等个人信息。

已完成模拟设备故障注入及本机回环测试。尚未在反馈者的游戏和实体手柄上复测。

## English

This update fixes cases where vibration stops in PS5 mode while buttons still work.

- **Virtual controller** — Feedback resumes when the connection recovers. A closing session can no longer remove the new session’s rumble and audio callbacks.
- **USB** — After a temporary write error or timeout, the assistant attempts to stop the motors and waits for fresh feedback. It skips stale effects. Reconnect if the device handle has closed.
- **Pro2 Bluetooth** — A late acknowledgement after a strength change no longer cancels a newer sustained effect in PS5 or Xbox mode.
- **PS5 rumble and HD haptics** — Active rumble and explicit game requests to disable audio haptics take priority. If the game only zeros the motors, fresh actuator audio can restore HD after a 120 ms guard interval. Speaker audio does not trigger vibration.

**Upgrade** — Quit the old assistant from the system tray and run `PRO2ControllerAssistant-v4.5.1-win-x64.exe`. Your settings carry over. Requires 64-bit Windows 10 version 2004 or later, or Windows 11.

**Troubleshooting** — In 震动 → HD 震动调校, select 双侧扫频 to test both grips. Include the result, game title, connection type and Steam Input setting when reporting an issue. Review exported diagnostics for device identifiers before sharing.

Tested with simulated device failures and local loopback connections. The original game and controller setup has yet to be verified.
