package main

import "os"

// gadget is the USB mass-storage device the Xbox sees.
type gadget struct {
	serial string
	run    func(name string, args ...string) error
}

// attach presents device as one read-only removable drive.
func (g gadget) attach(device string) error {
	return g.run("modprobe", "g_mass_storage", "file="+device, "stall=0", "removable=1", "ro=1",
		"idVendor=0x0781", "idProduct=0x5575", "iManufacturer=SanDisk",
		"iProduct=X360-NetDrive", "iSerialNumber="+g.serial)
}

func (g gadget) detach() error {
	if _, err := os.Stat("/sys/module/g_mass_storage"); err != nil {
		return nil
	}
	return g.run("modprobe", "-r", "g_mass_storage")
}
