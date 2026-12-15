use std::collections::{HashMap, HashSet};
use std::ffi::CString;
use std::net::{IpAddr, Ipv4Addr, SocketAddr};
use std::sync::Arc;
use std::time::{Duration, Instant};

use bytes::Bytes;
use cultnet_quic::ffi::{
    CULTNET_QUIC_BUFFER_TOO_SMALL, CULTNET_QUIC_ENDPOINT_CLIENT_ONLY,
    CULTNET_QUIC_ENDPOINT_ENABLE_SERVER, CULTNET_QUIC_ERR_BAD_CALL, CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED,
    CULTNET_QUIC_EVENT_CONNECTION_CONNECTED, CULTNET_QUIC_EVENT_CONNECTION_SHUTDOWN,
    CULTNET_QUIC_EVENT_DATAGRAM_RECEIVED, CULTNET_QUIC_EVENT_DELIVERED,
    CULTNET_QUIC_EVENT_STREAM_CLOSED, CULTNET_QUIC_EVENT_STREAM_DATA,
    CULTNET_QUIC_EVENT_STREAM_OPENED, CULTNET_QUIC_FLAG_FIN, CULTNET_QUIC_OK,
    CULTNET_QUIC_TRUST_ALLOW_LIST, CultNetQuicEvent, cultnet_quic_connection_close,
    cultnet_quic_connection_max_datagram_size, cultnet_quic_connection_open,
    cultnet_quic_connection_send_datagram, cultnet_quic_endpoint_close, cultnet_quic_endpoint_open,
    cultnet_quic_endpoint_set_peer_allowed, cultnet_quic_generate_seed, cultnet_quic_last_error,
    cultnet_quic_next_event, cultnet_quic_peer_id_from_seed, cultnet_quic_runtime_close,
    cultnet_quic_runtime_open, cultnet_quic_stream_close, cultnet_quic_stream_open,
    cultnet_quic_stream_send,
};
use cultnet_quic::{
    CultNetQuicError, DEFAULT_MAX_FRAME_BYTES, LengthPrefixedMessageFramer, PeerId, QuicConfig,
    QuicEndpoint, RpkIdentity, TrustPolicy, encode_frame, read_framed, write_framed,
};

