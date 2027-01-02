use std::collections::{HashMap, HashSet};
use std::ffi::CString;
use std::net::{IpAddr, Ipv4Addr, SocketAddr};
use std::sync::Arc;
use std::time::{Duration, Instant};

use bytes::Bytes;
use cultnet_quic::ffi::{
    CULTNET_QUIC_BUFFER_TOO_SMALL, CULTNET_QUIC_ENDPOINT_CLIENT_ONLY,
    CULTNET_QUIC_ENDPOINT_ENABLE_SERVER, CULTNET_QUIC_ERR_BACKPRESSURE,
    CULTNET_QUIC_ERR_BAD_ARGUMENT, CULTNET_QUIC_ERR_BAD_CALL,
    CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED,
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
    assert!(framer.push(&combined[..3]).unwrap().is_empty());
    let decoded = framer.push(&combined[3..]).unwrap();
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
    let (ready_tx, ready_rx) = std::sync::mpsc::channel();
    let poller = std::thread::spawn(move || {
        let ptr = rt_addr as *mut std::ffi::c_void;
        let mut e = CultNetQuicEvent::default();
        let mut r = 0i32;
        let mut b = [0u8; 64];
        let _ = ready_tx.send(());
        cultnet_quic_next_event(ptr, 10_000, &mut e, b.as_mut_ptr(), 64, &mut r)
    });

    ready_rx.recv().unwrap();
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
            std::ptr::null(),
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
            std::ptr::null(),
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
                std::ptr::null(),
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
                std::ptr::null(),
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
                std::ptr::null(),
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
                std::ptr::null(),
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

#[test]
fn ffi_burst_datagrams_and_streams_vs_connection_close_zero_data_after_shutdown() {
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
                std::ptr::null(),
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
                std::ptr::null(),
            ),
            CULTNET_QUIC_OK
        );

        let remote_addr = CString::new(format!("127.0.0.1:{srv_port}")).unwrap();
        let sni = CString::new("localhost").unwrap();

        for round in 0..30 {
            let mut cli_conn = 0u64;
            assert_eq!(
                cultnet_quic_connection_open(
                    rt,
                    cli_ep,
                    remote_addr.as_ptr(),
                    sni.as_ptr(),
                    srv_pid.as_ptr(),
                    &mut cli_conn,
                ),
                CULTNET_QUIC_OK
            );
            let mut srv_conn = None;
            let mut cli_ready = false;
            poll_until(rt, Duration::from_secs(3), |e, _| {
                if e.event_type == CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED {
                    srv_conn = Some(e.connection_id);
                } else if e.event_type == CULTNET_QUIC_EVENT_CONNECTION_CONNECTED
                    && e.connection_id == cli_conn
                {
                    cli_ready = true;
                }
                srv_conn.is_some() && cli_ready
            });
            let srv_conn = srv_conn.unwrap();

            let mut sid = 0u64;
            assert_eq!(cultnet_quic_stream_open(rt, cli_conn, 1, &mut sid), CULTNET_QUIC_OK);

            // Race a burst of datagrams + stream chunks on cli_conn against local close of srv_conn.
            let rt_addr = rt as usize;
            let delay_ms = (round % 3) as u64;
            let closer = std::thread::spawn(move || {
                if delay_ms > 0 {
                    std::thread::sleep(Duration::from_millis(delay_ms));
                }
                cultnet_quic_connection_close(
                    rt_addr as *mut std::ffi::c_void,
                    srv_conn,
                    55,
                    std::ptr::null(),
                );
            });

            let dg_payload = [0xABu8; 64];
            for i in 0..64 {
                let _ = cultnet_quic_connection_send_datagram(
                    rt,
                    cli_conn,
                    dg_payload.as_ptr(),
                    dg_payload.len() as i32,
                );
                let chunk = format!("burst-{round}-{i:02}");
                let _ = cultnet_quic_stream_send(
                    rt,
                    sid,
                    chunk.as_ptr(),
                    chunk.len() as i32,
                    i32::from(i == 63),
                );
            }
            closer.join().unwrap();

            // Drain all events for this round and assert 0 data events after CONNECTION_SHUTDOWN.
            let mut shutdown_conns = HashSet::new();
            let mut closed_streams = HashSet::new();
            let mut evt = CultNetQuicEvent::default();
            let mut buf = vec![0u8; 4096];
            let mut req = 0i32;
            let deadline = Instant::now() + Duration::from_secs(3);
            while Instant::now() < deadline {
                let rc = cultnet_quic_next_event(
                    rt,
                    25,
                    &mut evt,
                    buf.as_mut_ptr(),
                    buf.len() as i32,
                    &mut req,
                );
                if rc == CULTNET_QUIC_BUFFER_TOO_SMALL {
                    buf.resize(req as usize, 0);
                    continue;
                }
                if rc == CULTNET_QUIC_OK {
                    if shutdown_conns.contains(&srv_conn) && shutdown_conns.contains(&cli_conn) {
                        break;
                    }
                    continue;
                }
                assert_eq!(rc, CULTNET_QUIC_EVENT_DELIVERED);
                match evt.event_type {
                    CULTNET_QUIC_EVENT_CONNECTION_SHUTDOWN => {
                        assert!(
                            shutdown_conns.insert(evt.connection_id),
                            "round {round}: duplicate CONNECTION_SHUTDOWN for conn {}",
                            evt.connection_id
                        );
                    }
                    CULTNET_QUIC_EVENT_STREAM_CLOSED => {
                        assert!(
                            !shutdown_conns.contains(&evt.connection_id),
                            "round {round}: STREAM_CLOSED after CONNECTION_SHUTDOWN for conn {}",
                            evt.connection_id
                        );
                        closed_streams.insert(evt.stream_id);
                    }
                    CULTNET_QUIC_EVENT_DATAGRAM_RECEIVED => {
                        assert!(
                            !shutdown_conns.contains(&evt.connection_id),
                            "round {round}: DATAGRAM_RECEIVED after CONNECTION_SHUTDOWN for conn {}",
                            evt.connection_id
                        );
                    }
                    CULTNET_QUIC_EVENT_STREAM_DATA => {
                        assert!(
                            !shutdown_conns.contains(&evt.connection_id),
                            "round {round}: STREAM_DATA after CONNECTION_SHUTDOWN for conn {}",
                            evt.connection_id
                        );
                        assert!(
                            !closed_streams.contains(&evt.stream_id),
                            "round {round}: STREAM_DATA after STREAM_CLOSED for stream {}",
                            evt.stream_id
                        );
                    }
                    CULTNET_QUIC_EVENT_STREAM_OPENED => {
                        assert!(
                            !shutdown_conns.contains(&evt.connection_id),
                            "round {round}: STREAM_OPENED after CONNECTION_SHUTDOWN for conn {}",
                            evt.connection_id
                        );
                    }
                    _ => {}
                }
            }
            assert!(shutdown_conns.contains(&srv_conn), "round {round}: missing srv_conn shutdown");
            assert!(shutdown_conns.contains(&cli_conn), "round {round}: missing cli_conn shutdown");
        }

        cultnet_quic_runtime_close(rt);
    }
}

