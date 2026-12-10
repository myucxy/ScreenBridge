//go:build !linux

package main

import "context"

type powerKeyManager struct{}

func newPowerKeyManager(a *Agent) *powerKeyManager                               { return nil }
func (m *powerKeyManager) Start(ctx context.Context)                             {}
func (m *powerKeyManager) HandleLocalAction(action string, index int, gen uint64) {}
