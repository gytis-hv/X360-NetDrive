#!/bin/bash
# Joins the Wi-Fi network named in x360-netdrive.txt on the boot partition, with the address
# settings given there. Those settings are all the Pi is ever configured with.
set -euo pipefail

CONFIG_FILE="${CONFIG_FILE:-/boot/firmware/x360-netdrive.txt}"
CONNECTION="X360NetWiFi"

fail() {
    echo "[X360-NetDrive] $1" >&2
    exit 1
}

is_ipv4() {
    local part
    [[ "$1" =~ ^[0-9]{1,3}(\.[0-9]{1,3}){3}$ ]] || return 1
    for part in ${1//./ }; do
        [ "$((10#$part))" -le 255 ] || return 1
    done
}

if [ -f "$CONFIG_FILE" ]; then
    CONFIG_ENV=$(mktemp)
    trap 'rm -f "$CONFIG_ENV"' EXIT
    sed 's/\r$//' "$CONFIG_FILE" > "$CONFIG_ENV"
    # shellcheck disable=SC1090
    source "$CONFIG_ENV"
fi
if [ -z "${WIFI_SSID:-}" ] || [ "$WIFI_SSID" = "Your_WiFi_Name" ]; then
    fail "Configure WIFI_SSID in $CONFIG_FILE."
fi

# IP_ADDRESS is "dhcp" (or empty) for an address from the router, or a fixed address such as
# 192.168.1.60/24. Without a prefix length, /24 (netmask 255.255.255.0) is assumed.
IP_ADDRESS="${IP_ADDRESS:-dhcp}"
FIXED=()
if [ "${IP_ADDRESS,,}" != "dhcp" ]; then
    address="${IP_ADDRESS%%/*}"
    prefix=24
    if [[ "$IP_ADDRESS" == */* ]]; then
        prefix="${IP_ADDRESS#*/}"
    fi
    if ! is_ipv4 "$address" || [[ ! "$prefix" =~ ^[0-9]{1,2}$ ]] ||
        [ "$((10#$prefix))" -lt 1 ] || [ "$((10#$prefix))" -gt 32 ]; then
        fail "IP_ADDRESS in $CONFIG_FILE must be \"dhcp\" or an IPv4 address such as 192.168.1.60/24."
    fi
    FIXED=(ipv4.method manual ipv4.addresses "$address/$((10#$prefix))")
    if [ -n "${IP_GATEWAY:-}" ]; then
        is_ipv4 "$IP_GATEWAY" || fail "IP_GATEWAY in $CONFIG_FILE must be an IPv4 address such as 192.168.1.1."
        FIXED+=(ipv4.gateway "$IP_GATEWAY")
    fi
    # Name servers default to the gateway, which is where a home router answers them.
    IFS=', ' read -r -a servers <<< "${IP_DNS:-${IP_GATEWAY:-}}"
    for server in "${servers[@]}"; do
        is_ipv4 "$server" || fail "IP_DNS in $CONFIG_FILE must list IPv4 addresses such as 192.168.1.1."
    done
    if [ "${#servers[@]}" -gt 0 ]; then
        FIXED+=(ipv4.dns "$(IFS=,; echo "${servers[*]}")")
    fi
fi

raspi-config nonint do_wifi_country "${WIFI_COUNTRY:-US}"
rfkill unblock wifi
nmcli radio wifi on
if nmcli -g NAME connection show | grep -Fx "$CONNECTION" >/dev/null; then
    nmcli connection delete "$CONNECTION"
fi
if [ "${#FIXED[@]}" -eq 0 ]; then
    # Just after boot the radio has not scanned yet and nmcli finds no such network (status 10), so
    # the scan is given a moment. Any other failure, such as a wrong password, is reported at once.
    for attempt in 1 2 3 4 5 6; do
        status=0
        nmcli --wait 30 device wifi connect "$WIFI_SSID" password "${WIFI_PASSWORD:-}" name "$CONNECTION" ||
            status=$?
        if [ "$status" -ne 10 ] || [ "$attempt" -eq 6 ]; then
            break
        fi
        sleep "${SCAN_WAIT_SECONDS:-3}"
        nmcli device wifi rescan || true
    done
    [ "$status" -eq 0 ] || exit "$status"
else
    # A fixed address must work on a network with no DHCP server, so the connection is described in
    # full here instead of being derived from a scan, which would first wait for an automatic address.
    SECURITY=()
    if [ -n "${WIFI_PASSWORD:-}" ]; then
        SECURITY=(wifi-sec.key-mgmt wpa-psk wifi-sec.psk "$WIFI_PASSWORD")
    fi
    nmcli connection add type wifi con-name "$CONNECTION" ifname "*" ssid "$WIFI_SSID" \
        "${SECURITY[@]}" "${FIXED[@]}"
    nmcli --wait 30 connection up "$CONNECTION"
fi
echo "[X360-NetDrive] Wi-Fi connected."
ip -br address