#[test]
fn ffi_saturated_queue_local_close_zero_data_after_shutdown_or_stream_closed() {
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
                std::ptr::null(),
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
                std::ptr::null(),
            ),
            CULTNET_QUIC_OK
        );

        let remote_addr = CString::new(format!("127.0.0.1:{srv_port}")).unwrap();
        let sni = CString::new("localhost").unwrap();

        // 8 filler connections saturate the 4096-event global data queue (512 per-connection quota);
        // c2 tests stream_close(77) and connection_close under global saturation.
        let mut fillers = [0u64; 8];
        for filler in &mut fillers {
            assert_eq!(
                cultnet_quic_connection_open(rt, cli_ep, remote_addr.as_ptr(), sni.as_ptr(), srv_pid.as_ptr(), filler),
                CULTNET_QUIC_OK
            );
        }
        let mut cli_c2 = 0u64;
        assert_eq!(
            cultnet_quic_connection_open(rt, cli_ep, remote_addr.as_ptr(), sni.as_ptr(), srv_pid.as_ptr(), &mut cli_c2),
            CULTNET_QUIC_OK
        );

        let mut accepted = Vec::new();
        let mut connected = HashSet::new();
        poll_until(rt, Duration::from_secs(3), |e, _| {
            if e.event_type == CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED {
                accepted.push(e.connection_id);
            } else if e.event_type == CULTNET_QUIC_EVENT_CONNECTION_CONNECTED {
                connected.insert(e.connection_id);
            }
            accepted.len() == 9 && fillers.iter().all(|c| connected.contains(c)) && connected.contains(&cli_c2)
        });

        // Identify srv_c2 by opening a stream on cli_c2 and seeing STREAM_OPENED on the server.
        let mut cli_s2 = 0u64;
        assert_eq!(cultnet_quic_stream_open(rt, cli_c2, 1, &mut cli_s2), CULTNET_QUIC_OK);
        assert_eq!(
            cultnet_quic_stream_send(rt, cli_s2, b"prime".as_ptr(), 5, 0),
            CULTNET_QUIC_OK
        );
        let mut srv_s2 = 0u64;
        let mut srv_c2 = 0u64;
        poll_until(rt, Duration::from_secs(3), |e, _| {
            if e.event_type == CULTNET_QUIC_EVENT_STREAM_OPENED {
                srv_s2 = e.stream_id;
                srv_c2 = e.connection_id;
                true
            } else {
                false
            }
        });
        assert_ne!(srv_s2, 0);
        assert_ne!(srv_c2, 0);

        // Also open another stream srv_s2_b on c2 to test connection_close while stream_recv is parked.
        let mut cli_s2_b = 0u64;
        assert_eq!(cultnet_quic_stream_open(rt, cli_c2, 1, &mut cli_s2_b), CULTNET_QUIC_OK);
        assert_eq!(
            cultnet_quic_stream_send(rt, cli_s2_b, b"prime-b".as_ptr(), 7, 0),
            CULTNET_QUIC_OK
        );
        let mut srv_s2_b = 0u64;
        poll_until(rt, Duration::from_secs(3), |e, _| {
            if e.event_type == CULTNET_QUIC_EVENT_STREAM_OPENED && e.stream_id != srv_s2 {
                srv_s2_b = e.stream_id;
                true
            } else {
                false
            }
        });
        assert_ne!(srv_s2_b, 0);

        // Stop polling and saturate the 4096-event data queue across the 8 filler connections (512 each).
        let dg_fill = [0x5Au8; 8];
        for i in 0..700 {
            for &filler in &fillers {
                let _ = cultnet_quic_connection_send_datagram(
                    rt,
                    filler,
                    dg_fill.as_ptr(),
                    dg_fill.len() as i32,
                );
            }
            if i % 50 == 49 {
                std::thread::sleep(Duration::from_millis(2));
            }
        }
        std::thread::sleep(Duration::from_millis(120));

        // Now send data on c2 datagrams, cli_s2, and cli_s2_b so srv_c2 tasks park on the saturated queue.
        for _ in 0..16 {
            let _ = cultnet_quic_connection_send_datagram(
                rt,
                cli_c2,
                dg_fill.as_ptr(),
                dg_fill.len() as i32,
            );
            let _ = cultnet_quic_stream_send(rt, cli_s2, b"sat-chunk".as_ptr(), 9, 0);
            let _ = cultnet_quic_stream_send(rt, cli_s2_b, b"sat-chunk-b".as_ptr(), 11, 0);
        }
        std::thread::sleep(Duration::from_millis(30));

        // Close srv_s2 with code 77 while queue is saturated, then close srv_c2 with code 88.
        cultnet_quic_stream_close(rt, srv_s2, 77);
        std::thread::sleep(Duration::from_millis(20));
        cultnet_quic_connection_close(rt, srv_c2, 88, std::ptr::null());
        std::thread::sleep(Duration::from_millis(20));

        // First drain non-blocking (timeout_ms = 0) to verify queue was truly at 4096 and
        // STREAM_CLOSED(77) + CONNECTION_SHUTDOWN(88) were already queued without stalling.
        let mut initial_data_events = 0usize;
        let mut total_data_events = 0usize;
        let mut closed_streams: HashMap<u64, u64> = HashMap::new();
        let mut shutdown_conns: HashMap<u64, u64> = HashMap::new();
        let mut evt = CultNetQuicEvent::default();
        let mut buf = vec![0u8; 4096];
        let mut req = 0i32;
        let mut nonblocking = true;
        loop {
            let timeout = if nonblocking { 0 } else { 100 };
            let rc = cultnet_quic_next_event(
                rt,
                timeout,
                &mut evt,
                buf.as_mut_ptr(),
                buf.len() as i32,
                &mut req,
            );
            if rc == CULTNET_QUIC_BUFFER_TOO_SMALL {
                buf.resize(req as usize, 0);
                continue;
            }
            if rc == CULTNET_QUIC_OK {
                if nonblocking {
                    assert!(
                        initial_data_events >= 4096,
                        "expected queue already saturated at 4096 before drain, got {initial_data_events}"
                    );
                    assert_eq!(
                        closed_streams.get(&srv_s2),
                        Some(&77),
                        "STREAM_CLOSED(77) must already be queued before blocking drain"
                    );
                    assert_eq!(
                        shutdown_conns.get(&srv_c2),
                        Some(&88),
                        "CONNECTION_SHUTDOWN(88) must already be queued before blocking drain"
                    );
                    nonblocking = false;
                    continue;
                }
                break;
            }
            assert_eq!(rc, CULTNET_QUIC_EVENT_DELIVERED);
            match evt.event_type {
                CULTNET_QUIC_EVENT_DATAGRAM_RECEIVED => {
                    if nonblocking {
                        initial_data_events += 1;
                    }
                    total_data_events += 1;
                    assert!(
                        !shutdown_conns.contains_key(&evt.connection_id),
                        "DATAGRAM_RECEIVED emitted after CONNECTION_SHUTDOWN for conn {}",
                        evt.connection_id
                    );
                }
                CULTNET_QUIC_EVENT_STREAM_DATA => {
                    if nonblocking {
                        initial_data_events += 1;
                    }
                    total_data_events += 1;
                    assert!(
                        !shutdown_conns.contains_key(&evt.connection_id),
                        "STREAM_DATA emitted after CONNECTION_SHUTDOWN for conn {}",
                        evt.connection_id
                    );
                    assert!(
                        !closed_streams.contains_key(&evt.stream_id),
                        "STREAM_DATA emitted after STREAM_CLOSED for stream {}",
                        evt.stream_id
                    );
                }
                CULTNET_QUIC_EVENT_STREAM_CLOSED => {
                    assert!(
                        !shutdown_conns.contains_key(&evt.connection_id),
                        "STREAM_CLOSED emitted after CONNECTION_SHUTDOWN for conn {}",
                        evt.connection_id
                    );
                    assert!(
                        closed_streams.insert(evt.stream_id, evt.code).is_none(),
                        "duplicate STREAM_CLOSED for stream {}",
                        evt.stream_id
                    );
                }
                CULTNET_QUIC_EVENT_CONNECTION_SHUTDOWN => {
                    assert!(
                        shutdown_conns.insert(evt.connection_id, evt.code).is_none(),
                        "duplicate CONNECTION_SHUTDOWN for conn {}",
                        evt.connection_id
                    );
                }
                _ => {}
            }
        }

        assert!(
            total_data_events >= 4096,
            "expected saturated queue (>= 4096 data events), got {total_data_events}"
        );

        cultnet_quic_runtime_close(rt);
    }
}

