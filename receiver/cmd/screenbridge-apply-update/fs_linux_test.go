//go:build linux

package main

import "testing"

func TestIsReceiverSessionArgs(t *testing.T) {
	cases := []struct {
		name string
		args [][]byte
		want bool
	}{
		{"direct", [][]byte{[]byte("/usr/bin/screenbridge-receiver-session")}, true},
		{"legacy-sh", [][]byte{[]byte("/bin/sh"), []byte("/usr/bin/wyse-receiver-session")}, true},
		{"new-sh", [][]byte{[]byte("/usr/bin/sh"), []byte("/usr/bin/screenbridge-receiver-session")}, true},
		{"xinit-must-not-match", [][]byte{[]byte("xinit"), []byte("/usr/bin/wyse-receiver-session"), []byte("--"), []byte("/usr/bin/X"), []byte(":0")}, false},
		{"xinit-abs-must-not-match", [][]byte{[]byte("/usr/bin/xinit"), []byte("/usr/bin/screenbridge-receiver-session")}, false},
		{"startx-must-not-match", [][]byte{[]byte("/bin/sh"), []byte("/usr/bin/startx"), []byte("/usr/bin/wyse-receiver-session")}, false},
	}
	for _, tc := range cases {
		if got := isReceiverSessionArgs(tc.args); got != tc.want {
			t.Fatalf("%s: got %v, want %v", tc.name, got, tc.want)
		}
	}
}
