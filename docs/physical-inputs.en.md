# Connecting Pro1 and Pro2 controllers and reading NFC tags

[简体中文](physical-inputs.md) · English

Use a Nintendo Switch 2 Pro Controller (Pro2) or an original Switch Pro Controller (Pro1) with Windows. For local play, you can connect up to four controllers. Each slot has its own physical input and can appear to games as a Pro2, Pro1, Xbox or PS5 controller. Xbox mode does not send gyro data.

## Connect a controller

With no saved controller, the app checks USB, connected Pro1 Bluetooth HID devices and then nearby Pro2 advertisements. Select one to four results for local play. Bluetooth candidates are verified when you connect. Use **查找手柄** to rescan or choose **手动设置** for manual setup. A running Steam process alone does not prove that it holds the USB interface.

On the home screen, choose the connection type, controller model and **本机电脑** (This PC). For more than one controller, open **多手柄…** (Multiple controllers) and choose a device, connection type and output mode for each slot. **NFC 读卡…** (Read NFC) works with a controller you've already connected.

| Input | How to connect |
| --- | --- |
| Pro2 over Bluetooth | Hold the pairing button until the player LEDs start cycling, then connect in the app. This uses Bluetooth Low Energy (BLE). You can skip Windows pairing. |
| Pro1 over Bluetooth | Pair **Pro Controller** in Windows first. The app uses classic Bluetooth HID. |
| Pro1 over USB | Use a data cable. The app performs the USB handshake, reads factory calibration and enables full input and gyro reports. |
| Pro2 over USB | Use a data cable and connect in the app before opening Steam. The app initializes the vendor interface, reads HID report `05` and sends rumble via report `02`. |

The Pro2 USB vendor interface needs an existing WinUSB binding. Local play leaves the HID, composite USB and Bluetooth drivers in place. If Windows reports access denied, fully exit Steam and other controller tools and try again before reinstalling any drivers. Steam can hold the interface open. Since v3.0.1 the app checks both the singular and plural Windows interface GUID entries and skips an optional NFC initialization step that some firmware does not acknowledge.

Windows may also expose a physical Pro1 to games. Select the virtual controller in Steam or in the game to avoid duplicate input. A physical Pro1 lacks the Pro2 back buttons and C button. On a physical Pro2, you can map these buttons in all four output modes.

**Reconnecting** — The app remembers the device ID and connection type for each slot. Choosing a different input takes effect when you click Connect. If the saved device is missing, the app asks you to choose another one. Pausing a slot prevents USB monitoring from immediately reconnecting it.

## Calibrate sticks and gyro

Open **设置 → 手柄校准** (Settings → Controller calibration) and choose the slot.

1. Select **摇杆零位校准** (Center) and leave the sticks untouched for two seconds.
2. Select **摇杆行程校准** (Range) and move the sticks around their outer edges for eight seconds.
3. Select **陀螺仪校准** (Gyro) and leave the controller still for three seconds.

The panel shows the result and any errors. The app saves stick calibration on the PC using the Windows device ID and reloads it on reconnect. If moving to another USB port changes the ID, calibrate again. A failed sample or save leaves the previous settings intact. The app reads factory calibration without writing to controller flash.

## Input rate and diagnostics

Pro2 targets about 250 Hz over USB and 133 Hz over BLE. Actual rates depend on the device and connection. Pro1 runs at its native report rate. Three IMU samples in a report, acknowledgments, NFC replies and repeated virtual output frames do not increase the button report count.

Logs track input and other reports separately, along with changes to the device clock, identical raw packets, median (P50), P95 and maximum gaps, dropped queue entries and rumble write errors. Check multiple windows when assessing stability.

## Rumble

Open **震动 → HD 震动调校** (Rumble → HD tuning). Adjust low and high tones, boost weak effects or soften strong ones independently for each grip. Choose the connected slot and matching output mode to test a grip or run a sweep on both. Each output mode saves its own presets.

To preserve native rumble data, set master and both grip levels to 100% and select **重置调校** (Reset tuning). Pro1 output to a physical Pro1 then preserves the native eight-byte HD rumble signal. Pro2 output to a physical Pro2 preserves both actuator blocks.

Converting between generations can change the feel because the two models encode amplitude and pitch differently. Local PS5 mode can convert haptic audio when the game provides it. Xbox mode and Bluetooth forwarding in PS5 mode use conventional rumble. The logs record queue drops and write errors.

## Read an amiibo or NTAG215 tag

Open **NFC 读卡…**, select the connected slot and hold the tag steady over the controller's NFC area. On Pro2, this is near the top center. The app reads tags only. It does not write tags or firmware, provide amiibo keys or authenticate tags.

