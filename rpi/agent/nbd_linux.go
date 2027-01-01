//go:build linux

package main

import (
	"context"
	"errors"
	"fmt"
	"io"
	"log"
	"net"
	"os"
	"path/filepath"
	"runtime"
	"syscall"
	"time"
	"unsafe"
)

// Linux network block device ioctls (linux/nbd.h).
const (
	nbdSetSock       = 0xab00
	nbdSetBlockSize  = 0xab01
	nbdDoIt          = 0xab03
	nbdClearSock     = 0xab04
	nbdClearQueue    = 0xab05
	nbdSetSizeBlocks = 0xab07
	nbdSetTimeout    = 0xab09
	nbdSetFlags      = 0xab0a

	nbdFlagHasFlags = 1
	nbdFlagReadOnly = 2

	// A request the server has not answered in this many seconds ends the connection.
	nbdTimeoutSeconds = 60
	// Every read crosses Wi-Fi, so fetch further ahead of a sequential reader than the kernel's 128 KiB.
	readAheadKilobytes = "1024"
)

// nbdDrive presents a server's disk through the kernel's network block device and the USB gadget.
type nbdDrive struct {
	device string
	usb    gadget
}

func ioctl(f *os.File, request, argument uintptr) error {
	if _, _, errno := syscall.Syscall(syscall.SYS_IOCTL, f.Fd(), request, argument); errno != 0 {
		return errno
	}
	return nil
}

func (d nbdDrive) serve(ctx context.Context, conn *net.TCPConn, driveBytes uint64, accept func() error) error {
	device, err := os.OpenFile(d.device, os.O_RDWR, 0)
	if err != nil {
		return err
	}
	defer device.Close()
	for _, step := range []struct {
		request, argument uintptr
	}{
		{nbdSetBlockSize, sectorBytes},
		{nbdSetSizeBlocks, uintptr(driveBytes / sectorBytes)},
		{nbdSetFlags, nbdFlagHasFlags | nbdFlagReadOnly},
		{nbdSetTimeout, nbdTimeoutSeconds},
	} {
		if err := ioctl(device, step.request, step.argument); err != nil {
			return fmt.Errorf("configure %s: %w", d.device, err)
		}
	}
	raw, err := conn.SyscallConn()
	if err != nil {
		return err
	}
	if err := accept(); err != nil {
		return err
	}
	var handover error
	if err := raw.Control(func(fd uintptr) { handover = ioctl(device, nbdSetSock, fd) }); err != nil {
		return err
	}
	if handover != nil {
		return fmt.Errorf("give the connection to %s: %w", d.device, handover)
	}

	ended := make(chan error, 1)
	go func() { ended <- runDevice(device) }()
	reason, running := d.present(ctx, ended)
	if err := d.usb.detach(); err != nil {
		log.Printf("detach USB drive: %v", err)
	}
	// Ending the connection is what makes the kernel leave NBD_DO_IT, if it has not already.
	conn.CloseRead()
	conn.CloseWrite()
	if running {
		<-ended
	}
	ioctl(device, nbdClearQueue, 0)
	ioctl(device, nbdClearSock, 0)
	return reason
}

// present attaches the USB drive once the disk answers and waits for the connection to end.
// It reports why the session is over and whether the kernel is still running the device.
func (d nbdDrive) present(ctx context.Context, ended <-chan error) (reason error, running bool) {
	checking, stopChecking := context.WithCancel(ctx)
	defer stopChecking()
	checked := make(chan error, 1)
	go func() { checked <- checkDisk(checking, d.device) }()
	select {
	case err := <-ended:
		return fmt.Errorf("connection ended before the drive was ready: %w", orClosed(err)), false
	case <-ctx.Done():
		return ctx.Err(), true
	case err := <-checked:
		if err != nil {
			return err, true
		}
	}
	readAhead := filepath.Join("/sys/block", filepath.Base(d.device), "queue/read_ahead_kb")
	if err := os.WriteFile(readAhead, []byte(readAheadKilobytes), 0); err != nil {
		log.Printf("keeping the default read-ahead: %v", err)
	}
	if err := d.usb.attach(d.device); err != nil {
		return err, true
	}
	log.Printf("USB drive attached.")
	select {
	case err := <-ended:
		return orClosed(err), false
	case <-ctx.Done():
		return ctx.Err(), true
	}
}

func orClosed(err error) error {
	if err == nil {
		return errors.New("the server closed the connection")
	}
	return err
}

// runDevice has the kernel serve the device from the connection; it returns when the connection ends.
func runDevice(device *os.File) error {
	// The kernel abandons the device if a signal reaches the thread waiting in NBD_DO_IT, and a Go
	// process receives them routinely: a finished modprobe sends one. So wait on a thread that takes
	// none. The thread is discarded with this goroutine, which is why it is never unlocked.
	runtime.LockOSThread()
	everySignal := ^uint64(0)
	const sigBlock = 0
	if _, _, errno := syscall.RawSyscall6(syscall.SYS_RT_SIGPROCMASK, sigBlock,
		uintptr(unsafe.Pointer(&everySignal)), 0, unsafe.Sizeof(everySignal), 0, 0); errno != 0 {
		return fmt.Errorf("block signals: %w", errno)
	}
	return ioctl(device, nbdDoIt, 0)
}

// checkDisk reads the first sector through the new device, so a disk that cannot be read is found
// before the Xbox is shown a drive. The device takes a moment to come up, hence the retries.
func checkDisk(ctx context.Context, device string) error {
	var last error
	for deadline := time.Now().Add(15 * time.Second); time.Now().Before(deadline) && ctx.Err() == nil; time.Sleep(100 * time.Millisecond) {
		sector, err := readFirstSector(device)
		if err != nil {
			last = err
			continue
		}
		if sector[510] != 0x55 || sector[511] != 0xAA {
			return errors.New("the server's disk has no partition table")
		}
		return nil
	}
	return fmt.Errorf("the drive did not become readable: %w", last)
}

func readFirstSector(device string) ([]byte, error) {
	f, err := os.Open(device)
	if err != nil {
		return nil, err
	}
	defer f.Close()
	sector := make([]byte, 512)
	_, err = io.ReadFull(f, sector)
	return sector, err
}
