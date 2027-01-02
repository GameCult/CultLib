use std::sync::Arc;
use std::time::{Duration, Instant};

use anyhow::{Result, anyhow};
use chrono::Utc;
use cultnet_quic::{PeerId, RpkIdentity, TrustPolicy};
use cultnet_rs::*;

fn wait_for_hub_frame(hub: &mut CultNetQuicServerHub) -> Result<(CultNetQuicServerSessionContext, CultNetTransportFrame)> {
    let deadline = Instant::now() + Duration::from_secs(3);
    while Instant::now() < deadline {
        if let Some(event) = hub.receive_event_timeout(Duration::from_millis(25))? {
            if let CultNetQuicServerEvent::Frame { session, frame, .. } = event {
                return Ok((session, frame));
            }
        }
    }
    Err(anyhow!("timed out waiting for QUIC server hub frame"))
}

fn wait_for_hub_connected(hub: &mut CultNetQuicServerHub) -> Result<CultNetQuicServerSessionContext> {
    let deadline = Instant::now() + Duration::from_secs(3);
    while Instant::now() < deadline {
        if let Some(event) = hub.receive_event_timeout(Duration::from_millis(25))? {
            if let CultNetQuicServerEvent::Connected { session } = event {
                return Ok(session);
            }
        }
    }
    Err(anyhow!("timed out waiting for QUIC server hub connection"))
}

fn wait_for_client_frame(client: &mut CultNetQuicTransportConnection) -> Result<CultNetTransportFrame> {
    let deadline = Instant::now() + Duration::from_secs(3);
    while Instant::now() < deadline {
        if let Some(frame) = client.receive_once_timeout(Duration::from_millis(25))? {
            return Ok(frame);
        }
    }
    Err(anyhow!("timed out waiting for QUIC client frame"))
}

fn wait_for_client_message(client: &mut CultNetQuicTransportConnection) -> Result<CultNetMessage> {
    let frame = wait_for_client_frame(client)?;
    if frame.channel_id != "schema" {
        return Err(anyhow!("expected schema frame, got {}", frame.channel_id));
    }
    decode_cultnet_message_from_slice(&frame.payload, CultNetWireContract::CultNetSchemaV0)
}

#[test]
fn quic_endpoint_parser_enforces_peer_id_and_refuses_legacy_pin() -> Result<()> {
    let id = RpkIdentity::generate()?;
    let hex = id.peer_id().to_hex();
    let uri = format!("cultnet+quic://127.0.0.1:17878?peer-id={hex}");
    let parsed = CultNetQuicEndpoint::parse(&uri)?;
    assert_eq!(parsed.host, "127.0.0.1");
    assert_eq!(parsed.port, 17878);
    assert_eq!(parsed.peer_id, Some(id.peer_id()));
    assert_eq!(parsed.uri(), uri);

    let ipv6_uri = format!("cultnet+quic://[::1]:17878?peer-id={hex}");
    let ipv6 = CultNetQuicEndpoint::parse(&ipv6_uri)?;
    assert_eq!(ipv6.host, "::1");
    assert_eq!(ipv6.port, 17878);
    assert_eq!(ipv6.uri(), ipv6_uri);

    // Missing ?peer-id= fails closed under parse().
    assert!(CultNetQuicEndpoint::parse("cultnet+quic://127.0.0.1:17878").is_err());
    // Legacy ?cert-sha256= is refused even under allow_unpinned.
    assert!(
        CultNetQuicEndpoint::parse("cultnet+quic://127.0.0.1:17878?cert-sha256=deadbeef").is_err()
    );
    assert!(
        CultNetQuicEndpoint::parse_allow_unpinned(
            "cultnet+quic://127.0.0.1:17878?cert-sha256=deadbeef"
        )
        .is_err()
    );
    // Wrong scheme or bad peer-id or missing port fail closed.
    assert!(CultNetQuicEndpoint::parse(&format!("quic://127.0.0.1:17878?peer-id={hex}")).is_err());
    assert!(CultNetQuicEndpoint::parse(&format!("rudp://127.0.0.1:17878?peer-id={hex}")).is_err());
    assert!(CultNetQuicEndpoint::parse("cultnet+quic://127.0.0.1:17878?peer-id=abcd").is_err());
    assert!(CultNetQuicEndpoint::parse(&format!("cultnet+quic://127.0.0.1:0?peer-id={hex}")).is_err());
    assert!(CultNetQuicEndpoint::parse(&format!("cultnet+quic://127.0.0.1?peer-id={hex}")).is_err());

    // Unpinned parse succeeds only when no ?cert-sha256= or unknown query is present.
    let unpinned = CultNetQuicEndpoint::parse_allow_unpinned("cultnet+quic://127.0.0.1:17878")?;
    assert_eq!(unpinned.peer_id, None);
    Ok(())
}

