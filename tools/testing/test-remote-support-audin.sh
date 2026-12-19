#!/usr/bin/env bash
# Run in the isolated browser-rdp build stage. Neither a microphone nor an RDP server is used.
set -euo pipefail
cd /tmp/guacamole-server-2f75f485f7939faa90a1c4cb97441699fcd2e113
plugin=/gateway/usr/lib/$(gcc -print-multiarch)/freerdp3
export LD_LIBRARY_PATH=/gateway/usr/lib:$plugin
cc -include config.h -I. -Isrc/common -Isrc/libguac -Isrc/protocols/rdp \
    $(pkg-config --cflags freerdp3 freerdp-client3 winpr3 cairo) \
    -x c - -L/gateway/usr/lib -L"$plugin" -lguac-client-rdp -lguacai-client -lguac \
    $(pkg-config --libs freerdp3 freerdp-client3 winpr3) -pthread -o /tmp/audio-test <<'C'
#include "rdp.h"
#include "channels/audio-input/audio-input.h"
#include "plugins/guacai/guacai-messages.h"
#include <guacamole/stream.h>
#include <guacamole/socket.h>
#include <unistd.h>
#include <errno.h>
#include <sys/socket.h>

#define CHECK(test) do { if (!(test)) { fprintf(stderr, "AUDIN check failed on line %d\n", __LINE__); exit(1); } } while (0)
static int accepted, opened;
static UINT write_message(IWTSVirtualChannel* channel, ULONG size, const BYTE* data, void* ctx) {
    if (data[0] == GUAC_RDP_MSG_SNDIN_FORMATS) {
        CHECK(size == 27 && data[1] == 1 && data[11] == 1 && data[13] == 0x80 && data[14] == 0x3e);
        accepted++;
    }
    if (data[0] == GUAC_RDP_MSG_SNDIN_OPEN_REPLY) {
        CHECK(size == 5);
        opened = data[1] ? -1 : 1;
    }
    return 0;
}

static void ack(int socket, const char* expected) {
    char response[80];
    int n = recv(socket, response, sizeof(response), MSG_DONTWAIT);
    CHECK(n == strlen(expected) && !memcmp(response, expected, n));
}

int main(void) {
    int pair[2];
    CHECK(socketpair(AF_UNIX, SOCK_STREAM, 0, pair) == 0);
    guac_client* client = guac_client_alloc();
    guac_rdp_client rdp = { .message_lock = PTHREAD_MUTEX_INITIALIZER };
    client->data = &rdp;
    guac_user user = { .client = client, .socket = guac_socket_open(pair[0]) };
    client->__users = &user;
    guac_stream stream = { .index = 7 };
    rdp.audio_input = guac_rdp_audio_buffer_alloc(client);
    IWTSVirtualChannel channel = { .Write = write_message };
    CHECK(!guac_rdp_audio_handler(&user, &stream, "audio/L16;rate=16000,channels=1"));
    BYTE data[8 + 2*18] = {2,0,0,0, 44,0,0,0,
        1,0,2,0, 0x80,0xbb,0,0, 0,0xee,2,0, 4,0,16,0,0,0,
        1,0,1,0, 0x80,0x3e,0,0, 0,0x7d,0,0, 2,0,16,0,0,0};
    wStream input;
    guac_rdp_ai_process_formats(client, &channel, Stream_StaticInit(&input, data, sizeof(data)));
    CHECK(accepted == 1);
    BYTE open[8] = {0x41,0x06}; /* 1601 samples exceeds the 100 ms cap */
    guac_rdp_ai_process_open(client, &channel, Stream_StaticInit(&input, open, sizeof(open)));
    CHECK(opened == -1 && !rdp.audio_input->packet);
    CHECK(recv(pair[1], data, sizeof(data), MSG_DONTWAIT) < 0 && errno == EAGAIN);
    open[0] = 0x40;
    guac_rdp_ai_process_open(client, &channel, Stream_StaticInit(&input, open, sizeof(open)));
    CHECK(opened == 1);
    ack(pair[1], "3.ack,1.7,2.OK,1.0;");
    BYTE chunk[640] = {1};
    CHECK(!stream.blob_handler(&user, &stream, chunk, sizeof(chunk)));
    ack(pair[1], "3.ack,1.7,3.PCM,1.0;");
    CHECK(rdp.audio_input->bytes_written == 640);
    CHECK(!stream.end_handler(&user, &stream));
    CHECK(!rdp.audio_input->stream && !rdp.audio_input->bytes_written && !rdp.audio_input->packet[0]);
    stream.index = 8;
    CHECK(!guac_rdp_audio_handler(&user, &stream, "audio/L16;rate=16000,channels=1"));
    ack(pair[1], "3.ack,1.8,2.OK,1.0;");
    guac_rdp_audio_buffer_end(rdp.audio_input);
    ack(pair[1], "3.ack,1.8,6.CLOSED,3.518;");
    guac_rdp_audio_buffer_free(rdp.audio_input);
    client->__users = NULL;
    guac_socket_free(user.socket);
    close(pair[1]);
    guac_client_free(client);
    pthread_mutex_destroy(&rdp.message_lock);
    return 0;
}
C
timeout 5 /tmp/audio-test
echo 'Synthetic AUDIN negotiation, packet bound, readiness, credits, queue clearing, restart and close passed.'
