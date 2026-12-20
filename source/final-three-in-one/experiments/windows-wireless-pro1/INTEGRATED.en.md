# PRO2 Controller Assistant 4.5.0 · Bluetooth relay

[简体中文](INTEGRATED.md) · [User guide](../../../../README.md#english)

## Connect to an original Nintendo Switch

1. Connect a Switch 2 Pro (Pro2) or Switch Pro (Pro1) controller to the PC with a USB data cable. Choose one USB controller in the scan results or select the matching input on the home screen, **蓝牙转发** (Bluetooth relay) and **Pro1** output.
2. Leave **一代 Switch 模式** (Original Switch mode) on. Select a Bluetooth adapter and start the relay with **连接并转发**. If prompted, authorize adapter preparation. This interrupts existing Bluetooth connections on that adapter. When you stop the relay, the app attempts to restore the previous driver and checks the result.
3. On the Switch, open **Controllers → Change Grip/Order**. Press **L + R** on the controller connected to your PC, then **A**. Pairing is saved for the selected adapter. Use the same one to reconnect.

The app opens only the selected USB device instance. If you have two identical adapters, compare their instance paths. The Realtek `0BDA:0852` has been tested. Other WinUSB Bluetooth HCI adapters may work if they support Classic Bluetooth and the commands the Switch requires. The list explains why an adapter needs preparation or cannot be used. In a test with the Actions `10D7:B012`, the adapter reported HCI command `0x1408` as unsupported after encryption started.

## Use an amiibo

With Pro2 connected over USB, start an amiibo scan in the game and hold the tag steady over the controller's NFC reader. To scan in advance, expand **外发设置、反馈与 NFC** on the home screen and select **读取实体 NFC** (Read physical tag). With Pro1 over USB, load an existing tag file.

In *The Legend of Zelda: Breath of the Wild*, enable the amiibo rune, select it and press **L**. See [Nintendo's instructions](https://www.nintendo.com/en-gb/Support/Nintendo-Switch/How-to-Use-amiibo-Figures-Legend-of-Zelda-Breath-of-the-Wild--1510347.html).

- **载入标签文件** (Load tag file) accepts a 540-byte NTAG215 snapshot or a 572-byte file with a 32-byte signature. The app checks length, the capacity marker and the UID check bytes.
- **移除标签** (Remove tag) clears the tag seen by the console. Relay supports reading only. Saving character data, registering a nickname or recording results requires a device that can write to the tag.
- The NFC panel shows when a tag is ready, when the console requests it and when the app sends the data blocks. Check the game screen to confirm the game accepted the tag.

## Other output modes

Local play offers Pro2, Pro1, Xbox and PS5 modes. Bluetooth relay sends one physical controller at a time.

| Relay mode | Name on the receiving device | Features |
| --- | --- | --- |
| Pro1 | `Pro Controller` | Original Switch support and read-only amiibo relay |
| Xbox | `Xbox Wireless Controller` | Dual-motor rumble and Guide |
| PS5 | `Wireless Controller` | Gyro, mapped touchpad gestures and standard rumble |

PS5 relay does not support Bluetooth haptic audio, adaptive triggers or console authentication. Only Pro1 relay supports amiibo.

## Logs and driver recovery

USB input needs one compatible transmitter. Wireless input also needs a separate Windows-managed Bluetooth receiver for that controller. Multiple interfaces on one adapter count as one. If Windows does not report a capability, the connection still needs verification.

- If the adapter disappears, is busy or changes state, stop any relay using it, reconnect it, refresh the list and check the instance before retrying.
- If a driver switch is required, make sure you can control the PC without that adapter. Cancel to leave the driver alone. If restoration is unconfirmed, review `driver.log` in the current backup and check Device Manager before retrying.

Open the session logs from **外发设置、反馈与 NFC** or go to `%LOCALAPPDATA%\PRO2WirelessReceiverControlBoard\wireless_relay_logs\<timestamp>\`.

If Windows does not restore the adapter automatically, find the matching session under `%LOCALAPPDATA%\PRO2WirelessReceiverControlBoard\radio\<timestamp>\` and run its `Restore-Bluetooth.cmd`.

The v4.5.0 EXE includes the relay components. The runtime bundle includes the licenses for BTstack, btkeyLib and other dependencies. Builds containing BTstack are for personal, non-commercial use only. [Licenses and third-party components](../../../../NOTICE.md#english)
