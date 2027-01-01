package main

import (
	"bytes"
	"context"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
	"time"
)

type scriptFixture struct {
	root  string
	calls string
	env   map[string]string
}

func newScriptFixture(t *testing.T, stub string, names ...string) *scriptFixture {
	t.Helper()
	if runtime.GOOS == "windows" {
		t.Skip("Pi shell tests require Linux or WSL")
	}
	root := t.TempDir()
	for _, name := range names {
		if err := os.WriteFile(filepath.Join(root, name), []byte(stub), 0755); err != nil {
			t.Fatal(err)
		}
	}
	return &scriptFixture{
		root: root, calls: filepath.Join(root, "calls"),
		env: map[string]string{"PATH": root + string(os.PathListSeparator) + os.Getenv("PATH")},
	}
}

func (f *scriptFixture) run(t *testing.T, script string, args ...string) (int, string, string) {
	t.Helper()
	ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
	defer cancel()
	cmd := exec.CommandContext(ctx, "bash", append([]string{script}, args...)...)
	cmd.Env = os.Environ()
	for key, value := range f.env {
		cmd.Env = append(cmd.Env, key+"="+value)
	}
	var stdout, stderr bytes.Buffer
	cmd.Stdout, cmd.Stderr = &stdout, &stderr
	err := cmd.Run()
	if ctx.Err() != nil {
		t.Fatalf("script timed out: %v", ctx.Err())
	}
	if err == nil {
		return 0, stdout.String(), stderr.String()
	}
	if exit, ok := err.(*exec.ExitError); ok {
		return exit.ExitCode(), stdout.String(), stderr.String()
	}
	t.Fatal(err)
	return -1, "", ""
}

func (f *scriptFixture) callLog(t *testing.T) string {
	t.Helper()
	data, err := os.ReadFile(f.calls)
	if os.IsNotExist(err) {
		return ""
	}
	if err != nil {
		t.Fatal(err)
	}
	return string(data)
}

func requireContains(t *testing.T, text, part string) {
	t.Helper()
	if !strings.Contains(text, part) {
		t.Fatalf("%q does not contain %q", text, part)
	}
}

func requireAbsent(t *testing.T, text, part string) {
	t.Helper()
	if strings.Contains(text, part) {
		t.Fatalf("%q unexpectedly contains %q", text, part)
	}
}

func requireExit(t *testing.T, actual, expected int, stderr string) {
	t.Helper()
	if actual != expected {
		t.Fatalf("exit code %d, want %d; stderr: %s", actual, expected, stderr)
	}
}

// wifiStub records every command the Wi-Fi script runs and answers the one it reads from. The first
// CONNECT_FAILURES attempts to join a scanned network end with CONNECT_STATUS.
const wifiStub = `#!/bin/bash
printf '%s\n' "${0##*/} $*" >> "$CALLS"
if [ "${0##*/} $*" = 'nmcli -g NAME connection show' ]; then
    printf '%s\n' "${EXISTING:-}"
fi
if [ "${0##*/} $2 $3 $4 $5" = 'nmcli 30 device wifi connect' ]; then
    printf 'x' >> "$CALLS.connects"
    if [ "$(wc -c < "$CALLS.connects")" -le "${CONNECT_FAILURES:-0}" ]; then
        exit "$CONNECT_STATUS"
    fi
fi
`

// runWifi runs the Wi-Fi script against a configuration file and returns what it ran through nmcli.
func runWifi(t *testing.T, config string, env map[string]string) (code int, nmcli []string, stderr string) {
	t.Helper()
	f := newScriptFixture(t, wifiStub, "raspi-config", "rfkill", "nmcli", "ip")
	f.env["CALLS"] = f.calls
	f.env["CONFIG_FILE"] = filepath.Join(f.root, "x360-netdrive.txt")
	for key, value := range env {
		f.env[key] = value
	}
	if err := os.WriteFile(f.env["CONFIG_FILE"], []byte(config), 0600); err != nil {
		t.Fatal(err)
	}
	code, _, stderr = f.run(t, "../scripts/x360-netdrive-wifi.sh")
	for _, call := range strings.Split(f.callLog(t), "\n") {
		if strings.HasPrefix(call, "nmcli ") {
			nmcli = append(nmcli, call)
		}
	}
	return code, nmcli, stderr
}

const wifiConfig = "WIFI_SSID=\"Home Net\"\nWIFI_PASSWORD=\"secret pass\"\nWIFI_COUNTRY=\"LT\"\n"

