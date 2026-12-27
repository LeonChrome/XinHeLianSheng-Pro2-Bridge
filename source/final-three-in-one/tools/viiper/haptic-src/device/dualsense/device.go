package dualsense

import (
	"context"
	"encoding/binary"
	"encoding/json"
	"errors"
	"fmt"
	"log/slog"
	"math"
	"net"
	"sync"
	"time"

	"github.com/Alia5/VIIPER/device"
	"github.com/Alia5/VIIPER/usb"
	"github.com/Alia5/VIIPER/usbip"
)

type DualSense struct {
	inputQueue *device.InputQueue[queuedInput]
	inputState *InputState
	metaState  *MetaState

	deviceType            string
	outputFunc            func(OutputState)
	rawOutputFunc         func([]byte)
	hapticAudioFunc       func([]byte)
	feedbackGeneration    uint64
	descriptor            usb.Descriptor
	hapticEnabled         bool
	audioStreaming        bool
	microphoneStreaming   bool
	hapticAudioFrames     uint64
	interruptOutputFrames uint64
	controlOutputFrames   uint64

	subcommand [2]byte

	seqCounter             uint8
	packetSequence         uint32
	hostControlRequests    map[uint64]uint64
	timestampBase          time.Time
	sourcePaced            bool
	lastSampleTS           uint64
	clockMu                sync.Mutex
	reportMu               sync.Mutex
	lastOutputTS           uint64
	outputClockInitialized bool

	mtx sync.Mutex
}

type queuedInput struct {
	State     InputState
	Timestamp uint64
}

// A host HID read must not depend indefinitely on another physical input.
// This is an idle USB compatibility report, never a new source/FD2 sample.
const sourcePacedIdleReadLimit = 100 * time.Millisecond

func sameInputDigital(a, b queuedInput) bool {
	x, y := a.State, b.State
	return x.Buttons == y.Buttons && x.DPad == y.DPad && (x.L2 > 0) == (y.L2 > 0) && (x.R2 > 0) == (y.R2 > 0) && x.Touch1Active == y.Touch1Active && x.Touch2Active == y.Touch2Active
}

func New(o *device.CreateOptions) (*DualSense, error) {
	return new(o, false)
}
func NewEdge(o *device.CreateOptions) (*DualSense, error) {
	return new(o, true)
}

func new(o *device.CreateOptions, edge bool) (*DualSense, error) {
	metaState := &MetaState{
		SerialNumber:       DefaultSerialNumberDS,
		MACAddress:         DefaultMACAddressDS,
		Board:              DefaultBoardStringDS,
		BuildTime:          DefaultBuildTime,
		BatteryStatus:      DefaultBatteryStatus,
		TemperatureCelsius: DefaultTemperature,
		BatteryVoltage:     DefaultVoltage,
		ShellColor:         DefaultShellColor,
	}
	if edge {
		metaState.SerialNumber = DefaultSerialNumberDSEdge
		metaState.MACAddress = DefaultMACAddressDSEdge
		metaState.Board = DefaultBoardStringEdge
	}
	if o != nil && o.DeviceSpecific != "" {
		var newMeta MetaState
		err := json.Unmarshal([]byte(o.DeviceSpecific), &newMeta)
		if err != nil {
			return nil, fmt.Errorf("invalid JSON payload: %w", err)
		}
		if newMeta.SerialNumber != "" {
			metaState.SerialNumber = newMeta.SerialNumber
		}
		if newMeta.MACAddress != "" {
			metaState.MACAddress = newMeta.MACAddress
		}
		if newMeta.Board != "" {
			metaState.Board = newMeta.Board
		}
		if !newMeta.BuildTime.IsZero() {
			metaState.BuildTime = newMeta.BuildTime
		}
		if newMeta.BatteryStatus != 0 {
			metaState.BatteryStatus = newMeta.BatteryStatus
		}
		if newMeta.TemperatureCelsius != 0 {
			metaState.TemperatureCelsius = newMeta.TemperatureCelsius
		}
		if newMeta.BatteryVoltage != 0 {
			metaState.BatteryVoltage = newMeta.BatteryVoltage
		}
		metaState.ShellColor = newMeta.ShellColor
		metaState.SourcePaced = newMeta.SourcePaced
	}

	d := &DualSense{
		descriptor:  defaultDescriptor,
		metaState:   metaState,
		deviceType:  "dualsense",
		sourcePaced: metaState.SourcePaced,
	}
	d.descriptor.Device.IDProduct = DefaultPIDDS
	// Own descriptor slices: a second device must not mutate the first one.
	d.descriptor.Interfaces = append([]usb.InterfaceConfig(nil), defaultDescriptor.Interfaces...)
	if !edge {
		d.descriptor.Interfaces[0].HID = nativeHIDFunction(defaultDescriptor.Interfaces[0].HID)
	}
	if edge {
		d.deviceType = "dualsenseedge"
		d.descriptor.Device.IDProduct = DefaultPIDDSEdge
		d.descriptor.Strings[2] = "DualSense Edge Wireless Controller"
	}

	if o != nil {
		if o.IDVendor != nil {
			d.descriptor.Device.IDVendor = *o.IDVendor
		}
		if o.IDProduct != nil {
			d.descriptor.Device.IDProduct = *o.IDProduct
		}
	}

	slog.Info("DualSense device instantiated",
		"edge", edge,
		"vid", d.descriptor.Device.IDVendor,
		"pid", d.descriptor.Device.IDProduct,
		"interfaces", len(d.descriptor.Interfaces))

	d.inputState = NewInputState()
	d.timestampBase = time.Now()
	d.inputQueue = device.NewInputQueue[queuedInput](64, sameInputDigital)
	d.inputQueue.SetTelemetry("ps5", "sample_arrival_3ticks_per_us")
	d.inputQueue.Seed(queuedInput{State: *d.inputState, Timestamp: 1})
	d.lastSampleTS = 1

	return d, nil
}

