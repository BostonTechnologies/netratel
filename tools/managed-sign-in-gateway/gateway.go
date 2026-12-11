package main

import (
	"context"
	"encoding/base64"
	"errors"
	"io"
	"net"
	"net/http"
	"strings"
	"time"

	protocol "github.com/BostonTechnologies/netratel/tools/managed-sign-in-gateway/internal/rdpgwprotocol"
	"github.com/bolkedebruin/rdpgw/cmd/rdpgw/identity"
	"github.com/google/uuid"
)

const handshakeTimeout = 20 * time.Second
const renewalInterval = 2 * time.Second

type connectionKey struct{}

type connection struct {
	socket    net.Conn
	id        uuid.UUID
	grant     string
	session   uuid.UUID
	handshake *time.Timer
	stop      context.CancelFunc
}

type gateway struct {
	authority authority
	rdp       *protocol.Gateway
	slots     chan struct{}
	probe     chan struct{}
}

func newGateway(backend authority) *gateway {
	g := &gateway{authority: backend, slots: make(chan struct{}, 8), probe: make(chan struct{}, 1)}
	g.rdp = &protocol.Gateway{
		TokenAuth:      true,
		CheckPAACookie: readGrant,
		CheckHost:      g.claimTarget,
		OpenTarget:     g.openClientTunnel,
		RedirectFlags: protocol.RedirectFlags{
			DisableAll: true,
		},
	}
	return g
}

func connectionContext(ctx context.Context, socket net.Conn) context.Context {
	return context.WithValue(ctx, connectionKey{}, &connection{socket: socket, id: uuid.New()})
}

func readGrant(ctx context.Context, value string) (bool, error) {
	conn, ok := ctx.Value(connectionKey{}).(*connection)
	if !ok || conn.grant != "" || len(value) != base64.RawURLEncoding.EncodedLen(32) {
		return false, nil
	}
	decoded, err := base64.RawURLEncoding.Strict().DecodeString(value)
	if err != nil || len(decoded) != 32 {
		return false, nil
	}
	conn.grant = value
	return true, nil
}

func (g *gateway) claimTarget(ctx context.Context, target string) (bool, error) {
	conn, ok := ctx.Value(connectionKey{}).(*connection)
	if !ok || conn.grant == "" || conn.session != uuid.Nil || !validTarget(target) {
		return false, nil
	}
	claim := claimRequest{Grant: conn.grant, Connection: conn.id, Target: target}
	conn.grant = ""
	started := time.Now()
	var receipt leaseReceipt
	if err := g.authority.exchange(ctx, "claim", claim, &receipt); err != nil {
		return false, err
	}
	conn.session = receipt.Session
	deadline, err := receipt.deadline(started)
	if err != nil {
		return false, err
	}
	if conn.handshake != nil && !conn.handshake.Stop() {
		return false, errors.New("gateway handshake expired")
	}
	if err := conn.socket.SetDeadline(deadline); err != nil {
		return false, err
	}
	go g.watch(ctx, conn.socket, leaseRequest{Session: conn.session, Connection: conn.id}, deadline, conn.stop)
	return true, nil
}

func (g *gateway) openClientTunnel(ctx context.Context, _ string) (io.ReadWriteCloser, error) {
	conn, ok := ctx.Value(connectionKey{}).(*connection)
	if !ok || conn.session == uuid.Nil {
		return nil, errors.New("Windows sign-in requires a claimed session")
	}
	return g.authority.openTransport(ctx, leaseRequest{Session: conn.session, Connection: conn.id}, func() {
		_ = conn.socket.Close()
	})
}

