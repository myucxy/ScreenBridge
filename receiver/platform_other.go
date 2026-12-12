//go:build !windows && !android

package main

import (
	"context"
	"os"
	"os/exec"
	"time"
)

func configurePlatform(agent *Agent) error {
	if _, err := exec.LookPath("xrandr"); err == nil && os.Getenv("DISPLAY") != "" {
		agent.rotateScreen = func(display Display, angle int) error {
			ctx, cancel := context.WithTimeout(context.Background(), 4*time.Second)
			defer cancel()
			return exec.CommandContext(ctx, "xrandr", "--output", display.Connector, "--rotate", map[int]string{0: "normal", 90: "right", 180: "inverted", 270: "left"}[angle]).Run()
		}
	}
	return nil
}