func (d *DualSense) DeviceType() string {
	return d.deviceType
}

func (d *DualSense) SetMetaState(meta MetaState) {
	d.mtx.Lock()
	defer d.mtx.Unlock()
	d.metaState = &meta
}

func (d *DualSense) SetOutputCallback(f func(OutputState)) {
	d.mtx.Lock()
	defer d.mtx.Unlock()
	d.outputFunc = f
}

func (d *DualSense) SetRawOutputCallback(f func([]byte)) {
	d.mtx.Lock()
	defer d.mtx.Unlock()
	d.feedbackGeneration++
	d.rawOutputFunc = f
}

func (d *DualSense) SetHapticAudioCallback(f func([]byte)) {
	d.mtx.Lock()
	defer d.mtx.Unlock()
	d.feedbackGeneration++
	d.hapticAudioFunc = f
}

// A replacement API stream can register before the old reader returns.
// Install both routes atomically and only detach the pair we installed.
func (d *DualSense) bindFeedback(hid, pcm func([]byte)) func() {
	d.mtx.Lock()
	d.feedbackGeneration++
	gen := d.feedbackGeneration
	d.rawOutputFunc, d.hapticAudioFunc = hid, pcm
	d.mtx.Unlock()
	return func() {
		d.mtx.Lock()
		defer d.mtx.Unlock()
		if gen == d.feedbackGeneration {
			d.rawOutputFunc, d.hapticAudioFunc = nil, nil
		}
	}
}

func (d *DualSense) UpdateInputState(state *InputState) {
	if state == nil {
		return
	}
	owned := *state
	d.mtx.Lock()
	d.inputState = &owned
	d.mtx.Unlock()
	d.clockMu.Lock()
	ts := uint64(time.Since(d.timestampBase).Microseconds() * 3)
	if ts <= d.lastSampleTS {
		ts = d.lastSampleTS + 1
	}
	d.lastSampleTS = ts
	d.clockMu.Unlock()
	d.inputQueue.Push(queuedInput{State: owned, Timestamp: ts})
}

func (d *DualSense) SourcePacedInput() bool                     { return d.sourcePaced }
func (d *DualSense) InputTransferStats() device.InputQueueStats { return d.inputQueue.Stats() }
func (d *DualSense) RecordInputRepeat()                         { d.inputQueue.RecordRepeat() }

func (d *DualSense) GetDescriptor() *usb.Descriptor {
	return &d.descriptor
}

func (d *DualSense) GetDeviceSpecificArgs() map[string]any {
	var res map[string]any
	d.mtx.Lock()
	defer d.mtx.Unlock()

	bytes, err := json.Marshal(d.metaState)
	if err != nil {
		return map[string]any{}
	}
	err = json.Unmarshal(bytes, &res)
	if err != nil {
		return map[string]any{}
	}
	res["input_transfer"] = d.inputQueue.Stats()
	res["source_paced"] = d.sourcePaced
	res["host_hid_interrupt_output"] = d.interruptOutputFrames
	res["host_hid_control_output"] = d.controlOutputFrames
	res["host_pcm_packets"] = d.hapticAudioFrames
	res["host_audio_streaming"] = d.audioStreaming
	res["virtual_mic_silence_only"] = true
	return res
}