func TestWifiTakesAnAddressFromTheRouterUnlessOneIsGiven(t *testing.T) {
	for name, address := range map[string]string{
		"not mentioned": "", "empty": "IP_ADDRESS=\"\"\n", "dhcp": "IP_ADDRESS=\"DHCP\"\nIP_GATEWAY=\"192.168.1.1\"\n",
	} {
		t.Run(name, func(t *testing.T) {
			code, nmcli, stderr := runWifi(t, wifiConfig+address, nil)
			requireExit(t, code, 0, stderr)
			want := []string{
				"nmcli radio wifi on",
				"nmcli -g NAME connection show",
				"nmcli --wait 30 device wifi connect Home Net password secret pass name X360NetWiFi",
			}
			if strings.Join(nmcli, "\n") != strings.Join(want, "\n") {
				t.Fatalf("ran %q, want %q", nmcli, want)
			}
		})
	}
}

func TestWifiUsesTheFixedAddressGiven(t *testing.T) {
	for _, tc := range []struct{ name, settings, want string }{
		{"address, gateway and name servers",
			"IP_ADDRESS=\"192.168.1.60/24\"\nIP_GATEWAY=\"192.168.1.1\"\nIP_DNS=\"1.1.1.1, 8.8.8.8\"\n",
			"wifi-sec.key-mgmt wpa-psk wifi-sec.psk secret pass ipv4.method manual ipv4.addresses 192.168.1.60/24 ipv4.gateway 192.168.1.1 ipv4.dns 1.1.1.1,8.8.8.8"},
		{"name servers default to the gateway",
			"IP_ADDRESS=\"10.0.0.7/8\"\nIP_GATEWAY=\"10.0.0.1\"\n",
			"wifi-sec.key-mgmt wpa-psk wifi-sec.psk secret pass ipv4.method manual ipv4.addresses 10.0.0.7/8 ipv4.gateway 10.0.0.1 ipv4.dns 10.0.0.1"},
		{"the prefix defaults to /24 and a gateway is optional",
			"IP_ADDRESS=\"192.168.1.60\"\n",
			"wifi-sec.key-mgmt wpa-psk wifi-sec.psk secret pass ipv4.method manual ipv4.addresses 192.168.1.60/24"},
		{"an open network",
			"WIFI_PASSWORD=\"\"\nIP_ADDRESS=\"192.168.1.60/24\"\n",
			"ipv4.method manual ipv4.addresses 192.168.1.60/24"},
	} {
		t.Run(tc.name, func(t *testing.T) {
			// Windows editors save the file with CRLF line endings.
			code, nmcli, stderr := runWifi(t, strings.ReplaceAll(wifiConfig+tc.settings, "\n", "\r\n"), nil)
			requireExit(t, code, 0, stderr)
			want := []string{
				"nmcli radio wifi on",
				"nmcli -g NAME connection show",
				"nmcli connection add type wifi con-name X360NetWiFi ifname * ssid Home Net " + tc.want,
				"nmcli --wait 30 connection up X360NetWiFi",
			}
			if strings.Join(nmcli, "\n") != strings.Join(want, "\n") {
				t.Fatalf("ran %q, want %q", nmcli, want)
			}
		})
	}
}

func TestWifiRejectsSettingsItCannotApplyBeforeTouchingTheNetwork(t *testing.T) {
	for name, tc := range map[string]struct{ config, complaint string }{
		"no network name":      {"WIFI_SSID=\"\"\n", "WIFI_SSID"},
		"the template's name":  {"WIFI_SSID=\"Your_WiFi_Name\"\n", "WIFI_SSID"},
		"address out of range": {wifiConfig + "IP_ADDRESS=\"192.168.1.300/24\"\n", "IP_ADDRESS"},
		"prefix out of range":  {wifiConfig + "IP_ADDRESS=\"192.168.1.60/33\"\n", "IP_ADDRESS"},
		"a netmask":            {wifiConfig + "IP_ADDRESS=\"192.168.1.60/255.255.255.0\"\n", "IP_ADDRESS"},
		"a word":               {wifiConfig + "IP_ADDRESS=\"static\"\n", "IP_ADDRESS"},
		"a gateway name":       {wifiConfig + "IP_ADDRESS=\"192.168.1.60/24\"\nIP_GATEWAY=\"router\"\n", "IP_GATEWAY"},
		"a name server name":   {wifiConfig + "IP_ADDRESS=\"192.168.1.60/24\"\nIP_DNS=\"1.1.1.1 dns.example\"\n", "IP_DNS"},
	} {
		t.Run(name, func(t *testing.T) {
			code, nmcli, stderr := runWifi(t, tc.config, nil)
			requireExit(t, code, 1, stderr)
			requireContains(t, stderr, tc.complaint)
			if len(nmcli) != 0 {
				t.Fatalf("the network was touched: %q", nmcli)
			}
		})
	}
}

