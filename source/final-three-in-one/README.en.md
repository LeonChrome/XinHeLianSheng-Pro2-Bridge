# PRO2 Controller Assistant 4.5.3 · Build guide

[简体中文](README.md) · [User guide](../../README.md#english) · [Release notes](../../docs/RELEASE-v4.5.3.md#english)

## Source layout

| Component | Directory under `source/final-three-in-one` |
| --- | --- |
| Windows app | `windows/v60_viiper_app` |
| Native Bluetooth relay | `experiments/windows-wireless-pro1/native` |
| Original Switch relay | `experiments/windows-wireless-pro1/upstream-comparison` |
| Modified VIIPER virtual device backend | `tools/viiper/haptic-src` |
| Offline tests | `tools/tests/pure_software_core_test` |

The original Switch relay uses its own pinned btkeyLib and BTstack sources. The Xbox, PS5 and other standard relay modes use the BlueKitchen revision listed below.

## Requirements

- Windows x64 and PowerShell 7.
- .NET SDK 8.0.420 or a later patch in the 8.0.4xx series, as specified in [global.json](../../global.json).
- **LLVM-MinGW x64** for the native relay. Use `clang`, `mingw32-make`, `llvm-strip` and `x86_64-w64-mingw32-windres` from the same toolchain. Add its `bin` directory to `PATH`. The release used llvm-mingw 20260922 UCRT x86_64. Clang from an MSVC installation alone lacks the MinGW headers and import libraries.
- To rebuild VIIPER, install the Go version specified in [go.mod](tools/viiper/haptic-src/go.mod).

Use a folder without spaces, such as `D:\pro2`, to avoid path issues in upstream Makefiles. **Run the commands below from the repository root or the root of the extracted source bundle.**

## 1. Prepare dependencies

The [v4.5.3 source and dependency bundle](https://github.com/LeonChrome/XinHeLianSheng-Pro2-Bridge/releases/download/pro2-v4.5.3/PRO2ControllerAssistant-v4.5.3-source.zip) includes the pinned build inputs, SHA-256 manifests, firmware and original licenses. If you downloaded that bundle, **skip to step 2**.

For a Git clone or GitHub’s automatic source ZIP, fetch the dependencies first.

```powershell
git clone --filter=blob:none https://github.com/bluekitchen/btstack.git third_party/btstack
git -C third_party/btstack checkout e38553977a25fb0b55b383c72c289be0975f422c

git clone --filter=blob:none https://github.com/mizuyoukanao/btstack.git third_party/btkey-btstack
git -C third_party/btkey-btstack checkout 4b49cb955d08dc80a82673083fc0463cbc0c2540

New-Item -ItemType Directory -Force third_party/realtek-firmware | Out-Null
Invoke-WebRequest https://gitlab.com/kernel-firmware/linux-firmware/-/raw/main/rtl_bt/rtl8852cu_fw.bin -OutFile third_party/realtek-firmware/rtl8852cu_fw
Invoke-WebRequest https://gitlab.com/kernel-firmware/linux-firmware/-/raw/main/LICENCE.rtlwifi_firmware.txt -OutFile third_party/realtek-firmware/LICENCE.rtlwifi_firmware.txt
```

The build script checks the firmware against SHA-256 `9B8B27741A914C1CECC1AB9837194236890522101A57BA1898EB55F8D538DAE0`. If the upstream file has changed, use the matching file from the release bundle and keep the check enabled.

### Optional VIIPER rebuild

This release retains the v4.5.1 VIIPER backend with its PS5 feedback recovery fix. Its binary is at `tools/viiper/haptic-v0.8.0/viiper-haptic-v4.5.1.exe`. Its backend identifier is `4.5.1-feedback-recovery` and its SHA-256 is `6c31965abde76a59e61e63f4413ea6479135bb52f286cfeacdd93eb6b0d15f3c`.

```powershell
Push-Location source/final-three-in-one/tools/viiper/haptic-src
$env:CGO_ENABLED='0'
go test ./... -count=1 -timeout=120s
go build -buildvcs=false -tags release -trimpath -ldflags '-s -w -X main.Version=4.5.1-feedback-recovery' -o ../haptic-v0.8.0/viiper-haptic-v4.5.1.exe ./cmd/viiper
Pop-Location
```

The USBIP installer and license are in `source/final-three-in-one/tools/usbip-win2/v0.9.7.7`. Windows still requires administrator approval to install the kernel driver on the target PC.

## 2. Build the full Windows executable

```powershell
$relay='source/final-three-in-one/experiments/windows-wireless-pro1'
$out=Join-Path (Get-Location) 'artifacts/pro2-v4.5.3'
& "$relay/Publish-Integrated.ps1" -ArtifactDirectory $out -ToolBin (Split-Path (Get-Command mingw32-make).Source) -Dotnet (Get-Command dotnet).Source
```

The build writes `artifacts/pro2-v4.5.3/publish/PRO2ControllerAssistant.exe`. Before packaging, it checks for the original Switch backend’s adapter selection and read-only NFC interfaces introduced in v4.0, then runs offline self-tests. The EXE includes VIIPER, the USBIP installer, wireless backends, matching firmware, recovery scripts and licenses.

For a local-play-only build, use this command instead.

```powershell
dotnet publish source/final-three-in-one/windows/v60_viiper_app/Y700Switch2V60Viiper.csproj -c Release -p:PureSoftwareRelease=true -p:CompatibilityRendering=true -o artifacts/local-only
```

## 3. Run offline checks

These checks use the wireless bundle and EXE produced by the full build in step 2.

```powershell
$tests='source/final-three-in-one/tools/tests/pure_software_core_test/PureSoftwareCoreTest.csproj'
$bundle=Join-Path (Get-Location) 'artifacts/pro2-v4.5.3/wireless-runtime.zip'
dotnet build $tests -c Release -p:PureSoftwareRelease=true -p:CompatibilityRendering=true -p:EmbedWirelessRelay=true -p:EmbedUpstreamRealtek=true "-p:WirelessRelayBundlePath=$bundle" -o artifacts/qa-bin
./artifacts/qa-bin/PureSoftwareCoreTest.exe artifacts/qa-discovery --v45-only
./artifacts/qa-bin/PureSoftwareCoreTest.exe artifacts/qa-host --host-resume-only
./artifacts/qa-bin/PureSoftwareCoreTest.exe artifacts/qa-multi --multi-only
./artifacts/qa-bin/PureSoftwareCoreTest.exe artifacts/qa-wireless --wireless-only
./artifacts/qa-bin/PureSoftwareCoreTest.exe artifacts/qa-relay --relay-integration-only
./artifacts/qa-bin/PureSoftwareCoreTest.exe artifacts/qa-ui --relay-ui-only
./artifacts/qa-bin/PureSoftwareCoreTest.exe artifacts/qa-ultra --ultra-only
./artifacts/qa-bin/PureSoftwareCoreTest.exe artifacts/qa-feedback --feedback-only
./artifacts/qa-bin/PureSoftwareCoreTest.exe artifacts/qa-recovery --feedback-recovery-only
./artifacts/qa-bin/PureSoftwareCoreTest.exe artifacts/qa-rumble --native-rumble-only
./artifacts/qa-bin/PureSoftwareCoreTest.exe artifacts/qa-physical --physical-only
./source/final-three-in-one/tools/tests/Test-TrayBehavior.ps1 -Executable ./artifacts/pro2-v4.5.3/publish/PRO2ControllerAssistant.exe -Results ./artifacts/qa-tray
```

Loopback tests need TCP and UDP access to localhost. UI tests use preview data. The commands above leave physical Bluetooth adapters, USBIP attachments and drivers untouched. The source also includes separate hardware tests.

## Protocol support and licensing

Bluetooth relay supports Pro1, Xbox One S Classic HID and DualSense Classic HID. Native Pro2 BLE output, PS5 haptic audio over Bluetooth and console authentication are unsupported. Xbox and PS5 receiver compatibility still needs hardware testing.

Measure physical input, relay submissions, HCI acknowledgments and receiver updates separately. Repeated virtual frames do not count as new physical input.

The full build is free for personal, noncommercial use under the BTstack restrictions. See [NOTICE](../../NOTICE.md#english) for project and dependency licenses.

[Bluetooth relay and recovery](experiments/windows-wireless-pro1/INTEGRATED.en.md)
