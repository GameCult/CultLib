//! A live `cultnet.database_subscribe.v1` subscription over RUDP, for a caller that cannot block on the network.

use super::connect_rudp_client;
pub use crate::subscription_core::{
    CultMeshSubscriptionEvent, MemberRows, NoMembersReason, RecordWithRows, RowChange,
};
use crate::subscription_core::{
    SubscriptionClientCore, SubscriptionPumpConfig, SubscriptionTransport,
};
use anyhow::{Result, anyhow};
use cultnet_rs::{
    CultNetRudpReliableSendReceipt, CultNetRudpReliableSendStatus,
    CultNetRudpSocketTransportConnection, CultNetTransportFrame, Selection,
};
use std::net::SocketAddr;
use std::sync::Arc;
use std::time::Duration;

/// How a subscription client reaches its peer.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct CultMeshRudpSubscriptionOptions {
    pub target: SocketAddr,
    pub runtime_id: String,
    /// How long `connect` (and a reconnecting `resubscribe_all`) waits for the peer to accept.
    pub connect_timeout: Duration,
    /// The pump's cadence: how long it waits on the socket, and so how soon it sees a command.
    pub poll_interval: Duration,
    pub resend_delay_ms: u64,
    /// The RUDP connection id every packet carries. `None` picks a fresh one per connection.
    pub connection_id: Option<u32>,
    /// A ping goes to the peer this often while the session is quiet.
    pub keepalive_interval: Duration,
    /// A session in which no packet arrives for this long ends as `Disconnected`.
    pub idle_timeout: Duration,
    /// The most documents and changes that may sit undrained, or wait in the pump for their member rows.
    pub max_undrained: usize,
    /// How long events wait for a catalog answer.
    pub catalog_timeout: Duration,
}

impl CultMeshRudpSubscriptionOptions {
    pub fn new(target: SocketAddr, runtime_id: impl Into<String>) -> Self {
        Self {
            target,
            runtime_id: runtime_id.into(),
            connect_timeout: Duration::from_secs(5),
            poll_interval: Duration::from_millis(5),
            keepalive_interval: Duration::from_secs(2),
            idle_timeout: Duration::from_secs(10),
            resend_delay_ms: 50,
            connection_id: None,
            max_undrained: 1_000_000,
            catalog_timeout: Duration::from_secs(5),
        }
    }
}

/// A live RUDP subscription connection.
pub struct CultMeshRudpSubscriptionClient(SubscriptionClientCore);

impl CultMeshRudpSubscriptionClient {
    pub fn connect(options: CultMeshRudpSubscriptionOptions) -> Result<Self> {
        Self::start(options, None)
    }

    pub fn connect_with_wake(
        options: CultMeshRudpSubscriptionOptions,
        wake: impl Fn() + Send + Sync + 'static,
    ) -> Result<Self> {
        Self::start(options, Some(Arc::new(wake)))
    }

    fn start(
        options: CultMeshRudpSubscriptionOptions,
        wake: Option<Arc<dyn Fn() + Send + Sync>>,
    ) -> Result<Self> {
        if options.runtime_id.trim().is_empty() {
            return Err(anyhow!("runtime_id must be non-empty"));
        }
        let session = open(&options, &|| false)?;
        let config = SubscriptionPumpConfig {
            runtime_id: options.runtime_id.clone(),
            poll_interval: options.poll_interval,
            keepalive_interval: options.keepalive_interval,
            idle_timeout: options.idle_timeout,
            max_undrained: options.max_undrained,
            catalog_timeout: options.catalog_timeout,
        };
        let opener = Box::new(move |cancelled: &dyn Fn() -> bool| open(&options, cancelled));
        let core = SubscriptionClientCore::start(
            config,
            session,
            opener,
            wake,
            "cultmesh-rudp-subscription",
        )?;
        Ok(Self(core))
    }

    #[cfg(feature = "test-hooks")]
    pub fn pump_liveness(&self) -> std::sync::Weak<()> {
        self.0.pump_liveness()
    }

    #[cfg(feature = "test-hooks")]
    pub fn undrained_weight(&self) -> usize {
        self.0.undrained_weight()
    }

    pub fn subscribe(&self, subscription_id: impl Into<String>, selection: Selection) -> Result<()> {
        self.0.subscribe(subscription_id.into(), selection)
    }

    pub fn unsubscribe(&self, subscription_id: impl Into<String>) -> Result<()> {
        self.0.unsubscribe(subscription_id.into())
    }

    pub fn resubscribe_all(&self) -> Result<()> {
        self.0.resubscribe_all()
    }

    pub fn try_drain(&self) -> Vec<CultMeshSubscriptionEvent> {
        self.0.try_drain()
    }

    pub fn close(self) -> bool {
        self.0.close()
    }
}

impl SubscriptionTransport for CultNetRudpSocketTransportConnection {
    type Receipt = CultNetRudpReliableSendReceipt;

    fn poll_resends(&mut self) -> Result<()> {
        CultNetRudpSocketTransportConnection::poll_resends(self)
    }

    fn receive_once(&mut self) -> Result<Option<CultNetTransportFrame>> {
        CultNetRudpSocketTransportConnection::receive_once(self)
    }

    fn disconnect_reason(&self) -> Option<&[u8]> {
        CultNetRudpSocketTransportConnection::disconnect_reason(self)
    }

    fn send_keepalive(&mut self) -> Result<()> {
        self.ping(Vec::new())
    }

    fn check_idle_timeout(&mut self, timeout: Duration) -> Option<String> {
        let timeout_ms = timeout.as_millis() as u64;
        self.check_timeout(timeout_ms)
            .then(|| format!("no packet from the peer for {timeout:?}"))
    }

    fn send_reliable_schema(&mut self, payload: Vec<u8>) -> Result<Self::Receipt> {
        self.send_reliable("schema", payload)
    }

    fn check_receipts(&mut self, receipts: &mut Vec<Self::Receipt>) -> Option<String> {
        let mut lost = false;
        receipts.retain(|receipt| match self.reliable_send_status(receipt) {
            CultNetRudpReliableSendStatus::Acknowledged => false,
            CultNetRudpReliableSendStatus::Invalidated => {
                lost = true;
                false
            }
            CultNetRudpReliableSendStatus::Pending => true,
        });
        lost.then(|| "a reliable send was invalidated".to_owned())
    }

    fn disconnect(&mut self, reason: Vec<u8>) -> Result<()> {
        CultNetRudpSocketTransportConnection::disconnect(self, reason)
    }
}

fn open(
    options: &CultMeshRudpSubscriptionOptions,
    cancelled: &dyn Fn() -> bool,
) -> Result<CultNetRudpSocketTransportConnection> {
    connect_rudp_client(
        options.target,
        &options.runtime_id,
        options.connect_timeout,
        options.poll_interval,
        options.resend_delay_ms,
        "cultmesh-rudp-subscription-client",
        options.connection_id,
        cancelled,
    )
}