#[test]
fn service_identity_rpk_bridge_authenticates_mutual_quic_handshake_and_rejects_wrong_or_unlisted() -> Result<()> {
    let dir = tempfile::tempdir()?;
    let server_signer =
        enroll_service_identity_at::<IdunnServiceIdentity>(&dir.path().join("server.cc"))?;
    let client_signer =
        enroll_service_identity_at::<GameCultProviderHealthIdentity>(&dir.path().join("client.cc"))?;
    let rogue_signer =
        enroll_service_identity_at::<GameCultProviderHealthIdentity>(&dir.path().join("rogue.cc"))?;

    let server_anchor = server_signer.trust_anchor()?;
    let client_anchor = client_signer.trust_anchor()?;

    let server_rpk = Arc::new(server_signer.to_quic_rpk_identity()?);
    let client_rpk = Arc::new(client_signer.to_quic_rpk_identity()?);
    let rogue_rpk = Arc::new(rogue_signer.to_quic_rpk_identity()?);

    assert_eq!(server_rpk.peer_id(), server_signer.quic_peer_id()?);
    assert_eq!(server_rpk.peer_id(), server_anchor.quic_peer_id()?);
    assert_eq!(client_rpk.peer_id(), client_signer.quic_peer_id()?);
    assert_eq!(client_rpk.peer_id(), client_anchor.quic_peer_id()?);

    let server_trust = TrustPolicy::allow_list([client_anchor.quic_peer_id()?]);
    let mut hub = CultNetQuicServerHub::new(CultNetQuicServerHubOptions {
        identity: Some(server_rpk),
        client_trust: Some(server_trust),
        ..CultNetQuicServerHubOptions::new("idunn-quic-server")
    })?;

    // 1. Wrong server peer-id pin fails handshake immediately.
    let wrong_endpoint = format!(
        "cultnet+quic://{}:{}?peer-id={}",
        hub.local_addr()?.ip(),
        hub.local_addr()?.port(),
        rogue_rpk.peer_id().to_hex()
    );
    let mut wrong_client_opts = CultNetQuicClientOptions::default();
    wrong_client_opts.socket_options.identity = Some(Arc::clone(&client_rpk));
    assert!(
        CultNetQuicTransportConnection::connect_endpoint_str(
            "wrong-pin-client",
            &wrong_endpoint,
            wrong_client_opts,
        )
        .is_err()
    );

    // 2. Unpinned URI without explicit TrustPolicy fails closed before dialing.
    assert!(
        CultNetQuicTransportConnection::connect_endpoint_str(
            "unpinned-client",
            &format!(
                "cultnet+quic://{}:{}",
                hub.local_addr()?.ip(),
                hub.local_addr()?.port()
            ),
            CultNetQuicClientOptions::default(),
        )
        .is_err()
    );

    // 3. Unlisted client fails server ClientCertVerifier and is closed promptly without hub Connected.
    let mut rogue_opts = CultNetQuicClientOptions::default();
    rogue_opts.socket_options.identity = Some(rogue_rpk);
    if let Ok(mut rogue_conn) = CultNetQuicTransportConnection::connect_endpoint_str(
        "rogue-client",
        hub.endpoint_uri(),
        rogue_opts,
    ) {
        let deadline = Instant::now() + Duration::from_secs(3);
        while rogue_conn.connected() && Instant::now() < deadline {
            let _ = rogue_conn.receive_once_timeout(Duration::from_millis(20))?;
        }
        assert!(!rogue_conn.connected(), "unlisted client must be rejected by server");
    }
    assert!(hub.sessions().is_empty());

    // 4. Allowlisted client connects and both sides observe verified PeerIds.
    let mut good_opts = CultNetQuicClientOptions::default();
    good_opts.socket_options.identity = Some(Arc::clone(&client_rpk));
    let mut client = CultNetQuicTransportConnection::connect_endpoint_str(
        "good-client",
        hub.endpoint_uri(),
        good_opts,
    )?;
    assert_eq!(client.remote_peer_id(), server_anchor.quic_peer_id()?);
    let session = wait_for_hub_connected(&mut hub)?;
    assert_eq!(session.remote_peer_id, client_anchor.quic_peer_id()?);

    client.disconnect(b"done".to_vec())?;
    drop(client);
    drop(hub);
    Ok(())
}

#[test]
fn quic_schema_bistream_framing_and_rfc9221_datagram_roundtrip_and_oversized_fail_closed() -> Result<()> {
    let client_rpk = Arc::new(RpkIdentity::generate()?);
    let mut hub_opts = CultNetQuicServerHubOptions::new("quic-framing-hub");
    hub_opts.client_trust = Some(TrustPolicy::pinned(client_rpk.peer_id()));
    let mut hub = CultNetQuicServerHub::new(hub_opts)?;
    let mut client_opts = CultNetQuicClientOptions::default();
    client_opts.socket_options.identity = Some(client_rpk);
    let mut client = CultNetQuicTransportConnection::connect_endpoint_str(
        "quic-framing-client",
        hub.endpoint_uri(),
        client_opts,
    )?;
    let session = wait_for_hub_connected(&mut hub)?;

    // Large reliable 'schema' message (> 1200B RUDP ceiling) over persistent bi-stream.
    let big_body = vec![0xab; 32 * 1024];
    let ping = CultNetMessage::Hello {
        runtime_id: "client".to_string(),
        runtime_kind: "rust".to_string(),
        agent_id: None,
        role: None,
        display_name: Some(String::from_utf8(vec![b'x'; 20_000])?),
        supported_document_types: None,
        supported_mutation_contracts: None,
        supported_message_versions: Some(vec!["cultnet.write_admitted.v0".to_string()]),
        transport_profiles: None,
        supports_schema_catalog: None,
    };
    assert!(big_body.len() > 1200);
    client.send_schema_message(&ping)?;
    client.flush_reliable(Duration::from_secs(2))?;

    let (rx_session, rx_frame) = wait_for_hub_frame(&mut hub)?;
    assert_eq!(rx_session.session_generation, session.session_generation);
    assert_eq!(rx_frame.channel_id, "schema");
    let decoded = decode_cultnet_message_from_slice(&rx_frame.payload, CultNetWireContract::CultNetSchemaV0)?;
    assert_eq!(decoded, ping);

    let reply = CultNetMessage::Hello {
        runtime_id: "server".to_string(),
        runtime_kind: "rust".to_string(),
        agent_id: None,
        role: None,
        display_name: None,
        supported_document_types: None,
        supported_mutation_contracts: None,
        supported_message_versions: None,
        transport_profiles: None,
        supports_schema_catalog: None,
    };
    hub.send_schema_message(&session, &reply)?;
    assert_eq!(wait_for_client_message(&mut client)?, reply);

    // Unreliable RFC 9221 datagram roundtrip & oversized fail-closed.
    let max_dgram = client
        .max_datagram_size()
        .expect("RFC 9221 datagrams must be enabled on default QuicConfig");
    assert!(max_dgram > 100);
    client.send("media", b"unreliable-media-ping".to_vec())?;
    let (_, dgram_frame) = wait_for_hub_frame(&mut hub)?;
    assert_eq!(dgram_frame.channel_id, "media");
    assert_eq!(dgram_frame.payload, b"unreliable-media-ping");

    hub.send(&session, "realtime", b"unreliable-pong".to_vec())?;
    let client_dgram = wait_for_client_frame(&mut client)?;
    assert_eq!(client_dgram.channel_id, "realtime");
    assert_eq!(client_dgram.payload, b"unreliable-pong");

    hub.send(&session, "latest", b"unreliable-latest".to_vec())?;
    let client_latest = wait_for_client_frame(&mut client)?;
    assert_eq!(client_latest.channel_id, "latest");
    assert_eq!(client_latest.payload, b"unreliable-latest");

    let oversized = vec![0xcd; max_dgram + 1];
    assert!(client.send("media", oversized).is_err());

    Ok(())
}

