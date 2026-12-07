//go:build !linux

package main

type linuxTouchManager struct{}

func newLinuxTouchManager() *linuxTouchManager { return nil }

func (m *linuxTouchManager) HasDevice() bool { return false }

func (m *linuxTouchManager) StartForGrant(_ *Agent, _, _ string) {}

func (m *linuxTouchManager) Stop() {}