func (d *DualSense) HandleTransfer(ctx context.Context, ep uint32, dir uint32, out []byte) []byte {
	if dir == usbip.DirIn {
		switch ep {
		case 2:
			if d.hapticEnabled {
				// There is no physical microphone in this bridge. Complete the
				// advertised UAC capture transfer with silence rather than an
				// empty isochronous endpoint that can fail a native audio open.
				d.mtx.Lock()
				active := d.microphoneStreaming
				d.mtx.Unlock()
				if active {
					return make([]byte, HapticMicPacketSize)
				}
			}
			return nil
		case 4:
			var idle <-chan time.Time
			if d.sourcePaced {
				timer := time.NewTimer(sourcePacedIdleReadLimit)
				defer timer.Stop()
				idle = timer.C
			}
			for {
				if ctx.Err() != nil && d.sourcePaced {
					return nil
				}
				if sample, ok := d.inputQueue.Pop(); ok {
					d.mtx.Lock()
					ms := *d.metaState
					d.mtx.Unlock()
					return d.buildUSBInputReportAt(&sample.State, &ms, sample.Timestamp)
				}
				select {
				case <-idle:
					if ctx.Err() != nil {
						return nil
					}
					// Prefer a fresh edge if it arrived as the idle timer fired.
					if sample, ok := d.inputQueue.Pop(); ok {
						d.mtx.Lock()
						ms := *d.metaState
						d.mtx.Unlock()
						return d.buildUSBInputReportAt(&sample.State, &ms, sample.Timestamp)
					}
					d.mtx.Lock()
					held, ms := *d.inputState, *d.metaState
					d.mtx.Unlock()
					// Preserve buttons/gravity, but do not integrate an old angular
					// velocity across a period with no new physical measurement.
					held.GyroX, held.GyroY, held.GyroZ = 0, 0, 0
					d.inputQueue.RecordRepeat()
					// The builder advances equal/old clocks by one protocol tick;
					// do not assign 100ms of invented physical sensor time here.
					return d.buildUSBInputReportAt(&held, &ms, 0)
				case <-ctx.Done():
					if !d.sourcePaced && errors.Is(ctx.Err(), context.DeadlineExceeded) {
						d.mtx.Lock()
						is := d.inputState
						ms := *d.metaState
						d.mtx.Unlock()
						d.inputQueue.RecordRepeat()
						return d.buildUSBInputReport(is, &ms)
					}
					return nil
				case <-d.inputQueue.Wake():
				}
			}
		default:
			return nil
		}
	}

	if dir == usbip.DirOut && ep == 3 {
		d.routeOutputReport(out, false)
	}

	if dir == usbip.DirOut && ep == 1 && d.hapticEnabled {
		d.mtx.Lock()
		audioCallback := d.hapticAudioFunc
		d.hapticAudioFrames++
		frameCount := d.hapticAudioFrames
		d.mtx.Unlock()
		if frameCount == 1 {
			slog.Info(
				"DualSense haptic audio callback input is live",
				"bytes", len(out),
				"callbackReady", audioCallback != nil,
			)
		}
		if audioCallback != nil && len(out) > 0 {
			audioCallback(append([]byte(nil), out...))
		}
	}

	return nil
}

// Both USB HID output transports must reach the same feedback consumers.
// Haptic mode registers rawOutputFunc, whereas the legacy handler uses outputFunc.
// Invoke callbacks outside the mutex and give the raw consumer an owned copy.
func (d *DualSense) routeOutputReport(report []byte, control bool) bool {
	if len(report) < 48 || report[0] != ReportIDOutput {
		return false
	}
	d.mtx.Lock()
	outputCallback := d.outputFunc
	rawCallback := d.rawOutputFunc
	var count uint64
	transport := "interrupt_out"
	if control {
		d.controlOutputFrames++
		count = d.controlOutputFrames
		transport = "control_set_report"
	} else {
		d.interruptOutputFrames++
		count = d.interruptOutputFrames
	}
	haptic := d.hapticEnabled
	d.mtx.Unlock()
	if outputCallback != nil {
		outputCallback(parseOutputReport(report))
	}
	if rawCallback != nil {
		rawCallback(append([]byte(nil), report...))
	}
	if haptic && (count <= 3 || count%1000 == 0) {
		slog.Info("DualSense HID output routed",
			"transport", transport, "frames", count,
			"rawCallbackReady", rawCallback != nil,
			"legacyCallbackReady", outputCallback != nil,
			"bytes", len(report), "flag0", report[1],
			"rumbleSmall", report[3], "rumbleLarge", report[4])
	}
	return true
}

