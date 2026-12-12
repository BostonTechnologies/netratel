package main

import (
	"context"
	"crypto/tls"
	"crypto/x509"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log"
	"net"
	"net/http"
	"net/url"
	"os"
	"os/signal"
	"syscall"
	"time"
)

const maxConnectionInput = 8 * 1024 * 1024

type inputLimitedListener struct{ net.Listener }

func (l inputLimitedListener) Accept() (net.Conn, error) {
	socket, err := l.Listener.Accept()
	if err != nil {
		return nil, err
	}
	return &inputLimitedConnection{Conn: socket, remaining: maxConnectionInput}, nil
}

type inputLimitedConnection struct {
	net.Conn
	remaining int
}

func (c *inputLimitedConnection) Read(buffer []byte) (int, error) {
	// TLS serializes reads from the underlying socket. Cap the client's total
	// input because the WebSocket dependency buffers messages before parsing.
	if c.remaining <= 0 {
		return 0, io.EOF
	}
	n, err := c.Conn.Read(buffer[:min(len(buffer), c.remaining)])
	c.remaining -= n
	return n, err
}

type configuration struct {
	Listen               string
	GatewayCertificate   string
	GatewayKey           string
	AuthorityURL         string
	AuthorityCA          string
	AuthorityCertificate string
	AuthorityKey         string
}

func main() {
	// The upstream protocol logger may log malformed packets. Suppress its
	// output because a packet can contain an authorization grant.
	log.SetOutput(io.Discard)
	if len(os.Args) != 2 {
		fmt.Fprintln(os.Stderr, "usage: managed-sign-in-gateway <configuration.json>")
		os.Exit(2)
	}
	if err := run(os.Args[1]); err != nil {
		fmt.Fprintln(os.Stderr, "Managed sign-in gateway could not start or stopped unexpectedly.")
		os.Exit(1)
	}
}

func run(path string) error {
	file, err := os.Open(path)
	if err != nil {
		return err
	}
	var config configuration
	decoder := json.NewDecoder(io.LimitReader(file, 16384))
	decoder.DisallowUnknownFields()
	err = decoder.Decode(&config)
	file.Close()
	if err != nil || config.Listen == "" || config.GatewayCertificate == "" || config.GatewayKey == "" {
		return errConfiguration
	}
	backend, err := config.buildAuthority()
	if err != nil {
		return err
	}
	listener, err := net.Listen("tcp", config.Listen)
	if err != nil {
		return err
	}
	defer listener.Close()

	stopping, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()
	protocols := new(http.Protocols)
	protocols.SetHTTP1(true)
	server := &http.Server{
		Addr:              config.Listen,
		Handler:           newGateway(backend),
		ConnContext:       connectionContext,
		Protocols:         protocols,
		TLSConfig:         &tls.Config{MinVersion: tls.VersionTLS12},
		ReadHeaderTimeout: 5 * time.Second,
		IdleTimeout:       5 * time.Second,
		MaxHeaderBytes:    8 * 1024,
		ErrorLog:          log.New(io.Discard, "", 0),
	}
	go func() {
		<-stopping.Done()
		// Closing the process also terminates the hijacked WebSocket connections.
		server.Close()
	}()
	err = server.ServeTLS(inputLimitedListener{listener}, config.GatewayCertificate, config.GatewayKey)
	if errors.Is(err, http.ErrServerClosed) && stopping.Err() != nil {
		return nil
	}
	return err
}

func (config configuration) buildAuthority() (authority, error) {
	base, err := url.Parse(config.AuthorityURL)
	if err != nil || base.Scheme != "https" || base.Hostname() == "" || base.User != nil ||
		base.RawQuery != "" || base.ForceQuery || base.Fragment != "" || base.Path == "" || base.Path == "/" {
		return authority{}, errConfiguration
	}
	cert, err := tls.LoadX509KeyPair(config.AuthorityCertificate, config.AuthorityKey)
	if err != nil {
		return authority{}, err
	}
	ca, err := os.ReadFile(config.AuthorityCA)
	if err != nil {
		return authority{}, err
	}
	roots := x509.NewCertPool()
	if !roots.AppendCertsFromPEM(ca) {
		return authority{}, errConfiguration
	}
	transport := &http.Transport{
		TLSClientConfig: &tls.Config{
			MinVersion: tls.VersionTLS12,
			RootCAs:    roots, Certificates: []tls.Certificate{cert},
		},
		MaxIdleConnsPerHost:   8,
		DisableCompression:    true,
		ForceAttemptHTTP2:     true,
		ResponseHeaderTimeout: 8 * time.Second,
	}
	return authority{base: base, client: &http.Client{
		Transport: transport,
		CheckRedirect: func(*http.Request, []*http.Request) error {
			return http.ErrUseLastResponse
		},
	}}, nil
}