#[test]
fn quic_server_hub_multi_session_and_clean_drop_teardown() -> Result<()> {
    let c1_id = Arc::new(RpkIdentity::generate()?);
    let c2_id = Arc::new(RpkIdentity::generate()?);
    let mut hub_opts = CultNetQuicServerHubOptions::new("multi-hub");
    hub_opts.client_trust = Some(TrustPolicy::allow_list([c1_id.peer_id(), c2_id.peer_id()]));
    let mut hub = CultNetQuicServerHub::new(hub_opts)?;
    let mut c1_opts = CultNetQuicClientOptions::default();
    c1_opts.socket_options.identity = Some(c1_id);
    let mut c1 = CultNetQuicTransportConnection::connect_endpoint_str(
        "c1",
        hub.endpoint_uri(),
        c1_opts,
    )?;
    let s1 = wait_for_hub_connected(&mut hub)?;
    let mut c2_opts = CultNetQuicClientOptions::default();
    c2_opts.socket_options.identity = Some(c2_id);
    let mut c2 = CultNetQuicTransportConnection::connect_endpoint_str(
        "c2",
        hub.endpoint_uri(),
        c2_opts,
    )?;
    let s2 = wait_for_hub_connected(&mut hub)?;
    assert_ne!(s1.session_generation, s2.session_generation);
    assert_ne!(s1.remote_peer_id, s2.remote_peer_id);
    assert_eq!(hub.sessions().len(), 2);

    c1.send("schema", b"from-c1".to_vec())?;
    c2.send("schema", b"from-c2".to_vec())?;
    let (f1_s, f1) = wait_for_hub_frame(&mut hub)?;
    let (f2_s, f2) = wait_for_hub_frame(&mut hub)?;
    if f1_s.session_generation == s1.session_generation {
        assert_eq!(f1.payload, b"from-c1");
        assert_eq!(f2_s.session_generation, s2.session_generation);
        assert_eq!(f2.payload, b"from-c2");
    } else {
        assert_eq!(f1.payload, b"from-c2");
        assert_eq!(f2.payload, b"from-c1");
    }

    drop(c1);
    drop(c2);
    drop(hub);
    Ok(())
}

#[test]
fn quic_operation_server_handles_request_and_response() -> Result<()> {
    let client_id = Arc::new(RpkIdentity::generate()?);
    let mut server_opts = CultNetQuicServerHubOptions::new("op-server");
    server_opts.bind_host = Some("127.0.0.1".to_string());
    server_opts.client_trust = Some(TrustPolicy::pinned(client_id.peer_id()));
    let mut server = CultNetQuicOperationServer::bind_with_options(server_opts)?;
    let endpoint = server.endpoint().to_string();
    assert!(endpoint.starts_with("cultnet+quic://127.0.0.1:"));
    assert!(endpoint.contains("?peer-id="));

    let mut client_opts = CultNetQuicClientOptions::default();
    client_opts.socket_options.identity = Some(client_id);
    let mut client = CultMesh::connect_quic_client_for_endpoint(
        "op-client",
        &endpoint,
        client_opts,
    )?;
    let req = create_provider_session_request(
        "op-1",
        CULTMESH_PROVIDER_REGISTER_OPERATION,
        CULTMESH_PROVIDER_REGISTRATION_SCHEMA,
        &CultMeshProviderRegistrationWire {
            provider_id: "p1".into(),
            service_instance_id: "p1-1".into(),
            endpoint_id: "p1-pub".into(),
            verse_id: "public".into(),
            requested_lease_duration_ms: 30_000,
            authority_lease_id: None,
        },
        None,
        None,
    )?;
    client.send_schema_message(&req)?;

    let deadline = Instant::now() + Duration::from_secs(3);
    while Instant::now() < deadline {
        if server.serve_once(|msg| {
            create_provider_session_response(
                &msg,
                CultMeshProviderOperationStatus::Ok,
                CULTMESH_PROVIDER_LEASE_SCHEMA,
                &CultMeshProviderLeaseWire {
                    provider_id: "p1".into(),
                    service_instance_id: "p1-1".into(),
                    endpoint_id: "p1-pub".into(),
                    verse_id: "public".into(),
                    lease_id: "lease-1".into(),
                    valid_from_utc: "2026-12-16T00:00:00Z".into(),
                    expires_at_utc: "2026-12-16T00:01:00Z".into(),
                },
                None,
            )
        })? {
            break;
        }
        std::thread::sleep(Duration::from_millis(10));
    }

    let resp = wait_for_client_message(&mut client)?;
    let (status, lease) = decode_provider_session_response::<CultMeshProviderLeaseWire>(
        &resp,
        CULTMESH_PROVIDER_REGISTER_OPERATION,
        CULTMESH_PROVIDER_LEASE_SCHEMA,
    )?;
    assert_eq!(status, CultMeshProviderOperationStatus::Ok);
    assert_eq!(lease.lease_id, "lease-1");
    Ok(())
}

