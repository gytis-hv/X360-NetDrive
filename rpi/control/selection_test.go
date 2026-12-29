package main

import (
	"context"
	"fmt"
	"io"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

type manifestRoundTripper struct {
	body string
}

func (transport manifestRoundTripper) RoundTrip(request *http.Request) (*http.Response, error) {
	return &http.Response{
		StatusCode: http.StatusOK,
		Header:     http.Header{"Content-Type": []string{"application/json"}},
		Body:       io.NopCloser(strings.NewReader(transport.body)),
		Request:    request,
	}, nil
}

func manifestClient(body string) *http.Client {
	return &http.Client{Transport: manifestRoundTripper{body: body}}
}

func TestDiscoverSelectionRejectsUnsafeDiskManifests(t *testing.T) {
	tests := []struct {
		name     string
		disk     string
		bytes    int64
		sector   int
		readOnly bool
		godOnly  bool
	}{
		{"foreign origin", "http://other.test/exports/123456789012345678901234/disk", 8192, 4096, true, true},
		{"numbered disk", "/exports/123456789012345678901234/disk-1", 8192, 4096, true, true},
		{"query", "/exports/123456789012345678901234/disk?x=1", 8192, 4096, true, true},
		{"unaligned", "/exports/123456789012345678901234/disk", 8193, 4096, true, true},
		{"too large", "/exports/123456789012345678901234/disk", 17592186044416, 4096, true, true},
		{"empty", "/exports/123456789012345678901234/disk", 0, 4096, true, true},
		{"writable", "/exports/123456789012345678901234/disk", 8192, 4096, false, true},
	}
	for _, tc := range tests {
		t.Run(tc.name, func(t *testing.T) {
			body := fmt.Sprintf(`{"disk":%q,"diskBytes":%d,"sectorBytes":%d,"readOnly":%t,"godOnly":%t}`,
				tc.disk, tc.bytes, tc.sector, tc.readOnly, tc.godOnly)
			_, err := discoverSelection(context.Background(), manifestClient(body), selection{
				ServerURL: "http://server.test", Games: []string{},
			})
			if err == nil {
				t.Fatal("unsafe disk manifest accepted")
			}
		})
	}
}

func TestDiscoverSelectionRejectsLegacy512AndAcceptsOnlyValidatedGodOnly4KManifests(t *testing.T) {
	tests := []struct {
		name     string
		bytes    int64
		sector   int
		readOnly bool
		godOnly  bool
		wantErr  bool
	}{
		{"legacy 512 maximum", 2199023255040, 512, true, false, true},
		{"512 with GOD-only flag", 2199023255040, 512, true, true, true},
		{"missing sector", 8192, 0, true, true, true},
		{"4K minimum", 4096, 4096, true, true, false},
		{"4K aligned interior", 8192, 4096, true, true, false},
		{"4K 4 TiB padding boundary", 4398046507008, 4096, true, true, false},
		{"4K maximum", 17592186040320, 4096, true, true, false},
		{"4K exceeds maximum by one sector", 17592186044416, 4096, true, true, true},
		{"4K unaligned", 4608, 4096, true, true, true},
		{"4K writable", 8192, 4096, false, true, true},
		{"4K not GOD-only", 8192, 4096, true, false, true},
		{"unsupported sector size", 8192, 2048, true, true, true},
	}
	for _, tc := range tests {
		t.Run(tc.name, func(t *testing.T) {
			body := fmt.Sprintf(`{"disk":"/exports/123456789012345678901234/disk","diskBytes":%d,"sectorBytes":%d,"readOnly":%t,"godOnly":%t}`,
				tc.bytes, tc.sector, tc.readOnly, tc.godOnly)
			address, err := discoverSelection(context.Background(), manifestClient(body), selection{
				ServerURL: "http://server.test", Games: []string{},
			})
			if tc.wantErr {
				if err == nil {
					t.Fatal("invalid disk geometry accepted")
				}
				return
			}
			if err != nil {
				t.Fatalf("valid disk geometry rejected: %v", err)
			}
			if address != "http://server.test/exports/123456789012345678901234/disk" {
				t.Fatalf("unexpected disk URL %q", address)
			}
		})
	}
}

func TestPrepareSourcesWritesExplicitFourKilobyteGeometry(t *testing.T) {
	body := `{"disk":"/exports/123456789012345678901234/disk","diskBytes":8192,"sectorBytes":4096,"readOnly":true,"godOnly":true}`
	dir := t.TempDir()
	config := filepath.Join(dir, "selection.json")
	state := filepath.Join(dir, "state")
	if err := saveSelection(config, &selection{ServerURL: "http://server.test", Games: []string{}}); err != nil {
		t.Fatal(err)
	}
	if err := prepareSources(context.Background(), config, state, manifestClient(body)); err != nil {
		t.Fatalf("prepare source: %v", err)
	}
	got, err := os.ReadFile(filepath.Join(state, "source.conf"))
	if err != nil {
		t.Fatal(err)
	}
	want := "DISK_URL='http://server.test/exports/123456789012345678901234/disk'\nSECTOR_BYTES=4096\n"
	if string(got) != want {
		t.Fatalf("source config = %q, want %q", got, want)
	}
}

func TestSelectionRejectsMalformedSavedStateWithoutReplacingRuntimeConfig(t *testing.T) {
	dir := t.TempDir()
	path := filepath.Join(dir, "selection.json")
	state := filepath.Join(dir, "state")
	if err := os.Mkdir(state, 0700); err != nil {
		t.Fatal(err)
	}
	runtime := filepath.Join(state, "source.conf")
	if err := os.WriteFile(runtime, []byte("prior"), 0600); err != nil {
		t.Fatal(err)
	}
	for _, data := range []string{
		`{"serverUrl":"http://example.test","games":null}`,
		`{"serverUrl":"http://example.test","games":["bad"]}`,
		`{"serverUrl":"http://example.test/path","games":[]}`,
		`{"serverUrl":"http://example.test","games":[]} {}`,
		`{"serverUrl":"http://example.test","games":[],"extra":true}`,
	} {
		if err := os.WriteFile(path, []byte(data), 0600); err != nil {
			t.Fatal(err)
		}
		if err := prepareSources(context.Background(), path, state, discoveryClient()); err == nil {
			t.Fatalf("invalid state accepted: %s", data)
		}
		got, err := os.ReadFile(runtime)
		if err != nil || string(got) != "prior" {
			t.Fatalf("invalid state changed runtime source: %q %v", got, err)
		}
	}
}

func TestMountStopFailurePreservesSavedSelection(t *testing.T) {
	var calls []string
	c := testController(t, func(_ context.Context, name string, args ...string) (string, error) {
		calls = append(calls, name+" "+strings.Join(args, " "))
		return "", fmt.Errorf("stop failed")
	})
	c.client = manifestClient(`{"disk":"/exports/123456789012345678901234/disk","diskBytes":8192,"readOnly":true,"sectorBytes":4096,"godOnly":true}`)
	old := &selection{ServerURL: "http://old.test", Games: []string{}}
	if err := saveSelection(c.configFile, old); err != nil {
		t.Fatal(err)
	}
	if err := c.apply(context.Background(), &selection{ServerURL: "http://server.test", Games: []string{}}); err == nil {
		t.Fatal("stop failure was hidden")
	}
	got, err := loadSelection(c.configFile)
	if err != nil || got == nil || got.ServerURL != old.ServerURL || len(calls) != 1 {
		t.Fatalf("stop failure changed state or stopped more services: %+v %v %v", got, err, calls)
	}
}
