# PRO2 手柄助手 / PRO2 Controller Assistant v4.5.4

[简体中文](#简体中文) · [English](#english)

## 简体中文

**无线 Pro2 收到第一份有效输入就开始转发，游戏控制不用等测速完成。** 从托盘退出旧版，运行 `PRO2ControllerAssistant-v4.5.4-win-x64.exe`。已有设置沿用。

- 首次连接、手动连接、断线重连和主机模式唤醒都走同一流程。每只手柄独立判断，不必等其他手柄完成测速。
- 助手在后台统计约 5 秒的真实输入。低于 60 Hz 也能操作，首页会提示优化。高速状态只按实测结果显示。
- 旧连接残留的数据不能触发新连接。助手会区分等待手柄输入、等待虚拟手柄就绪和后台测速。

蓝牙建链、Windows 识别虚拟手柄和游戏响应仍需要时间。若唤醒后仍有延迟，可在「设置」导出诊断，查看 `BLE_CONNECT_TIMING`、`BLE_INPUT` 和 `PRO2_WAKE_TIMING`。

适用于 Windows 10 2004 及以上和 Windows 11 x64。已通过离线回归，尚未实测实体手柄唤醒到游戏响应的总耗时。

## English

**Wireless Pro2 input starts on the first valid report. Rate checks run in the background.** Quit the old version from the tray and run `PRO2ControllerAssistant-v4.5.4-win-x64.exe`. Your settings carry over.

- This applies to first connections, manual connections, reconnects and waking from Console mode. Each controller can start independently.
- The app measures live input over about five seconds. You can play even below 60 Hz, with a tuning suggestion on the home screen. The high-rate indicator still requires measured results.
- Reports from a previous connection cannot activate a new one. The app distinguishes waiting for input, waiting for a virtual controller and measuring the rate.

Bluetooth setup, Windows device detection and the game itself still take time. For persistent delays, export diagnostics from Settings and look for `BLE_CONNECT_TIMING`, `BLE_INPUT` and `PRO2_WAKE_TIMING`.

For Windows 10 version 2004 or later and Windows 11 x64. Offline regression tests passed. End-to-end wake time with a physical controller and a running game remains unverified.