#[test]
fn quic_transport_profile_and_authorized_peer_facade_parity() -> Result<()> {
    let profile = create_quic_transport_profile(
        "quic-runtime",
        QuicTransportProfileOptions {
            host: Some("127.0.0.1".into()),
            port: Some(17878),
            ..Default::default()
        },
    );
    assert_eq!(profile.transports[0].protocol, CultNetTransportProtocol::Quic);
    let json = serde_json::to_value(&profile)?;
    assert_eq!(json["transports"][0]["protocol"], "quic");

    let registry = builtin_schema_registry()?;
    let catalog = registry.create_catalog_response(&CultNetMessage::SchemaCatalogRequest {
        message_id: "quic-profile-check".into(),
        include_schema_json: Some(true),
        include_members: None,
        schema_ids: Some(vec![
            "https://github.com/GameCult/CultLib/contracts/cultnet/cultnet.transport-profile.schema.json".into(),
        ]),
        kinds: None,
    })?;
    let CultNetMessage::SchemaCatalogResponse { schemas, .. } = catalog else {
        return Err(anyhow!("expected SchemaCatalogResponse"));
    };
    let schema_json = schemas[0]
        .schema_json
        .as_deref()
        .expect("transport profile schema JSON present");
    assert!(schema_json.contains("\"quic\""));

    let hello = CultNetMessage::Hello {
        runtime_id: "quic-runtime".into(),
        runtime_kind: "rust".into(),
        agent_id: None,
        role: None,
        display_name: None,
        supported_document_types: None,
        supported_mutation_contracts: None,
        supported_message_versions: None,
        transport_profiles: Some(vec![profile.clone()]),
        supports_schema_catalog: None,
    };
    let wire = encode_cultnet_message_to_vec(&hello, CultNetWireContract::CultNetSchemaV0)?;
    let roundtrip = decode_cultnet_message_from_slice(&wire, CultNetWireContract::CultNetSchemaV0)?;
    assert_eq!(roundtrip, hello);

    let client_rpk = Arc::new(RpkIdentity::generate()?);
    let mut server_opts = CultNetQuicSocketOptions::default();
    server_opts.trust_policy = Some(TrustPolicy::pinned(client_rpk.peer_id()));
    let mut server = CultMesh::create_quic_server("auth-hub", server_opts)?;
    let endpoint = server.endpoint_uri().to_string();

    let mut peers = CultMesh::create_peer_catalog();
    let verifier =
        CultMeshHmacAuthorityLeaseVerifier::new([("local", "test-quic-lease-key")])?;
    let mut leases = CultMesh::create_verified_authority_lease_catalog(verifier.clone());
    let now = Utc::now();
    peers.upsert(
        CultMeshPeerCard::new("peer-1", "verse-a", [endpoint])
            .with_roles(["catalog"])
            .with_authority_lease_id("lease-a"),
    )?;
    leases.upsert(verifier.issue(CultMeshAuthorityLease {
        lease_id: "lease-a".into(),
        verse_id: "verse-a".into(),
        peer_id: "peer-1".into(),
        roles: vec!["catalog".into()],
        shard_ids: vec![],
        issuer_runtime_id: None,
        valid_from: now - chrono::TimeDelta::minutes(1),
        expires_at: now + chrono::TimeDelta::minutes(5),
        authority_epoch: Some(1),
        signature: None,
        revoked: false,
    })?)?;

    let mut client_opts = CultNetQuicClientOptions::default();
    client_opts.socket_options.identity = Some(client_rpk);
    let _client = CultMesh::connect_quic_client_for_authorized_peer(
        "auth-client",
        &peers,
        &leases,
        "verse-a",
        "catalog",
        None,
        now,
        client_opts.clone(),
    )?;
    let session = wait_for_hub_connected(&mut server)?;
    assert_ne!(session.remote_peer_id, PeerId::from_bytes([0; 32]));

    assert!(leases.revoke("lease-a")?);
    assert!(
        CultMesh::connect_quic_client_for_authorized_peer(
            "auth-client-revoked",
            &peers,
            &leases,
            "verse-a",
            "catalog",
            None,
            now,
            client_opts,
        )
        .is_err()
    );
    Ok(())
}

