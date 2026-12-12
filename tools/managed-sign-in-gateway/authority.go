package main

import (
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"net/url"
	"sync"
	"time"

	"github.com/google/uuid"
)

const authorityTimeout = 2 * time.Second

type claimRequest struct {
	Grant      string    `json:"grant"`
	Connection uuid.UUID `json:"connection"`
	Target     string    `json:"target"`
}

type leaseRequest struct {
	Session    uuid.UUID `json:"session"`
	Connection uuid.UUID `json:"connection"`
}

type leaseReceipt struct {
	Session         uuid.UUID `json:"session"`
	ValidForSeconds int       `json:"validForSeconds"`
}

func (r leaseReceipt) deadline(started time.Time) (time.Time, error) {
	if r.Session == uuid.Nil || r.ValidForSeconds < 1 || r.ValidForSeconds > 10 {
		return time.Time{}, errors.New("invalid lease receipt")
	}
	deadline := started.Add(time.Duration(r.ValidForSeconds) * time.Second)
	if !deadline.After(time.Now()) {
		return time.Time{}, errors.New("lease receipt expired")
	}
	return deadline, nil
}

type authority struct {
	base   *url.URL
	client *http.Client
}

func (a authority) openTransport(ctx context.Context, lease leaseRequest, onClose func()) (io.ReadWriteCloser, error) {
	lifetime, cancel := context.WithCancel(ctx)
	source, sink := io.Pipe()
	request, err := http.NewRequestWithContext(lifetime, http.MethodPost, a.base.JoinPath("transport").String(), source)
	if err == nil {
		request.Header.Set("Content-Type", "application/octet-stream")
		request.Header.Set("X-NetRatel-Sign-In-Session", lease.Session.String())
		request.Header.Set("X-NetRatel-Sign-In-Connection", lease.Connection.String())
		response, failure := a.client.Do(request)
		if failure == nil && response.StatusCode == http.StatusOK && response.ProtoMajor == 2 {
			return &transportStream{body: response.Body, writer: sink, cancel: cancel, onClose: onClose}, nil
		}
		if response != nil {
			response.Body.Close()
		}
	}
	cancel()
	sink.Close()
	source.Close()
	return nil, errors.New("Windows sign-in transport was unavailable")
}

type transportStream struct {
	body    io.ReadCloser
	writer  *io.PipeWriter
	cancel  context.CancelFunc
	onClose func()
	closed  sync.Once
}

func (stream *transportStream) Read(buffer []byte) (int, error) {
	return stream.body.Read(buffer)
}

func (stream *transportStream) Write(buffer []byte) (int, error) {
	return stream.writer.Write(buffer)
}

func (stream *transportStream) Close() error {
	stream.closed.Do(func() {
		stream.cancel()
		stream.writer.Close()
		stream.body.Close()
		stream.onClose()
	})
	return nil
}

func (a authority) exchange(ctx context.Context, operation string, body any, receipt *leaseReceipt) error {
	ctx, cancel := context.WithTimeout(ctx, authorityTimeout)
	defer cancel()
	var payload io.Reader
	if body != nil {
		data, err := json.Marshal(body)
		if err != nil {
			return err
		}
		payload = bytes.NewReader(data)
	}
	method := http.MethodPost
	if body == nil {
		method = http.MethodHead
	}
	request, err := http.NewRequestWithContext(ctx, method, a.base.JoinPath(operation).String(), payload)
	if err != nil {
		return err
	}
	request.Header.Set("Content-Type", "application/json")
	response, err := a.client.Do(request)
	if err != nil {
		return err
	}
	defer response.Body.Close()
	if receipt == nil && response.StatusCode == http.StatusNoContent {
		return nil
	}
	if receipt == nil || response.StatusCode != http.StatusOK {
		return errors.New("authority refused the request")
	}
	decoder := json.NewDecoder(io.LimitReader(response.Body, 4096))
	if err := decoder.Decode(receipt); err != nil {
		return err
	}
	if err := decoder.Decode(new(any)); err != io.EOF {
		return errors.New("invalid authority response")
	}
	return nil
}