| Input | NFC support |
| --- | --- |
| Pro2 BLE | Read an NTAG215 tag, including amiibo. FD2 input continues. The app pauses rumble, battery queries and auto-sleep on that controller until reading finishes. |
| Pro2 USB | Read a physical tag. Repeated 540-byte reads and recovery to about 250 Hz were recorded on one setup. |
| Pro1 classic Bluetooth | Experimental read support. Game input and rumble pause on the selected slot while other slots continue running. |
| Pro1 USB | No physical tag reading. Use an existing tag file for Pro1 Bluetooth forwarding. |

The default Pro2 export is a 540-byte `.bin` file. You can include the 32-byte signature field for a 572-byte file. The app verifies the temporary and final files in the background and logs the SHA-256 hash. A failure to save the information file is reported separately. Full 2 KB tag reads and writing are unsupported.

Saving a file does not send it to a local game. Import it in an emulator that accepts the format, or use Pro1 Bluetooth forwarding for read-only tag responses. Acceptance depends on the receiving game.

### If reading fails

Keep the same tag in place during recovery. On a confirmed NFC error or rejected read command, Pro2 BLE can stop scanning, wait briefly and identify the tag again up to twice on the same connection. A changed UID stops the operation. The meanings of `07/3D` and `07/3E` remain uncertain. Neither status alone establishes a controller, tag or adapter fault.

If a reply times out, reconnect before reading again. Late chunks have no transaction ID, so the app cannot safely match them to a new read. A timeout, cancellation, malformed chunk or failed content check ends the attempt. On cancellation or failure the app tries to stop scanning.

### Protocol and log details

- **Pro1 Bluetooth** activates the MCU, waits for NFC readiness, detects the tag and reads 135 NTAG215 pages. It checks the length, UID and block check characters (BCC), then offers a 540-byte export and read details. It attempts to suspend the MCU and restore report mode `30` after reading, including when no tag is found.
- **Pro2 BLE** follows the public PicoSwitch2 v2.6.0 sequence, reusing the primary acknowledgment channel. A normal connection adds no NFC commands or subscriptions. Starting a read leaves the negotiated connection parameters and the 133 Hz descriptor unchanged. A failed read of an auxiliary CCCD does not block the first NFC command.
- **Data checks** use the declared length of each chunk, excluding trailing bytes. The 600-byte buffer contains 540 bytes of tag data. The app checks padding, bounds, end flags, UID, BCC and capacity. It recognizes amiibo page 3 (`F1 10 FF EE`), standard NDEF (`E1 10 3E 00`) and the read-only variant. A truncated or inconsistent read cannot be exported.
- **Recovery** starts with the zero-UID read descriptor observed on the console. The app checks for the same UID repeatedly before reading and can try a UID-bound descriptor during recovery. It allows up to four seconds for the busy state and two seconds for a read command.
- **Diagnostics** use `PRO2_NFC`, `PRO2_NFC_COMMAND`, `PRO2_NFC_RATE` and `PRO2_NFC_RESULT` for progress, API write status, reply headers, tag state, cleanup and FD2/parsed rates before, during and after scanning. `PRO2_NFC_VALIDATE` reports UID comparisons, BCC0, BCC1, page format and tag type without logging the UID, signature or tag contents. NFC replies do not count toward input rate.

## Test coverage

Offline replays exercise the production parser and virtual input and rumble loops. They cover the three HID input paths, all four output modes, ForceUSB without an acknowledgment, duplicate ownership, cancellation, cleanup, source changes and recovery after NFC success, timeout or cancellation.

Two measurements from individual hardware tests illustrate what has been observed.

- **Pro2 USB, v3.0.1** — About 30 seconds at 249.99 Hz. P50 was 4.00 ms, P95 was 4.02 ms, with no parse failures.
- **Pro2 BLE, v3.2.12, firmware 1.1.5, November 16, 2026** — One physical amiibo read succeeded with `console_zero_uid`. The app received the 600-byte buffer, validated 540 bytes of data, UID/BCC and the amiibo page format, and confirmed that scanning stopped. FD2 measured 132.83, 133.03 and 132.33 Hz before, during and after reading. The same log includes earlier failures.

These results do not establish a success rate across tags and PCs. Further hardware checks include Pro1 tag reads, receiver compatibility, emulator imports, extended gameplay in each mode, rumble under load and recovery after unplugging.

The app uses its existing C# input and VIIPER output paths. Protocol references include the [SDL Pro1 driver](https://github.com/libsdl-org/SDL/blob/main/src/joystick/hidapi/SDL_hidapi_switch.c), [SDL Pro2 driver](https://github.com/libsdl-org/SDL/blob/main/src/joystick/hidapi/SDL_hidapi_switch2.c), [Nintendo Switch protocol research](https://github.com/dekuNukem/Nintendo_Switch_Reverse_Engineering) and [Switch 2 protocol research](https://github.com/ndeadly/switch2_controller_research).
