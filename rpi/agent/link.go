package main

import (
	"context"
	"crypto/hmac"
	"crypto/rand"
	"crypto/sha256"
	"encoding/binary"
	"errors"
	"fmt"
	"io"
	"log"
	"net"
	"sync"
	"sync/atomic"
	"time"
)

// The link protocol, spoken on a connection a server opens to this Pi. Integers are big-endian.
//
//	server: "X360NBD1" | server nonce (32)
//	pi:     pi nonce (32) | HMAC(key, "x360-netdrive pi" | server nonce | pi nonce)
//	server: drive bytes (8) | sector bytes (4) |
//	        HMAC(key, "x360-netdrive server" | server nonce | pi nonce | drive bytes | sector bytes)
//	pi:     status (1)
//
// Each side proves it holds the key over a nonce the other chose, so neither a recording nor a
// reflected message is accepted. After statusServing the connection carries the NBD transmission
// protocol with this Pi's kernel as the client. The key authenticates the two ends; it does not
// encrypt or sign the disk data that follows.
const (
	linkMagic  = "X360NBD1"
	rolePi     = "x360-netdrive pi"
	roleServer = "x360-netdrive server"
	nonceBytes = 32

	statusServing byte = 0 // the drive is starting
	statusBusy    byte = 1 // another server is already being served
	statusFailed  byte = 2 // the drive could not be started

	sectorBytes      = 4096
	maximumDiskBytes = 17592186040320 // 4 KiB * 2^32 sectors, less one sector

	handshakeTimeout = 10 * time.Second
)

func linkMAC(key, role string, parts ...[]byte) []byte {
	mac := hmac.New(sha256.New, []byte(key))
	mac.Write([]byte(role))
	for _, part := range parts {
		mac.Write(part)
	}
	return mac.Sum(nil)
}

// handshake authenticates both ends and returns the size of the drive the server offers.
func handshake(conn io.ReadWriter, key string) (uint64, error) {
	hello := make([]byte, len(linkMagic)+nonceBytes)
	if _, err := io.ReadFull(conn, hello); err != nil {
		return 0, fmt.Errorf("read greeting: %w", err)
	}
	if string(hello[:len(linkMagic)]) != linkMagic {
		return 0, errors.New("not an X360 NetDrive server")
	}
	serverNonce := hello[len(linkMagic):]
	piNonce := make([]byte, nonceBytes)
	if _, err := rand.Read(piNonce); err != nil {
		return 0, err
	}
	if _, err := conn.Write(append(piNonce, linkMAC(key, rolePi, serverNonce, piNonce)...)); err != nil {
		return 0, err
	}
	offer := make([]byte, 12+sha256.Size)
	if _, err := io.ReadFull(conn, offer); err != nil {
		return 0, fmt.Errorf("the server offered no drive, as one holding another key does: %w", err)
	}
	if !hmac.Equal(offer[12:], linkMAC(key, roleServer, serverNonce, piNonce, offer[:12])) {
		return 0, errors.New("the server does not hold this Pi's key")
	}
	driveBytes := binary.BigEndian.Uint64(offer[:8])
	if binary.BigEndian.Uint32(offer[8:12]) != sectorBytes || driveBytes == 0 ||
		driveBytes > maximumDiskBytes || driveBytes%sectorBytes != 0 {
		return 0, fmt.Errorf("unsupported drive: %d bytes in %d-byte sectors",
			driveBytes, binary.BigEndian.Uint32(offer[8:12]))
	}
	return driveBytes, nil
}

// driveFunc presents the disk behind conn as the USB drive and returns when the connection ends or
// ctx is done. It calls accept once the drive is about to start and must not write to conn after that.
type driveFunc func(ctx context.Context, conn *net.TCPConn, driveBytes uint64, accept func() error) error

// agent serves one authenticated server at a time.
type agent struct {
	key     string
	serve   driveFunc
	serving atomic.Bool
}

// run accepts servers until the listener is closed, then waits for the drive to be put away.
func (a *agent) run(ctx context.Context, listener net.Listener) {
	var sessions sync.WaitGroup
	defer sessions.Wait()
	for {
		conn, err := listener.Accept()
		if err != nil {
			if ctx.Err() == nil {
				log.Printf("stopped accepting servers: %v", err)
			}
			return
		}
		sessions.Add(1)
		go func() {
			defer sessions.Done()
			a.handle(ctx, conn.(*net.TCPConn))
		}()
	}
}

func (a *agent) handle(ctx context.Context, conn *net.TCPConn) {
	defer conn.Close()
	conn.SetDeadline(time.Now().Add(handshakeTimeout))
	driveBytes, err := handshake(conn, a.key)
	if err != nil {
		log.Printf("Refused %s: %v", conn.RemoteAddr(), err)
		return
	}
	// The slot is taken only by a server that has proved it holds the key.
	if !a.serving.CompareAndSwap(false, true) {
		conn.Write([]byte{statusBusy})
		return
	}
	defer a.serving.Store(false)
	// A server that vanishes without closing the connection is noticed within about half a minute.
	conn.SetKeepAliveConfig(net.KeepAliveConfig{Enable: true, Idle: 10 * time.Second, Interval: 5 * time.Second, Count: 3})
	accepted := false
	log.Printf("Server %s connected with a %d-byte drive.", conn.RemoteAddr(), driveBytes)
	err = a.serve(ctx, conn, driveBytes, func() error {
		accepted = true
		_, err := conn.Write([]byte{statusServing})
		// From here on the connection belongs to the kernel.
		conn.SetDeadline(time.Time{})
		return err
	})
	if !accepted {
		conn.Write([]byte{statusFailed})
		log.Printf("Could not present the drive of server %s: %v", conn.RemoteAddr(), err)
		return
	}
	log.Printf("Server %s disconnected; the drive is detached: %v", conn.RemoteAddr(), err)
}
