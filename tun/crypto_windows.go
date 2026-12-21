package main

import (
	"bytes"
	"crypto/aes"
	"crypto/cipher"
	"crypto/ecdsa"
	"crypto/rand"
	"crypto/tls"
	"crypto/x509"
	"encoding/pem"
	"errors"
	"os"
	"path/filepath"
	"sync/atomic"
	"unsafe"

	"golang.org/x/sys/windows"
)

var hybridTLS, classicalTLS atomic.Uint64
var caProtected atomic.Bool

func upstreamTLS() *tls.Config {
	return &tls.Config{MinVersion: tls.VersionTLS12,
		CurvePreferences: []tls.CurveID{tls.X25519MLKEM768, tls.SecP384r1MLKEM1024, tls.SecP256r1MLKEM768, tls.X25519, tls.CurveP256, tls.CurveP384, tls.CurveP521},
		VerifyConnection: func(cs tls.ConnectionState) error {
			switch cs.CurveID {
			case tls.X25519MLKEM768, tls.SecP384r1MLKEM1024, tls.SecP256r1MLKEM768:
				hybridTLS.Add(1)
			default:
				classicalTLS.Add(1)
			}
			return nil
		}}
}

const caHeader = "NexS-CA-v1\x00"

// DPAPI binds the envelope to the service identity, never machine-wide.
func dpapiCA(data []byte, protect bool) ([]byte, error) {
	if len(data) == 0 || len(data) > 65536 {
		return nil, errors.New("invalid CA envelope")
	}
	in := windows.DataBlob{Size: uint32(len(data)), Data: &data[0]}
	var out windows.DataBlob
	var err error
	if protect {
		err = windows.CryptProtectData(&in, nil, nil, 0, nil, windows.CRYPTPROTECT_UI_FORBIDDEN, &out)
	} else {
		err = windows.CryptUnprotectData(&in, nil, nil, 0, nil, windows.CRYPTPROTECT_UI_FORBIDDEN, &out)
	}
	if err != nil {
		return nil, err
	}
	defer windows.LocalFree(windows.Handle(unsafe.Pointer(out.Data)))
	b := unsafe.Slice(out.Data, out.Size)
	defer clear(b)
	return bytes.Clone(b), nil
}

func caCipher(key []byte) (cipher.AEAD, error) {
	block, err := aes.NewCipher(key)
	if err != nil {
		return nil, err
	}
	return cipher.NewGCMWithRandomNonce(block)
}

func readCAKey(data []byte) (*ecdsa.PrivateKey, bool, error) {
	if bytes.HasPrefix(data, []byte("-----BEGIN EC PRIVATE KEY-----")) {
		if block, rest := pem.Decode(data); block != nil && len(bytes.TrimSpace(rest)) == 0 {
			defer clear(block.Bytes)
			k, e := x509.ParseECPrivateKey(block.Bytes)
			return k, true, e
		}
	}
	if !bytes.HasPrefix(data, []byte(caHeader)) {
		return nil, false, errors.New("unknown CA format")
	}
	raw, err := dpapiCA(data[len(caHeader):], false)
	if err != nil {
		return nil, false, err
	}
	defer clear(raw)
	if len(raw) <= 32 {
		return nil, false, errors.New("short CA envelope")
	}
	a, err := caCipher(raw[:32])
	if err != nil {
		return nil, false, err
	}
	der, err := a.Open(nil, nil, raw[32:], []byte(caHeader))
	if err != nil {
		return nil, false, err
	}
	defer clear(der)
	k, err := x509.ParseECPrivateKey(der)
	return k, false, err
}

func saveCAKey(path string, k *ecdsa.PrivateKey) error {
	der, err := x509.MarshalECPrivateKey(k)
	if err != nil {
		return err
	}
	defer clear(der)
	key := make([]byte, 32)
	defer clear(key)
	rand.Read(key)
	a, err := caCipher(key)
	if err != nil {
		return err
	}
	raw := append(key, a.Seal(nil, nil, der, []byte(caHeader))...)
	defer clear(raw)
	protected, err := dpapiCA(raw, true)
	if err != nil {
		return err
	}
	data := append([]byte(caHeader), protected...)
	restored, _, err := readCAKey(data)
	if err != nil {
		return err
	}
	if !k.Equal(restored) {
		return errors.New("CA key verification failed")
	}
	tmp, err := os.CreateTemp(filepath.Dir(path), "ca-*.tmp")
	if err != nil {
		return err
	}
	defer os.Remove(tmp.Name())
	_, err = tmp.Write(data)
	if err == nil {
		err = tmp.Sync()
	}
	closeErr := tmp.Close()
	if err != nil {
		return err
	}
	if closeErr != nil {
		return closeErr
	}
	return os.Rename(tmp.Name(), path)
}