func (d *DualSense) HandleControl(bmRequestType, bRequest uint8, wValue, wIndex, wLength uint16, data []byte) (response []byte, handled bool) {
	// Bounded, metadata-only trace. It distinguishes failed native handshakes
	// from a game that simply never opens the audio endpoint.
	if d.hapticEnabled {
		defer func() { d.traceHostControl(bmRequestType, bRequest, wValue, wIndex, wLength, len(response), handled) }()
	}
	if d.hapticEnabled {
		switch {
		case bmRequestType == 0x01 && bRequest == 0x0b:
			iface := uint8(wIndex)
			alt := uint8(wValue)
			if iface == 1 {
				d.mtx.Lock()
				d.audioStreaming = alt != 0
				d.mtx.Unlock()
			}
			if iface == 2 {
				d.mtx.Lock()
				d.microphoneStreaming = alt != 0
				d.mtx.Unlock()
			}
			return nil, true
		case bmRequestType == 0xa2 && bRequest == 0x81 && uint8(wValue>>8) == 0x01:
			return []byte{0x80, 0xbb, 0x00}, true
		case bmRequestType == 0x22 && bRequest == 0x01:
			return nil, true
		case bmRequestType == 0xa1:
			switch bRequest {
			case 0x81:
				return make([]byte, wLength), true
			case 0x82:
				return fitControlResponse([]byte{0x00, 0xa0}, wLength), true
			case 0x83:
				return fitControlResponse([]byte{0x00, 0x00}, wLength), true
			case 0x84:
				return fitControlResponse([]byte{0x00, 0x01}, wLength), true
			}
		case bmRequestType == 0x21 && bRequest == 0x01:
			return nil, true
		case bmRequestType == 0x02 && bRequest == 0x01:
			return nil, true
		}
	}

	reportType := uint8(wValue >> 8)
	reportID := uint8(wValue & 0xFF)

	switch bmRequestType {
	case hidClassIN:
		switch bRequest {
		case hidGetReport:
			if reportType == reportTypeInput && reportID == ReportIDInput {
				d.mtx.Lock()
				is := *d.inputState
				ms := *d.metaState
				d.mtx.Unlock()
				b := d.buildUSBInputReport(&is, &ms)
				if wLength > 0 && int(wLength) < len(b) {
					b = b[:wLength]
				}
				return b, true
			}
			if reportType == reportTypeFeature {
				if fn, ok := featureGetHandlers[reportID]; ok {
					b := fn(d)
					if wLength > 0 && int(wLength) < len(b) {
						b = b[:wLength]
					}
					return b, true
				}
			}
		case hidGetIdle:
			return []byte{0x00}, true
		case hidGetProtocol:
			return []byte{0x01}, true
		}
	case hidClassOUT:
		switch bRequest {
		case hidSetReport:
			switch {
			case reportType == reportTypeFeature && reportID == featureIDCommand && len(data) >= 3:
				d.subcommand[0] = data[1]
				d.subcommand[1] = data[2]
				return nil, true
			case reportType == reportTypeFeature:
				return nil, true
			case reportType == reportTypeOutput && reportID == ReportIDOutput && len(data) >= 48:
				return nil, d.routeOutputReport(data, true)
			}
		case hidSetIdle, hidSetProtocol:
			return nil, true
		}
	}

	slog.Warn("DualSense control request unhandled",
		"bmRequestType", bmRequestType,
		"bRequest", bRequest,
		"reportType", reportType,
		"reportID", reportID,
		"wIndex", wIndex,
		"wLength", wLength,
		"dataLen", len(data))

	return nil, false
}

func fitControlResponse(value []byte, length uint16) []byte {
	response := make([]byte, length)
	copy(response, value)
	return response
}

