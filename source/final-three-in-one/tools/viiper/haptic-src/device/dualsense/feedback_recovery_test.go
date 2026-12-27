package dualsense

import (
	"bytes"
	"context"
	"io"
	"log/slog"
	"net"
	"testing"
	"time"

	"github.com/Alia5/VIIPER/usbip"
)

func TestHapticStreamOldDisconnectKeepsNewCallbacks(t *testing.T) {
	handler := &hapticHandler{}
	dev, err := handler.CreateDevice(nil)
	if err != nil {
		t.Fatal(err)
	}
	d := dev.(*DualSense)
	logger := slog.New(slog.NewTextHandler(io.Discard, nil))
	start := func() (net.Conn, <-chan error) {
		server, client := net.Pipe()
		t.Cleanup(func() { client.Close(); server.Close() })
		done := make(chan error, 1)
		go func() { done <- handler.StreamHandler()(server, &dev, logger) }()
		if err := client.SetDeadline(time.Now().Add(3 * time.Second)); err != nil {
			t.Fatal(err)
		}
		// Completion proves the handler has installed both callbacks and entered ReadFull.
		if _, err := client.Write(make([]byte, InputStateSize)); err != nil {
			t.Fatal(err)
		}
		return client, done
	}
	closeAndWait := func(c net.Conn, done <-chan error) {
		c.Close()
		select {
		case err := <-done:
			if err != nil {
				t.Fatal(err)
			}
		case <-time.After(2 * time.Second):
			t.Fatal("stream did not stop")
		}
	}
	old, first := start()
	next, second := start()
	closeAndWait(old, first)
	for _, kind := range []byte{hapticFrameHIDOutput, hapticFrameAudioPCM} {
		payload := rumbleRoutingReport(64, 99, 101)
		if kind == hapticFrameAudioPCM {
			payload = bytes.Repeat([]byte{0, 0, 0, 0, 99, 1, 2, 3}, 48)
		}
		sent := make(chan struct{})
		go func() {
			defer close(sent)
			if kind == hapticFrameAudioPCM {
				d.HandleTransfer(context.Background(), 1, usbip.DirOut, payload)
			} else {
				sendRoutingReport(d, true, payload)
			}
		}()
		wire := make([]byte, HapticFeedbackFrameSize)
		if _, err := io.ReadFull(next, wire); err != nil {
			t.Fatalf("replacement lost callback %d: %v", kind, err)
		}
		<-sent
		if wire[0] != kind || !bytes.Equal(wire[4:4+len(payload)], payload) {
			t.Fatalf("wrong replacement feedback %d", kind)
		}
	}
	closeAndWait(next, second)
	d.mtx.Lock()
	defer d.mtx.Unlock()
	if d.rawOutputFunc != nil || d.hapticAudioFunc != nil {
		t.Fatal("last stream callbacks still installed")
	}
}
