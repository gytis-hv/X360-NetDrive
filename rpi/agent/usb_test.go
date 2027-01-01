package main

import (
	"strings"
	"testing"
)

func TestGadgetPresentsOneReadOnlyRemovableDrive(t *testing.T) {
	var command string
	usb := gadget{serial: "10000000abcdef01", run: func(name string, args ...string) error {
		command = name + " " + strings.Join(args, " ")
		return nil
	}}
	if err := usb.attach("/dev/nbd0"); err != nil {
		t.Fatal(err)
	}
	want := "modprobe g_mass_storage file=/dev/nbd0 stall=0 removable=1 ro=1 idVendor=0x0781 " +
		"idProduct=0x5575 iManufacturer=SanDisk iProduct=X360-NetDrive iSerialNumber=10000000abcdef01"
	if command != want {
		t.Fatalf("ran %q, want %q", command, want)
	}
}

func TestGadgetDetachDoesNothingWhenNoDriveIsAttached(t *testing.T) {
	usb := gadget{run: func(string, ...string) error {
		t.Fatal("a command ran")
		return nil
	}}
	if err := usb.detach(); err != nil {
		t.Fatal(err)
	}
}