func TestWifiWaitsForTheFirstScanAfterBoot(t *testing.T) {
	const connect = "nmcli --wait 30 device wifi connect Home Net password secret pass name X360NetWiFi"
	const rescan = "nmcli device wifi rescan"
	for name, tc := range map[string]struct {
		failures, status string
		code             int
		want             []string
	}{
		"found on the third scan": {"2", "10", 0, []string{connect, rescan, connect, rescan, connect}},
		"never found": {"99", "10", 10,
			[]string{connect, rescan, connect, rescan, connect, rescan, connect, rescan, connect, rescan, connect}},
		"refused for another reason": {"99", "4", 4, []string{connect}},
	} {
		t.Run(name, func(t *testing.T) {
			code, nmcli, stderr := runWifi(t, wifiConfig, map[string]string{
				"CONNECT_FAILURES": tc.failures, "CONNECT_STATUS": tc.status, "SCAN_WAIT_SECONDS": "0"})
			requireExit(t, code, tc.code, stderr)
			if len(nmcli) < 2 || strings.Join(nmcli[2:], "\n") != strings.Join(tc.want, "\n") {
				t.Fatalf("ran %q, want %q after the first two", nmcli, tc.want)
			}
		})
	}
}

func TestWifiReplacesTheConnectionFromAnEarlierBoot(t *testing.T) {
	code, nmcli, stderr := runWifi(t, wifiConfig, map[string]string{"EXISTING": "X360NetWiFi"})
	requireExit(t, code, 0, stderr)
	if len(nmcli) != 4 || nmcli[2] != "nmcli connection delete X360NetWiFi" {
		t.Fatalf("ran %q", nmcli)
	}
}

const publicImageStub = `#!/bin/bash
set -eu
command=${0##*/}
printf '%s\n' "$command $*" >> "$CALLS"
case "$command $*" in
    'getent passwd')
        printf 'root:x:0:0:root:/root:/bin/bash\n'
        if [ ! -f "$CALLS.deleted" ]; then
            printf '%s' "${EXTRA_PASSWD:-}"
        fi
        ;;
    'userdel --remove pi')
        if [ "${USERDEL_STATUS:-0}" -ne 0 ]; then
            exit "$USERDEL_STATUS"
        fi
        touch "$CALLS.deleted"
        ;;
    'getent shadow root') printf 'root:%s:19000:0:99999:7:::\n' "${ROOT_HASH:-!locked}" ;;
    'passwd -l root') exit "${PASSWD_STATUS:-0}" ;;
    'systemctl mask '*) exit "${MASK_STATUS:-0}" ;;
    'systemctl is-enabled '*) echo "${UNIT_STATE:-masked}"; exit 1 ;;
    *) exit 2 ;;
esac
`

var publicUnits = []string{
	"userconfig.service", "ssh.service", "ssh.socket",
	"getty@.service", "serial-getty@.service",
	"getty@tty1.service", "serial-getty@ttyAMA0.service", "serial-getty@serial0.service",
}

func newPublicImageFixture(t *testing.T) *scriptFixture {
	t.Helper()
	f := newScriptFixture(t, publicImageStub, "getent", "passwd", "systemctl", "userdel")
	f.env["CALLS"] = f.calls
	if err := os.Mkdir(filepath.Join(f.root, "boot"), 0755); err != nil {
		t.Fatal(err)
	}
	return f
}

func (f *scriptFixture) publicImage(t *testing.T, mode string) (int, string) {
	t.Helper()
	code, _, stderr := f.run(t, "../scripts/prepare-public-image.sh", filepath.Join(f.root, "boot"), mode)
	return code, stderr
}

func TestPublicImageLocksRootAndMasksInteractiveServices(t *testing.T) {
	f := newPublicImageFixture(t)
	code, stderr := f.publicImage(t, "prepare")
	requireExit(t, code, 0, stderr)
	calls := f.callLog(t)
	requireContains(t, calls, "passwd -l root\n")
	requireContains(t, calls, "systemctl mask "+strings.Join(publicUnits, " ")+"\n")
	for _, unit := range publicUnits {
		requireContains(t, calls, "systemctl is-enabled "+unit+"\n")
	}
}

func TestPublicImageRejectsUnexpectedAccountsBeforeChangingAccess(t *testing.T) {
	for _, tc := range []struct {
		name    string
		account string
	}{
		{"existing user", "existing:x:1000:1000::/home/existing:/bin/bash\n"},
		{"additional user", "pi:x:1000:1000::/home/pi:/bin/bash\nother:x:1001:1001::/home/other:/bin/bash\n"},
		{"wrong uid", "pi:x:1001:1001::/home/pi:/bin/bash\n"},
		{"wrong home", "pi:x:1000:1000::/home/other:/bin/bash\n"},
	} {
		t.Run(tc.name, func(t *testing.T) {
			f := newPublicImageFixture(t)
			f.env["EXTRA_PASSWD"] = tc.account
			code, stderr := f.publicImage(t, "prepare")
			if code == 0 {
				t.Fatal("unexpected account was accepted")
			}
			requireContains(t, stderr, "interactive user account")
			requireAbsent(t, f.callLog(t), "userdel")
			requireAbsent(t, f.callLog(t), "passwd -l root")
		})
	}
}

