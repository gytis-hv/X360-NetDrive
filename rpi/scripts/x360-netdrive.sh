#!/bin/bash
set -euo pipefail

CONFIG_FILE="${CONFIG_FILE:-/boot/firmware/x360-netdrive.txt}"
STATE_DIR="${STATE_DIR:-/run/x360-netdrive}"
USB_GADGET="${USB_GADGET:-/sys/kernel/config/usb_gadget/x360_netdrive}"
USB_UDC_DIR="${USB_UDC_DIR:-/sys/class/udc}"

# 1. Load user config safely (strip Windows CRLF line endings)
if [ -f "$CONFIG_FILE" ]; then
    CONFIG_ENV=$(mktemp)
    trap 'rm -f "$CONFIG_ENV"' EXIT
    sed 's/\r$//' "$CONFIG_FILE" > "$CONFIG_ENV"
    # shellcheck disable=SC1091
    source "$CONFIG_ENV"
    rm -f "$CONFIG_ENV"
    trap - EXIT
fi

if [ "${1:-}" = "--wifi-only" ]; then
    if [ -z "${WIFI_SSID:-}" ] || [ "$WIFI_SSID" = "Your_WiFi_Name" ]; then
        echo "[X360-NetDrive] Configure WIFI_SSID in $CONFIG_FILE." >&2
        exit 1
    fi
    raspi-config nonint do_wifi_country "${WIFI_COUNTRY:-US}"
    rfkill unblock wifi
    nmcli radio wifi on
    if nmcli -g NAME connection show | grep -Fx "X360NetWiFi" >/dev/null; then
        nmcli connection delete "X360NetWiFi"
    fi
    nmcli --wait 30 device wifi connect "$WIFI_SSID" password "${WIFI_PASSWORD:-}" name "X360NetWiFi"
    echo "[X360-NetDrive] Wi-Fi connected."
    ip -br address
    exit 0
fi

usb_detach() {
    if [ -d "$USB_GADGET" ]; then
        if [ -s "$USB_GADGET/UDC" ]; then printf '\n' > "$USB_GADGET/UDC"; fi
        for i in {1..7}; do
            if [ -L "$USB_GADGET/configs/c.1/mass_storage.$i" ]; then
                rm "$USB_GADGET/configs/c.1/mass_storage.$i"
            fi
            if [ -d "$USB_GADGET/functions/mass_storage.$i" ]; then
                rmdir "$USB_GADGET/functions/mass_storage.$i"
            fi
        done
        if [ -d "$USB_GADGET/configs/c.1/strings/0x409" ]; then rmdir "$USB_GADGET/configs/c.1/strings/0x409"; fi
        if [ -d "$USB_GADGET/configs/c.1" ]; then rmdir "$USB_GADGET/configs/c.1"; fi
        if [ -d "$USB_GADGET/strings/0x409" ]; then rmdir "$USB_GADGET/strings/0x409"; fi
        rmdir "$USB_GADGET"
    fi
    if [ -d /sys/module/g_mass_storage ]; then
        modprobe -r g_mass_storage
    fi
}

