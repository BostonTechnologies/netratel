package main

import (
	"context"
	"crypto/tls"
	"encoding/base64"
	"encoding/binary"
	"encoding/json"
	"errors"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"sync/atomic"
	"testing"
	"time"

	protocol "github.com/BostonTechnologies/netratel/tools/managed-sign-in-gateway/internal/rdpgwprotocol"
	"github.com/google/uuid"
	"github.com/gorilla/websocket"
)

func TestExactTargetOneUseAndRevocation(t *testing.T) {
	target := "desktop.lab.example:3389"
	grant := base64.RawURLEncoding.EncodeToString(make([]byte, 32))
	session := uuid.New()
	var redeemed atomic.Bool
	var revoked atomic.Bool
	var connectionID atomic.Value
	backend := httptest.NewTLSServer(http.HandlerFunc(func(response http.ResponseWriter, request *http.Request) {
		switch request.URL.Path {
		case "/authority/claim":
			var claim claimRequest
			if json.NewDecoder(request.Body).Decode(&claim) != nil || claim.Grant != grant || claim.Target != target ||
				claim.Connection == uuid.Nil || !redeemed.CompareAndSwap(false, true) {
				response.WriteHeader(http.StatusForbidden)
				return
			}
			connectionID.Store(claim.Connection)
		case "/authority/renew":
			var lease leaseRequest
			if json.NewDecoder(request.Body).Decode(&lease) != nil || lease.Session != session ||
				lease.Connection != connectionID.Load() || revoked.Load() {
				response.WriteHeader(http.StatusForbidden)
				return
			}
		default:
			response.WriteHeader(http.StatusNotFound)
			return
		}
		if err := json.NewEncoder(response).Encode(leaseReceipt{Session: session, ValidForSeconds: 6}); err != nil {
			t.Error(err)
		}
	}))
	t.Cleanup(backend.Close)
	base, err := url.Parse(backend.URL + "/authority")
	if err != nil {
		t.Fatal(err)
	}
	gateway := newGateway(authority{base: base, client: backend.Client()})
	wrong, _ := fixtureConnection(t, grant)
	if approved, _ := gateway.claimTarget(wrong, "different.lab.example:3389"); approved || redeemed.Load() {
		t.Fatal("wrong hostname was accepted or consumed the grant")
	}
	current, socket := fixtureConnection(t, grant)
	if approved, err := gateway.claimTarget(current, target); !approved || err != nil {
		t.Fatalf("approved connection was refused: %v", err)
	}
	duplicate, _ := fixtureConnection(t, grant)
	if approved, _ := gateway.claimTarget(duplicate, target); approved {
		t.Fatal("duplicate connection redeemed the grant")
	}
	if err := socket.SetReadDeadline(time.Now().Add(4 * time.Second)); err != nil {
		t.Fatal(err)
	}
	revoked.Store(true)
	if _, err := socket.Read(make([]byte, 1)); err == nil || errors.Is(err, os.ErrDeadlineExceeded) {
		t.Fatalf("revoked connection stayed open: %v", err)
	}
}

func TestWindowsSignInAcceptsAWorkgroupComputerName(t *testing.T) {
	if !validTarget("DISPLAY-PC:3389") {
		t.Fatal("valid Windows computer name was rejected")
	}
	for _, target := range []string{"127.0.0.1:3389", "DISPLAY-PC:445", "DISPLAY PC:3389", ":3389"} {
		if validTarget(target) {
			t.Errorf("invalid Windows computer target was accepted: %s", target)
		}
	}
}

func TestLeaseReceiptUsesRequestStartAndBoundsExpiry(t *testing.T) {
	started := time.Now()
	session := uuid.New()
	for _, receipt := range []leaseReceipt{{session, 0}, {session, 11}, {uuid.Nil, 5}} {
		if _, err := receipt.deadline(started); err == nil {
			t.Fatal("invalid lease receipt was accepted")
		}
	}
	valid := leaseReceipt{Session: session, ValidForSeconds: 5}
	if deadline, err := valid.deadline(started); err != nil || !deadline.Equal(started.Add(5*time.Second)) {
		t.Fatal("lease deadline was extended beyond the authorized request")
	}
	if _, err := valid.deadline(started.Add(-6 * time.Second)); err == nil {
		t.Fatal("an expired response was accepted")
	}
}

