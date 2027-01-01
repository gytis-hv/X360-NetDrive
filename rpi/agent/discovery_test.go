package main

import (
	"net"
	"strings"
	"testing"
	"time"
)

// The server's PiDiscoveryTests parse this same reply.
func TestDiscoveryReplyMatchesTheServer(t *testing.T) {
	probe := []byte(strings.Repeat("ab", 32))
	reply := discoveryReply(testKey, probe, 49833, "192.168.1.20")
	if !isProbe(probe) || reply != "49833:192.168.1.20:98a845667de1c3fba4859457cf0a3eefa4daa9a2a8aaf57d221244e7882db886" {
		t.Fatalf("reply %q", reply)
	}
}

func TestDiscoveryIgnoresMalformedProbes(t *testing.T) {
	for _, probe := range []string{"", "ab", strings.Repeat("zz", 32), strings.Repeat("ab", 33)} {
		if isProbe([]byte(probe)) {
			t.Errorf("%q was taken for a probe", probe)
		}
	}
}

func TestDiscoveryAnswersWithTheAddressTheSenderCanReach(t *testing.T) {
	probes, err := net.ListenPacket("udp4", "127.0.0.1:0")
	if err != nil {
		t.Fatal(err)
	}
	go serveDiscovery(probes, testKey, 49833)
	client, err := net.Dial("udp4", probes.LocalAddr().String())
	if err != nil {
		t.Fatal(err)
	}
	defer client.Close()
	defer probes.Close()
	nonce := strings.Repeat("cd", 32)
	client.SetDeadline(time.Now().Add(5 * time.Second))
	// The malformed datagram gets no answer, so the first thing to arrive answers the probe after it.
	client.Write([]byte("not a probe"))
	client.Write([]byte(nonce))
	buf := make([]byte, 256)
	n, err := client.Read(buf)
	if err != nil {
		t.Fatal(err)
	}
	want := discoveryReply(testKey, []byte(nonce), 49833, "127.0.0.1")
	if string(buf[:n]) != want {
		t.Fatalf("reply %q, want %q", buf[:n], want)
	}
}

func TestListenPortRequiresAFixedPort(t *testing.T) {
	if port, err := listenPort(":49833"); err != nil || port != 49833 {
		t.Fatalf("port %d, error %v", port, err)
	}
	for _, listen := range []string{"49833", ":0", ":http", ":70000"} {
		if _, err := listenPort(listen); err == nil {
			t.Errorf("%q was accepted", listen)
		}
	}
}
