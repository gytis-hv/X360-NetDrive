package main

import (
	"context"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"reflect"
	"strings"
	"testing"
)

const testToken = "test-only-admin-token-0123456789abcdef"

func testController(t *testing.T, run commandRunner) *controller {
	t.Helper()
	c, err := newController(testToken, t.TempDir(), run)
	if err != nil {
		t.Fatal(err)
	}
	return c
}

func TestAgentRejectsUnauthorizedAndUnconfirmedMounts(t *testing.T) {
	var calls []string
	c := testController(t, func(_ context.Context, name string, args ...string) (string, error) {
		calls = append(calls, name+" "+strings.Join(args, " "))
		return "", nil
	})
	for _, tc := range []struct {
		token string
		body  string
		code  int
	}{
		{"wrong", `{"serverUrl":"http://example.test","games":[],"confirm":true}`, 401},
		{testToken, `{"serverUrl":"http://example.test","games":[],"confirm":false}`, 400},
		{testToken, `{"serverUrl":"http://example.test","games":null,"confirm":true}`, 400},
	} {
		req := httptest.NewRequest(http.MethodPost, "/agent/mount", strings.NewReader(tc.body))
		req.Header.Set("Authorization", "Bearer "+tc.token)
		req.Header.Set("Content-Type", "application/json")
		res := httptest.NewRecorder()
		c.agentHandler(res, req)
		if res.Code != tc.code {
			t.Fatalf("got status %d, want %d: %s", res.Code, tc.code, res.Body.String())
		}
	}
	if len(calls) != 0 {
		t.Fatalf("rejected requests touched services: %v", calls)
	}
}

func TestAgentMountPreflightsBeforeDisconnecting(t *testing.T) {
	ok := false
	source := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if !ok {
			http.Error(w, "unavailable", http.StatusServiceUnavailable)
			return
		}

		if r.Method != http.MethodPost || r.URL.Path != "/selections" {
			t.Errorf("unexpected request: %s %s", r.Method, r.URL.Path)
		}
		w.Header().Set("Content-Type", "application/json")
		w.Write([]byte(`{"disk":"/exports/123456789012345678901234/disk","diskBytes":8192,"readOnly":true,"sectorBytes":4096,"godOnly":true}`))
	}))
	defer source.Close()
	var calls []string
	c := testController(t, func(_ context.Context, name string, args ...string) (string, error) {
		calls = append(calls, name+" "+strings.Join(args, " "))
		return "", nil
	})
	mount := func() *httptest.ResponseRecorder {
		req := httptest.NewRequest(http.MethodPost, "/agent/mount", strings.NewReader(
			`{"serverUrl":"`+source.URL+`","games":[],"confirm":true}`))
		req.Header.Set("Authorization", "Bearer "+testToken)
		req.Header.Set("Content-Type", "application/json")
		res := httptest.NewRecorder()
		c.agentHandler(res, req)
		return res
	}
	if res := mount(); res.Code != 400 || len(calls) != 0 {
		t.Fatalf("failed preflight detached USB: %d %v", res.Code, calls)
	}
	ok = true
	if res := mount(); res.Code != 204 {
		t.Fatalf("mount failed: %d %s", res.Code, res.Body.String())
	}
	want := []string{"systemctl stop " + usbUnit, "systemctl stop " + sourceUnit, "systemctl start --no-block " + usbUnit}
	if !reflect.DeepEqual(calls, want) {
		t.Fatalf("incorrect mount sequence: %v", calls)
	}
	s, err := loadSelection(c.configFile)
	if err != nil || s == nil || s.ServerURL != source.URL || s.Games == nil || len(s.Games) != 0 {
		t.Fatalf("selection was not persisted for reconnect: %+v %v", s, err)
	}
	stateDir := t.TempDir()
	if err := prepareSources(context.Background(), c.configFile, stateDir, c.client); err != nil {
		t.Fatal(err)
	}
	config, err := os.ReadFile(filepath.Join(stateDir, "source.conf"))
	if err != nil || string(config) != "DISK_URL='"+source.URL+"/exports/123456789012345678901234/disk'\nSECTOR_BYTES=4096\n" {
		t.Fatalf("reconnect did not restore the selection: %q %v", config, err)
	}
}

func TestAgentUnmountClearsActiveSource(t *testing.T) {
	var calls []string
	c := testController(t, func(_ context.Context, name string, args ...string) (string, error) {
		calls = append(calls, name+" "+strings.Join(args, " "))
		return "", nil
	})
	if err := saveSelection(c.configFile, &selection{ServerURL: "http://server.test", Games: []string{}}); err != nil {
		t.Fatal(err)
	}
	req := httptest.NewRequest(http.MethodPost, "/agent/unmount", strings.NewReader(`{"confirm":true}`))
	req.Header.Set("Authorization", "Bearer "+testToken)
	req.Header.Set("Content-Type", "application/json")
	res := httptest.NewRecorder()
	c.agentHandler(res, req)
	if res.Code != http.StatusNoContent {
		t.Fatalf("unmount failed: %d %s", res.Code, res.Body.String())
	}
	want := []string{"systemctl stop " + usbUnit, "systemctl stop " + sourceUnit}
	if !reflect.DeepEqual(calls, want) {
		t.Fatalf("incorrect unmount sequence: %v", calls)
	}
	s, err := loadSelection(c.configFile)
	if err != nil || s != nil {
		t.Fatalf("unmount did not clear the active source: %+v %v", s, err)
	}
	stateDir := t.TempDir()
	if err := prepareSources(context.Background(), c.configFile, stateDir, c.client); err != nil {
		t.Fatal(err)
	}
	config, err := os.ReadFile(filepath.Join(stateDir, "source.conf"))
	if err != nil || string(config) != "DISK_URL=''\nSECTOR_BYTES=4096\n" {
		t.Fatalf("unmounted source was recreated: %q %v", config, err)
	}
}
