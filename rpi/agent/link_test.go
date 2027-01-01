package main

import (
	"bytes"
	"context"
	"crypto/rand"
	"encoding/binary"
	"encoding/hex"
	"errors"
	"io"
	"net"
	"strings"
	"testing"
	"time"
)

const testKey = "0123456789abcdef0123456789abcdef"

// The same vectors are asserted by the server's PiLinkTests, so the two implementations cannot drift.
func TestLinkMACMatchesTheServer(t *testing.T) {
	serverNonce := bytes.Repeat([]byte{0x11}, nonceBytes)
	piNonce := bytes.Repeat([]byte{0x22}, nonceBytes)
	offer := make([]byte, 12)
	binary.BigEndian.PutUint64(offer, 4398046507008)
	binary.BigEndian.PutUint32(offer[8:], sectorBytes)
	for _, tc := range []struct {
		name, want string
		mac        []byte
	}{
		{"pi", "18acec8f78b09e75b869f29658bfebdd2334ee868f36d51784a4015ecd33d473", linkMAC(testKey, rolePi, serverNonce, piNonce)},
		{"server", "4f2994cc43ee52d9c98f081a42bc1ef4288d9a11b296af7ec5737d4370781bb9", linkMAC(testKey, roleServer, serverNonce, piNonce, offer)},
	} {
		if got := hex.EncodeToString(tc.mac); got != tc.want {
			t.Errorf("%s MAC = %s, want %s", tc.name, got, tc.want)
		}
	}
}

// fakeServer speaks the server's half of the handshake and returns the Pi's status byte.
func fakeServer(t *testing.T, address, key string, driveBytes uint64, sector uint32) (net.Conn, byte, error) {
	t.Helper()
	conn, err := net.Dial("tcp4", address)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { conn.Close() })
	conn.SetDeadline(time.Now().Add(5 * time.Second))
	serverNonce := make([]byte, nonceBytes)
	rand.Read(serverNonce)
	conn.Write(append([]byte(linkMagic), serverNonce...))
	reply := make([]byte, nonceBytes+32)
	if _, err := io.ReadFull(conn, reply); err != nil {
		return conn, 0, err
	}
	piNonce := reply[:nonceBytes]
	if !bytes.Equal(reply[nonceBytes:], linkMAC(testKey, rolePi, serverNonce, piNonce)) {
		return conn, 0, errors.New("the Pi does not hold the test key")
	}
	offer := make([]byte, 12)
	binary.BigEndian.PutUint64(offer, driveBytes)
	binary.BigEndian.PutUint32(offer[8:], sector)
	conn.Write(append(offer, linkMAC(key, roleServer, serverNonce, piNonce, offer)...))
	status := make([]byte, 1)
	_, err = io.ReadFull(conn, status)
	return conn, status[0], err
}

type session struct {
	driveBytes uint64
	release    chan error
}

