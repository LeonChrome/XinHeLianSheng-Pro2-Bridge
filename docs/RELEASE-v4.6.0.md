# PRO2 手柄助手 / PRO2 Controller Assistant v4.6.0

[简体中文](#简体中文) · [English](#english)

## 简体中文

**精简优化版。** 从托盘退出旧版，运行 `PRO2ControllerAssistant-v4.6.0-win-x64.exe`。保留原来的按键、震动、蓝牙和手柄配置，升级无需重新配对。

- **无线输入**　收到第一份有效输入就开始转发。保留 133 Hz 优化和后台实测速率，减少正常游玩时的体感调试开销。
- **休眠和多手柄**　长时间休眠不再持续积累循环统计。多只手柄共享短时 USBIP 端口和设备列表，故障恢复仍逐只核对。
- **安装与升级**　压缩内置 VIIPER，内容相同的版本共用一份校验过的缓存。保留 .NET、USBIP 离线安装器和蓝牙转发组件。
- **清理旧版**　停止游戏输出后，在「设置 → 高级设置与诊断 → 清理旧版缓存」查看预计释放空间。确认后只清理匹配已知版本的旧缓存和过期日志，跳过未识别、已改动或被占用的文件。保留手动导出、配对、设置和驱动恢复备份。
- **日志**　常规启动时自动整理会话日志，按 30 天和 128 MiB 预算保留。最近 24 小时、当前会话和使用中的文件受保护，实际占用可能暂时超出预算。

支持 Windows 10 2004 及以上和 Windows 11 x64。已做四路 7.5 ms 输入回放和模拟 24 小时休眠检查。回放只验证软件处理，实际蓝牙速率取决于电脑与无线环境。本版未做实体手柄长测。

## English

**A smaller build with less background work.** Quit the previous version from the tray and run `PRO2ControllerAssistant-v4.6.0-win-x64.exe`. Your controller, button, vibration and Bluetooth settings carry over. No new pairing is required for this update.

- **Wireless input** starts on the first valid report. The 133 Hz tuning option and background rate measurements remain available. Motion diagnostics now do less work during play.
- **Sleep and multiplayer** use bounded timing statistics and share recent USBIP port and device listings. Recovery checks each controller separately.
- **Upgrades** reuse a verified VIIPER cache when the bundled server is unchanged. The compressed EXE still includes .NET, the offline USBIP installer and the wireless relay.
- **Storage** is under **设置 → 高级设置与诊断 → 清理旧版缓存** (Settings → Advanced settings and diagnostics → Clean old caches). Stop game output to review the estimated size before confirming. Cleanup skips unknown, modified and busy packages. Settings, pairing data, manual exports and driver recovery backups are preserved.
- **Log retention** runs on normal startup with a 30-day limit and a 128 MiB budget for ordinary session logs. Files from the last 24 hours, the current session and busy files are protected, so total usage can exceed the budget.

For Windows 10 version 2004 or later and Windows 11 x64. Offline checks included four simulated input streams at 7.5 ms intervals and 24 hours of simulated sleep. Actual Bluetooth performance varies by computer and radio environment. This release has not had a long-duration physical controller test.