fn loopback_ephemeral() -> SocketAddr {
    SocketAddr::new(IpAddr::V4(Ipv4Addr::LOCALHOST), 0)
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn mutual_rpk_handshake_rejects_wrong_pin_and_unlisted_client() {
    let server_id = Arc::new(RpkIdentity::generate().unwrap());
    let client_id = Arc::new(RpkIdentity::generate().unwrap());
    let wrong_id = Arc::new(RpkIdentity::generate().unwrap());

    let server_trust = TrustPolicy::allow_list([]);
    let server = QuicEndpoint::bind_server(
        loopback_ephemeral(),
        Arc::clone(&server_id),
        server_trust.clone(),
        QuicConfig::default(),
    )
    .unwrap();
    let server_addr = server.local_addr().unwrap();

    let server_task = tokio::spawn(async move {
        let mut accepted = Vec::new();
        while let Some(res) = server.accept().await {
            if let Ok(conn) = res {
                accepted.push(conn);
                break;
            }
        }
        accepted
    });

    // 1. Client pinning wrong server PeerId fails handshake immediately.
    let client = QuicEndpoint::bind_client(
        loopback_ephemeral(),
        Arc::clone(&client_id),
        TrustPolicy::allow_any_rpk_insecure_opt_in(),
        QuicConfig::default(),
    )
    .unwrap();
    let wrong_pin_res = client
        .connect(server_addr, "localhost", Some(wrong_id.peer_id()))
        .await;
    assert!(
        wrong_pin_res.is_err(),
        "client pinning wrong server PeerId must fail handshake"
    );

    // 2. Unlisted client pinning right server PeerId: client finishes Connecting (half-RTT before
    //    server ClientCertVerifier finishes), then promptly observes ConnectionClosed from TLS alert.
    let unlisted_conn = client
        .connect(server_addr, "localhost", Some(server_id.peer_id()))
        .await;
    match unlisted_conn {
        Err(_) => {}
        Ok(conn) => {
            let closed = tokio::time::timeout(Duration::from_secs(3), conn.closed())
                .await
                .expect("unlisted client must observe prompt close alert");
            assert!(
                matches!(closed, quinn::ConnectionError::ConnectionClosed(_))
                    || matches!(closed, quinn::ConnectionError::ApplicationClosed(_))
                    || matches!(closed, quinn::ConnectionError::LocallyClosed),
                "unexpected close error: {closed:?}"
            );
        }
    }

    // 3. Live allow_peer admits subsequent reconnect and verifies mutual PeerIds.
    assert!(server_trust.allow_peer(client_id.peer_id()));
    let conn = client
        .connect(server_addr, "localhost", Some(server_id.peer_id()))
        .await
        .expect("allowlisted client must connect");
    assert_eq!(conn.remote_peer_id(), server_id.peer_id());
    assert_eq!(conn.remote_spki_der(), server_id.spki_der());

    let accepted = tokio::time::timeout(Duration::from_secs(3), server_task)
        .await
        .unwrap()
        .unwrap();
    assert_eq!(accepted.len(), 1);
    assert_eq!(accepted[0].remote_peer_id(), client_id.peer_id());
    assert_eq!(accepted[0].remote_spki_der(), client_id.spki_der());

    conn.close(0, b"done");
    client.wait_idle().await;
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn rfc9221_datagrams_and_multistream_no_hol_blocking() {
    let server_id = Arc::new(RpkIdentity::generate().unwrap());
    let client_id = Arc::new(RpkIdentity::generate().unwrap());

    let server = QuicEndpoint::bind_server(
        loopback_ephemeral(),
        Arc::clone(&server_id),
        TrustPolicy::pinned(client_id.peer_id()),
        QuicConfig::default(),
    )
    .unwrap();
    let server_addr = server.local_addr().unwrap();

    let client = QuicEndpoint::bind_client(
        loopback_ephemeral(),
        Arc::clone(&client_id),
        TrustPolicy::pinned(server_id.peer_id()),
        QuicConfig::default(),
    )
    .unwrap();

    let accept_fut = server.accept();
    let connect_fut = client.connect(server_addr, "localhost", None);
    let (accepted_opt, client_res) = tokio::join!(accept_fut, connect_fut);
    let server_conn = accepted_opt.unwrap().unwrap();
    let client_conn = client_res.unwrap();

    // Bi-directional RFC 9221 datagram exchange + oversized fail-closed check.
    let max_dg = client_conn
        .max_datagram_size()
        .expect("RFC 9221 datagrams must be enabled");
    assert!(max_dg >= 1000, "expected >= 1000 byte datagram MTU, got {max_dg}");

    let hard_oversized_err = client_conn
        .send_datagram(Bytes::from(vec![0xAA; 65536]))
        .unwrap_err();
    assert!(
        matches!(hard_oversized_err, CultNetQuicError::DatagramTooLarge { .. }),
        "expected DatagramTooLarge, got {hard_oversized_err:?}"
    );

    client_conn
        .send_datagram(Bytes::from_static(b"ping-dg"))
        .unwrap();
    let rx_server = tokio::time::timeout(Duration::from_secs(2), server_conn.recv_datagram())
        .await
        .unwrap()
        .unwrap();
    assert_eq!(rx_server.as_ref(), b"ping-dg");

    server_conn
        .send_datagram(Bytes::from_static(b"pong-dg"))
        .unwrap();
    let rx_client = tokio::time::timeout(Duration::from_secs(2), client_conn.recv_datagram())
        .await
        .unwrap()
        .unwrap();
    assert_eq!(rx_client.as_ref(), b"pong-dg");

    // Verify exact max_datagram_size + 1 boundary (accounting for async PMTUD growth).
    let mut boundary_checked = false;
    for _ in 0..4 {
        let cur_max = client_conn.max_datagram_size().unwrap();
        match client_conn.send_datagram(Bytes::from(vec![0xAA; cur_max + 1])) {
            Err(e) => {
                assert!(
                    matches!(e, CultNetQuicError::DatagramTooLarge { .. }),
                    "expected DatagramTooLarge, got {e:?}"
                );
                boundary_checked = true;
                break;
            }
            Ok(()) => {
                assert!(client_conn.max_datagram_size().unwrap() > cur_max);
            }
        }
    }
    assert!(boundary_checked, "max_datagram_size() + 1 must fail closed");

    // Two concurrent reliable streams with BE-u32 framing: stream 2 completes even while
    // stream 1 stalls mid-frame (demonstrating independent stream delivery without HOL blocking).
    let (mut c_send_1, _c_recv_1) = client_conn.open_bi().await.unwrap();
    let (mut c_send_2, _c_recv_2) = client_conn.open_bi().await.unwrap();

    // Send only the 4-byte length header of a 100-byte frame on stream 1 so it stays incomplete.
    let partial_frame = encode_frame(&[0x11; 100]).unwrap();
    c_send_1.write_all(&partial_frame[..4]).await.unwrap();

    // Send a complete framed message on stream 2.
    write_framed(&mut c_send_2, b"fast-stream-2").await.unwrap();
    c_send_2.finish().unwrap();

    let server_read_task = tokio::spawn(async move {
        let mut got_fast = None;
        for _ in 0..2 {
            let (_s_send, mut s_recv) = server_conn.accept_bi().await.unwrap();
            let first = tokio::time::timeout(
                Duration::from_millis(250),
                read_framed(&mut s_recv, DEFAULT_MAX_FRAME_BYTES),
            )
            .await;
            if let Ok(Ok(Some(payload))) = first {
                got_fast = Some(payload);
            }
        }
        got_fast
    });

    let got = server_read_task.await.unwrap();
    assert_eq!(got.as_deref(), Some(b"fast-stream-2".as_slice()));

    // Also test LengthPrefixedMessageFramer parity on split chunks.
    let mut framer = LengthPrefixedMessageFramer::new();
    let f1 = encode_frame(b"alpha").unwrap();
    let f2 = encode_frame(b"beta").unwrap();
    let mut combined = Vec::new();
    combined.extend_from_slice(&f1);
    combined.extend_from_slice(&f2);
    assert!(framer.push(&combined[..3]).is_empty());
    let decoded = framer.push(&combined[3..]);
    assert_eq!(decoded, vec![b"alpha".to_vec(), b"beta".to_vec()]);

    drop(c_send_1);
    client_conn.close(0, b"done");
    client.wait_idle().await;
    server.wait_idle().await;
}

fn poll_until<F>(
    runtime: *mut std::ffi::c_void,
    timeout: Duration,
    mut predicate: F,
) -> Vec<(CultNetQuicEvent, Vec<u8>)>
where
    F: FnMut(&CultNetQuicEvent, &[u8]) -> bool,
{
    let deadline = Instant::now() + timeout;
    let mut out = Vec::new();
    let mut buf = vec![0u8; 4096];
    loop {
        let remaining = deadline.saturating_duration_since(Instant::now());
        if remaining.is_zero() {
            panic!("timed out waiting for FFI event; collected {} events", out.len());
        }
        let mut evt = CultNetQuicEvent::default();
        let mut required = 0i32;
        let rc = unsafe {
            cultnet_quic_next_event(
                runtime,
                remaining.as_millis().min(200) as i32,
                &mut evt,
                buf.as_mut_ptr(),
                buf.len() as i32,
                &mut required,
            )
        };
        if rc == CULTNET_QUIC_BUFFER_TOO_SMALL {
            buf.resize(required as usize, 0);
            continue;
        }
        if rc == CULTNET_QUIC_OK {
            continue;
        }
        assert_eq!(rc, CULTNET_QUIC_EVENT_DELIVERED);
        let payload = buf[..(evt.payload_length as usize)].to_vec();
        let done = predicate(&evt, &payload);
        out.push((evt, payload));
        if done {
            return out;
        }
    }
}

#[test]
fn ffi_quiesce_and_bad_handle_safety() {
    unsafe {
    // Bad handle / null arg safety checks.
    assert_eq!(cultnet_quic_runtime_open(std::ptr::null_mut()), CULTNET_QUIC_ERR_BAD_CALL);
    assert_eq!(cultnet_quic_generate_seed(std::ptr::null_mut()), CULTNET_QUIC_ERR_BAD_CALL);
    assert_eq!(
        cultnet_quic_peer_id_from_seed(std::ptr::null(), std::ptr::null_mut(), std::ptr::null_mut()),
        CULTNET_QUIC_ERR_BAD_CALL
    );
    let mut err_buf = [0i8; 64];
    assert_eq!(
        cultnet_quic_last_error(std::ptr::null_mut(), err_buf.as_mut_ptr(), 64),
        CULTNET_QUIC_ERR_BAD_CALL
    );
    cultnet_quic_runtime_close(std::ptr::null_mut());

    // 1. Open runtime, spawn blocked poller, verify runtime_close wakes poller and joins cleanly.
    let mut rt: *mut std::ffi::c_void = std::ptr::null_mut();
    assert_eq!(cultnet_quic_runtime_open(&mut rt), CULTNET_QUIC_OK);
    assert!(!rt.is_null());

    // Null payload with non-zero capacity must be rejected.
    let mut evt = CultNetQuicEvent::default();
    let mut req = 0i32;
    assert_eq!(
        cultnet_quic_next_event(rt, 0, &mut evt, std::ptr::null_mut(), 16, &mut req),
        CULTNET_QUIC_ERR_BAD_CALL
    );
    // Stale IDs return -1 without panicking.
    assert_eq!(
        cultnet_quic_connection_max_datagram_size(rt, 999_999, &mut req),
        CULTNET_QUIC_ERR_BAD_CALL
    );
    assert_eq!(
        cultnet_quic_stream_send(rt, 999_999, std::ptr::null(), 0, 1),
        CULTNET_QUIC_ERR_BAD_CALL
    );

    let rt_addr = rt as usize;
    let poller = std::thread::spawn(move || {
        let ptr = rt_addr as *mut std::ffi::c_void;
        let mut e = CultNetQuicEvent::default();
        let mut r = 0i32;
        let mut b = [0u8; 64];
        cultnet_quic_next_event(ptr, 10_000, &mut e, b.as_mut_ptr(), 64, &mut r)
    });

    std::thread::sleep(Duration::from_millis(40));
    let close_start = Instant::now();
    cultnet_quic_runtime_close(rt);
    assert!(
        close_start.elapsed() < Duration::from_secs(2),
        "runtime_close must wake blocked poller promptly"
    );
    let poller_rc = poller.join().unwrap();
    assert_eq!(poller_rc, CULTNET_QUIC_OK);

    // 2. Full FFI loopback: two-phase poll, datagram, stream, live allowlist, shutdown emitted once.
    let mut rt2: *mut std::ffi::c_void = std::ptr::null_mut();
    assert_eq!(cultnet_quic_runtime_open(&mut rt2), CULTNET_QUIC_OK);

    let mut srv_seed = [0u8; 32];
    let mut cli_seed = [0u8; 32];
    assert_eq!(cultnet_quic_generate_seed(srv_seed.as_mut_ptr()), CULTNET_QUIC_OK);
    assert_eq!(cultnet_quic_generate_seed(cli_seed.as_mut_ptr()), CULTNET_QUIC_OK);

    let mut srv_pid = [0u8; 32];
    let mut cli_pid = [0u8; 32];
    assert_eq!(
        cultnet_quic_peer_id_from_seed(srv_seed.as_ptr(), srv_pid.as_mut_ptr(), std::ptr::null_mut()),
        CULTNET_QUIC_OK
    );
    assert_eq!(
        cultnet_quic_peer_id_from_seed(cli_seed.as_ptr(), cli_pid.as_mut_ptr(), std::ptr::null_mut()),
        CULTNET_QUIC_OK
    );

    let bind_addr = CString::new("127.0.0.1:0").unwrap();
    let mut srv_ep = 0u64;
    let mut srv_port = 0u16;
    assert_eq!(
        cultnet_quic_endpoint_open(
            rt2,
            bind_addr.as_ptr(),
            srv_seed.as_ptr(),
            CULTNET_QUIC_ENDPOINT_ENABLE_SERVER,
            CULTNET_QUIC_TRUST_ALLOW_LIST,
            std::ptr::null(),
            0,
            &mut srv_ep,
            &mut srv_port,
        ),
        CULTNET_QUIC_OK
    );
    assert_ne!(srv_ep, 0);
    assert_ne!(srv_port, 0);

    // Allow client dynamically.
    assert_eq!(
        cultnet_quic_endpoint_set_peer_allowed(rt2, srv_ep, cli_pid.as_ptr(), 1),
        CULTNET_QUIC_OK
    );

    let mut cli_ep = 0u64;
    assert_eq!(
        cultnet_quic_endpoint_open(
            rt2,
            bind_addr.as_ptr(),
            cli_seed.as_ptr(),
            CULTNET_QUIC_ENDPOINT_CLIENT_ONLY,
            CULTNET_QUIC_TRUST_ALLOW_LIST,
            srv_pid.as_ptr(),
            1,
            &mut cli_ep,
            std::ptr::null_mut(),
        ),
        CULTNET_QUIC_OK
    );

    let remote_addr = CString::new(format!("127.0.0.1:{srv_port}")).unwrap();
    let sni = CString::new("localhost").unwrap();
    let mut cli_conn = 0u64;
    assert_eq!(
        cultnet_quic_connection_open(
            rt2,
            cli_ep,
            remote_addr.as_ptr(),
            sni.as_ptr(),
            srv_pid.as_ptr(),
            &mut cli_conn,
        ),
        CULTNET_QUIC_OK
    );
    assert_ne!(cli_conn, 0);

    let mut saw_accepted = None;
    let mut saw_connected = false;
    poll_until(rt2, Duration::from_secs(3), |e, _| {
        if e.event_type == CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED {
            assert_eq!(e.peer_id, cli_pid);
            saw_accepted = Some(e.connection_id);
        } else if e.event_type == CULTNET_QUIC_EVENT_CONNECTION_CONNECTED && e.connection_id == cli_conn {
            assert_eq!(e.peer_id, srv_pid);
            saw_connected = true;
        }
        saw_accepted.is_some() && saw_connected
    });
    let srv_conn = saw_accepted.unwrap();

    // Send datagram and verify two-phase buffer-too-small query before reading.
    let msg = b"ffi-dg-payload";
    assert_eq!(
        cultnet_quic_connection_send_datagram(rt2, cli_conn, msg.as_ptr(), msg.len() as i32),
        CULTNET_QUIC_OK
    );
    let mut probe_evt = CultNetQuicEvent::default();
    let mut probe_req = 0i32;
    loop {
        let rc = cultnet_quic_next_event(rt2, 2000, &mut probe_evt, std::ptr::null_mut(), 0, &mut probe_req);
        if rc == CULTNET_QUIC_BUFFER_TOO_SMALL {
            assert_eq!(probe_req, msg.len() as i32);
            let mut exact = vec![0u8; probe_req as usize];
            let rc2 = cultnet_quic_next_event(
                rt2,
                2000,
                &mut probe_evt,
                exact.as_mut_ptr(),
                exact.len() as i32,
                &mut probe_req,
            );
            assert_eq!(rc2, CULTNET_QUIC_EVENT_DELIVERED);
            assert_eq!(probe_evt.event_type, CULTNET_QUIC_EVENT_DATAGRAM_RECEIVED);
            assert_eq!(exact.as_slice(), msg);
            break;
        }
        assert_eq!(rc, CULTNET_QUIC_OK, "unexpected rc={rc}");
    }

    // Stream open + send + FIN + close.
    let mut stream_id = 0u64;
    assert_eq!(cultnet_quic_stream_open(rt2, cli_conn, 1, &mut stream_id), CULTNET_QUIC_OK);
    let stream_payload = b"hello-stream-ffi";
    assert_eq!(
        cultnet_quic_stream_send(
            rt2,
            stream_id,
            stream_payload.as_ptr(),
            stream_payload.len() as i32,
            1
        ),
        CULTNET_QUIC_OK
    );

    let mut received_stream = Vec::new();
    let mut saw_fin = false;
    poll_until(rt2, Duration::from_secs(3), |e, p| {
        if e.event_type == CULTNET_QUIC_EVENT_STREAM_DATA && e.connection_id == srv_conn {
            received_stream.extend_from_slice(p);
            if (e.flags & CULTNET_QUIC_FLAG_FIN) != 0 {
                saw_fin = true;
            }
        }
        saw_fin
    });
    assert_eq!(received_stream.as_slice(), stream_payload);

    cultnet_quic_stream_close(rt2, stream_id, 0);
    let reason = CString::new("test-done").unwrap();
    cultnet_quic_connection_close(rt2, cli_conn, 42, reason.as_ptr());

    // Shutdown emitted exactly once for cli_conn and once for srv_conn.
    let mut cli_shutdowns = 0;
    let mut srv_shutdowns = 0;
    poll_until(rt2, Duration::from_secs(3), |e, _| {
        if e.event_type == CULTNET_QUIC_EVENT_CONNECTION_SHUTDOWN {
            if e.connection_id == cli_conn {
                cli_shutdowns += 1;
            } else if e.connection_id == srv_conn {
                srv_shutdowns += 1;
            }
        }
        cli_shutdowns >= 1 && srv_shutdowns >= 1
    });
    assert_eq!(cli_shutdowns, 1);
    assert_eq!(srv_shutdowns, 1);

    // Ensure no duplicate shutdown is queued.
    let mut extra_evt = CultNetQuicEvent::default();
    let mut extra_buf = [0u8; 256];
    let mut extra_req = 0i32;
    while cultnet_quic_next_event(
        rt2,
        20,
        &mut extra_evt,
        extra_buf.as_mut_ptr(),
        extra_buf.len() as i32,
        &mut extra_req,
    ) == CULTNET_QUIC_EVENT_DELIVERED
    {
        assert_ne!(
            extra_evt.event_type, CULTNET_QUIC_EVENT_CONNECTION_SHUTDOWN,
            "CONNECTION_SHUTDOWN must be emitted exactly once per connection_id"
        );
    }

    // Verify PeerId hex consistency from FFI seed.
    let peer_from_ffi = PeerId::from_bytes(cli_pid);
    assert_eq!(peer_from_ffi.to_hex().len(), 64);

    cultnet_quic_endpoint_close(rt2, cli_ep);
    cultnet_quic_endpoint_close(rt2, srv_ep);
    cultnet_quic_runtime_close(rt2);
    }
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn revoked_peer_cannot_reconnect_via_tls_resumption() {
    use std::sync::atomic::{AtomicUsize, Ordering};

    let server_id = Arc::new(RpkIdentity::generate().unwrap());
    let client_id = Arc::new(RpkIdentity::generate().unwrap());
    let server_trust = TrustPolicy::allow_list([client_id.peer_id()]);

    let server = QuicEndpoint::bind_server(
        loopback_ephemeral(),
        Arc::clone(&server_id),
        server_trust.clone(),
        QuicConfig::default(),
    )
    .unwrap();
    let server_addr = server.local_addr().unwrap();

    let client = QuicEndpoint::bind_client(
        loopback_ephemeral(),
        Arc::clone(&client_id),
        TrustPolicy::pinned(server_id.peer_id()),
        QuicConfig::default(),
    )
    .unwrap();

    let accepted_count = Arc::new(AtomicUsize::new(0));
    let revoked_dg_count = Arc::new(AtomicUsize::new(0));
    let accepted_clone = Arc::clone(&accepted_count);
    let revoked_clone = Arc::clone(&revoked_dg_count);

    let server_clone = server.clone();
    let accept_task = tokio::spawn(async move {
        while let Some(res) = server_clone.accept().await {
            if let Ok(conn) = res {
                accepted_clone.fetch_add(1, Ordering::SeqCst);
                let revoked_c = Arc::clone(&revoked_clone);
                tokio::spawn(async move {
                    while let Ok(dg) = conn.recv_datagram().await {
                        if dg.as_ref() == b"revoked-client-datagram" {
                            revoked_c.fetch_add(1, Ordering::SeqCst);
                        }
                    }
                });
            }
        }
    });

    let conn1 = client
        .connect(server_addr, "localhost", Some(server_id.peer_id()))
        .await
        .expect("allowed peer must connect initially");
    conn1.send_datagram(Bytes::from_static(b"allowed-dg")).unwrap();
    tokio::time::sleep(Duration::from_millis(80)).await;
    conn1.close(0, b"done-1");

    assert!(server_trust.revoke_peer(client_id.peer_id()));
    match client
        .connect(server_addr, "localhost", Some(server_id.peer_id()))
        .await
    {
        Err(_) => {}
        Ok(conn2) => {
            let _ = conn2.send_datagram(Bytes::from_static(b"revoked-client-datagram"));
            let _ = tokio::time::timeout(Duration::from_secs(3), conn2.closed())
                .await
                .expect("revoked client must close promptly");
        }
    }

    tokio::time::sleep(Duration::from_millis(150)).await;
    assert_eq!(accepted_count.load(Ordering::SeqCst), 1, "revoked peer must not be accepted again");
    assert_eq!(revoked_dg_count.load(Ordering::SeqCst), 0, "revoked peer must not deliver datagrams");

    server.close(0, b"done");
    let _ = tokio::time::timeout(Duration::from_secs(2), accept_task).await;
}

#[test]
fn ffi_stream_send_fin_and_immediate_graceful_close_delivers_all_chunks() {
    unsafe {
        let mut rt: *mut std::ffi::c_void = std::ptr::null_mut();
        assert_eq!(cultnet_quic_runtime_open(&mut rt), CULTNET_QUIC_OK);

        let mut srv_seed = [0u8; 32];
        let mut cli_seed = [0u8; 32];
        assert_eq!(cultnet_quic_generate_seed(srv_seed.as_mut_ptr()), CULTNET_QUIC_OK);
        assert_eq!(cultnet_quic_generate_seed(cli_seed.as_mut_ptr()), CULTNET_QUIC_OK);
        let mut srv_pid = [0u8; 32];
        let mut cli_pid = [0u8; 32];
        assert_eq!(
            cultnet_quic_peer_id_from_seed(srv_seed.as_ptr(), srv_pid.as_mut_ptr(), std::ptr::null_mut()),
            CULTNET_QUIC_OK
        );
        assert_eq!(
            cultnet_quic_peer_id_from_seed(cli_seed.as_ptr(), cli_pid.as_mut_ptr(), std::ptr::null_mut()),
            CULTNET_QUIC_OK
        );

        let bind_addr = CString::new("127.0.0.1:0").unwrap();
        let mut srv_ep = 0u64;
        let mut srv_port = 0u16;
        assert_eq!(
            cultnet_quic_endpoint_open(
                rt,
                bind_addr.as_ptr(),
                srv_seed.as_ptr(),
                CULTNET_QUIC_ENDPOINT_ENABLE_SERVER,
                CULTNET_QUIC_TRUST_ALLOW_LIST,
                cli_pid.as_ptr(),
                1,
                &mut srv_ep,
                &mut srv_port,
            ),
            CULTNET_QUIC_OK
        );
        let mut cli_ep = 0u64;
        assert_eq!(
            cultnet_quic_endpoint_open(
                rt,
                bind_addr.as_ptr(),
                cli_seed.as_ptr(),
                CULTNET_QUIC_ENDPOINT_CLIENT_ONLY,
                CULTNET_QUIC_TRUST_ALLOW_LIST,
                srv_pid.as_ptr(),
                1,
                &mut cli_ep,
                std::ptr::null_mut(),
            ),
            CULTNET_QUIC_OK
        );

        let remote_addr = CString::new(format!("127.0.0.1:{srv_port}")).unwrap();
        let sni = CString::new("localhost").unwrap();
        let mut cli_conn = 0u64;
        assert_eq!(
            cultnet_quic_connection_open(rt, cli_ep, remote_addr.as_ptr(), sni.as_ptr(), srv_pid.as_ptr(), &mut cli_conn),
            CULTNET_QUIC_OK
        );

        let mut srv_conn = None;
        let mut cli_ready = false;
        poll_until(rt, Duration::from_secs(3), |e, _| {
            if e.event_type == CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED {
                srv_conn = Some(e.connection_id);
            } else if e.event_type == CULTNET_QUIC_EVENT_CONNECTION_CONNECTED && e.connection_id == cli_conn {
                cli_ready = true;
            }
            srv_conn.is_some() && cli_ready
        });
        let srv_conn = srv_conn.unwrap();

        const TRIALS: usize = 20;
        for i in 0..TRIALS {
            let mut sid = 0u64;
            assert_eq!(cultnet_quic_stream_open(rt, cli_conn, 0, &mut sid), CULTNET_QUIC_OK);
            let msg = format!("graceful-payload-{i:02}");
            assert_eq!(
                cultnet_quic_stream_send(rt, sid, msg.as_ptr(), msg.len() as i32, 1),
                CULTNET_QUIC_OK
            );
            // Immediate graceful close must NOT reset/drop queued write+FIN!
            cultnet_quic_stream_close(rt, sid, 0);
        }

        let mut stream_bufs: HashMap<u64, (Vec<u8>, bool)> = HashMap::new();
        poll_until(rt, Duration::from_secs(5), |e, p| {
            if e.connection_id == srv_conn && e.event_type == CULTNET_QUIC_EVENT_STREAM_DATA {
                let entry = stream_bufs.entry(e.stream_id).or_default();
                entry.0.extend_from_slice(p);
                if (e.flags & CULTNET_QUIC_FLAG_FIN) != 0 {
                    entry.1 = true;
                }
            }
            stream_bufs.values().filter(|(_, fin)| *fin).count() == TRIALS
        });

        let mut received: Vec<String> = stream_bufs
            .into_values()
            .filter(|(_, fin)| *fin)
            .map(|(bytes, _)| String::from_utf8(bytes).unwrap())
            .collect();
        received.sort();
        let expected: Vec<String> = (0..TRIALS).map(|i| format!("graceful-payload-{i:02}")).collect();
        assert_eq!(received, expected, "all 20 payloads + FIN must arrive intact");

        cultnet_quic_runtime_close(rt);
    }
}

#[test]
fn ffi_high_churn_shutdown_ordering_and_u64_error_code_roundtrip() {
    unsafe {
        let mut rt: *mut std::ffi::c_void = std::ptr::null_mut();
        assert_eq!(cultnet_quic_runtime_open(&mut rt), CULTNET_QUIC_OK);

        let mut srv_seed = [0u8; 32];
        let mut cli_seed = [0u8; 32];
        assert_eq!(cultnet_quic_generate_seed(srv_seed.as_mut_ptr()), CULTNET_QUIC_OK);
        assert_eq!(cultnet_quic_generate_seed(cli_seed.as_mut_ptr()), CULTNET_QUIC_OK);
        let mut srv_pid = [0u8; 32];
        let mut cli_pid = [0u8; 32];
        assert_eq!(
            cultnet_quic_peer_id_from_seed(srv_seed.as_ptr(), srv_pid.as_mut_ptr(), std::ptr::null_mut()),
            CULTNET_QUIC_OK
        );
        assert_eq!(
            cultnet_quic_peer_id_from_seed(cli_seed.as_ptr(), cli_pid.as_mut_ptr(), std::ptr::null_mut()),
            CULTNET_QUIC_OK
        );

        let bind_addr = CString::new("127.0.0.1:0").unwrap();
        let mut srv_ep = 0u64;
        let mut srv_port = 0u16;
        assert_eq!(
            cultnet_quic_endpoint_open(
                rt,
                bind_addr.as_ptr(),
                srv_seed.as_ptr(),
                CULTNET_QUIC_ENDPOINT_ENABLE_SERVER,
                CULTNET_QUIC_TRUST_ALLOW_LIST,
                cli_pid.as_ptr(),
                1,
                &mut srv_ep,
                &mut srv_port,
            ),
            CULTNET_QUIC_OK
        );
        let mut cli_ep = 0u64;
        assert_eq!(
            cultnet_quic_endpoint_open(
                rt,
                bind_addr.as_ptr(),
                cli_seed.as_ptr(),
                CULTNET_QUIC_ENDPOINT_CLIENT_ONLY,
                CULTNET_QUIC_TRUST_ALLOW_LIST,
                srv_pid.as_ptr(),
                1,
                &mut cli_ep,
                std::ptr::null_mut(),
            ),
            CULTNET_QUIC_OK
        );

        let remote_addr = CString::new(format!("127.0.0.1:{srv_port}")).unwrap();
        let sni = CString::new("localhost").unwrap();

        // Part A: > u32::MAX 62-bit application error code round-trip.
        const BIG_APP_CODE: u64 = 0x1_0000_0005;
        let mut code_cli_conn = 0u64;
        assert_eq!(
            cultnet_quic_connection_open(rt, cli_ep, remote_addr.as_ptr(), sni.as_ptr(), srv_pid.as_ptr(), &mut code_cli_conn),
            CULTNET_QUIC_OK
        );
        let mut code_srv_conn = None;
        let mut code_cli_ready = false;
        poll_until(rt, Duration::from_secs(3), |e, _| {
            if e.event_type == CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED {
                code_srv_conn = Some(e.connection_id);
            } else if e.event_type == CULTNET_QUIC_EVENT_CONNECTION_CONNECTED && e.connection_id == code_cli_conn {
                code_cli_ready = true;
            }
            code_srv_conn.is_some() && code_cli_ready
        });
        let code_srv_conn = code_srv_conn.unwrap();
        let reason = CString::new("big-u64-code").unwrap();
        cultnet_quic_connection_close(rt, code_cli_conn, BIG_APP_CODE, reason.as_ptr());

        let mut local_code = None;
        let mut peer_code = None;
        poll_until(rt, Duration::from_secs(3), |e, _| {
            if e.event_type == CULTNET_QUIC_EVENT_CONNECTION_SHUTDOWN {
                if e.connection_id == code_cli_conn {
                    local_code = Some(e.code);
                } else if e.connection_id == code_srv_conn {
                    peer_code = Some(e.code);
                }
            }
            local_code.is_some() && peer_code.is_some()
        });
        assert_eq!(local_code, Some(BIG_APP_CODE));
        assert_eq!(peer_code, Some(BIG_APP_CODE), "peer must observe full >u32::MAX error code");

        // Part B: Concurrent stream_open vs connection_close churn must NEVER emit stream events after CONNECTION_SHUTDOWN.
        for _ in 0..40 {
            let mut c = 0u64;
            assert_eq!(
                cultnet_quic_connection_open(rt, cli_ep, remote_addr.as_ptr(), sni.as_ptr(), srv_pid.as_ptr(), &mut c),
                CULTNET_QUIC_OK
            );
            poll_until(rt, Duration::from_secs(3), |e, _| {
                e.event_type == CULTNET_QUIC_EVENT_CONNECTION_CONNECTED && e.connection_id == c
            });

            let rt_addr = rt as usize;
            let closer = std::thread::spawn(move || {
                std::thread::sleep(Duration::from_millis(2));
                cultnet_quic_connection_close(rt_addr as *mut std::ffi::c_void, c, 99, std::ptr::null());
            });
            for _ in 0..16 {
                let mut sid = 0u64;
                if cultnet_quic_stream_open(rt, c, 1, &mut sid) == CULTNET_QUIC_OK {
                    let _ = cultnet_quic_stream_send(rt, sid, b"churn".as_ptr(), 5, 1);
                    cultnet_quic_stream_close(rt, sid, 0);
                }
            }
            closer.join().unwrap();
        }

        // Drain all queued events and check strict per-connection shutdown ordering.
        let mut shutdown_conns = HashSet::new();
        let mut evt = CultNetQuicEvent::default();
        let mut buf = vec![0u8; 4096];
        let mut req = 0i32;
        loop {
            let rc = cultnet_quic_next_event(rt, 60, &mut evt, buf.as_mut_ptr(), buf.len() as i32, &mut req);
            if rc == CULTNET_QUIC_BUFFER_TOO_SMALL {
                buf.resize(req as usize, 0);
                continue;
            }
            if rc == CULTNET_QUIC_OK {
                break;
            }
            assert_eq!(rc, CULTNET_QUIC_EVENT_DELIVERED);
            if evt.event_type == CULTNET_QUIC_EVENT_CONNECTION_SHUTDOWN {
                assert!(
                    shutdown_conns.insert(evt.connection_id),
                    "duplicate CONNECTION_SHUTDOWN for conn {}",
                    evt.connection_id
                );
            } else if matches!(
                evt.event_type,
                CULTNET_QUIC_EVENT_STREAM_OPENED
                    | CULTNET_QUIC_EVENT_STREAM_DATA
                    | CULTNET_QUIC_EVENT_STREAM_CLOSED
            ) {
                assert!(
                    !shutdown_conns.contains(&evt.connection_id),
                    "stream event {} emitted AFTER CONNECTION_SHUTDOWN for conn {}",
                    evt.event_type,
                    evt.connection_id
                );
            }
        }

        cultnet_quic_runtime_close(rt);
    }
}
