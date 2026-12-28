package main

import (
	"context"
	"crypto/hmac"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log"
	"net"
	"net/http"
	"os"
	"strconv"
	"strings"
	"time"
)

func advertiseAgent(token, listen string) error {
	_, portText, err := net.SplitHostPort(listen)
	if err != nil {
		return fmt.Errorf("invalid agent listen address: %w", err)
	}
	port, err := strconv.Atoi(portText)
	if err != nil || port < 1 || port > 65535 {
		return errors.New("agent listen address must specify a fixed port")
	}
	serial, err := os.ReadFile("/sys/firmware/devicetree/base/serial-number")
	if err != nil {
		return fmt.Errorf("read Pi serial for discovery: %w", err)
	}
	serialText := strings.TrimSpace(strings.TrimRight(string(serial), "\x00"))
	if serialText == "" {
		return errors.New("Pi serial is empty")
	}
	identityHash := sha256.Sum256([]byte(serialText))
	identity := hex.EncodeToString(identityHash[:16])
	conn, err := net.ListenPacket("udp4", ":49832")
	if err != nil {
		return fmt.Errorf("start agent discovery: %w", err)
	}
	go func() {
		defer conn.Close()
		buf := make([]byte, 128)
		for {
			n, remote, err := conn.ReadFrom(buf)
			if err != nil {
				log.Printf("agent discovery stopped: %v", err)
				return
			}
			nonce := string(buf[:n])
			if len(nonce) != 64 {
				continue
			}
			if _, err := hex.DecodeString(nonce); err != nil {
				continue
			}
			mac := hmac.New(sha256.New, []byte(token))
			fmt.Fprintf(mac, "%s:%d:%s", nonce, port, identity)
			reply := fmt.Sprintf("%d:%s:%x", port, identity, mac.Sum(nil))
			if _, err := conn.WriteTo([]byte(reply), remote); err != nil {
				log.Printf("reply to discovery: %v", err)
			}
		}
	}()
	return nil
}

func (c *controller) agentHandler(w http.ResponseWriter, r *http.Request) {
	w.Header().Set("Cache-Control", "no-store")
	if !strings.HasPrefix(r.Header.Get("Authorization"), "Bearer ") {
		http.Error(w, "Unauthorized", http.StatusUnauthorized)
		return
	}
	hash := sha256.Sum256([]byte(strings.TrimPrefix(r.Header.Get("Authorization"), "Bearer ")))
	if subtle.ConstantTimeCompare(hash[:], c.tokenHash[:]) != 1 {
		http.Error(w, "Unauthorized", http.StatusUnauthorized)
		return
	}
	ctx, cancel := context.WithTimeout(r.Context(), 65*time.Second)
	defer cancel()
	switch {
	case r.Method == http.MethodGet && r.URL.Path == "/agent/status":
		source, err := c.unit(ctx, sourceUnit)
		if err != nil {
			http.Error(w, err.Error(), http.StatusServiceUnavailable)
			return
		}
		usb, err := c.unit(ctx, usbUnit)
		if err != nil {
			http.Error(w, err.Error(), http.StatusServiceUnavailable)
			return
		}
		w.Header().Set("Content-Type", "application/json")
		json.NewEncoder(w).Encode(map[string]any{"agent": "x360-netdrive", "source": source, "usb": usb})
	case r.Method == http.MethodPost && (r.URL.Path == "/agent/mount" || r.URL.Path == "/agent/unmount"):
		if !strings.HasPrefix(r.Header.Get("Content-Type"), "application/json") {
			http.Error(w, "Expected application/json", http.StatusUnsupportedMediaType)
			return
		}
		var request struct {
			ServerURL string   `json:"serverUrl"`
			Games     []string `json:"games"`
			Confirm   bool     `json:"confirm"`
		}
		decoder := json.NewDecoder(http.MaxBytesReader(w, r.Body, 65536))
		decoder.DisallowUnknownFields()
		if err := decoder.Decode(&request); err != nil {
			http.Error(w, "Invalid mount request", http.StatusBadRequest)
			return
		}
		if err := decoder.Decode(new(any)); err != io.EOF {
			http.Error(w, "Unexpected trailing data", http.StatusBadRequest)
			return
		}
		if !request.Confirm || (r.URL.Path == "/agent/mount" && request.Games == nil) {
			http.Error(w, "An idle Xbox confirmation and game selection are required", http.StatusBadRequest)
			return
		}
		if !c.mu.TryLock() {
			http.Error(w, "Another control action is running", http.StatusConflict)
			return
		}
		var err error
		if r.URL.Path == "/agent/unmount" {
			err = c.apply(ctx, nil)
		} else {
			err = c.apply(ctx, &selection{ServerURL: request.ServerURL, Games: request.Games})
		}
		c.mu.Unlock()
		if err != nil {
			http.Error(w, err.Error(), http.StatusBadRequest)
			return
		}
		w.WriteHeader(http.StatusNoContent)
	default:
		http.NotFound(w, r)
	}
}