#[test]
fn ffi_saturated_queue_remote_peer_close_emits_shutdown_promptly_without_stall() {
    unsafe {
        let mut srv_rt: *mut std::ffi::c_void = std::ptr::null_mut();
        assert_eq!(cultnet_quic_runtime_open(&mut srv_rt), CULTNET_QUIC_OK);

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
                srv_rt,
                bind_addr.as_ptr(),
                srv_seed.as_ptr(),
                CULTNET_QUIC_ENDPOINT_ENABLE_SERVER,
                CULTNET_QUIC_TRUST_ALLOW_LIST,
                cli_pid.as_ptr(),
                1,
                &mut srv_ep,
                &mut srv_port,
                std::ptr::null(),
            ),
            CULTNET_QUIC_OK
        );

        let client_rt = tokio::runtime::Builder::new_multi_thread()
            .worker_threads(2)
            .enable_all()
            .build()
            .unwrap();
        let client_id = Arc::new(RpkIdentity::from_seed(cli_seed).unwrap());
        let server_peer = PeerId::from_bytes(srv_pid);
        let server_addr = SocketAddr::new(IpAddr::V4(Ipv4Addr::LOCALHOST), srv_port);

        let cli_conn = client_rt.block_on(async {
            let client_ep = QuicEndpoint::bind_client(
                loopback_ephemeral(),
                client_id,
                TrustPolicy::pinned(server_peer),
                QuicConfig::default(),
            )
            .unwrap();
            client_ep
                .connect(server_addr, "localhost", Some(server_peer))
                .await
                .unwrap()
        });

        let mut srv_conn = None;
        poll_until(srv_rt, Duration::from_secs(3), |e, _| {
            if e.event_type == CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED {
                srv_conn = Some(e.connection_id);
                true
            } else {
                false
            }
        });
        let srv_conn = srv_conn.unwrap();

        // Saturate srv_conn's 512-event per-connection data queue quota and park dg_task inside push_data_event.
        let payload = Bytes::from_static(&[0x33u8; 8]);
        for i in 0..1000 {
            let _ = cli_conn.send_datagram(payload.clone());
            if i % 100 == 99 {
                std::thread::sleep(Duration::from_millis(2));
            }
        }
        std::thread::sleep(Duration::from_millis(120));

        // Remote peer closes with code 77 while srv_conn's per-connection queue is saturated at 512.
        cli_conn.close(77, b"remote-close-77");
        std::thread::sleep(Duration::from_millis(60));

        // Drain strictly non-blocking (timeout_ms = 0): CONNECTION_SHUTDOWN(77) MUST already be
        // queued without stalling behind dg_task or waiting for data events to drain first.
        let mut dg_count = 0usize;
        let mut shutdown_idx = None;
        let mut shutdown_code = None;
        let mut idx = 0usize;
        let mut evt = CultNetQuicEvent::default();
        let mut buf = vec![0u8; 4096];
        let mut req = 0i32;
        loop {
            let rc = cultnet_quic_next_event(
                srv_rt,
                0,
                &mut evt,
                buf.as_mut_ptr(),
                buf.len() as i32,
                &mut req,
            );
            if rc == CULTNET_QUIC_BUFFER_TOO_SMALL {
                buf.resize(req as usize, 0);
                continue;
            }
            if rc == CULTNET_QUIC_OK {
                break;
            }
            assert_eq!(rc, CULTNET_QUIC_EVENT_DELIVERED);
            if evt.event_type == CULTNET_QUIC_EVENT_DATAGRAM_RECEIVED {
                assert!(
                    shutdown_idx.is_none(),
                    "DATAGRAM_RECEIVED emitted after CONNECTION_SHUTDOWN at idx {idx}"
                );
                dg_count += 1;
            } else if evt.event_type == CULTNET_QUIC_EVENT_CONNECTION_SHUTDOWN
                && evt.connection_id == srv_conn
            {
                assert!(shutdown_idx.is_none(), "duplicate CONNECTION_SHUTDOWN");
                shutdown_idx = Some(idx);
                shutdown_code = Some(evt.code);
            }
            idx += 1;
        }

        assert_eq!(dg_count, 512, "per-connection quota must saturate at 512 without dg_task pushing extras during drain");
        assert_eq!(shutdown_idx, Some(512), "CONNECTION_SHUTDOWN(77) must already be queued right after the 512 datagrams");
        assert_eq!(shutdown_code, Some(77));

        cultnet_quic_runtime_close(srv_rt);
    }
}