usb_attach() {
    if [ ! -s "$STATE_DIR/devices" ]; then
        echo "[X360-NetDrive] Connect a source before attaching USB." >&2
        return 1
    fi
    if [ -d /sys/module/g_mass_storage ] || [ -d "$USB_GADGET" ]; then
        echo "[X360-NetDrive] USB is already attached."
        return
    fi
    mapfile -t devices < "$STATE_DIR/devices"
    if [ "${#devices[@]}" -gt 7 ]; then
        echo "[X360-NetDrive] At most seven USB volumes are supported." >&2
        return 1
    fi
    NBD_DEVICES="${devices[0]}"
    USB_SERIAL=$(tr -d '\0' < "${USB_SERIAL_FILE:-/sys/firmware/devicetree/base/serial-number}")
    if [ -z "$USB_SERIAL" ]; then
        echo "[X360-NetDrive] Cannot determine the Pi USB serial number." >&2
        return 1
    fi
    if [ "${#devices[@]}" -eq 1 ]; then
        modprobe g_mass_storage file="$NBD_DEVICES" stall=0 \
            removable=1 ro=1 \
            idVendor=0x0781 idProduct=0x5575 iManufacturer="SanDisk" \
            iProduct="X360-NetDrive" iSerialNumber="$USB_SERIAL"
        return
    fi

    modprobe libcomposite
    local -a controllers=()
    local controller function i
    for controller in "$USB_UDC_DIR"/*; do
        [ -e "$controller" ] && controllers+=("${controller##*/}")
    done
    if [ "${#controllers[@]}" -ne 1 ]; then
        echo "[X360-NetDrive] Exactly one USB device controller is required." >&2
        return 1
    fi
    trap 'status=$?; trap - ERR; usb_detach; exit "$status"' ERR
    mkdir "$USB_GADGET"
    printf '0x0781' > "$USB_GADGET/idVendor"
    printf '0x5575' > "$USB_GADGET/idProduct"
    printf '0x0200' > "$USB_GADGET/bcdUSB"
    mkdir "$USB_GADGET/strings/0x409"
    printf '%s' "$USB_SERIAL" > "$USB_GADGET/strings/0x409/serialnumber"
    printf 'SanDisk' > "$USB_GADGET/strings/0x409/manufacturer"
    printf 'X360-NetDrive' > "$USB_GADGET/strings/0x409/product"
    mkdir "$USB_GADGET/configs/c.1"
    mkdir "$USB_GADGET/configs/c.1/strings/0x409"
    printf 'X360-NetDrive volumes' > "$USB_GADGET/configs/c.1/strings/0x409/configuration"
    for i in "${!devices[@]}"; do
        function="$USB_GADGET/functions/mass_storage.$((i + 1))"
        mkdir "$function"
        printf '1' > "$function/lun.0/ro"
        printf '1' > "$function/lun.0/removable"
        printf '%s' "${devices[$i]}" > "$function/lun.0/file"
        ln -s "$function" "$USB_GADGET/configs/c.1/mass_storage.$((i + 1))"
    done
    printf '%s' "${controllers[0]}" > "$USB_GADGET/UDC"
    trap - ERR
}

source_disconnect() {
    usb_detach
    if [ -f "$STATE_DIR/devices" ]; then
        while IFS= read -r dev; do
            status=0
            nbd-client -c "$dev" >/dev/null 2>&1 || status=$?
            case "$status" in
                0) nbd-client -d "$dev" ;;
                1) ;;
                *) echo "[X360-NetDrive] Cannot check NBD connection: $dev" >&2; return "$status" ;;
            esac
        done < "$STATE_DIR/devices"
    fi
    for i in {1..8}; do
        if mountpoint -q "/mnt/lun$i"; then
            umount "/mnt/lun$i"
        fi
    done
    rm -f "$STATE_DIR/devices" "$STATE_DIR/usb-files"
    for i in {1..7}; do
        rm -f "$STATE_DIR/nbd${i}-raw.sock"
    done
}

case "${1:-}" in
    --usb-attach) usb_attach; exit ;;
    --usb-detach) usb_detach; exit ;;
    --disconnect) source_disconnect; exit ;;
    ""|--source-only) ;;
    *) echo "[X360-NetDrive] Unknown action: $1" >&2; exit 1 ;;
esac

if [ -f "$STATE_DIR/source.conf" ]; then
    # Written only by the authenticated controller with shell-quoted values.
    source "$STATE_DIR/source.conf"
fi
SERVER_URL="${SERVER_URL:-}"
HTTP_DISK_URL="${HTTP_DISK_URL:-}"
if [ "${MANAGED_SLOTS:-0}" = 1 ]; then
    HTTP_DISK_URL=""
else
    if [ -n "$HTTP_DISK_URL" ]; then
        server_address="$HTTP_DISK_URL"
    else
        server_address="$SERVER_URL"
    fi
    if [ -z "$server_address" ]; then
        echo "[X360-NetDrive] Configure SERVER_URL with an X360 Net Server base URL or select a server in the control page." >&2
        exit 1
    fi
    discovered=$("${CONTROL_BIN:-/usr/local/bin/x360-netdrive-control}" --discover-server "$server_address")
    if [ -z "$discovered" ]; then
        echo "[X360-NetDrive] Server discovery returned no volumes." >&2
        exit 1
    fi
    mapfile -t discovered_urls <<< "$discovered"
    SLOT_TYPES=()
    SLOT_URLS=()
    for i in "${!discovered_urls[@]}"; do
        SLOT_TYPES[$((i + 1))]=disk
        SLOT_URLS[$((i + 1))]="${discovered_urls[$i]}"
    done