#[test]
fn quic_flush_reliable_before_disconnect_delivers_30_of_30_32kib_frames() -> Result<()> {
    let client_id = Arc::new(RpkIdentity::generate()?);
    let mut hub_opts = CultNetQuicServerHubOptions::new("flush-30x-hub");
    hub_opts.client_trust = Some(TrustPolicy::pinned(client_id.peer_id()));
    let mut hub = CultNetQuicServerHub::new(hub_opts)?;
    let endpoint = hub.endpoint_uri().to_string();

    for iter in 0..30_u8 {
        let mut client_opts = CultNetQuicClientOptions::default();
        client_opts.socket_options.identity = Some(Arc::clone(&client_id));
        let mut client = CultNetQuicTransportConnection::connect_endpoint_str(
            format!("flush-client-{iter}"),
            &endpoint,
            client_opts,
        )?;
        let session = wait_for_hub_connected(&mut hub)?;

        let mut payload = vec![iter.wrapping_mul(37).wrapping_add(1); 32 * 1024];
        payload[0] = iter;
        payload[32 * 1024 - 1] = iter ^ 0xA5;

        client.send("schema", payload.clone())?;
        client.flush_reliable(Duration::from_secs(2))?;
        client.disconnect(b"done".to_vec())?;

        let (rx_session, rx_frame) = wait_for_hub_frame(&mut hub)?;
        assert_eq!(rx_session.session_generation, session.session_generation);
        assert_eq!(rx_frame.channel_id, "schema");
        assert_eq!(
            rx_frame.payload.len(),
            32 * 1024,
            "iteration {iter} payload truncated"
        );
        assert_eq!(rx_frame.payload, payload, "iteration {iter} payload corrupted");
    }

    Ok(())
}

#[test]
fn quic_ipv6_loopback_default_client_connects_and_roundtrips() -> Result<()> {
    let client_id = Arc::new(RpkIdentity::generate()?);
    let mut hub_opts = CultNetQuicServerHubOptions::new("ipv6-loopback-hub");
    hub_opts.bind_host = Some("::1".to_string());
    hub_opts.client_trust = Some(TrustPolicy::pinned(client_id.peer_id()));
    let mut hub = CultNetQuicServerHub::new(hub_opts)?;
    let endpoint = hub.endpoint_uri().to_string();
    assert!(
        endpoint.starts_with("cultnet+quic://[::1]:"),
        "expected IPv6 loopback URI, got {endpoint}"
    );

    let mut client_opts = CultNetQuicClientOptions::default();
    client_opts.socket_options.identity = Some(client_id);
    let mut client = CultNetQuicTransportConnection::connect_endpoint_str(
        "ipv6-default-client",
        &endpoint,
        client_opts,
    )?;
    assert!(client.local_addr()?.is_ipv6());
    let session = wait_for_hub_connected(&mut hub)?;

    let payload = b"ipv6-loopback-schema-frame".to_vec();
    client.send("schema", payload.clone())?;
    client.flush_reliable(Duration::from_secs(2))?;
    let (rx_session, rx_frame) = wait_for_hub_frame(&mut hub)?;
    assert_eq!(rx_session.session_generation, session.session_generation);
    assert_eq!(rx_frame.payload, payload);
    client.disconnect(b"done".to_vec())?;
    Ok(())
}

#[test]
fn quic_server_hub_defaults_fail_closed_and_accepts_only_explicit_opt_in_or_allowlist() -> Result<()> {
    // 1. Default CultNetQuicServerHubOptions::new(...) MUST fail closed (empty allowlist) and reject unknown peers.
    let closed_hub = CultNetQuicServerHub::new(CultNetQuicServerHubOptions::new("fail-closed-hub"))?;
    let rogue_opts = CultNetQuicClientOptions::default();
    if let Ok(mut conn) = CultNetQuicTransportConnection::connect_endpoint_str(
        "unknown-client",
        closed_hub.endpoint_uri(),
        rogue_opts,
    ) {
        let deadline = Instant::now() + Duration::from_secs(3);
        while conn.connected() && Instant::now() < deadline {
            let _ = conn.receive_once_timeout(Duration::from_millis(20))?;
        }
        assert!(!conn.connected(), "default CultNetQuicServerHub must reject unknown peer");
    }
    assert!(closed_hub.sessions().is_empty());
    drop(closed_hub);

    // 2. Explicit TrustPolicy::allow_any_rpk_insecure_opt_in() allows arbitrary RPK clients.
    let mut opt_in_opts = CultNetQuicServerHubOptions::new("opt-in-hub");
    opt_in_opts.client_trust = Some(TrustPolicy::allow_any_rpk_insecure_opt_in());
    let mut opt_in_hub = CultNetQuicServerHub::new(opt_in_opts)?;
    let mut client = CultNetQuicTransportConnection::connect_endpoint_str(
        "opt-in-client",
        opt_in_hub.endpoint_uri(),
        CultNetQuicClientOptions::default(),
    )?;
    let session = wait_for_hub_connected(&mut opt_in_hub)?;
    assert_eq!(session.remote_peer_id, client.local_peer_id());
    client.disconnect(b"done".to_vec())?;
    Ok(())
}