// startAgent runs an agent whose drive records each session and holds it until released.
func startAgent(t *testing.T, key string, acceptDrive bool) (address string, sessions chan session, stop func()) {
	t.Helper()
	listener, err := net.Listen("tcp4", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	sessions = make(chan session, 4)
	ctx, cancel := context.WithCancel(context.Background())
	a := &agent{key: key, serve: func(ctx context.Context, _ *net.TCPConn, driveBytes uint64, accept func() error) error {
		if !acceptDrive {
			return errors.New("no block device")
		}
		if err := accept(); err != nil {
			return err
		}
		s := session{driveBytes, make(chan error)}
		sessions <- s
		select {
		case err := <-s.release:
			return err
		case <-ctx.Done():
			return ctx.Err()
		}
	}}
	done := make(chan struct{})
	go func() { a.run(ctx, listener); close(done) }()
	stop = func() {
		cancel()
		listener.Close()
		select {
		case <-done:
		case <-time.After(5 * time.Second):
			t.Error("the agent did not stop")
		}
	}
	t.Cleanup(stop)
	return listener.Addr().String(), sessions, stop
}

func TestAgentPresentsTheDriveOfAServerHoldingTheKey(t *testing.T) {
	address, sessions, _ := startAgent(t, testKey, true)
	_, status, err := fakeServer(t, address, testKey, 4398046507008, sectorBytes)
	if err != nil || status != statusServing {
		t.Fatalf("status %d, error %v", status, err)
	}
	if s := <-sessions; s.driveBytes != 4398046507008 {
		t.Fatalf("drive of %d bytes", s.driveBytes)
	}
}

func TestAgentRefusesAServerWithoutTheKey(t *testing.T) {
	address, sessions, _ := startAgent(t, testKey, true)
	_, _, err := fakeServer(t, address, strings.Repeat("x", 32), 4398046507008, sectorBytes)
	if err == nil {
		t.Fatal("a server with another key was answered")
	}
	select {
	case <-sessions:
		t.Fatal("a drive was presented")
	default:
	}
}

func TestAgentRefusesDrivesItCannotPresent(t *testing.T) {
	for name, offer := range map[string]struct {
		driveBytes uint64
		sector     uint32
	}{
		"empty":            {0, sectorBytes},
		"partial sector":   {sectorBytes + 512, sectorBytes},
		"too large":        {maximumDiskBytes + sectorBytes, sectorBytes},
		"512-byte sectors": {4398046507008, 512},
	} {
		t.Run(name, func(t *testing.T) {
			address, _, _ := startAgent(t, testKey, true)
			if _, _, err := fakeServer(t, address, testKey, offer.driveBytes, offer.sector); err == nil {
				t.Fatal("the drive was accepted")
			}
		})
	}
}

func TestAgentIgnoresOtherProtocols(t *testing.T) {
	address, _, _ := startAgent(t, testKey, true)
	conn, err := net.Dial("tcp4", address)
	if err != nil {
		t.Fatal(err)
	}
	defer conn.Close()
	conn.SetDeadline(time.Now().Add(5 * time.Second))
	conn.Write([]byte("GET / HTTP/1.1\r\nHost: pi\r\n\r\n" + strings.Repeat(" ", 40)))
	if n, err := conn.Read(make([]byte, 1)); err == nil {
		t.Fatalf("the agent answered %d bytes", n)
	}
}

func TestAgentServesOneServerAtATimeAndThenTheNext(t *testing.T) {
	address, sessions, _ := startAgent(t, testKey, true)
	if _, status, err := fakeServer(t, address, testKey, sectorBytes, sectorBytes); err != nil || status != statusServing {
		t.Fatalf("first server: status %d, error %v", status, err)
	}
	first := <-sessions
	if _, status, err := fakeServer(t, address, testKey, sectorBytes, sectorBytes); err != nil || status != statusBusy {
		t.Fatalf("second server: status %d, error %v", status, err)
	}
	first.release <- errors.New("server gone")
	deadline := time.Now().Add(5 * time.Second)
	for {
		_, status, err := fakeServer(t, address, testKey, sectorBytes, sectorBytes)
		if err == nil && status == statusServing {
			return
		}
		if time.Now().After(deadline) {
			t.Fatalf("the next server was not served: status %d, error %v", status, err)
		}
		time.Sleep(20 * time.Millisecond)
	}
}

func TestAgentReportsADriveThatCannotStart(t *testing.T) {
	address, _, _ := startAgent(t, testKey, false)
	if _, status, err := fakeServer(t, address, testKey, sectorBytes, sectorBytes); err != nil || status != statusFailed {
		t.Fatalf("status %d, error %v", status, err)
	}
}

func TestAgentPutsTheDriveAwayBeforeItStops(t *testing.T) {
	address, sessions, stop := startAgent(t, testKey, true)
	conn, status, err := fakeServer(t, address, testKey, sectorBytes, sectorBytes)
	if err != nil || status != statusServing {
		t.Fatalf("status %d, error %v", status, err)
	}
	<-sessions
	stop() // returns only once the session has ended
	if _, err := conn.Read(make([]byte, 1)); err == nil {
		t.Fatal("the connection is still open")
	}
}
