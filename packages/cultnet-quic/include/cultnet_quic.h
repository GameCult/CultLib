/* CultNet QUIC — C ABI v1 (callback-free poll-queue over quinn + RFC 9221 + RFC 7250 RPK).
 *
 * This header is the single authoritative C ABI contract for `cultnet_quic`.
 * All FFI callers (.NET P/Invoke, Unity, C/C++) bind these 16 exports and the
 * 80-byte `cultnet_quic_event` layout.
 */

#ifndef CULTNET_QUIC_H
#define CULTNET_QUIC_H

#include <stddef.h>
#include <stdint.h>

#if defined(__cplusplus)
#define CULTNET_QUIC_STATIC_ASSERT(cond, msg) static_assert(cond, msg)
#elif defined(__STDC_VERSION__) && __STDC_VERSION__ >= 201112L
#define CULTNET_QUIC_STATIC_ASSERT(cond, msg) _Static_assert(cond, msg)
#else
#define CULTNET_QUIC_STATIC_ASSERT(cond, msg)
#endif

#if defined(_WIN32)
#  if defined(CULTNET_QUIC_BUILD)
#    define CULTNET_QUIC_API __declspec(dllexport)
#  else
#    define CULTNET_QUIC_API __declspec(dllimport)
#  endif
#else
#  if defined(CULTNET_QUIC_BUILD)
#    define CULTNET_QUIC_API __attribute__((visibility("default")))
#  else
#    define CULTNET_QUIC_API
#  endif
#endif