#[test]
fn ffi_custom_alpn_connects_and_rejects_mismatch() {
    use cultnet_quic::ffi::{
        CULTNET_QUIC_ENDPOINT_CLIENT_ONLY, CULTNET_QUIC_ENDPOINT_ENABLE_SERVER,
        CULTNET_QUIC_ERR_BAD_ARGUMENT, CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED,
        CULTNET_QUIC_EVENT_CONNECTION_CONNECTED, CULTNET_QUIC_EVENT_CONNECTION_SHUTDOWN,
        CULTNET_QUIC_OK, CULTNET_QUIC_TRUST_ALLOW_LIST, cultnet_quic_connection_open,
        cultnet_quic_endpoint_open, cultnet_quic_generate_seed, cultnet_quic_peer_id_from_seed,
        cultnet_quic_runtime_close, cultnet_quic_runtime_open,
    };
    use std::ffi::CString;

    unsafe {
        let mut rt: *mut std::ffi::c_void = std::ptr::null_mut();
        assert_eq!(cultnet_quic_runtime_open(&mut rt), CULTNET_QUIC_OK);
        assert!(!rt.is_null());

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
        let oversized_alpn = CString::new("a".repeat(256)).unwrap();
        let mut bad_ep = 0u64;
        assert_eq!(
            cultnet_quic_endpoint_open(
                rt,
                bind_addr.as_ptr(),
                srv_seed.as_ptr(),
                CULTNET_QUIC_ENDPOINT_ENABLE_SERVER,
                CULTNET_QUIC_TRUST_ALLOW_LIST,
                cli_pid.as_ptr(),
                1,
                &mut bad_ep,
                std::ptr::null_mut(),
                oversized_alpn.as_ptr(),
            ),
            CULTNET_QUIC_ERR_BAD_ARGUMENT
        );

        let mesh_alpn = CString::new("cultmesh-state-v1").unwrap();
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
                mesh_alpn.as_ptr(),
            ),
            CULTNET_QUIC_OK
        );

        let mut cli_match_ep = 0u64;
        assert_eq!(
            cultnet_quic_endpoint_open(
                rt,
                bind_addr.as_ptr(),
                cli_seed.as_ptr(),
                CULTNET_QUIC_ENDPOINT_CLIENT_ONLY,
                CULTNET_QUIC_TRUST_ALLOW_LIST,
                srv_pid.as_ptr(),
                1,
                &mut cli_match_ep,
                std::ptr::null_mut(),
                mesh_alpn.as_ptr(),
            ),
            CULTNET_QUIC_OK
        );

        let mut cli_default_ep = 0u64;
        let empty_alpn = CString::new("   ").unwrap();
        assert_eq!(
            cultnet_quic_endpoint_open(
                rt,
                bind_addr.as_ptr(),
                cli_seed.as_ptr(),
                CULTNET_QUIC_ENDPOINT_CLIENT_ONLY,
                CULTNET_QUIC_TRUST_ALLOW_LIST,
                srv_pid.as_ptr(),
                1,
                &mut cli_default_ep,
                std::ptr::null_mut(),
                empty_alpn.as_ptr(),
            ),
            CULTNET_QUIC_OK
        );

        let remote_addr = CString::new(format!("127.0.0.1:{srv_port}")).unwrap();
        let sni = CString::new("localhost").unwrap();

        let mut ok_conn = 0u64;
        assert_eq!(
            cultnet_quic_connection_open(rt, cli_match_ep, remote_addr.as_ptr(), sni.as_ptr(), srv_pid.as_ptr(), &mut ok_conn),
            CULTNET_QUIC_OK
        );
        let mut accepted = false;
        let mut connected = false;
        poll_until(rt, Duration::from_secs(3), |e, _| {
            if e.event_type == CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED {
                accepted = true;
            } else if e.event_type == CULTNET_QUIC_EVENT_CONNECTION_CONNECTED && e.connection_id == ok_conn {
                connected = true;
            }
            accepted && connected
        });

        let mut mismatch_conn = 0u64;
        assert_eq!(
            cultnet_quic_connection_open(rt, cli_default_ep, remote_addr.as_ptr(), sni.as_ptr(), srv_pid.as_ptr(), &mut mismatch_conn),
            CULTNET_QUIC_OK
        );
        let mut mismatch_connected = false;
        poll_until(rt, Duration::from_secs(3), |e, _| {
            if e.connection_id == mismatch_conn && e.event_type == CULTNET_QUIC_EVENT_CONNECTION_CONNECTED {
                mismatch_connected = true;
            }
            e.connection_id == mismatch_conn && e.event_type == CULTNET_QUIC_EVENT_CONNECTION_SHUTDOWN
        });
        assert!(!mismatch_connected, "mismatched ALPN must fail closed");

        cultnet_quic_runtime_close(rt);
    }
}

