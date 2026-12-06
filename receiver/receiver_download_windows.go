package main

import "golang.org/x/sys/windows"

func publishReceiverDownload(source, target string) error {
	from, err := windows.UTF16PtrFromString(source)
	if err != nil {
		return err
	}
	to, err := windows.UTF16PtrFromString(target)
	if err != nil {
		return err
	}
	// Windows MoveFile refuses to overwrite, including on removable drives.
	return windows.MoveFile(from, to)
}
