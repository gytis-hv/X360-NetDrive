package main

import (
	"crypto/hmac"
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"fmt"
	"log"
	"net"
	"strconv"
)

const discoveryPort = ":49832"

func listenPort(listen string) (int, error) {
	_, portText, err := net.SplitHostPort(listen)
	if err != nil {
		return 0, fmt.Errorf("invalid listen address: %w", err)
	}
	port, err := strconv.Atoi(portText)
	if err != nil || port < 1 || port > 65535 {
		return 0, errors.New("the listen address must specify a fixed port")
	}
	return port, nil
}

// isProbe reports whether a datagram is a server's probe: a nonce of 64 hex digits.
func isProbe(datagram []byte) bool {
	if len(datagram) != 64 {
		return false
	}
	_, err := hex.DecodeString(string(datagram))
	return err == nil
}

// discoveryReply authenticates this agent to the sender of a probe's nonce. The reply names the
// address and port servers should connect to and signs both, so a server connects only there and
// never to whichever host a reply happened to arrive from.
func discoveryReply(key string, nonce []byte, port int, address string) string {
	mac := hmac.New(sha256.New, []byte(key))
	fmt.Fprintf(mac, "%s:%d:%s", nonce, port, address)
	return fmt.Sprintf("%d:%s:%x", port, address, mac.Sum(nil))
}

// localAddressFor returns the IPv4 address this Pi would use to reach remote. Nothing is sent:
// connecting a UDP socket only asks the kernel which interface routes there.
func localAddressFor(remote net.Addr) (string, error) {
	conn, err := net.Dial("udp4", remote.String())
	if err != nil {
		return "", err
	}
	defer conn.Close()
	local, ok := conn.LocalAddr().(*net.UDPAddr)
	if !ok || local.IP.To4() == nil {
		return "", errors.New("no IPv4 address routes to the sender")
	}
	return local.IP.To4().String(), nil
}

func serveDiscovery(conn net.PacketConn, key string, port int) {
	defer conn.Close()
	buf := make([]byte, 128)
	for {
		n, remote, err := conn.ReadFrom(buf)
		if err != nil {
			log.Printf("discovery stopped: %v", err)
			return
		}
		// Anything on the network can send a datagram here; only a well-formed probe costs a lookup.
		if !isProbe(buf[:n]) {
			continue
		}
		address, err := localAddressFor(remote)
		if err != nil {
			log.Printf("find address for discovery reply: %v", err)
			continue
		}
		reply := discoveryReply(key, buf[:n], port, address)
		if _, err := conn.WriteTo([]byte(reply), remote); err != nil {
			log.Printf("reply to discovery: %v", err)
		}
	}
}
