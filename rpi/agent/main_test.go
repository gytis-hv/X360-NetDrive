package main

import "testing"

func TestKeyTextReadsWhatWindowsToolsWrite(t *testing.T) {
	const key = "0123456789abcdef0123456789abcdef"
	utf16le := []byte{0xFF, 0xFE}
	utf16be := []byte{0xFE, 0xFF}
	for _, c := range key + "\r\n" {
		utf16le = append(utf16le, byte(c), 0)
		utf16be = append(utf16be, 0, byte(c))
	}
	for name, data := range map[string][]byte{
		"plain":            []byte(key),
		"trailing newline": []byte(key + "\r\n"),
		"UTF-8 with BOM":   append([]byte{0xEF, 0xBB, 0xBF}, key+"\n"...),
		"UTF-16 LE":        utf16le,
		"UTF-16 BE":        utf16be,
	} {
		if got := keyText(data); got != key {
			t.Errorf("%s: keyText = %q, want %q", name, got, key)
		}
	}
	if got := keyText([]byte{0xFF, 0xFE, 0x41}); got != "" {
		t.Errorf("truncated UTF-16: keyText = %q, want empty", got)
	}
}
