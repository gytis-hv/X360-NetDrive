//go:build !linux

package main

import (
	"context"
	"errors"
	"net"
)

// nbdDrive exists off Linux only so the package and its protocol tests build there.
type nbdDrive struct {
	device string
	usb    gadget
}

func (nbdDrive) serve(context.Context, *net.TCPConn, uint64, func() error) error {
	return errors.New("the network block device is only available on Linux")
}