fi
install -d -m 700 "$STATE_DIR"
if [ -e "$STATE_DIR/devices" ]; then
    echo "[X360-NetDrive] Source state already exists; disconnect before connecting." >&2
    exit 1
fi
# Daemons belong to the source systemd unit; systemd terminates them on failure/stop.
for i in {1..8}; do
    if [ -S "/tmp/nbd$i.sock" ]; then
        rm -- "/tmp/nbd$i.sock"
    fi
done

wait_for_server() {
    echo "[X360-NetDrive] Waiting for server at $1..."
    until curl -s --head --fail --connect-timeout 3 --max-time 10 "$1" >/dev/null; do
        sleep 2
    done
}
VOLUME_LIST=()
if [ "${MANAGED_SLOTS:-0}" != 1 ]; then
    if [ "${LUN_COUNT:-auto}" != auto ] && [ "${LUN_COUNT:-auto}" != 1 ]; then
        echo "[X360-NetDrive] Only one USB drive is supported; set LUN_COUNT=1 or use the control page." >&2
        exit 1
    fi
fi
for idx in "${!SLOT_URLS[@]}"; do
    if [ -n "${SLOT_URLS[$idx]:-}" ]; then VOLUME_LIST+=("$idx"); fi
done
if [ "${#VOLUME_LIST[@]}" -gt 7 ]; then
    echo "[X360-NetDrive] At most seven USB volumes are supported." >&2; exit 1
fi
for i in "${!VOLUME_LIST[@]}"; do
    idx="${VOLUME_LIST[$i]}"
    if [ "$idx" -ne $((i + 1)) ]; then
        echo "[X360-NetDrive] Invalid volume mapping; reconnect the server." >&2; exit 1
    fi
    case "${SLOT_TYPES[$idx]:-}" in
        disk) ;;
        disk-4k) echo "[X360-NetDrive] 4 KiB-sector servers are not supported; update the server." >&2; exit 1 ;;
        webdav) echo "[X360-NetDrive] WebDAV sources are no longer supported; select an X360 Net Server." >&2; exit 1 ;;
        *) echo "[X360-NetDrive] Invalid source type in volume $idx." >&2; exit 1 ;;
    esac
done

echo "[X360-NetDrive] Connecting volumes: ${VOLUME_LIST[*]}"

# Initialize the NBD disk export.
USB_MAX_DISK_BYTES=2199023255040
USB_DISK_SIZE_STEP=$((64 * 1024 * 1024))
NBD_SIZE_HELPER="${NBD_SIZE_HELPER:-/usr/local/bin/x360-nbd-size.py}"
modprobe nbd max_part=8 nbds_max=8
NBD_DEVICES=""
: > "$STATE_DIR/devices"

for i in "${VOLUME_LIST[@]}"; do
    USB_DISK_BYTES=$((USB_MAX_DISK_BYTES - (i - 1) * USB_DISK_SIZE_STEP))
    wait_for_server "${SLOT_URLS[$i]}"
    SOCK="/tmp/nbd${i}.sock"
    RAW_SOCK="$STATE_DIR/nbd${i}-raw.sock"
    DEV="/dev/nbd$((i - 1))"
    rm -f "$RAW_SOCK"
    printf '%s\n' "$DEV" >> "$STATE_DIR/devices"

    nbdkit -r -U "$RAW_SOCK" curl "${SLOT_URLS[$i]}" \
        protocols=http,https timeout=30 tcp-keepalive=true tcp-nodelay=true

    "$NBD_SIZE_HELPER" "$RAW_SOCK" "$USB_DISK_BYTES"

    # Keep the raw export alive so the size check and padded view use the same snapshot.
    nbdkit --filter=truncate -U "$SOCK" nbd socket="$RAW_SOCK" truncate="$USB_DISK_BYTES"
    nbd-client -unix "$SOCK" "$DEV" -b 512
    if [ -z "$NBD_DEVICES" ]; then
        NBD_DEVICES="$DEV"
    else
        NBD_DEVICES="${NBD_DEVICES},${DEV}"
    fi

done

if [ "${1:-}" != --source-only ]; then
    usb_attach
fi
echo "[X360-NetDrive] Source connected on $NBD_DEVICES"
