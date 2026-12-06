//go:build !windows

package main

import "os"

func publishReceiverDownload(source, target string) error {
	// Android SELinux disallows hard links in app data. The target directory
	// belongs to the app and the agent serializes downloads in this directory.
	return os.Rename(source, target)
}