#[test]
fn ffi_stream_close_nonzero_always_delivers_reset_never_fin() {
    unsafe {
        let mut rt: *mut std::ffi::c_void = std::ptr::null_mut();
        assert_eq!(cultnet_quic_runtime_open(&mut rt), CULTNET_QUIC_OK);

        let mut srv_seed = [0u8; 32];
        let mut cli_seed = [0u8; 32];
        assert_eq!(cultnet_quic_generate_seed(srv_seed.as_mut_ptr()), CULTNET_QUIC_OK);
        assert_eq!(cultnet_quic_generate_seed(cli_seed.as_mut_ptr()), CULTNET_QUIC_OK);

        let mut srv_pid = [0u8; 32];
        let mut srv_spki = [0u8; 44];
        assert_eq!(
            cultnet_quic_peer_id_from_seed(srv_seed.as_mut_ptr(), srv_pid.as_mut_ptr(), srv_spki.as_mut_ptr()),
            CULTNET_QUIC_OK
        );

        let bind_addr = CString::new("127.0.0.1:0").unwrap();
        let alpn = CString::new("cultmesh-state-v1").unwrap();
        let mut srv_ep = 0u64;
        let mut srv_port = 0u16;
        assert_eq!(
            cultnet_quic_endpoint_open(
                rt,
                bind_addr.as_ptr(),
                srv_seed.as_ptr(),
                CULTNET_QUIC_ENDPOINT_ENABLE_SERVER,
                cultnet_quic::ffi::CULTNET_QUIC_TRUST_ALLOW_ANY_RPK,
                std::ptr::null(),
                0,
                &mut srv_ep,
                &mut srv_port,
                alpn.as_ptr(),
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
                alpn.as_ptr(),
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

        let mut srv_conn = 0u64;
        let mut cli_connected = false;
        poll_until(rt, Duration::from_secs(3), |e, _| {
            if e.event_type == CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED && e.endpoint_id == srv_ep {
                srv_conn = e.connection_id;
            } else if e.event_type == CULTNET_QUIC_EVENT_CONNECTION_CONNECTED && e.connection_id == cli_conn {
                cli_connected = true;
            }
            srv_conn != 0 && cli_connected
        });

        for iter in 0..40 {
            let mut send_stream = 0u64;
            assert_eq!(
                cultnet_quic_stream_open(rt, srv_conn, 0, &mut send_stream),
                CULTNET_QUIC_OK
            );
            let byte = [1u8];
            assert_eq!(
                cultnet_quic_stream_send(rt, send_stream, byte.as_ptr(), 1, 0),
                CULTNET_QUIC_OK
            );

            // Wait until the receiver has opened the peer stream (same precondition as the TS test).
            let mut recv_stream = 0u64;
            let mut saw_fin = false;
            poll_until(rt, Duration::from_secs(3), |e, _| {
                if e.connection_id == cli_conn {
                    if e.event_type == CULTNET_QUIC_EVENT_STREAM_OPENED {
                        recv_stream = e.stream_id;
                    } else if e.event_type == CULTNET_QUIC_EVENT_STREAM_DATA
                        && (e.flags & CULTNET_QUIC_FLAG_FIN) != 0
                    {
                        saw_fin = true;
                    }
                }
                recv_stream != 0
            });
            assert!(!saw_fin, "iteration {iter}: unexpected FIN before stream_close(42)");

            cultnet_quic_stream_close(rt, send_stream, 42);

            let mut closed_code: Option<u64> = None;
            poll_until(rt, Duration::from_secs(3), |e, _| {
                if e.connection_id == cli_conn && e.stream_id == recv_stream {
                    if e.event_type == CULTNET_QUIC_EVENT_STREAM_DATA
                        && (e.flags & CULTNET_QUIC_FLAG_FIN) != 0
                    {
                        saw_fin = true;
                    } else if e.event_type == CULTNET_QUIC_EVENT_STREAM_CLOSED {
                        closed_code = Some(e.code);
                        return true;
                    }
                }
                false
            });
            assert!(!saw_fin, "iteration {iter}: stream_close(42) emitted clean FIN instead of RESET(42)");
            assert_eq!(
                closed_code,
                Some(42),
                "iteration {iter}: expected RESET code 42, got {closed_code:?}"
            );
        }

        cultnet_quic_runtime_close(rt);
    }
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn read_framed_truncated_16mib_header_and_framer_bound_reject_without_oom() {
    // 1. Incremental framer rejects an oversized header immediately without buffering trailing bytes.
    let mut framer = LengthPrefixedMessageFramer::with_max_frame_bytes(1024);
    let mut oversized_hdr = (2048_u32).to_be_bytes().to_vec();
    oversized_hdr.extend_from_slice(&[0xAA; 256]);
    let err = framer.push(&oversized_hdr).unwrap_err();
    assert!(matches!(err, CultNetQuicError::FrameTooLarge { size: 2048, max: 1024 }));
    assert_eq!(framer.buffered_bytes(), 0);

    // 2. read_framed on a stream sending only a 16 MiB header + immediate FIN fails with UnexpectedEof.
    let server_id = Arc::new(RpkIdentity::generate().unwrap());
    let client_id = Arc::new(RpkIdentity::generate().unwrap());
    let server = QuicEndpoint::bind_server(
        loopback_ephemeral(),
        Arc::clone(&server_id),
        TrustPolicy::pinned(client_id.peer_id()),
        QuicConfig::default(),
    )
    .unwrap();
    let client = QuicEndpoint::bind_client(
        loopback_ephemeral(),
        Arc::clone(&client_id),
        TrustPolicy::pinned(server_id.peer_id()),
        QuicConfig::default(),
    )
    .unwrap();
    let (acc_opt, cli_res) = tokio::join!(
        server.accept(),
        client.connect(server.local_addr().unwrap(), "localhost", None)
    );
    let srv_conn = acc_opt.unwrap().unwrap();
    let cli_conn = cli_res.unwrap();

    let mut c_uni = cli_conn.open_uni().await.unwrap();
    let fake_16mib_header = (DEFAULT_MAX_FRAME_BYTES as u32).to_be_bytes();
    c_uni.write_all(&fake_16mib_header).await.unwrap();
    c_uni.finish().unwrap();

    let mut s_uni = srv_conn.accept_uni().await.unwrap();
    let read_res = read_framed(&mut s_uni, DEFAULT_MAX_FRAME_BYTES).await;
    assert!(
        matches!(read_res, Err(CultNetQuicError::UnexpectedEof)),
        "expected UnexpectedEof on truncated 16 MiB frame, got {read_res:?}"
    );

    cli_conn.close(0, b"done");
    client.wait_idle().await;
    server.wait_idle().await;
}

#[test]
fn ffi_hardening_post_fin_allowlist_overflow_lifecycle_cap_and_revoke_disconnect() {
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

        // 1. allow_list_count overflow / unreasonable count must return BAD_ARGUMENT without dereferencing or OOM.
        let mut bad_ep = 0u64;
        let rc_overflow = cultnet_quic_endpoint_open(
            rt,
            bind_addr.as_ptr(),
            srv_seed.as_ptr(),
            CULTNET_QUIC_ENDPOINT_ENABLE_SERVER,
            CULTNET_QUIC_TRUST_ALLOW_LIST,
            cli_pid.as_ptr(),
            i32::MAX,
            &mut bad_ep,
            std::ptr::null_mut(),
            std::ptr::null(),
        );
        assert_eq!(rc_overflow, CULTNET_QUIC_ERR_BAD_ARGUMENT);
        assert_eq!(bad_ep, 0);

        // Verify thread-local last_error recorded it on this thread and is independent from another thread.
        let mut err_buf = [0i8; 256];
        let err_len = cultnet_quic_last_error(rt, err_buf.as_mut_ptr(), 256);
        assert!(err_len > 0);
        let rt_addr = rt as usize;
        let other_len = std::thread::spawn(move || {
            let mut b = [0i8; 256];
            cultnet_quic_last_error(rt_addr as *mut std::ffi::c_void, b.as_mut_ptr(), 256)
        })
        .join()
        .unwrap();
        assert_eq!(other_len, 0, "thread-local last_error must be isolated per thread");

        // 2. Open valid server + client endpoints.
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
                std::ptr::null(),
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
                std::ptr::null(),
            ),
            CULTNET_QUIC_OK
        );

        let remote_addr = CString::new(format!("127.0.0.1:{srv_port}")).unwrap();
        let sni = CString::new("localhost").unwrap();
        let mut cli_conn = 0u64;
        assert_eq!(
            cultnet_quic_connection_open(
                rt,
                cli_ep,
                remote_addr.as_ptr(),
                sni.as_ptr(),
                srv_pid.as_ptr(),
                &mut cli_conn,
            ),
            CULTNET_QUIC_OK
        );
        let mut srv_conn = 0u64;
        let mut cli_ready = false;
        poll_until(rt, Duration::from_secs(3), |e, _| {
            if e.event_type == CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED {
                srv_conn = e.connection_id;
            } else if e.event_type == CULTNET_QUIC_EVENT_CONNECTION_CONNECTED && e.connection_id == cli_conn {
                cli_ready = true;
            }
            srv_conn != 0 && cli_ready
        });

        // 3. Post-FIN stream_send must fail with BAD_CALL instead of returning OK and silently dropping.
        let mut sid = 0u64;
        assert_eq!(cultnet_quic_stream_open(rt, cli_conn, 0, &mut sid), CULTNET_QUIC_OK);
        let part1 = b"fin-now";
        assert_eq!(
            cultnet_quic_stream_send(rt, sid, part1.as_ptr(), part1.len() as i32, 1),
            CULTNET_QUIC_OK
        );
        let part2 = b"after-fin";
        assert_eq!(
            cultnet_quic_stream_send(rt, sid, part2.as_ptr(), part2.len() as i32, 0),
            CULTNET_QUIC_ERR_BAD_CALL
        );

        // 4. Revoking an already-connected peer immediately disconnects its active connection.
        assert_eq!(
            cultnet_quic_endpoint_set_peer_allowed(rt, srv_ep, cli_pid.as_ptr(), 0),
            CULTNET_QUIC_OK
        );
        let mut saw_srv_shutdown = false;
        let mut saw_cli_shutdown = false;
        poll_until(rt, Duration::from_secs(3), |e, _| {
            if e.event_type == CULTNET_QUIC_EVENT_CONNECTION_SHUTDOWN {
                if e.connection_id == srv_conn {
                    saw_srv_shutdown = true;
                } else if e.connection_id == cli_conn {
                    saw_cli_shutdown = true;
                }
            }
            saw_srv_shutdown && saw_cli_shutdown
        });

        // 5. Saturate lifecycle event queue via rapid stream open/close without polling, verifying bounded cap.
        assert_eq!(
            cultnet_quic_endpoint_set_peer_allowed(rt, srv_ep, cli_pid.as_ptr(), 1),
            CULTNET_QUIC_OK
        );
        let mut cli_conn2 = 0u64;
        assert_eq!(
            cultnet_quic_connection_open(
                rt,
                cli_ep,
                remote_addr.as_ptr(),
                sni.as_ptr(),
                srv_pid.as_ptr(),
                &mut cli_conn2,
            ),
            CULTNET_QUIC_OK
        );
        poll_until(rt, Duration::from_secs(3), |e, _| {
            e.event_type == CULTNET_QUIC_EVENT_CONNECTION_CONNECTED && e.connection_id == cli_conn2
        });
        let mut hit_backpressure = false;
        let bp_deadline = std::time::Instant::now() + Duration::from_secs(8);
        let mut sent_streams = 0usize;
        while std::time::Instant::now() < bp_deadline {
            let mut s = 0u64;
            let rc = cultnet_quic_stream_open(rt, cli_conn2, 0, &mut s);
            if rc == CULTNET_QUIC_ERR_BACKPRESSURE {
                hit_backpressure = true;
                break;
            }
            assert_eq!(rc, CULTNET_QUIC_OK);
            let _ = cultnet_quic_stream_send(rt, s, std::ptr::null(), 0, 1);
            cultnet_quic_stream_close(rt, s, 0);
            sent_streams += 1;
            if sent_streams >= 3600 {
                std::thread::sleep(Duration::from_millis(5));
            } else if sent_streams % 32 == 0 {
                std::thread::sleep(Duration::from_millis(2));
            }
        }
        assert!(
            hit_backpressure,
            "lifecycle queue cap must trigger CULTNET_QUIC_ERR_BACKPRESSURE (sent {sent_streams})"
        );

        // 6. Verify subsequent OK FFI call clears stale LAST_FFI_ERROR, and BAD_CALL populates descriptive error.
        let mut ok_seed = [0u8; 32];
        assert_eq!(cultnet_quic_generate_seed(ok_seed.as_mut_ptr()), CULTNET_QUIC_OK);
        let cleared_len = cultnet_quic_last_error(rt, err_buf.as_mut_ptr(), 256);
        assert_eq!(cleared_len, 0, "successful FFI call must clear stale thread-local last_error");

        let mut bad_max = 0i32;
        assert_eq!(
            cultnet_quic_connection_max_datagram_size(rt, 0, &mut bad_max),
            CULTNET_QUIC_ERR_BAD_CALL
        );
        let bad_len = cultnet_quic_last_error(rt, err_buf.as_mut_ptr(), 256);
        assert!(bad_len > 0, "BAD_CALL must record descriptive thread-local error");

        cultnet_quic_runtime_close(rt);
    }
}