#[tokio::test]
async fn quic_accepts_unidirectional_streams_and_does_not_panic_inside_tokio_runtime() -> Result<()> {
    let client_id = Arc::new(RpkIdentity::generate()?);
    let mut hub_opts = CultNetQuicServerHubOptions::new("uni-tokio-hub");
    hub_opts.client_trust = Some(TrustPolicy::pinned(client_id.peer_id()));
    let mut hub = CultNetQuicServerHub::new(hub_opts)?;

    // Verify send/flush/receive_timeout/disconnect work cleanly from inside an active Tokio current_thread runtime.
    let mut client_opts = CultNetQuicClientOptions::default();
    client_opts.socket_options.identity = Some(Arc::clone(&client_id));
    let mut client = CultNetQuicTransportConnection::connect_endpoint_str(
        "uni-tokio-client",
        hub.endpoint_uri(),
        client_opts,
    )?;
    let session = wait_for_hub_connected(&mut hub)?;
    client.send("schema", b"from-tokio-runtime".to_vec())?;
    client.flush_reliable(Duration::from_secs(2))?;
    let (rx_session, rx_frame) = wait_for_hub_frame(&mut hub)?;
    assert_eq!(rx_session.session_generation, session.session_generation);
    assert_eq!(rx_frame.payload, b"from-tokio-runtime");
    client.disconnect(b"done".to_vec())?;

    // Verify server hub accepts unidirectional QUIC streams (`open_uni` -> `accept_uni`).
    let endpoint_uri = hub.endpoint_uri().to_string();
    let uni_sender = std::thread::spawn(move || -> Result<()> {
        let rt = tokio::runtime::Builder::new_current_thread()
            .enable_all()
            .build()?;
        rt.block_on(async move {
            let server_ep = CultNetQuicEndpoint::parse(&endpoint_uri)?;
            let mut raw_cfg = cultnet_quic::QuicConfig::default();
            raw_cfg.alpn = cultnet_rs::CULTNET_QUIC_MUX_ALPN.to_vec();
            let raw_ep = cultnet_quic::QuicEndpoint::bind_client(
                "127.0.0.1:0".parse().unwrap(),
                client_id,
                TrustPolicy::pinned(server_ep.peer_id.unwrap()),
                raw_cfg,
            )?;
            let raw_conn = raw_ep
                .connect(server_ep.socket_addr()?, server_ep.server_name(), server_ep.peer_id)
                .await?;
            let mut uni_send = raw_conn.open_uni().await?;
            cultnet_quic::write_framed(&mut uni_send, b"via-uni-stream").await?;
            uni_send.finish()?;
            let _ = tokio::time::timeout(Duration::from_millis(200), uni_send.stopped()).await;
            raw_conn.close(0, b"done");
            raw_ep.wait_idle().await;
            Ok(())
        })
    });
    let uni_session = wait_for_hub_connected(&mut hub)?;
    let (uni_rx_session, uni_frame) = wait_for_hub_frame(&mut hub)?;
    assert_eq!(uni_rx_session.session_generation, uni_session.session_generation);
    assert_eq!(uni_frame.channel_id, "schema");
    assert_eq!(uni_frame.payload, b"via-uni-stream");
    uni_sender.join().unwrap()?;
    Ok(())
}

#[test]
fn quic_saturated_events_queue_does_not_drop_disconnect_or_deadlock_send_and_rejects_long_channel() -> Result<()> {
    let client_id = Arc::new(RpkIdentity::generate()?);
    let mut hub_opts = CultNetQuicServerHubOptions::new("sat-disconnect-hub");
    hub_opts.client_trust = Some(TrustPolicy::pinned(client_id.peer_id()));
    let mut hub = CultNetQuicServerHub::new(hub_opts)?;

    let mut client_opts = CultNetQuicClientOptions::default();
    client_opts.socket_options.identity = Some(client_id);
    let mut client = CultNetQuicTransportConnection::connect_endpoint_str(
        "sat-disconnect-client",
        hub.endpoint_uri(),
        client_opts,
    )?;
    let session = wait_for_hub_connected(&mut hub)?;

    // Channel id > 255 bytes must fail cleanly rather than truncating.
    let long_channel = "c".repeat(256);
    assert!(client.send(&long_channel, b"x".to_vec()).is_err());

    // Saturate this peer's per-peer inbound quota (512) without polling events_queue.
    for i in 0..600_u32 {
        client.send("schema", i.to_be_bytes().to_vec())?;
    }
    std::thread::sleep(Duration::from_millis(80));

    // Even with peer inbound queue saturated at 512, hub.send() and hub.disconnect() must NOT deadlock!
    hub.send(&session, "schema", b"reply-while-full".to_vec())?;
    let reply = wait_for_client_frame(&mut client)?;
    assert_eq!(reply.payload, b"reply-while-full");

    assert!(hub.disconnect(&session, b"bye-sat".to_vec())?);

    // Drain hub events and verify Disconnected is guaranteed to arrive despite saturation.
    let mut frame_count = 0usize;
    let mut saw_disconnected = false;
    let deadline = Instant::now() + Duration::from_secs(5);
    while Instant::now() < deadline {
        match hub.receive_event_timeout(Duration::from_millis(25))? {
            Some(CultNetQuicServerEvent::Frame { .. }) => frame_count += 1,
            Some(CultNetQuicServerEvent::Disconnected { session: s, .. })
                if s.session_generation == session.session_generation =>
            {
                saw_disconnected = true;
                break;
            }
            _ => {}
        }
    }
    assert!(frame_count >= 512, "expected >= 512 queued frames, got {frame_count}");
    assert!(saw_disconnected, "Disconnected event must never be dropped when events_queue is full");
    Ok(())
}

