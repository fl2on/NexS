// Package air carries NexS UDP frames over a single LAN QUIC session.
// The existing pinned TLS channel supplies a fresh certificate pin and
// a separate random capability. Never expose the phone's TLS login here.
package air

import (
	"context"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	"crypto/tls"
	"crypto/x509"
	"encoding/binary"
	"errors"
	"github.com/quic-go/quic-go"
	"io"
	"math/big"
	"net"
	"sync"
	"sync/atomic"
	"time"
)

const alpn = "nexs-udp/1"

var Sent, Received, Dropped, StreamFrames atomic.Uint64

func config() *quic.Config {
	return &quic.Config{EnableDatagrams: true, HandshakeIdleTimeout: 3 * time.Second, MaxIdleTimeout: 35 * time.Second, KeepAlivePeriod: 12 * time.Second, MaxIncomingStreams: 128, MaxIncomingUniStreams: -1}
}
func Pinned(pin [32]byte) *tls.Config {
	// Pin the entire DER certificate delivered over the authenticated parent link.
	return &tls.Config{MinVersion: tls.VersionTLS13, InsecureSkipVerify: true, VerifyConnection: func(cs tls.ConnectionState) error {
		if len(cs.PeerCertificates) == 0 || sha256.Sum256(cs.PeerCertificates[0].Raw) != pin {
			return errors.New("unexpected phone certificate")
		}
		return nil
	}}
}

type Session struct {
	conn  *quic.Conn
	flows sync.Map // stream ID -> bounded receive queue
}

func newSession(c *quic.Conn) *Session {
	s := &Session{conn: c}
	go s.receive()
	return s
}
func (s *Session) Close()                { s.conn.CloseWithError(0, "") }
func (s *Session) Done() <-chan struct{} { return s.conn.Context().Done() }

func Dial(ctx context.Context, addr string, pin, key [32]byte) (*Session, error) {
	cfg := Pinned(pin)
	cfg.NextProtos = []string{alpn}
	c, err := quic.DialAddr(ctx, addr, cfg, config())
	if err != nil {
		return nil, err
	}
	if !c.ConnectionState().SupportsDatagrams.Remote {
		c.CloseWithError(1, "")
		return nil, errors.New("no datagrams")
	}
	st, err := c.OpenStreamSync(ctx)
	if err != nil {
		c.CloseWithError(1, "")
		return nil, err
	}
	deadline, ok := ctx.Deadline()
	if !ok {
		deadline = time.Now().Add(3 * time.Second)
	}
	st.SetDeadline(deadline)
	var ack [1]byte
	if _, err = st.Write(key[:]); err == nil {
		_, err = io.ReadFull(st, ack[:])
	}
	st.Close()
	if err != nil || ack[0] != 1 {
		c.CloseWithError(1, "")
		return nil, errors.New("air authentication failed")
	}
	return newSession(c), nil
}

func Listen(address string) (*quic.Listener, [32]byte, error) {
	key, e := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if e != nil {
		return nil, [32]byte{}, e
	}
	cert := &x509.Certificate{SerialNumber: big.NewInt(1), NotBefore: time.Now().Add(-time.Minute), NotAfter: time.Now().Add(24 * time.Hour), KeyUsage: x509.KeyUsageDigitalSignature}
	der, e := x509.CreateCertificate(rand.Reader, cert, cert, &key.PublicKey, key)
	if e != nil {
		return nil, [32]byte{}, e
	}
	l, e := quic.ListenAddr(address, &tls.Config{Certificates: []tls.Certificate{{Certificate: [][]byte{der}, PrivateKey: key}}, NextProtos: []string{alpn}}, config())
	return l, sha256.Sum256(der), e
}