func (g *gateway) watch(ctx context.Context, socket net.Conn, lease leaseRequest, deadline time.Time, stop context.CancelFunc) {
	defer socket.Close()
	if stop != nil {
		defer stop()
	}
	ticker := time.NewTicker(renewalInterval)
	defer ticker.Stop()
	expiry := time.NewTimer(time.Until(deadline))
	defer expiry.Stop()
	for {
		select {
		case <-ctx.Done():
			return
		case <-expiry.C:
			return
		case <-ticker.C:
			started := time.Now()
			if !started.Before(deadline) {
				return
			}
			renewal, cancel := context.WithDeadline(ctx, deadline)
			var receipt leaseReceipt
			err := g.authority.exchange(renewal, "renew", lease, &receipt)
			cancel()
			if err != nil || receipt.Session != lease.Session || !time.Now().Before(deadline) {
				return
			}
			deadline, err = receipt.deadline(started)
			if err != nil || socket.SetDeadline(deadline) != nil {
				return
			}
			expiry.Reset(time.Until(deadline))
		}
	}
}

func (g *gateway) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	if r.URL.RawQuery != "" || r.URL.ForceQuery {
		w.WriteHeader(http.StatusBadRequest)
		return
	}
	if r.Method == http.MethodGet && r.URL.Path == "/health/ready" {
		select {
		case g.probe <- struct{}{}:
			defer func() { <-g.probe }()
		default:
			w.WriteHeader(http.StatusServiceUnavailable)
			return
		}
		if g.authority.exchange(r.Context(), "health", nil, nil) != nil {
			w.WriteHeader(http.StatusServiceUnavailable)
			return
		}
		w.WriteHeader(http.StatusNoContent)
		return
	}
	if r.Method != protocol.MethodRDGOUT || r.URL.Path != "/remoteDesktopGateway/" ||
		!strings.EqualFold(r.Header.Get("Upgrade"), "websocket") || !hasUpgradeToken(r.Header.Values("Connection")) {
		w.WriteHeader(http.StatusNotFound)
		return
	}
	select {
	case g.slots <- struct{}{}:
		defer func() { <-g.slots }()
	default:
		w.WriteHeader(http.StatusServiceUnavailable)
		return
	}
	conn, ok := r.Context().Value(connectionKey{}).(*connection)
	if !ok {
		w.WriteHeader(http.StatusServiceUnavailable)
		return
	}
	ctx, cancel := context.WithCancel(r.Context())
	conn.stop = cancel
	// The WebSocket upgrader clears the TCP deadlines. Keep an independent
	// handshake timer until the authority approves a bounded lease.
	conn.handshake = time.AfterFunc(handshakeTimeout, func() { conn.socket.Close() })
	defer func() {
		conn.handshake.Stop()
		cancel()
		conn.socket.Close()
		if conn.session != uuid.Nil {
			lease := leaseRequest{Session: conn.session, Connection: conn.id}
			_ = g.authority.exchange(context.Background(), "disconnect", lease, nil)
		}
	}()
	// Do not accept the legacy two-connection transport. Each authorization
	// is bound to one TLS/WebSocket connection and never resumes in place.
	id := identity.NewUser()
	peer, _, err := net.SplitHostPort(r.RemoteAddr)
	if err != nil {
		w.WriteHeader(http.StatusBadRequest)
		return
	}
	id.SetAttribute(identity.AttrRemoteAddr, r.RemoteAddr)
	id.SetAttribute(identity.AttrClientIp, peer)
	g.rdp.HandleGatewayProtocol(w, identity.AddToRequestCtx(id, r.WithContext(ctx)))
}

func hasUpgradeToken(values []string) bool {
	for _, value := range values {
		for token := range strings.SplitSeq(value, ",") {
			if strings.EqualFold(strings.TrimSpace(token), "upgrade") {
				return true
			}
		}
	}
	return false
}

func validTarget(target string) bool {
	host, port, err := net.SplitHostPort(target)
	if err != nil || port != "3389" || len(host) > 253 || !strings.Contains(host, ".") {
		return false
	}
	if net.ParseIP(host) != nil {
		return false
	}
	for label := range strings.SplitSeq(host, ".") {
		if len(label) == 0 || len(label) > 63 || label[0] == '-' || label[len(label)-1] == '-' {
			return false
		}
		for _, ch := range label {
			if (ch < 'a' || ch > 'z') && (ch < 'A' || ch > 'Z') && (ch < '0' || ch > '9') && ch != '-' {
				return false
			}
		}
	}
	return true
}

var errConfiguration = errors.New("invalid managed sign-in gateway configuration")