#[test]
fn quic_multi_peer_concurrent_reliable_schema_under_saturated_queue_delivers_all_frames_and_disconnects() -> Result<()> {
    const PEER_COUNT: usize = 4;
    const FRAMES_PER_PEER: usize = 600; // 2400 total > 1024 BOUNDED_INBOUND_QUEUE

    let mut hub_opts = CultNetQuicServerHubOptions::new("multi-peer-sat-hub");
    hub_opts.client_trust = Some(TrustPolicy::allow_any_rpk_insecure_opt_in());
    let mut hub = CultNetQuicServerHub::new(hub_opts)?;
    let endpoint_uri = hub.endpoint_uri().to_string();

    // Connect all peers first and capture their session generations.
    let mut clients = Vec::with_capacity(PEER_COUNT);
    for peer_idx in 0..PEER_COUNT {
        let client = CultNetQuicTransportConnection::connect_endpoint_str(
            format!("sat-peer-{peer_idx}"),
            &endpoint_uri,
            CultNetQuicClientOptions::default(),
        )?;
        let session = wait_for_hub_connected(&mut hub)?;
        clients.push((peer_idx, session.session_generation, client));
    }

    // Blast reliable "schema" frames concurrently from all 4 peers while hub does not poll
    // initially, forcing BOUNDED_INBOUND_QUEUE (1024) saturation + multi-peer try_push_data races
    // + peer exit drain on flush_reliable + disconnect.
    let mut handles = Vec::with_capacity(PEER_COUNT);
    for (peer_idx, generation, mut client) in clients {
        handles.push(std::thread::spawn(move || -> Result<(usize, u64)> {
            for seq in 0..FRAMES_PER_PEER {
                let mut payload = Vec::with_capacity(8);
                payload.extend_from_slice(&(peer_idx as u32).to_be_bytes());
                payload.extend_from_slice(&(seq as u32).to_be_bytes());
                client.send("schema", payload)?;
            }
            client.flush_reliable(Duration::from_secs(10))?;
            client.disconnect(b"peer-done".to_vec())?;
            Ok((peer_idx, generation))
        }));
    }

    // Let peers saturate the queue before beginning to drain.
    std::thread::sleep(Duration::from_millis(120));

    let mut received_per_peer: Vec<Vec<u32>> = vec![Vec::new(); PEER_COUNT];
    let mut disconnected_after_frames = std::collections::BTreeSet::new();
    let mut gen_to_peer = std::collections::BTreeMap::new();
    let mut total_frames = 0usize;

    // Wait for sender threads? No, drain concurrently because flush_reliable waits on peer drain!
    let deadline = Instant::now() + Duration::from_secs(15);
    while Instant::now() < deadline
        && (total_frames < PEER_COUNT * FRAMES_PER_PEER
            || disconnected_after_frames.len() < PEER_COUNT)
    {
        match hub.receive_event_timeout(Duration::from_millis(25))? {
            Some(CultNetQuicServerEvent::Frame { session, frame, .. }) => {
                assert_eq!(frame.channel_id, "schema");
                assert_eq!(frame.payload.len(), 8);
                let peer_idx = u32::from_be_bytes(frame.payload[0..4].try_into().unwrap()) as usize;
                let seq = u32::from_be_bytes(frame.payload[4..8].try_into().unwrap());
                assert!(
                    !disconnected_after_frames.contains(&session.session_generation),
                    "received frame after Disconnected for session {}",
                    session.session_generation
                );
                gen_to_peer.insert(session.session_generation, peer_idx);
                received_per_peer[peer_idx].push(seq);
                total_frames += 1;
            }
            Some(CultNetQuicServerEvent::Disconnected { session, .. }) => {
                disconnected_after_frames.insert(session.session_generation);
            }
            Some(CultNetQuicServerEvent::Connected { .. }) => {}
            None => {}
        }
    }

    for handle in handles {
        let (_peer_idx, generation) = handle.join().map_err(|_| anyhow!("sender thread panicked"))??;
        assert!(
            disconnected_after_frames.contains(&generation),
            "missing Disconnected event for session {generation}"
        );
    }

    assert_eq!(
        total_frames,
        PEER_COUNT * FRAMES_PER_PEER,
        "expected 100% of sent reliable schema frames with 0 drops"
    );
    assert_eq!(hub.stats().frames_received, (PEER_COUNT * FRAMES_PER_PEER) as u64);
    assert_eq!(hub.stats().packets_dropped, 0);
    for (peer_idx, seqs) in received_per_peer.iter().enumerate() {
        let expected: Vec<u32> = (0..FRAMES_PER_PEER as u32).collect();
        assert_eq!(seqs, &expected, "peer {peer_idx} lost or reordered frames");
    }
    Ok(())
}

#[tokio::test]
async fn quic_mux_alpn_rejects_raw_cultnet_quic_v1_handshake() -> Result<()> {
    let client_id = Arc::new(RpkIdentity::generate()?);
    let mut hub_opts = CultNetQuicServerHubOptions::new("alpn-isolation-hub");
    hub_opts.client_trust = Some(TrustPolicy::pinned(client_id.peer_id()));
    let hub = CultNetQuicServerHub::new(hub_opts)?;
    let server_ep = CultNetQuicEndpoint::parse(hub.endpoint_uri())?;

    // Raw cultnet-quic-v1 client must NOT be able to handshake with cultnet-quic-mux-v1 hub.
    let raw_ep = cultnet_quic::QuicEndpoint::bind_client(
        "127.0.0.1:0".parse().unwrap(),
        client_id,
        TrustPolicy::pinned(server_ep.peer_id.unwrap()),
        cultnet_quic::QuicConfig::default(),
    )?;
    let res = tokio::time::timeout(
        Duration::from_secs(2),
        raw_ep.connect(server_ep.socket_addr()?, server_ep.server_name(), server_ep.peer_id),
    )
    .await;
    assert!(
        matches!(res, Ok(Err(_))),
        "raw cultnet-quic-v1 must fail ALPN negotiation against cultnet-quic-mux-v1 hub"
    );
    Ok(())
}

