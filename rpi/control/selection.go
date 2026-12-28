package main

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"mime"
	"net/http"
	"net/url"
	"os"
	"path/filepath"
	"regexp"
	"strings"
	"time"
)

type selection struct {
	ServerURL string   `json:"serverUrl"`
	Games     []string `json:"games"`
}

var diskPathPattern = regexp.MustCompile(`^/exports/[0-9a-f]{24}/disk$`)
var gameIDPattern = regexp.MustCompile(`^[0-9a-f]{24}$`)

func (s selection) validate() (*url.URL, error) {
	if len(s.ServerURL) > 2048 || strings.ContainsAny(s.ServerURL, "\r\n\t\x00") {
		return nil, errors.New("server URL is too long or contains control characters")
	}
	u, err := url.Parse(s.ServerURL)
	if err != nil || u.Hostname() == "" || u.User != nil || u.Fragment != "" || u.RawQuery != "" ||
		(u.Path != "" && u.Path != "/") || (u.Scheme != "http" && u.Scheme != "https") {
		return nil, errors.New("server URL must be an HTTP(S) origin without credentials")
	}
	if s.Games == nil {
		return nil, errors.New("game selection is required")
	}
	seen := make(map[string]bool)
	for _, id := range s.Games {
		if !gameIDPattern.MatchString(id) || seen[id] {
			return nil, errors.New("game selection contains an invalid or duplicate ID")
		}
		seen[id] = true
	}
	return u, nil
}

func loadSelection(path string) (*selection, error) {
	data, err := os.ReadFile(path)
	if os.IsNotExist(err) {
		return nil, nil
	}
	if err != nil {
		return nil, fmt.Errorf("read saved selection: %w", err)
	}
	if len(data) > 1024*1024 {
		return nil, errors.New("saved selection exceeds 1 MiB")
	}
	var selected *selection
	decoder := json.NewDecoder(bytes.NewReader(data))
	decoder.DisallowUnknownFields()
	if err := decoder.Decode(&selected); err != nil {
		return nil, fmt.Errorf("invalid saved selection: %w", err)
	}
	if err := decoder.Decode(new(any)); err != io.EOF {
		return nil, errors.New("saved selection contains trailing data")
	}
	if selected != nil {
		if _, err := selected.validate(); err != nil {
			return nil, fmt.Errorf("invalid saved selection: %w", err)
		}
	}
	return selected, nil
}

func atomicWrite(path string, data []byte) error {
	if err := os.MkdirAll(filepath.Dir(path), 0700); err != nil {
		return err
	}
	temp, err := os.CreateTemp(filepath.Dir(path), ".x360-*")
	if err != nil {
		return err
	}
	defer os.Remove(temp.Name())
	if _, err := temp.Write(data); err != nil {
		temp.Close()
		return err
	}
	if err := temp.Sync(); err != nil {
		temp.Close()
		return err
	}
	if err := temp.Close(); err != nil {
		return err
	}
	return os.Rename(temp.Name(), path)
}

func saveSelection(path string, selected *selection) error {
	if selected != nil {
		if _, err := selected.validate(); err != nil {
			return err
		}
	}
	data, err := json.Marshal(selected)
	if err != nil {
		return err
	}
	return atomicWrite(path, append(data, '\n'))
}

func discoveryClient() *http.Client {
	return &http.Client{
		Timeout: 45 * time.Second,
		CheckRedirect: func(req *http.Request, via []*http.Request) error {
			if len(via) >= 5 || req.URL.Scheme != via[0].URL.Scheme || req.URL.Host != via[0].URL.Host {
				return errors.New("server redirects must stay on the same origin (maximum five redirects)")
			}
			return nil
		},
	}
}

type diskSource struct {
	URL         string
	SectorBytes int
}

func discoverSelection(ctx context.Context, client *http.Client, selected selection) (string, error) {
	disk, err := discoverDisk(ctx, client, selected)
	return disk.URL, err
}

func discoverDisk(ctx context.Context, client *http.Client, selected selection) (diskSource, error) {
	base, err := selected.validate()
	if err != nil {
		return diskSource{}, err
	}
	body, err := json.Marshal(struct {
		Games []string `json:"games"`
	}{Games: selected.Games})
	if err != nil {
		return diskSource{}, err
	}
	req, err := http.NewRequestWithContext(ctx, http.MethodPost,
		base.ResolveReference(&url.URL{Path: "/selections"}).String(), bytes.NewReader(body))
	if err != nil {
		return diskSource{}, err
	}
	req.Header.Set("Accept", "application/json")
	req.Header.Set("Content-Type", "application/json")
	resp, err := client.Do(req)
	if err != nil {
		return diskSource{}, fmt.Errorf("request selected disk: %w", err)
	}
	defer resp.Body.Close()
	if resp.StatusCode != http.StatusOK {
		message, _ := io.ReadAll(io.LimitReader(resp.Body, 4096))
		return diskSource{}, fmt.Errorf("game selection returned HTTP %d: %s", resp.StatusCode, strings.TrimSpace(string(message)))
	}
	mediaType, _, _ := mime.ParseMediaType(resp.Header.Get("Content-Type"))
	if mediaType != "application/json" {
		return diskSource{}, errors.New("server returned a non-JSON disk manifest")
	}
	var manifest struct {
		Disk        string `json:"disk"`
		DiskBytes   int64  `json:"diskBytes"`
		ReadOnly    bool   `json:"readOnly"`
		SectorBytes int    `json:"sectorBytes"`
		GodOnly     bool   `json:"godOnly"`
	}
	if err := json.NewDecoder(io.LimitReader(resp.Body, 1024*1024)).Decode(&manifest); err != nil {
		return diskSource{}, fmt.Errorf("invalid disk manifest: %w", err)
	}
	maximumBytes := int64(2199023255040)
	if manifest.SectorBytes == 4096 && manifest.GodOnly {
		maximumBytes = 17592186040320
	} else if manifest.SectorBytes != 512 {
		return diskSource{}, errors.New("server returned unsupported disk geometry; 4K requires a GOD-only export")
	}
	disk, err := base.Parse(manifest.Disk)
	if manifest.Disk == "" || err != nil || disk.Scheme != base.Scheme || disk.Host != base.Host ||
		disk.User != nil || !diskPathPattern.MatchString(disk.Path) || disk.RawQuery != "" ||
		disk.Fragment != "" || !manifest.ReadOnly || manifest.DiskBytes <= 0 ||
		manifest.DiskBytes > maximumBytes || manifest.DiskBytes%int64(manifest.SectorBytes) != 0 {
		return diskSource{}, errors.New("server returned an invalid read-only disk manifest")
	}
	return diskSource{URL: disk.String(), SectorBytes: manifest.SectorBytes}, nil
}

func prepareSources(ctx context.Context, configFile, stateDir string, client *http.Client) error {
	selected, err := loadSelection(configFile)
	if err != nil {
		return err
	}
	address := ""
	sectorBytes := 512
	if selected != nil {
		var disk diskSource
		disk, err = discoverDisk(ctx, client, *selected)
		if err != nil {
			return err
		}
		address = disk.URL
		sectorBytes = disk.SectorBytes
	}
	quoted := "'" + strings.ReplaceAll(address, "'", "'\"'\"'") + "'"
	config := "DISK_URL=" + quoted + "\n"
	if sectorBytes == 4096 {
		config += "SECTOR_BYTES=4096\n"
	}
	return atomicWrite(filepath.Join(stateDir, "source.conf"), []byte(config))
}
