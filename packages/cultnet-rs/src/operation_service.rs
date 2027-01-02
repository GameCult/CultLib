use std::net::UdpSocket;
use std::time::Duration;

use anyhow::{Result, anyhow};

use crate::{
    CultNetMessage, CultNetQuicServerEvent, CultNetQuicServerHub, CultNetQuicServerHubOptions,
    CultNetRudpSocketTransportConnection, CultNetRudpSocketTransportOptions,
    CultNetTransportDelivery, CultNetWireContract, decode_cultnet_message_from_slice,
};

pub const CULTNET_OPERATION_CONNECTION_ID: u32 = 0x4355_4c54;

pub struct CultNetQuicOperationServer {
    hub: CultNetQuicServerHub,
    endpoint: String,
}

impl CultNetQuicOperationServer {
    pub fn bind(runtime_id: impl Into<String>, host: &str, port: u16) -> Result<Self> {
        let mut options = CultNetQuicServerHubOptions::new(runtime_id);
        options.bind_host = Some(host.to_string());
        options.bind_port = port;
        Self::bind_with_options(options)
    }

    pub fn bind_with_options(options: CultNetQuicServerHubOptions) -> Result<Self> {
        let hub = CultNetQuicServerHub::new(options)?;
        let endpoint = hub.endpoint_uri().to_string();
        Ok(Self { hub, endpoint })
    }

    pub fn endpoint(&self) -> &str {
        &self.endpoint
    }

    pub fn local_peer_id(&self) -> cultnet_quic::PeerId {
        self.hub.local_peer_id()
    }

    pub fn serve_once(
        &mut self,
        mut handler: impl FnMut(CultNetMessage) -> Result<CultNetMessage>,
    ) -> Result<bool> {
        while let Some(event) = self.hub.receive_event_once()? {
            let CultNetQuicServerEvent::Frame {
                session,
                frame,
                delivery,
            } = event
            else {
                continue;
            };
            if delivery != CultNetTransportDelivery::Reliable || frame.channel_id != "schema" {
                continue;
            }
            let request = decode_cultnet_message_from_slice(
                &frame.payload,
                CultNetWireContract::CultNetSchemaV0,
            )?;
            if !matches!(request, CultNetMessage::OperationRequest { .. }) {
                return Err(anyhow!(
                    "CultNet QUIC operation service received a non-operation message"
                ));
            }
            let response = handler(request)?;
            if !matches!(response, CultNetMessage::OperationResponse { .. }) {
                return Err(anyhow!(
                    "CultNet QUIC operation handler returned a non-operation response"
                ));
            }
            self.hub.send_schema_message(&session, &response)?;
            return Ok(true);
        }
        Ok(false)
    }
}

pub struct CultNetOperationServer {
    transport: CultNetRudpSocketTransportConnection,
    endpoint: String,
}

impl CultNetOperationServer {
    pub fn bind(runtime_id: impl Into<String>, host: &str, port: u16) -> Result<Self> {
        let socket = UdpSocket::bind((host, port))?;
        socket.set_read_timeout(Some(Duration::from_millis(25)))?;
        let address = socket.local_addr()?;
        let mut options = CultNetRudpSocketTransportOptions::server(
            runtime_id,
            socket,
            CULTNET_OPERATION_CONNECTION_ID,
        );
        options.max_fragment_bytes = Some(2048);
        Ok(Self {
            transport: CultNetRudpSocketTransportConnection::new(options)?,
            endpoint: format!("rudp://{}:{}", address.ip(), address.port()),
        })
    }

    pub fn endpoint(&self) -> &str {
        &self.endpoint
    }

    pub fn serve_once(
        &mut self,
        mut handler: impl FnMut(CultNetMessage) -> Result<CultNetMessage>,
    ) -> Result<bool> {
        let Some(request) = self.transport.receive_schema_message_once()? else {
            self.transport.poll_resends()?;
            return Ok(false);
        };
        if !matches!(request, CultNetMessage::OperationRequest { .. }) {
            return Err(anyhow!(
                "CultNet operation service received a non-operation message"
            ));
        }
        let response = handler(request)?;
        if !matches!(response, CultNetMessage::OperationResponse { .. }) {
            return Err(anyhow!(
                "CultNet operation handler returned a non-operation response"
            ));
        }
        self.transport.send_schema_message(&response)?;
        Ok(true)
    }
}
