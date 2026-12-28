package main

import (
	"context"
	"crypto/sha256"
	"errors"
	"flag"
	"fmt"
	"log"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"strings"
	"sync"
	"time"
)

const sourceUnit = "x360-netdrive-source.service"
const usbUnit = "x360-netdrive.service"

type commandRunner func(context.Context, string, ...string) (string, error)

type controller struct {
	tokenHash  [32]byte
	configFile string
	client     *http.Client
	run        commandRunner
	mu         sync.Mutex
}

type unitState struct {
	ActiveState string
	SubState    string
	Result      string
}

func runCommand(ctx context.Context, name string, args ...string) (string, error) {
	output, err := exec.CommandContext(ctx, name, args...).CombinedOutput()
	if err != nil {
		return string(output), fmt.Errorf("%s failed: %w: %s", name, err, strings.TrimSpace(string(output)))
	}
	return string(output), nil
}

func newController(token, stateDir string, run commandRunner) (*controller, error) {
	if !regexp.MustCompile(`^[A-Za-z0-9_-]{32,128}$`).MatchString(token) {
		return nil, errors.New("admin token must contain 32-128 ASCII letters, digits, underscores or hyphens")
	}
	return &controller{
		tokenHash:  sha256.Sum256([]byte(token)),
		configFile: filepath.Join(stateDir, "selection.json"),
		client:     discoveryClient(),
		run:        run,
	}, nil
}

func (c *controller) unit(ctx context.Context, name string) (unitState, error) {
	output, err := c.run(ctx, "systemctl", "show", name,
		"--property=ActiveState,SubState,Result", "--no-pager")
	if err != nil {
		return unitState{}, err
	}
	var state unitState
	for _, line := range strings.Split(output, "\n") {
		key, value, _ := strings.Cut(line, "=")
		switch key {
		case "ActiveState":
			state.ActiveState = value
		case "SubState":
			state.SubState = value
		case "Result":
			state.Result = value
		}
	}
	if state.ActiveState == "" {
		return state, fmt.Errorf("missing service state for %s", name)
	}
	return state, nil
}

func (c *controller) apply(ctx context.Context, selected *selection) error {
	if selected != nil {
		if _, err := discoverSelection(ctx, c.client, *selected); err != nil {
			return err
		}
	}
	for _, unit := range []string{usbUnit, sourceUnit} {
		if _, err := c.run(ctx, "systemctl", "stop", unit); err != nil {
			return err
		}
	}
	if err := saveSelection(c.configFile, selected); err != nil {
		return fmt.Errorf("USB is detached; could not persist the selection: %w", err)
	}
	if selected != nil {
		if _, err := c.run(ctx, "systemctl", "start", "--no-block", usbUnit); err != nil {
			return fmt.Errorf("selection saved, but USB startup failed: %w", err)
		}
	}
	return nil
}

func main() {
	listen := flag.String("listen", ":8080", "LAN listen address")
	tokenFile := flag.String("token-file", "/boot/firmware/x360-admin-token.txt", "shared token file")
	stateDir := flag.String("state-dir", "/run/x360-netdrive", "runtime source directory")
	configFile := flag.String("config-file", "/boot/firmware/x360-netdrive/selection.json", "persistent selection")
	prepare := flag.Bool("prepare-sources", false, "resolve the saved selection for the source service")
	flag.Parse()
	if *prepare {
		ctx, cancel := context.WithTimeout(context.Background(), 50*time.Second)
		defer cancel()
		if err := prepareSources(ctx, *configFile, *stateDir, discoveryClient()); err != nil {
			log.Fatal(err)
		}
		return
	}
	token, err := os.ReadFile(*tokenFile)
	if err != nil {
		log.Fatalf("read shared token: %v", err)
	}
	tokenText := strings.TrimSpace(string(token))
	control, err := newController(tokenText, *stateDir, runCommand)
	if err != nil {
		log.Fatal(err)
	}
	control.configFile = *configFile
	if err := advertiseAgent(tokenText, *listen); err != nil {
		log.Fatal(err)
	}
	server := &http.Server{
		Addr: *listen, Handler: http.HandlerFunc(control.agentHandler), ReadHeaderTimeout: 5 * time.Second,
		ReadTimeout: 10 * time.Second, WriteTimeout: 75 * time.Second,
		IdleTimeout: 30 * time.Second, MaxHeaderBytes: 8192,
	}
	log.Printf("Control agent listening on %s; use only on a trusted LAN or behind HTTPS.", *listen)
	log.Fatal(server.ListenAndServe())
}
