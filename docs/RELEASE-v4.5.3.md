# PRO2 手柄助手 / PRO2 Controller Assistant v4.5.3

[简体中文](#简体中文) · [English](#english)

## 简体中文

**缩短主机模式下从手柄唤醒到游戏能用的等待。** 从托盘退出旧版，打开 `PRO2ControllerAssistant-v4.5.3-win-x64.exe`。已有设置沿用，无需调整休眠时间。

- 已保存的无线 Pro2 发出唤醒广播后，助手会核对设备并等待真实输入。原来两轮测速合计约 3 秒，现在先检查约 450 毫秒。输入和解析均达到 60 Hz、间隔正常且其他手柄未受影响时，立即放行游戏输入。
- 接下来约 5 秒在后台确认速率。输入不稳定时仍走常规检测。首次配对和高速判定标准保持不变。
- 助手重启后如需重建虚拟手柄，确认本地虚拟总线为空时可跳过 900 毫秒等待。检测不确定或发现残留时保留原清理流程。

450 毫秒只包括收到首帧后的快速检查。蓝牙建链、Windows 识别虚拟设备和游戏响应还需要时间。若仍有延迟，可在「设置」导出诊断，查看 `PRO2_WAKE_INPUT` 和 `PRO2_WAKE_TIMING`。

适用于 Windows 10 2004 及以上和 Windows 11 x64。已通过离线回归测试，未实测实体手柄唤醒到游戏响应的总耗时。

## English

**Less waiting after waking a wireless Pro2 in Console mode.** Quit the old version from the tray and open `PRO2ControllerAssistant-v4.5.3-win-x64.exe`. Your settings carry over. No sleep timer changes are needed.

- When a saved controller advertises that it is awake, the app checks its identity and waits for live input. A roughly 450 ms check replaces two initial checks totaling about 3 seconds when both incoming and parsed reports reach 60 Hz, timing is consistent, and other controllers remain healthy.
- Input can resume while the app checks the rate in the background for about 5 seconds. Unstable input falls back to the usual checks. Initial pairing and the high-rate threshold are unchanged.
- When rebuilding a virtual controller after an app restart, the app skips a 900 ms wait if it confirms that the local virtual bus list is empty. Existing cleanup safeguards still apply when devices remain or detection is inconclusive.

The 450 ms check starts after the first live report. Bluetooth connection, Windows device detection and the game's response take additional time. If a delay persists, export diagnostics from Settings and look for `PRO2_WAKE_INPUT` and `PRO2_WAKE_TIMING`.

For Windows 10 version 2004 or later and Windows 11 x64. Offline regression tests passed. End-to-end wake time with a physical controller and a running game remains unverified.
