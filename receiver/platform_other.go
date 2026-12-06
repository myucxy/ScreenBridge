//go:build !windows && !android

package main

func configurePlatform(_ *Agent) error { return nil }