#[test]
fn ffi_terminal_lifecycle_events_never_dropped_under_saturation_16x240() {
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
                std::ptr::null(),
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
                std::ptr::null(),
            ),
            CULTNET_QUIC_OK
        );

        let remote_addr = CString::new(format!("127.0.0.1:{srv_port}")).unwrap();
        let sni = CString::new("localhost").unwrap();

        let mut cli_conns = Vec::with_capacity(16);
        for _ in 0..16 {
            let mut cid = 0u64;
            assert_eq!(
                cultnet_quic_connection_open(rt, cli_ep, remote_addr.as_ptr(), sni.as_ptr(), srv_pid.as_ptr(), &mut cid),
                CULTNET_QUIC_OK
            );
            cli_conns.push(cid);
        }

        let mut srv_conns = Vec::new();
        let mut connected_set = HashSet::new();
        poll_until(rt, Duration::from_secs(5), |e, _| {
            if e.event_type == CULTNET_QUIC_EVENT_CONNECTION_ACCEPTED {
                srv_conns.push(e.connection_id);
            } else if e.event_type == CULTNET_QUIC_EVENT_CONNECTION_CONNECTED {
                connected_set.insert(e.connection_id);
            }
            srv_conns.len() == 16 && cli_conns.iter().all(|c| connected_set.contains(c))
        });

        // Open and close up to 240 streams on each of the 16 connections WITHOUT polling.
        // Terminal STREAM_CLOSED and CONNECTION_SHUTDOWN events must NEVER be dropped.
        let mut opened_streams = HashSet::new();
        for &cid in &cli_conns {
            for _ in 0..240 {
                let mut sid = 0u64;
                let rc = cultnet_quic_stream_open(rt, cid, 0, &mut sid);
                if rc == CULTNET_QUIC_ERR_BACKPRESSURE {
                    break;
                }
                assert_eq!(rc, CULTNET_QUIC_OK);
                opened_streams.insert(sid);
                cultnet_quic_stream_close(rt, sid, 1);
            }
        }
        assert!(!opened_streams.is_empty());

        for &cid in &cli_conns {
            cultnet_quic_connection_close(rt, cid, 0, std::ptr::null());
        }
        for &cid in &srv_conns {
            cultnet_quic_connection_close(rt, cid, 0, std::ptr::null());
        }

        let mut closed_streams = HashSet::new();
        let mut shutdown_conns = HashSet::new();
        let mut evt = CultNetQuicEvent::default();
        let mut buf = vec![0u8; 4096];
        let mut req = 0i32;
        let deadline = Instant::now() + Duration::from_secs(5);
        while Instant::now() < deadline
            && (shutdown_conns.len() < 32 || !opened_streams.is_subset(&closed_streams))
        {
            let rc = cultnet_quic_next_event(rt, 25, &mut evt, buf.as_mut_ptr(), buf.len() as i32, &mut req);
            if rc == CULTNET_QUIC_BUFFER_TOO_SMALL {
                buf.resize(req as usize, 0);
                continue;
            }
            if rc == CULTNET_QUIC_OK {
                continue;
            }
            assert_eq!(rc, CULTNET_QUIC_EVENT_DELIVERED);
            if evt.event_type == CULTNET_QUIC_EVENT_STREAM_CLOSED {
                closed_streams.insert(evt.stream_id);
            } else if evt.event_type == CULTNET_QUIC_EVENT_CONNECTION_SHUTDOWN {
                shutdown_conns.insert(evt.connection_id);
            }
        }

        assert_eq!(
            shutdown_conns.len(),
            32,
            "all 32 CONNECTION_SHUTDOWN events (16 client + 16 server) must be delivered unconditionally"
        );
        assert!(
            opened_streams.is_subset(&closed_streams),
            "every opened stream must receive STREAM_CLOSED ({} opened, {} closed)",
            opened_streams.len(),
            closed_streams.len()
        );

        cultnet_quic_runtime_close(rt);
    }
}