func TestPublicImageRemovesPlaceholderBeforeLockingAccess(t *testing.T) {
	f := newPublicImageFixture(t)
	f.env["EXTRA_PASSWD"] = "pi:x:1000:1000::/home/pi:/bin/bash\n"
	code, stderr := f.publicImage(t, "prepare")
	requireExit(t, code, 0, stderr)
	calls := f.callLog(t)
	if remove, lock := strings.Index(calls, "userdel --remove pi\n"), strings.Index(calls, "passwd -l root\n"); remove < 0 || lock <= remove {
		t.Fatalf("placeholder was not removed before locking: %s", calls)
	}
	if strings.Count(calls, "getent passwd\n") != 2 {
		t.Fatalf("accounts were not rechecked after removal: %s", calls)
	}
}

func TestPublicImageSurfacesPlaceholderRemovalFailure(t *testing.T) {
	f := newPublicImageFixture(t)
	f.env["EXTRA_PASSWD"] = "pi:x:1000:1000::/home/pi:/bin/bash\n"
	f.env["USERDEL_STATUS"] = "42"
	code, stderr := f.publicImage(t, "prepare")
	requireExit(t, code, 42, stderr)
	requireAbsent(t, f.callLog(t), "passwd -l root")
}

func TestPublicImageVerificationRejectsPlaceholderWithoutRemovingIt(t *testing.T) {
	f := newPublicImageFixture(t)
	f.env["EXTRA_PASSWD"] = "pi:x:1000:1000::/home/pi:/bin/bash\n"
	code, stderr := f.publicImage(t, "verify")
	if code == 0 {
		t.Fatal("verification accepted placeholder account")
	}
	requireContains(t, stderr, "interactive user account")
	requireAbsent(t, f.callLog(t), "userdel")
}

func TestPublicImageRejectsBootAccountAndSSHMarkers(t *testing.T) {
	for _, marker := range []string{"userconf.txt", "ssh", "ssh.txt"} {
		t.Run(marker, func(t *testing.T) {
			f := newPublicImageFixture(t)
			if err := os.WriteFile(filepath.Join(f.root, "boot", marker), nil, 0600); err != nil {
				t.Fatal(err)
			}
			code, stderr := f.publicImage(t, "prepare")
			if code == 0 {
				t.Fatal("boot marker was accepted")
			}
			requireContains(t, stderr, marker)
			if _, err := os.Stat(f.calls); !os.IsNotExist(err) {
				t.Fatalf("system commands ran before marker rejection: %v", err)
			}
		})
	}
}

func TestPublicImageRejectsUnlockedRoot(t *testing.T) {
	f := newPublicImageFixture(t)
	f.env["ROOT_HASH"] = "not-locked"
	code, stderr := f.publicImage(t, "prepare")
	if code == 0 {
		t.Fatal("unlocked root was accepted")
	}
	requireContains(t, stderr, "root account is not locked")
	requireAbsent(t, f.callLog(t), "systemctl mask")
}

func TestPublicImageRejectsUnmaskedServices(t *testing.T) {
	f := newPublicImageFixture(t)
	f.env["UNIT_STATE"] = "enabled"
	code, stderr := f.publicImage(t, "prepare")
	if code == 0 {
		t.Fatal("unmasked service was accepted")
	}
	requireContains(t, stderr, "service is masked")
	requireContains(t, f.callLog(t), "systemctl is-enabled userconfig.service")
}

func TestPublicImageSurfacesMaskFailure(t *testing.T) {
	f := newPublicImageFixture(t)
	f.env["MASK_STATUS"] = "42"
	code, stderr := f.publicImage(t, "prepare")
	requireExit(t, code, 42, stderr)
	requireAbsent(t, f.callLog(t), "systemctl is-enabled")
}

func TestPublicImageFinalVerificationDoesNotChangeAccess(t *testing.T) {
	f := newPublicImageFixture(t)
	code, stderr := f.publicImage(t, "verify")
	requireExit(t, code, 0, stderr)
	calls := f.callLog(t)
	requireAbsent(t, calls, "passwd -l root")
	requireAbsent(t, calls, "systemctl mask")
	for _, unit := range publicUnits {
		requireContains(t, calls, "systemctl is-enabled "+unit+"\n")
	}
}
