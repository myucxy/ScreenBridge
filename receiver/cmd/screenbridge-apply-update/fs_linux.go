//go:build linux

package main

import (
	"bytes"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"strconv"
	"syscall"
)

func acquireExclusiveLock(path string) (func(), error) {
	f, err := os.OpenFile(path, os.O_CREATE|os.O_RDWR, 0o600)
	if err != nil {
		return nil, err
	}
	if err := syscall.Flock(int(f.Fd()), syscall.LOCK_EX|syscall.LOCK_NB); err != nil {
		_ = f.Close()
		return nil, err
	}
	return func() {
		_ = syscall.Flock(int(f.Fd()), syscall.LOCK_UN)
		_ = f.Close()
	}, nil
}

func openNoFollowRegular(dir, name string, maxSize int64) (*os.File, int64, error) {
	full := filepath.Join(dir, name)
	fd, err := syscall.Open(full, syscall.O_RDONLY|syscall.O_NOFOLLOW|syscall.O_NONBLOCK|syscall.O_CLOEXEC, 0)
	if err != nil {
		return nil, 0, err
	}
	file := os.NewFile(uintptr(fd), full)
	var st syscall.Stat_t
	if err := syscall.Fstat(fd, &st); err != nil {
		_ = file.Close()
		return nil, 0, err
	}
	if (st.Mode & syscall.S_IFMT) != syscall.S_IFREG {
		_ = file.Close()
		return nil, 0, errors.New("not a regular file")
	}
	if st.Size < 0 || st.Size > maxSize {
		_ = file.Close()
		return nil, 0, fmt.Errorf("file size %d exceeds limit %d", st.Size, maxSize)
	}
	return file, st.Size, nil
}

func readStagingFileSafe(dir, name string, maxSize int64) ([]byte, error) {
	file, _, err := openNoFollowRegular(dir, name, maxSize)
	if err != nil {
		return nil, err
	}
	defer file.Close()
	data, err := io.ReadAll(io.LimitReader(file, maxSize+1))
	if err != nil {
		return nil, err
	}
	if int64(len(data)) > maxSize {
		return nil, errors.New("file exceeded limit during read")
	}
	return data, nil
}

func copyStagingDebSafe(dir, name, dst string, maxSize int64) (int64, error) {
	src, size, err := openNoFollowRegular(dir, name, maxSize)
	if err != nil {
		return 0, err
	}
	defer src.Close()
	out, err := os.OpenFile(dst, os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0o600)
	if err != nil {
		return 0, err
	}
	n, err := io.Copy(out, io.LimitReader(src, maxSize+1))
	if err != nil {
		_ = out.Close()
		_ = os.Remove(dst)
		return 0, err
	}
	if n > maxSize || n != size {
		_ = out.Close()
		_ = os.Remove(dst)
		return 0, errors.New("file changed or exceeded size limit during copy")
	}
	if err := out.Sync(); err != nil {
		_ = out.Close()
		_ = os.Remove(dst)
		return 0, err
	}
	return n, out.Close()
}

func checkDirFreeSpace(dir string, requiredBytes uint64) error {
	var fs syscall.Statfs_t
	if err := syscall.Statfs(dir, &fs); err != nil {
		return err
	}
	avail := fs.Bavail * uint64(fs.Bsize)
	if avail < requiredBytes {
		return fmt.Errorf("available %d < required %d", avail, requiredBytes)
	}
	return nil
}

func cleanupStagingFixedFiles(dir string) {
	dirFd, err := syscall.Open(dir, syscall.O_RDONLY|syscall.O_DIRECTORY|syscall.O_NOFOLLOW|syscall.O_CLOEXEC, 0)
	if err != nil {
		return
	}
	defer syscall.Close(dirFd)
	for _, name := range []string{"manifest.json", "update.deb", "SHA256SUMS.txt", "SHA256SUMS.txt.sig"} {
		_ = syscall.Unlinkat(dirFd, name)
	}
}

func sendReloadSignal(pid int) error {
	return syscall.Kill(pid, syscall.SIGUSR1)
}

// findReceiverSessionPIDs scans /proc directly, returning only non-root interactive user processes
// whose argv explicitly runs /usr/bin/wyse-receiver-session (immune to PID file spoofing and pgrep substring matches).
func findReceiverSessionPIDs() []int {
	entries, err := os.ReadDir("/proc")
	if err != nil {
		return nil
	}
	var pids []int
	for _, entry := range entries {
		if !entry.IsDir() {
			continue
		}
		pid, err := strconv.Atoi(entry.Name())
		if err != nil || pid <= 1 {
			continue
		}
		procDir := filepath.Join("/proc", entry.Name())
		var st syscall.Stat_t
		if err := syscall.Stat(procDir, &st); err != nil || st.Uid < 1000 || st.Uid >= 60000 {
			continue
		}
		cmdline, err := os.ReadFile(filepath.Join(procDir, "cmdline"))
		if err != nil || len(cmdline) == 0 {
			continue
		}
		args := bytes.Split(bytes.TrimRight(cmdline, "\x00"), []byte{0})
		if isReceiverSessionArgs(args) {
			pids = append(pids, pid)
		}
	}
	return pids
}

func isReceiverSessionArgs(args [][]byte) bool {
	if len(args) == 0 {
		return false
	}
	isSession := func(s string) bool {
		return s == "/usr/bin/screenbridge-receiver-session" || s == "/usr/bin/wyse-receiver-session"
	}
	first := string(args[0])
	if isSession(first) {
		return true
	}
	if len(args) < 2 {
		return false
	}
	switch filepath.Base(first) {
	case "sh", "dash", "bash":
		return isSession(string(args[1]))
	default:
		return false
	}
}