#[tokio::test(flavor = "multi_thread", worker_threads = 2)]
async fn accept_rechecks_trust_policy_after_handshake_and_rejects_revoked_peer() {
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
    let client = QuicEndpoint::bind_client(
        loopback_ephemeral(),
        Arc::clone(&client_id),
        TrustPolicy::pinned(server_id.peer_id()),
        QuicConfig::default(),
    )
    .unwrap();

    // Complete the TLS RPK handshake while allowed, then revoke before server admission —
    // post-handshake re-check inside admit_accepted (used by accept()) must reject it.
    let accept_and_finish = async {
        let incoming = server.accept_incoming().await.unwrap();
        QuicEndpoint::finish_incoming(incoming).await
    };
    let (srv_res, cli_res) = tokio::join!(
        accept_and_finish,
        client.connect(server.local_addr().unwrap(), "localhost", None)
    );
    let srv_conn = srv_res.unwrap();
    let cli_conn = cli_res.unwrap();
    assert!(server.revoke_peer(client_id.peer_id()));
    let admitted = server.admit_accepted(srv_conn);
    assert!(
        matches!(admitted, Err(CultNetQuicError::UntrustedPeer(_))),
        "admit_accepted() must reject peer revoked before admission, got {admitted:?}"
    );
    cli_conn.close(0, b"done");
    client.wait_idle().await;
    server.wait_idle().await;
}