func TestProviderClosesIdleConnectionAtExpiryWithoutASocketDeadline(t *testing.T) {
	server, client := net.Pipe()
	defer client.Close()
	ctx, cancel := context.WithCancel(t.Context())
	defer cancel()
	gateway := newGateway(authority{})
	go gateway.watch(ctx, server, leaseRequest{}, time.Now().Add(100*time.Millisecond), cancel)
	if err := client.SetReadDeadline(time.Now().Add(time.Second)); err != nil {
		t.Fatal(err)
	}
	if _, err := client.Read(make([]byte, 1)); err == nil || errors.Is(err, os.ErrDeadlineExceeded) {
		t.Fatalf("expired connection stayed open: %v", err)
	}
}

func TestClientTunnelUsesTheClaimedLeaseOverHTTP2(t *testing.T) {
	session := uuid.New()
	server, desktop := net.Pipe()
	defer server.Close()
	defer desktop.Close()
	ctx, cancel := context.WithTimeout(connectionContext(t.Context(), server), 5*time.Second)
	defer cancel()
	conn := ctx.Value(connectionKey{}).(*connection)
	backend := httptest.NewUnstartedServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.ProtoMajor != 2 || r.Method != http.MethodPost || r.URL.Path != "/authority/transport" ||
			r.Header.Get("X-NetRatel-Sign-In-Session") != session.String() ||
			r.Header.Get("X-NetRatel-Sign-In-Connection") != conn.id.String() {
			w.WriteHeader(http.StatusForbidden)
			return
		}
		w.WriteHeader(http.StatusOK)
		w.(http.Flusher).Flush()
		payload := make([]byte, len("from operator"))
		if _, err := io.ReadFull(r.Body, payload); err != nil || string(payload) != "from operator" {
			t.Errorf("operator payload did not reach the Client transport: %v", err)
			return
		}
		_, _ = io.WriteString(w, "from Windows")
	}))
	backend.EnableHTTP2 = true
	backend.StartTLS()
	defer backend.Close()
	base, err := url.Parse(backend.URL + "/authority")
	if err != nil {
		t.Fatal(err)
	}
	gateway := newGateway(authority{base: base, client: backend.Client()})
	if _, err := gateway.openClientTunnel(ctx, "unreachable.example:3389"); err == nil {
		t.Fatal("a connection without a claim opened the Windows channel")
	}
	conn.session = session
	stream, err := gateway.openClientTunnel(ctx, "unreachable.example:3389")
	if err != nil {
		t.Fatal(err)
	}
	defer stream.Close()
	if _, err := io.WriteString(stream, "from operator"); err != nil {
		t.Fatal(err)
	}
	payload := make([]byte, len("from Windows"))
	if _, err := io.ReadFull(stream, payload); err != nil || string(payload) != "from Windows" {
		t.Fatalf("Windows payload did not reach the client: %v", err)
	}
}

func TestConnectionInputBudgetBoundsBufferedReads(t *testing.T) {
	server, client := net.Pipe()
	defer server.Close()
	defer client.Close()
	written := make(chan error, 1)
	go func() {
		_, err := client.Write([]byte("abc"))
		written <- err
	}()
	limited := &inputLimitedConnection{Conn: server, remaining: 3}
	buffer := make([]byte, 16)
	if n, err := limited.Read(buffer); err != nil || string(buffer[:n]) != "abc" {
		t.Fatalf("bounded read returned %d bytes, %v", n, err)
	}
	if err := <-written; err != nil {
		t.Fatal(err)
	}
	if _, err := limited.Read(buffer); !errors.Is(err, io.EOF) {
		t.Fatalf("input limit did not close reads: %v", err)
	}
}