#[test]
fn quic_begin_flush_reliable_preserves_fifo_order_for_subsequent_writes() -> Result<()> {
    let client_id = Arc::new(RpkIdentity::generate()?);
    let mut hub_opts = CultNetQuicServerHubOptions::new("fifo-flush-hub");
    hub_opts.client_trust = Some(TrustPolicy::pinned(client_id.peer_id()));
    let mut hub = CultNetQuicServerHub::new(hub_opts)?;

    let mut client_opts = CultNetQuicClientOptions::default();
    client_opts.socket_options.identity = Some(client_id);
    let mut client = CultNetQuicTransportConnection::connect_endpoint_str(
        "fifo-flush-client",
        hub.endpoint_uri(),
        client_opts,
    )?;
    let _session = wait_for_hub_connected(&mut hub)?;

    for i in 0..40_u32 {
        client.send("schema", i.to_be_bytes().to_vec())?;
        if i % 5 == 0 {
            let _flush = client.begin_flush_reliable(Duration::from_secs(2))?;
        }
    }
    client.flush_reliable(Duration::from_secs(3))?;

    let mut received = Vec::new();
    let deadline = Instant::now() + Duration::from_secs(5);
    while received.len() < 40 && Instant::now() < deadline {
        if let Some(CultNetQuicServerEvent::Frame { frame, .. }) =
            hub.receive_event_timeout(Duration::from_millis(25))?
        {
            received.push(u32::from_be_bytes(frame.payload.try_into().unwrap()));
        }
    }
    assert_eq!(received, (0..40_u32).collect::<Vec<_>>());
    Ok(())
}

#[test]
fn quic_per_peer_inbound_quota_prevents_cross_peer_starvation() -> Result<()> {
    let mut hub_opts = CultNetQuicServerHubOptions::new("per-peer-quota-hub");
    hub_opts.client_trust = Some(TrustPolicy::allow_any_rpk_insecure_opt_in());
    let mut hub = CultNetQuicServerHub::new(hub_opts)?;

    let mut flooder = CultNetQuicTransportConnection::connect_endpoint_str(
        "flooder",
        hub.endpoint_uri(),
        CultNetQuicClientOptions::default(),
    )?;
    let flooder_session = wait_for_hub_connected(&mut hub)?;

    // Flooder fills more than its 512 per-peer quota without the hub draining.
    for i in 0..700_u32 {
        flooder.send("schema", i.to_be_bytes().to_vec())?;
    }
    std::thread::sleep(Duration::from_millis(100));

    // A second peer connects and sends a frame; global queue still has 512 slots free for it!
    let mut healthy = CultNetQuicTransportConnection::connect_endpoint_str(
        "healthy",
        hub.endpoint_uri(),
        CultNetQuicClientOptions::default(),
    )?;
    healthy.send("schema", b"healthy-msg".to_vec())?;
    healthy.flush_reliable(Duration::from_secs(2))?;

    let mut saw_healthy = false;
    let mut flooder_frames = 0usize;
    let deadline = Instant::now() + Duration::from_secs(5);
    while Instant::now() < deadline && !saw_healthy {
        match hub.receive_event_timeout(Duration::from_millis(25))? {
            Some(CultNetQuicServerEvent::Frame { session, frame, .. }) => {
                if session.session_generation == flooder_session.session_generation {
                    flooder_frames += 1;
                } else if frame.payload == b"healthy-msg" {
                    saw_healthy = true;
                }
            }
            Some(CultNetQuicServerEvent::Connected { .. }) => {}
            _ => {}
        }
    }
    assert!(saw_healthy, "healthy peer must not be starved by flooder peer");
    assert!(flooder_frames <= 700);
    Ok(())
}

#[test]
fn quic_tags_rfc9221_datagram_spoofing_schema_as_unreliable() -> Result<()> {
    let client_rpk = Arc::new(RpkIdentity::generate()?);
    let mut hub_opts = CultNetQuicServerHubOptions::new("delivery-tag-hub");
    hub_opts.client_trust = Some(TrustPolicy::pinned(client_rpk.peer_id()));
    let mut hub = CultNetQuicServerHub::new(hub_opts)?;

    let mut client_opts = CultNetQuicClientOptions::default();
    client_opts.socket_options.identity = Some(client_rpk);
    let mut client = CultNetQuicTransportConnection::connect_endpoint_str(
        "delivery-tag-client",
        hub.endpoint_uri(),
        client_opts,
    )?;
    let _session = wait_for_hub_connected(&mut hub)?;

    // Send a legitimate reliable schema frame over QUIC stream.
    client.send("schema", b"stream-schema".to_vec())?;
    client.flush_reliable(Duration::from_secs(2))?;
    let deadline = Instant::now() + Duration::from_secs(3);
    loop {
        assert!(Instant::now() < deadline, "timed out waiting for reliable schema event");
        if let Some(CultNetQuicServerEvent::Frame { frame, delivery, .. }) =
            hub.receive_event_timeout(Duration::from_millis(25))?
        {
            assert_eq!(frame.channel_id, "schema");
            assert_eq!(frame.payload, b"stream-schema");
            assert_eq!(delivery, CultNetTransportDelivery::Reliable);
            break;
        }
    }

    // Downgrade client's local channel table so it sends "schema" via RFC 9221 datagram.
    for ch in &mut client.profile.transports[0].channels {
        if ch.channel_id == "schema" {
            ch.delivery = CultNetTransportDelivery::Unreliable;
        }
    }
    client.send("schema", b"dgram-schema-spoof".to_vec())?;
    let deadline = Instant::now() + Duration::from_secs(3);
    loop {
        assert!(Instant::now() < deadline, "timed out waiting for unreliable datagram event");
        if let Some(CultNetQuicServerEvent::Frame { frame, delivery, .. }) =
            hub.receive_event_timeout(Duration::from_millis(25))?
        {
            assert_eq!(frame.channel_id, "schema");
            assert_eq!(frame.payload, b"dgram-schema-spoof");
            assert_eq!(delivery, CultNetTransportDelivery::Unreliable);
            break;
        }
    }
    Ok(())
}