// Authenticate before allocating any phone relay. Bound unauthenticated work.
func Serve(l *quic.Listener, key [32]byte, relay func() (net.Conn, error)) error {
	slots := make(chan struct{}, 8)
	for {
		c, err := l.Accept(context.Background())
		if err != nil {
			return err
		}
		select {
		case slots <- struct{}{}:
		default:
			c.CloseWithError(1, "")
			continue
		}
		go func() {
			defer func() { <-slots }()
			s := newSession(c)
			defer s.Close()
			ctx, cancel := context.WithTimeout(c.Context(), 4*time.Second)
			auth, e := c.AcceptStream(ctx)
			cancel()
			if e != nil {
				return
			}
			auth.SetDeadline(time.Now().Add(3 * time.Second))
			var token [32]byte
			if _, e = io.ReadFull(auth, token[:]); e != nil || subtle.ConstantTimeCompare(key[:], token[:]) != 1 {
				return
			}
			if _, e = auth.Write([]byte{1}); e != nil {
				return
			}
			auth.Close()
			for {
				st, e := c.AcceptStream(c.Context())
				if e != nil {
					return
				}
				st.SetDeadline(time.Now().Add(4 * time.Second))
				var request [1]byte
				if _, e = io.ReadFull(st, request[:]); e != nil || request[0] != 1 {
					abort(st)
					continue
				}
				go func() {
					peer, err := relay()
					if err != nil {
						abort(st)
						return
					}
					queue := s.register(st)
					if _, err = st.Write([]byte{1}); err != nil {
						s.flows.Delete(st.StreamID())
						peer.Close()
						abort(st)
						return
					}
					s.pipe(st, peer, queue)
				}()
			}
		}()
	}
}
func abort(st *quic.Stream) { st.CancelRead(1); st.CancelWrite(1) }
func (s *Session) register(st *quic.Stream) chan []byte {
	q := make(chan []byte, 128)
	s.flows.Store(st.StreamID(), q)
	return q
}
func (s *Session) Open(ctx context.Context) (net.Conn, error) {
	st, err := s.conn.OpenStreamSync(ctx)
	if err != nil {
		return nil, err
	}
	deadline, ok := ctx.Deadline()
	if !ok {
		deadline = time.Now().Add(time.Second)
	}
	st.SetDeadline(deadline)
	q := s.register(st)
	var ack [1]byte
	if _, err = st.Write([]byte{1}); err == nil {
		_, err = io.ReadFull(st, ack[:])
	}
	if err != nil || ack[0] != 1 {
		s.flows.Delete(st.StreamID())
		abort(st)
		return nil, errors.New("air flow refused")
	}
	a, b := net.Pipe()
	go s.pipe(st, b, q)
	return a, nil
}

func (s *Session) receive() {
	for {
		b, e := s.conn.ReceiveDatagram(s.conn.Context())
		if e != nil {
			return
		}
		if len(b) < 16 || int(binary.BigEndian.Uint16(b[8:])) != len(b)-16 {
			continue
		}
		if q, ok := s.flows.Load(quic.StreamID(binary.BigEndian.Uint64(b))); ok {
			select {
			case q.(chan []byte) <- b[8:]:
				Received.Add(1)
			default:
				Dropped.Add(1)
			}
		}
	}
}

func frame(r io.Reader, b []byte) ([]byte, error) {
	if _, e := io.ReadFull(r, b[:8]); e != nil {
		return nil, e
	}
	n := int(binary.BigEndian.Uint16(b)) + 8
	_, e := io.ReadFull(r, b[8:n])
	return b[:n], e
}
func (s *Session) pipe(st *quic.Stream, local net.Conn, q chan []byte) {
	st.SetDeadline(time.Time{})
	done := make(chan struct{})
	defer func() { s.flows.Delete(st.StreamID()); close(done); abort(st); local.Close() }()
	// One local writer for both native datagrams and oversized reliable frames.
	go func() {
		defer local.Close()
		for {
			select {
			case <-done:
				return
			case b := <-q:
				local.SetWriteDeadline(time.Now().Add(5 * time.Second))
				if _, e := local.Write(b); e != nil {
					return
				}
			}
		}
	}()
	go func() {
		defer local.Close()
		buf := make([]byte, 65543)
		for {
			b, e := frame(st, buf)
			if e != nil {
				return
			}
			select {
			case <-done:
				return
			case q <- append([]byte(nil), b...):
			}
		}
	}()
	buf := make([]byte, 65551)
	binary.BigEndian.PutUint64(buf, uint64(st.StreamID()))
	for {
		b, e := frame(local, buf[8:])
		if e != nil {
			return
		}
		if len(b) <= 1400 {
			e = s.conn.SendDatagram(buf[:8+len(b)])
			if e == nil {
				Sent.Add(1)
				continue
			}
			var large *quic.DatagramTooLargeError
			if !errors.As(e, &large) {
				return
			}
		}
		if _, e = st.Write(b); e != nil {
			return
		}
		StreamFrames.Add(1)
	}
}