func TestWebSocketGatewayChecksTheAuthorityBeforeOpeningAnRdpChannel(t *testing.T) {
	claims := make(chan claimRequest, 1)
	authorityServer := httptest.NewTLSServer(http.HandlerFunc(func(response http.ResponseWriter, request *http.Request) {
		var claim claimRequest
		if request.Method != http.MethodPost || request.URL.Path != "/authority/claim" ||
			json.NewDecoder(request.Body).Decode(&claim) != nil {
			response.WriteHeader(http.StatusBadRequest)
			return
		}
		select {
		case claims <- claim:
		default:
			t.Error("gateway submitted a second claim")
		}
		response.WriteHeader(http.StatusForbidden)
	}))
	defer authorityServer.Close()
	base, err := url.Parse(authorityServer.URL + "/authority")
	if err != nil {
		t.Fatal(err)
	}
	gateway := newGateway(authority{base: base, client: authorityServer.Client()})
	front := httptest.NewUnstartedServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		// The Gorilla test client sends GET. Native RD Gateway clients send
		// RDG_OUT_DATA before the same WebSocket frame exchange.
		r.Method = protocol.MethodRDGOUT
		gateway.ServeHTTP(w, r)
	}))
	front.Config.ConnContext = connectionContext
	front.StartTLS()
	defer front.Close()
	endpoint, err := url.Parse(front.URL + "/remoteDesktopGateway/")
	if err != nil {
		t.Fatal(err)
	}
	endpoint.Scheme = "wss"
	transport := front.Client().Transport.(*http.Transport)
	dialer := websocket.Dialer{HandshakeTimeout: 5 * time.Second,
		TLSClientConfig: &tls.Config{MinVersion: tls.VersionTLS12, RootCAs: transport.TLSClientConfig.RootCAs}}
	socket, response, err := dialer.DialContext(t.Context(), endpoint.String(), nil)
	if err != nil {
		if response != nil {
			response.Body.Close()
		}
		t.Fatal(err)
	}
	defer socket.Close()
	if err := socket.SetReadDeadline(time.Now().Add(5 * time.Second)); err != nil {
		t.Fatal(err)
	}
	order := binary.LittleEndian
	handshake := order.AppendUint16(make([]byte, 4), protocol.HTTP_EXTENDED_AUTH_PAA)
	exchangePacket(t, socket, protocol.PKT_TYPE_HANDSHAKE_REQUEST, protocol.PKT_TYPE_HANDSHAKE_RESPONSE, handshake)

	grant := base64.RawURLEncoding.EncodeToString(make([]byte, 32))
	cookie := protocol.EncodeUTF16(grant)
	tunnel := order.AppendUint32(nil, protocol.HTTP_CAPABILITY_IDLE_TIMEOUT)
	tunnel = order.AppendUint16(tunnel, protocol.HTTP_TUNNEL_PACKET_FIELD_PAA_COOKIE)
	tunnel = order.AppendUint16(tunnel, 0)
	tunnel = order.AppendUint16(tunnel, uint16(len(cookie)))
	exchangePacket(t, socket, protocol.PKT_TYPE_TUNNEL_CREATE, protocol.PKT_TYPE_TUNNEL_RESPONSE, append(tunnel, cookie...))
	client := protocol.EncodeUTF16("fixture")
	identity := append(order.AppendUint16(nil, uint16(len(client))), client...)
	exchangePacket(t, socket, protocol.PKT_TYPE_TUNNEL_AUTH, protocol.PKT_TYPE_TUNNEL_AUTH_RESPONSE, identity)

	host := protocol.EncodeUTF16("desktop.lab.example")
	channel := order.AppendUint16([]byte{1, 0}, 3389)
	channel = order.AppendUint16(channel, 3)
	channel = order.AppendUint16(channel, uint16(len(host)))
	reply := exchangePacket(t, socket, protocol.PKT_TYPE_CHANNEL_CREATE, protocol.PKT_TYPE_CHANNEL_RESPONSE, append(channel, host...))
	if len(reply) < 4 || order.Uint32(reply) == 0 {
		t.Fatal("authority denial did not prevent the RDP channel")
	}
	select {
	case claim := <-claims:
		if claim.Connection == uuid.Nil || claim.Grant != grant || claim.Target != "desktop.lab.example:3389" {
			t.Fatal("authority did not receive the expected connection, grant and target")
		}
	default:
		t.Fatal("gateway did not consult the private authority")
	}
}

func exchangePacket(t *testing.T, socket *websocket.Conn, kind, replyKind uint16, payload []byte) []byte {
	t.Helper()
	order := binary.LittleEndian
	packet := order.AppendUint16(nil, kind)
	packet = order.AppendUint16(packet, 0)
	packet = order.AppendUint32(packet, uint32(8+len(payload)))
	if err := socket.WriteMessage(websocket.BinaryMessage, append(packet, payload...)); err != nil {
		t.Fatal(err)
	}
	messageType, reply, err := socket.ReadMessage()
	if err != nil || messageType != websocket.BinaryMessage || len(reply) < 8 || order.Uint16(reply) != replyKind {
		t.Fatalf("missing gateway reply type %d: %v", replyKind, err)
	}
	return reply[8:]
}

func fixtureConnection(t *testing.T, grant string) (context.Context, net.Conn) {
	t.Helper()
	server, client := net.Pipe()
	ctx, cancel := context.WithCancel(t.Context())
	t.Cleanup(func() {
		cancel()
		server.Close()
		client.Close()
	})
	ctx = connectionContext(ctx, server)
	if allowed, err := readGrant(ctx, grant); err != nil || !allowed {
		t.Fatal("valid grant could not be received")
	}
	return ctx, client
}
