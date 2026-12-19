#!/usr/bin/env bash
# Run in the disposable browser-rdp build stage, without a Windows host.
set -euo pipefail
cd /tmp/guacamole-server-2f75f485f7939faa90a1c4cb97441699fcd2e113
export LD_LIBRARY_PATH=/gateway/usr/lib
# Exercise the real static FreeRDP request callback between Guacamole blobs.
cc -include config.h -I. -Isrc/common -Isrc/libguac -Isrc/protocols/rdp \
    $(pkg-config --cflags freerdp3 freerdp-client3 winpr3 cairo) \
    -ffunction-sections -fdata-sections -Wl,--gc-sections \
    -x c - -L/gateway/usr/lib -lguac-client-rdp -lguac $(pkg-config --libs freerdp3 freerdp-client3 winpr3) -pthread -o /tmp/clipboard-test <<'C'
#include "channels/cliprdr.c"

static int advertised;
static int reads;

static UINT announce(CliprdrClientContext* ctx, const CLIPRDR_FORMAT_LIST* formats) {
    advertised++;
    return CHANNEL_RC_OK;
}

static UINT receive(CliprdrClientContext* ctx, const CLIPRDR_FORMAT_DATA_RESPONSE* response) {
    const BYTE old[] = { 'A', 0, 0, 0 };
    const BYTE next[] = { 0x3c, 0xd8, 0x10, 0xdf, 9, 0, 13, 0, 10, 0, 0, 0 };
    const BYTE* expected = advertised ? next : old;
    size_t size = advertised ? sizeof(next) : sizeof(old);
    if (response->common.msgFlags != CB_RESPONSE_OK || response->common.dataLen != size ||
            memcmp(response->requestedFormatData, expected, size))
        exit(1);
    reads++;
    return CHANNEL_RC_OK;
}

int main(void) {
    guac_rdp_settings settings = { .clipboard_crlf = 1 };
    guac_rdp_client rdp = { .settings = &settings, .message_lock = PTHREAD_MUTEX_INITIALIZER };
    guac_client client = { .data = &rdp };
    guac_user user = { .client = &client };
    guac_stream stream = { .index = 7 };
    rdp.clipboard = guac_rdp_clipboard_alloc(&client);
    CliprdrClientContext channel = { .custom = rdp.clipboard, .ClientFormatList = announce,
        .ClientFormatDataResponse = receive };
    rdp.clipboard->cliprdr = &channel;
    CLIPRDR_FORMAT_DATA_REQUEST request = { .requestedFormatId = CF_UNICODETEXT };
    guac_common_clipboard_append(rdp.clipboard->clipboard, "A", 2);
    guac_rdp_clipboard_handler(&user, &stream, "text/plain");
    stream.blob_handler(&user, &stream, "\xf0\x9f", 2);
    guac_rdp_cliprdr_format_data_request(&channel, &request);
    stream.blob_handler(&user, &stream, "\x8c\x90\t\n", 4);
    guac_rdp_cliprdr_format_data_request(&channel, &request);
    if (advertised || reads != 2)
        return 1;
    stream.end_handler(&user, &stream);
    guac_rdp_cliprdr_format_data_request(&channel, &request);
    if (advertised != 1 || reads != 3 || rdp.clipboard->pending_paste != 7)
        return 1;
    guac_rdp_clipboard_free(rdp.clipboard);
    pthread_mutex_destroy(&rdp.message_lock);
    return 0;
}
C
/tmp/clipboard-test
echo 'CLIPRDR delayed reads, split Unicode, tab, CRLF and terminator passed.'
