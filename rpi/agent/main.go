// The Pi agent. It is passive: it answers a server's discovery probe and waits for a server to
// connect. A server that proves it holds the shared key serves its disk down that connection, and
// the agent presents the disk to the Xbox as a USB drive for as long as the connection lasts.
// It keeps no state and never connects to anything itself.
package main

import (
	"bytes"
	"context"
	"encoding/binary"
	"errors"
	"flag"
	"log"
	"net"
	"os"
	"os/exec"
	"os/signal"
	"regexp"
	"strings"
	"syscall"
	"unicode/utf16"
)

// exitUnconfigured tells systemd not to restart the agent: what is wrong is on the SD card, and
// nothing changes there until the card has been taken out and edited.
const exitUnconfigured = 78

// keyPattern mirrors the server's SharedKey validation (32-128 ASCII letters, digits, _ or -).
var keyPattern = regexp.MustCompile(`^[A-Za-z0-9_-]{32,128}$`)

// keyText reads the key file as the server does. The file is usually written on Windows, where
// tools add a byte-order mark or write UTF-16; a key the server accepts must not fail here.
func keyText(data []byte) string {
	switch {
	case bytes.HasPrefix(data, []byte{0xEF, 0xBB, 0xBF}):
		data = data[3:]
	case bytes.HasPrefix(data, []byte{0xFF, 0xFE}), bytes.HasPrefix(data, []byte{0xFE, 0xFF}):
		var order binary.ByteOrder = binary.LittleEndian
		if data[0] == 0xFE {
			order = binary.BigEndian
		}
		units := make([]uint16, (len(data)-2)/2)
		for i := range units {
			units[i] = order.Uint16(data[2+2*i:])
		}
		return strings.TrimSpace(string(utf16.Decode(units)))
	}
	return strings.TrimSpace(string(data))
}

func runCommand(name string, args ...string) error {
	if output, err := exec.Command(name, args...).CombinedOutput(); err != nil {
		return errors.New(name + " failed: " + err.Error() + ": " + strings.TrimSpace(string(output)))
	}
	return nil
}

func main() {
	listen := flag.String("listen", ":49833", "TCP address servers connect to")
	keyFile := flag.String("key-file", "/boot/firmware/x360-key.txt", "shared key file")
	device := flag.String("device", "/dev/nbd0", "kernel network block device to present")
	serialFile := flag.String("serial-file", "/sys/firmware/devicetree/base/serial-number", "source of the USB serial number")
	flag.Parse()

	data, err := os.ReadFile(*keyFile)
	key := keyText(data)
	if err != nil || !keyPattern.MatchString(key) {
		if err == nil {
			err = errors.New("it does not hold one")
		}
		log.Printf("No server can connect: %s must hold the server's key, 32-128 ASCII letters, digits, underscores or hyphens: %v", *keyFile, err)
		os.Exit(exitUnconfigured)
	}
	serial, err := os.ReadFile(*serialFile)
	if err != nil || strings.Trim(string(serial), "\x00\n ") == "" {
		log.Fatalf("cannot determine the USB serial number from %s: %v", *serialFile, err)
	}
	usb := gadget{serial: strings.Trim(string(serial), "\x00\n "), run: runCommand}
	// A previous run that was killed may have left the drive attached with nothing behind it.
	if err := usb.detach(); err != nil {
		log.Printf("detach stale USB drive: %v", err)
	}

	port, err := listenPort(*listen)
	if err != nil {
		log.Fatal(err)
	}
	listener, err := net.Listen("tcp4", *listen)
	if err != nil {
		log.Fatal(err)
	}
	probes, err := net.ListenPacket("udp4", discoveryPort)
	if err != nil {
		log.Fatalf("start discovery: %v", err)
	}
	go serveDiscovery(probes, key, port)

	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()
	go func() {
		<-ctx.Done()
		listener.Close()
	}()
	log.Printf("Waiting for a server on %s.", *listen)
	a := &agent{key: key, serve: nbdDrive{device: *device, usb: usb}.serve}
	a.run(ctx, listener)
}