var featureGetHandlers = map[byte]func(*DualSense) []byte{
	featureIDCalibration:     (*DualSense).featureReportCalibration,
	featureIDPairing:         (*DualSense).featureReportPairing,
	featureIDFirmware:        (*DualSense).featureReportFirmware,
	featureIDCommandResponse: (*DualSense).featureReportCommandResponse,
}

func parseOutputReport(out []byte) OutputState {
	feedback := OutputState{
		RumbleSmall: out[3],
		RumbleLarge: out[4],
	}
	if len(out) > 2 {
		flag1 := out[2]
		if flag1&0x04 != 0 && len(out) > 47 {
			feedback.LedRed = out[45]
			feedback.LedGreen = out[46]
			feedback.LedBlue = out[47]
		}
		if flag1&0x10 != 0 && len(out) > 44 {
			feedback.PlayerLeds = out[44]
		}
	}
	return feedback
}

func (d *DualSense) featureReportCalibration() []byte {
	report := make([]byte, 41)
	report[0] = featureIDCalibration

	for i, v := range [17]int16{
		0, 0, 0,
		8192, -8192, 8192, -8192, 8192, -8192,
		500, 500,
		8192, -8192, 8192, -8192, 8192, -8192,
	} {
		binary.LittleEndian.PutUint16(report[1+i*2:], uint16(v))
	}

	report[35] = 0x0B // TODO:
	return report
}

func (d *DualSense) featureReportPairing() []byte {
	report := make([]byte, 20)
	report[0] = featureIDPairing

	d.mtx.Lock()
	mac := d.metaState.MACAddress
	d.mtx.Unlock()

	if hw, err := net.ParseMAC(mac); err == nil && len(hw) == 6 {
		for i := range 6 {
			report[1+i] = hw[5-i]
		}
	}

	// TODO:
	report[7] = 0x08
	report[8] = 0x25
	report[10] = 0x1E
	report[12] = 0xEE
	report[13] = 0x74
	report[14] = 0xD0
	report[15] = 0xBC
	return report
}

func (d *DualSense) featureReportFirmware() []byte {
	report := make([]byte, 64)
	report[0] = featureIDFirmware

	d.mtx.Lock()
	bt := d.metaState.BuildTime
	d.mtx.Unlock()

	copy(report[1:12], bt.Format("Jan 02 2006"))
	copy(report[12:20], bt.Format("15:04:05"))

	report[20] = HardwareType
	report[21] = 0x01 // TODO: unknown
	report[22] = 0x44 // TODO: put in CONST!!! // build revision from real device

	binary.LittleEndian.PutUint32(report[24:28], HwInfo)

	// TODO: unknown
	report[28] = 0x36
	report[31] = 0x01
	report[32] = 0xC1
	report[33] = 0xC8

	binary.LittleEndian.PutUint16(report[44:46], FirmwareVersion)

	// TODO: unknown
	report[48] = 0x14
	report[52] = 0x0B
	report[54] = 0x01
	report[56] = 0x06
	return report
}

func (d *DualSense) featureReportCommandResponse() []byte {
	report := make([]byte, 64)
	report[0] = featureIDCommandResponse

	d.mtx.Lock()
	sub := d.subcommand
	serial := d.metaState.SerialNumber
	voltage := d.metaState.BatteryVoltage
	temp := d.metaState.TemperatureCelsius
	d.mtx.Unlock()

	switch sub[0] {
	case subcmdSerial:
		copy(report[3:21], serial)
	case subcmdStatus:
		// nvs locked
		report[1] = 0x01
		report[4] = 0x01
	case subcmdSensors:
		vRaw := uint16(math.Round(voltage * 1000))
		report[4] = byte(vRaw)
		report[5] = byte(vRaw >> 8)
		tRaw := uint16(math.Max(0, math.Min(4095, math.Round((2470.0-temp*26.0)/0.78125))))
		report[6] = byte(tRaw)
		report[7] = byte(tRaw >> 8)
	default:
		slog.Warn("DualSense: unknown sub-command for featureIDCommandResponse",
			"sub0", sub[0], "sub1", sub[1])
		report[1] = 0x01
	}
	return report
}