#[test]
fn ffi_stream_open_caps_at_512_and_stream_send_sets_last_error_on_backpressure() {
    unsafe {
        let mut rt = std::ptr::null_mut();
        assert_eq!(cultnet_quic_runtime_open(&mut rt), CULTNET_QUIC_OK);

        let mut server_seed = [0u8; 32];
        let mut client_seed = [0u8; 32];
        assert_eq!(cultnet_quic_generate_seed(server_seed.as_mut_ptr()), CULTNET_QUIC_OK);
        assert_eq!(cultnet_quic_generate_seed(client_seed.as_mut_ptr()), CULTNET_QUIC_OK);

        let mut server_peer_id = [0u8; 32];
        let mut spki = [0u8; 44];
        assert_eq!(
            cultnet_quic_peer_id_from_seed(
                server_seed.as_ptr(),
                server_peer_id.as_mut_ptr(),
                spki.as_mut_ptr()
            ),
            CULTNET_QUIC_OK
        );

        let bind_addr = CString::new("127.0.0.1:0").unwrap();
        let mut server_ep = 0u64;
        let mut server_port = 0u16;
        assert_eq!(
            cultnet_quic_endpoint_open(
                rt,
                bind_addr.as_ptr(),
                server_seed.as_ptr(),
                CULTNET_QUIC_ENDPOINT_ENABLE_SERVER,
                1,
                std::ptr::null(),
                0,
                &mut server_ep,
                &mut server_port,
                std::ptr::null(),
            ),
            CULTNET_QUIC_OK
        );

        let mut client_ep = 0u64;
        let mut client_port = 0u16;
        assert_eq!(
            cultnet_quic_endpoint_open(
                rt,
                bind_addr.as_ptr(),
                client_seed.as_ptr(),
                CULTNET_QUIC_ENDPOINT_CLIENT_ONLY,
                CULTNET_QUIC_TRUST_ALLOW_LIST,
                server_peer_id.as_ptr(),
                1,
                &mut client_ep,
                &mut client_port,
                std::ptr::null(),
            ),
            CULTNET_QUIC_OK
        );

        let remote_addr = CString::new(format!("127.0.0.1:{server_port}")).unwrap();
        let server_name = CString::new("localhost").unwrap();
        let mut conn_id = 0u64;
        assert_eq!(
            cultnet_quic_connection_open(
                rt,
                client_ep,
                remote_addr.as_ptr(),
                server_name.as_ptr(),
                server_peer_id.as_ptr(),
                &mut conn_id,
            ),
            CULTNET_QUIC_OK
        );

        let mut evt = CultNetQuicEvent::default();
        let mut buf = vec![0u8; 256];
        let mut req = 0i32;
        let deadline = Instant::now() + Duration::from_secs(5);
        let mut connected = false;
        while Instant::now() < deadline && !connected {
            let rc = cultnet_quic_next_event(rt, 25, &mut evt, buf.as_mut_ptr(), buf.len() as i32, &mut req);
            if rc == CULTNET_QUIC_BUFFER_TOO_SMALL {
                buf.resize(req as usize, 0);
                continue;
            }
            if rc == CULTNET_QUIC_EVENT_DELIVERED
                && evt.event_type == CULTNET_QUIC_EVENT_CONNECTION_CONNECTED
                && evt.connection_id == conn_id
            {
                connected = true;
            }
        }
        assert!(connected, "client connection must connect");

        let mut opened = Vec::new();
        for _ in 0..512 {
            let mut sid = 0u64;
            assert_eq!(cultnet_quic_stream_open(rt, conn_id, 1, &mut sid), CULTNET_QUIC_OK);
            opened.push(sid);
        }
        let mut over_cap_sid = 0u64;
        assert_eq!(
            cultnet_quic_stream_open(rt, conn_id, 1, &mut over_cap_sid),
            CULTNET_QUIC_ERR_BACKPRESSURE
        );
        let mut err_buf = vec![0u8; 256];
        let err_len = cultnet_quic_last_error(rt, err_buf.as_mut_ptr() as *mut i8, err_buf.len() as i32);
        assert!(err_len > 0, "stream_open backpressure must populate last_error");

        // Trigger stream_send outbound queue backpressure (>256 queued writes on one stream).
        let first_sid = opened[0];
        let payload = [0x5Au8; 64];
        let mut saw_backpressure = false;
        for _ in 0..300 {
            let rc = cultnet_quic_stream_send(rt, first_sid, payload.as_ptr(), payload.len() as i32, 0);
            if rc == CULTNET_QUIC_ERR_BACKPRESSURE {
                let len = cultnet_quic_last_error(rt, err_buf.as_mut_ptr() as *mut i8, err_buf.len() as i32);
                assert!(len > 0, "stream_send backpressure must populate last_error");
                let msg = std::str::from_utf8(&err_buf[..len as usize]).unwrap();
                assert!(msg.contains("backpressured"), "unexpected last_error: {msg}");
                saw_backpressure = true;
                break;
            }
            assert_eq!(rc, CULTNET_QUIC_OK);
        }
        assert!(saw_backpressure, "expected stream_send to hit outbound queue backpressure");

        let closed_target = opened.pop().unwrap();
        cultnet_quic_stream_close(rt, closed_target, 1);
        let close_deadline = Instant::now() + Duration::from_secs(5);
        let mut saw_stream_closed = false;
        while Instant::now() < close_deadline && !saw_stream_closed {
            let rc = cultnet_quic_next_event(rt, 25, &mut evt, buf.as_mut_ptr(), buf.len() as i32, &mut req);
            if rc == CULTNET_QUIC_BUFFER_TOO_SMALL {
                buf.resize(req as usize, 0);
                continue;
            }
            if rc == CULTNET_QUIC_EVENT_DELIVERED
                && evt.event_type == CULTNET_QUIC_EVENT_STREAM_CLOSED
                && evt.stream_id == closed_target
            {
                saw_stream_closed = true;
            }
        }
        assert!(saw_stream_closed, "closed stream must emit STREAM_CLOSED");

        let mut reopened_sid = 0u64;
        assert_eq!(
            cultnet_quic_stream_open(rt, conn_id, 1, &mut reopened_sid),
            CULTNET_QUIC_OK
        );
        opened.push(reopened_sid);

        for sid in opened {
            cultnet_quic_stream_close(rt, sid, 0);
        }
        cultnet_quic_connection_close(rt, conn_id, 0, std::ptr::null());
        cultnet_quic_endpoint_close(rt, client_ep);
        cultnet_quic_endpoint_close(rt, server_ep);
        cultnet_quic_runtime_close(rt);
    }
}