#if defined(__cplusplus)
extern "C" {
#endif

/* ---------------------------------------------------------------------------
 * 1. Event structure (exact 80-byte ABI contract, zero implicit padding)
 * --------------------------------------------------------------------------- */

struct cultnet_quic_event {
    uint32_t event_type;     /* offset  0 — cultnet_quic_event_type */
    uint32_t flags;          /* offset  4 — event flags (FIN, unidirectional, etc.) */
    uint64_t endpoint_id;    /* offset  8 */
    uint64_t connection_id;  /* offset 16 */
    uint64_t stream_id;      /* offset 24 */
    uint64_t code;           /* offset 32 — application close/error code */
    int32_t  payload_length; /* offset 40 — bytes copied into caller payload buffer */
    int32_t  reserved;       /* offset 44 — reserved, always 0 */
    uint8_t  peer_id[32];    /* offset 48 — SHA-256(RFC 8410 Ed25519 SPKI DER) */
};

CULTNET_QUIC_STATIC_ASSERT(sizeof(struct cultnet_quic_event) == 80,
    "cultnet_quic_event must be exactly 80 bytes");
CULTNET_QUIC_STATIC_ASSERT(offsetof(struct cultnet_quic_event, event_type) == 0,
    "cultnet_quic_event.event_type offset mismatch");
CULTNET_QUIC_STATIC_ASSERT(offsetof(struct cultnet_quic_event, flags) == 4,
    "cultnet_quic_event.flags offset mismatch");
CULTNET_QUIC_STATIC_ASSERT(offsetof(struct cultnet_quic_event, endpoint_id) == 8,
    "cultnet_quic_event.endpoint_id offset mismatch");
CULTNET_QUIC_STATIC_ASSERT(offsetof(struct cultnet_quic_event, connection_id) == 16,
    "cultnet_quic_event.connection_id offset mismatch");
CULTNET_QUIC_STATIC_ASSERT(offsetof(struct cultnet_quic_event, stream_id) == 24,
    "cultnet_quic_event.stream_id offset mismatch");
CULTNET_QUIC_STATIC_ASSERT(offsetof(struct cultnet_quic_event, code) == 32,
    "cultnet_quic_event.code offset mismatch");
CULTNET_QUIC_STATIC_ASSERT(offsetof(struct cultnet_quic_event, payload_length) == 40,
    "cultnet_quic_event.payload_length offset mismatch");
CULTNET_QUIC_STATIC_ASSERT(offsetof(struct cultnet_quic_event, reserved) == 44,
    "cultnet_quic_event.reserved offset mismatch");
CULTNET_QUIC_STATIC_ASSERT(offsetof(struct cultnet_quic_event, peer_id) == 48,
    "cultnet_quic_event.peer_id offset mismatch");

enum cultnet_quic_event_type {
    CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED = 1,
    CULTNET_QUIC_EVENT_CONNECTION_CONNECTED = 2,
    CULTNET_QUIC_EVENT_CONNECTION_SHUTDOWN = 3,
    CULTNET_QUIC_EVENT_DATAGRAM_RECEIVED = 4,
    CULTNET_QUIC_EVENT_STREAM_OPENED = 5,
    CULTNET_QUIC_EVENT_STREAM_DATA = 6,
    CULTNET_QUIC_EVENT_STREAM_CLOSED = 7,
    CULTNET_QUIC_EVENT_ENDPOINT_CLOSED = 8
};

enum cultnet_quic_event_flags {
    CULTNET_QUIC_FLAG_NONE = 0,
    CULTNET_QUIC_FLAG_FIN = 1,
    CULTNET_QUIC_FLAG_UNIDIRECTIONAL = 2
};

enum cultnet_quic_endpoint_flags {
    CULTNET_QUIC_ENDPOINT_CLIENT_ONLY = 0,
    CULTNET_QUIC_ENDPOINT_ENABLE_SERVER = 1
};

enum cultnet_quic_trust_mode {
    CULTNET_QUIC_TRUST_ALLOW_LIST = 0,
    CULTNET_QUIC_TRUST_ALLOW_ANY_RPK = 1
};

/* ---------------------------------------------------------------------------
 * 2. Return codes
 * --------------------------------------------------------------------------- */

#define CULTNET_QUIC_OK (0)
#define CULTNET_QUIC_EVENT_DELIVERED (1)
#define CULTNET_QUIC_BUFFER_TOO_SMALL (2)
#define CULTNET_QUIC_ERR_BAD_CALL (-1)
#define CULTNET_QUIC_ERR_BAD_ARGUMENT (-2)
#define CULTNET_QUIC_ERR_BACKPRESSURE (-3)
#define CULTNET_QUIC_ERR_INTERNAL_BASE (-1000)

/* ---------------------------------------------------------------------------
 * 3. Exports (16 callback-free functions)
 * --------------------------------------------------------------------------- */

CULTNET_QUIC_API int32_t cultnet_quic_runtime_open(void** out_runtime);

CULTNET_QUIC_API void cultnet_quic_runtime_close(void* runtime);

CULTNET_QUIC_API int32_t cultnet_quic_generate_seed(uint8_t* out_seed_32);

CULTNET_QUIC_API int32_t cultnet_quic_peer_id_from_seed(
    const uint8_t* seed_32,
    uint8_t* out_peer_id_32,
    uint8_t* out_spki_der_44);

CULTNET_QUIC_API int32_t cultnet_quic_endpoint_open(
    void* runtime,
    const char* bind_addr_utf8,
    const uint8_t* seed_32,
    uint32_t flags,
    uint32_t trust_mode,
    const uint8_t* allow_list_peer_ids,
    int32_t allow_list_count,
    uint64_t* out_endpoint_id,
    uint16_t* out_bound_port,
    const char* alpn_utf8);

CULTNET_QUIC_API int32_t cultnet_quic_endpoint_set_peer_allowed(
    void* runtime,
    uint64_t endpoint_id,
    const uint8_t* peer_id_32,
    int32_t allowed);

CULTNET_QUIC_API void cultnet_quic_endpoint_close(
    void* runtime,
    uint64_t endpoint_id);

/* Opens a connection to remote_addr_utf8 from endpoint_id.
 * If expected_peer_id_32 is non-NULL, it pins the peer's exact 32-byte Ed25519 PeerId
 * for this connection (overriding the endpoint's allow-list for this dial); if NULL,
 * the endpoint's TrustPolicy governs whether the remote peer is accepted.
 */
CULTNET_QUIC_API int32_t cultnet_quic_connection_open(
    void* runtime,
    uint64_t endpoint_id,
    const char* remote_addr_utf8,
    const char* server_name_utf8,
    const uint8_t* expected_peer_id_32,
    uint64_t* out_connection_id);

CULTNET_QUIC_API void cultnet_quic_connection_close(
    void* runtime,
    uint64_t connection_id,
    uint64_t error_code,
    const char* reason_utf8);

CULTNET_QUIC_API int32_t cultnet_quic_connection_max_datagram_size(
    void* runtime,
    uint64_t connection_id,
    int32_t* out_max_size);

CULTNET_QUIC_API int32_t cultnet_quic_connection_send_datagram(
    void* runtime,
    uint64_t connection_id,
    const uint8_t* payload,
    int32_t length);

/* Opens a new outbound stream on connection_id (bidirectional != 0 for bidi, 0 for uni).
 * Concurrent open streams per connection are capped at MAX_STREAMS_PER_CONNECTION (512);
 * exceeding the cap returns CULTNET_QUIC_ERR_BACKPRESSURE.
 */
CULTNET_QUIC_API int32_t cultnet_quic_stream_open(
    void* runtime,
    uint64_t connection_id,
    int32_t bidirectional,
    uint64_t* out_stream_id);

/* Enqueues up to length bytes on stream_id (and optional FIN when fin != 0).
 * Per-stream outbound write queue depth is capped at MAX_STREAM_OUTBOUND_QUEUE (256) writes
 * and maximum single send length / per-stream queued outbound byte budget are capped at
 * MAX_STREAM_OUTBOUND_BYTES (4 MiB = 4 * 1024 * 1024 bytes): larger payloads return
 * CULTNET_QUIC_ERR_BAD_ARGUMENT, and exceeding the queue depth or byte budget returns
 * CULTNET_QUIC_ERR_BACKPRESSURE.
 */
CULTNET_QUIC_API int32_t cultnet_quic_stream_send(
    void* runtime,
    uint64_t stream_id,
    const uint8_t* payload,
    int32_t length,
    int32_t fin);

/* Closes stream_id. error_code == 0 performs a bounded graceful close (draining queued
 * outbound writes + FIN up to GRACEFUL_CLOSE_TIMEOUT = 5 seconds; on timeout the stream is
 * reset with application error code 1); non-zero resets/stops immediately with error_code.
 */
CULTNET_QUIC_API void cultnet_quic_stream_close(
    void* runtime,
    uint64_t stream_id,
    uint64_t error_code);

/* Polls the next queued runtime event.
 * timeout_ms == 0 polls non-blocking; timeout_ms > 0 waits up to timeout_ms milliseconds;
 * negative timeout_ms (< 0) waits indefinitely until an event arrives or the runtime closes.
 */
CULTNET_QUIC_API int32_t cultnet_quic_next_event(
    void* runtime,
    int32_t timeout_ms,
    struct cultnet_quic_event* out_event,
    uint8_t* payload,
    int32_t payload_capacity,
    int32_t* out_required);

CULTNET_QUIC_API int32_t cultnet_quic_last_error(
    void* runtime,
    char* destination,
    int32_t capacity);

#if defined(__cplusplus)
}
#endif

#endif /* CULTNET_QUIC_H */