func (d *DualSense) buildUSBInputReport(s *InputState, m *MetaState) []byte {
	return d.buildUSBInputReportAt(s, m, uint64(time.Since(d.timestampBase).Microseconds()*3))
}
func (d *DualSense) buildUSBInputReportAt(s *InputState, m *MetaState, timestamp uint64) []byte {
	d.reportMu.Lock()
	defer d.reportMu.Unlock()
	// SDL's 32-bit parser treats an equal tick as a full wrap. Preserve strict
	// modulo ordering even for a concurrent HID GET_REPORT and a queued sample.
	if d.outputClockInitialized && timestamp <= d.lastOutputTS {
		timestamp = d.lastOutputTS + 1
	}
	d.lastOutputTS = timestamp
	d.outputClockInitialized = true
	b := make([]byte, InputReportSize)

	b[0] = ReportIDInput

	b[1] = uint8(int16(s.LX) + 128)
	b[2] = uint8(int16(s.LY) + 128)
	b[3] = uint8(int16(s.RX) + 128)
	b[4] = uint8(int16(s.RY) + 128)

	b[5] = s.L2
	b[6] = s.R2

	d.seqCounter++
	b[7] = d.seqCounter
	d.packetSequence++
	binary.LittleEndian.PutUint32(b[12:16], d.packetSequence)

	usbDPad := uint8(DPadUSBNeutral)
	switch {
	case s.DPad&DPadUp != 0 && s.DPad&DPadRight != 0:
		usbDPad = DPadUSBUpRight
	case s.DPad&DPadUp != 0 && s.DPad&DPadLeft != 0:
		usbDPad = DPadUSBUpLeft
	case s.DPad&DPadDown != 0 && s.DPad&DPadRight != 0:
		usbDPad = DPadUSBDownRight
	case s.DPad&DPadDown != 0 && s.DPad&DPadLeft != 0:
		usbDPad = DPadUSBDownLeft
	case s.DPad&DPadUp != 0:
		usbDPad = DPadUSBUp
	case s.DPad&DPadDown != 0:
		usbDPad = DPadUSBDown
	case s.DPad&DPadLeft != 0:
		usbDPad = DPadUSBLeft
	case s.DPad&DPadRight != 0:
		usbDPad = DPadUSBRight
	}
	b[8] = (usbDPad & DPadMask) | (uint8(s.Buttons) & 0xF0)
	b[9] = uint8(s.Buttons >> 8)
	b[10] = uint8(s.Buttons >> 16)

	binary.LittleEndian.PutUint16(b[16:18], uint16(s.GyroX))
	binary.LittleEndian.PutUint16(b[18:20], uint16(s.GyroY))
	binary.LittleEndian.PutUint16(b[20:22], uint16(s.GyroZ))

	binary.LittleEndian.PutUint16(b[22:24], uint16(s.AccelX))
	binary.LittleEndian.PutUint16(b[24:26], uint16(s.AccelY))
	binary.LittleEndian.PutUint16(b[26:28], uint16(s.AccelZ))

	binary.LittleEndian.PutUint32(b[28:32], uint32(timestamp))
	// Match the wired device's secondary clock and USB connection flag.
	// These clocks do not create additional physical Pro2 samples.
	binary.LittleEndian.PutUint32(b[49:53], uint32(timestamp))

	touch1 := uint8(0)
	if !s.Touch1Active {
		touch1 |= TouchInactiveMask
	}
	b[33] = touch1
	encodeTouchCoords(b[34:37], s.Touch1X, s.Touch1Y)

	touch2 := uint8(0)
	if !s.Touch2Active {
		touch2 |= TouchInactiveMask
	}
	b[37] = touch2
	encodeTouchCoords(b[38:41], s.Touch2X, s.Touch2Y)

	b[53] = m.BatteryStatus
	b[54] = 0x08

	return b
}

func (d *DualSense) traceHostControl(bm, request uint8, value, index, length uint16, responseLength int, handled bool) {
	key := uint64(bm)<<40 | uint64(request)<<32 | uint64(value)<<16 | uint64(index)
	d.mtx.Lock()
	if d.hostControlRequests == nil {
		d.hostControlRequests = make(map[uint64]uint64)
	}
	count, known := d.hostControlRequests[key]
	if !known && len(d.hostControlRequests) >= 32 {
		d.mtx.Unlock()
		return
	}
	d.hostControlRequests[key] = count + 1
	d.mtx.Unlock()
	if count != 0 {
		return
	}
	slog.Info("[PS5_HOST_CONTROL]", "request_type", fmt.Sprintf("0x%02X", bm),
		"request", fmt.Sprintf("0x%02X", request), "value", fmt.Sprintf("0x%04X", value),
		"interface_or_endpoint", index, "requested_bytes", length,
		"response_bytes", responseLength, "handled", handled)
}
