//go:build !linux

package main

import (
	"errors"
	"os"
	"path/filepath"
)

func acquireExclusiveLock(path string) (func(), error) {
	return func() {}, nil
}

func readStagingFileSafe(dir, name string, maxSize int64) ([]byte, error) {
	return os.ReadFile(filepath.Join(dir, name))
}

func copyStagingDebSafe(dir, name, dst string, maxSize int64) (int64, error) {
	return 0, errors.New("apply-update is only supported on Linux")
}

func checkDirFreeSpace(dir string, requiredBytes uint64) error {
	return nil
}

func cleanupStagingFixedFiles(dir string) {}

func sendReloadSignal(pid int) error {
	return errors.New("unsupported on non-Linux")
}

func findReceiverSessionPIDs() []int { return nil }
