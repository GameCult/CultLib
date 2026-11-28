//! The subscriber's side of `cultnet.database_subscribe.v1`, with no transport, clock or threads: it is fed decoded
//! messages and returns events. It mirrors `CultNetDatabaseSubscriptionClient.HandleChange` (commit assembly, the
//! buffer bound, the fault) so that a driver cannot decide commit completeness, bounds or fault itself.

use crate::{CultNetMessage, DatabaseChangeKind, SelectionDocumentRecord};
use anyhow::{Result, anyhow};
use std::collections::{HashMap, HashSet};

/// The most commits that may be incomplete at once (`MaxPendingCommits` in the C# client).
pub const MAX_PENDING_COMMITS: usize = 64;
/// The most changes the incomplete commits may announce between them (`MaxBufferedChanges` in the C# client).
pub const MAX_BUFFERED_CHANGES: u64 = 1_000_000;

/// One record change. `record_key` and `schema_id` are the document's for added and updated changes, the message's
/// for removed ones; `document` is `None` for a removal.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Change {
    pub kind: DatabaseChangeKind,
    pub record_key: String,
    pub schema_id: String,
    pub document: Option<SelectionDocumentRecord>,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum SubscriptionEvent {
    /// The answer to a subscribe the driver began.
    Snapshot { subscription_id: String, documents: Vec<SelectionDocumentRecord> },
    /// One change, or every change of one commit in arrival order; a partial commit is never emitted.
    Commit { subscription_id: String, changes: Vec<Change> },
    /// The connection's replica no longer matches its source. Nothing more is emitted until `reset`.
    Faulted { reason: String },
}

struct PendingCommit {
    announced: u32,
    ids: HashSet<String>,
    changes: Vec<Change>,
}

#[derive(Default)]
struct Subscription {
    snapshotted: bool,
    /// Complete commits that arrived before the snapshot, in arrival order.
    waiting: Vec<Vec<Change>>,
}

/// The one owner of subscription state for a connection.
#[derive(Default)]
pub struct SubscriptionAssembler {
    outstanding: HashMap<String, String>,
    subscriptions: HashMap<String, Subscription>,
    commits: HashMap<(String, String), PendingCommit>,
    fault: Option<String>,
}

impl SubscriptionAssembler {
    pub fn new() -> Self {
        Self::default()
    }

    /// Records a subscribe the driver sent. Refused once faulted, and for a message id already outstanding.
    pub fn begin(&mut self, subscription_id: &str, message_id: &str) -> Result<()> {
        if self.fault.is_some() {
            return Err(anyhow!(
                "the replica refused a commit and differs from its source; reset before subscribing"
            ));
        }
        if self.outstanding.contains_key(message_id) {
            return Err(anyhow!("Duplicate database subscription message id '{message_id}'."));
        }
        self.outstanding.insert(message_id.to_owned(), subscription_id.to_owned());
        self.subscriptions.entry(subscription_id.to_owned()).or_default();
        Ok(())
    }

    /// Forgets a subscription and evicts its buffered commits.
    pub fn end(&mut self, subscription_id: &str) {
        self.subscriptions.remove(subscription_id);
        self.outstanding.retain(|_, id| id != subscription_id);
        self.commits.retain(|(id, _), _| id != subscription_id);
    }

    /// Clears every subscription and the fault.
    pub fn reset(&mut self) {
        *self = Self::default();
    }

    pub fn fault(&self) -> Option<&str> {
        self.fault.as_deref()
    }

    /// Feeds one decoded message. Messages that are not a snapshot response or a change (a hello; an error, which
    /// the driver reports through [`refused`](Self::refused), because only the driver may quote its text) are not
    /// this assembler's and return nothing.
    pub fn accept(&mut self, message: CultNetMessage) -> Vec<SubscriptionEvent> {
        if self.fault.is_some() {
            return Vec::new();
        }
        match message {
            CultNetMessage::SnapshotResponseRawV1 { message_id, documents, .. } => {
                self.snapshot(&message_id, documents.unwrap_or_default())
            }
            CultNetMessage::DatabaseChangeRaw {
                message_id,
                subscription_id,
                change_kind,
                document,
                record_key,
                schema_id,
                commit_id,
                commit_count,
            } => {
                let change = Change {
                    kind: change_kind,
                    record_key: document
                        .as_ref()
                        .map(|document| document.record_key.clone())
                        .or(record_key)
                        .unwrap_or_default(),
                    schema_id: document
                        .as_ref()
                        .map(|document| document.schema_id.clone())
                        .or(schema_id)
                        .unwrap_or_default(),
                    document,
                };
                self.change(message_id, subscription_id, change, commit_id, commit_count)
            }
            _ => Vec::new(),
        }
    }

    /// The peer answered a subscribe with an error. `answering` is the error's request id when it carries one
    /// (`cultnet.error.v1`): an id that is not an outstanding subscribe is not this assembler's and returns nothing,
    /// and an outstanding one stops being outstanding. An error with no request id (`cultnet.error.v0`) faults only
    /// while some subscribe is outstanding, since a subscribe is the only request a subscription connection makes.
    /// The fault is the connection's, like every other: the consumer resubscribes, or ends the subscription and
    /// gives up. `detail` is the driver's quotable text for the refusal (empty, or `": text"`).
    pub fn refused(&mut self, answering: Option<&str>, detail: &str) -> Vec<SubscriptionEvent> {
        if self.fault.is_some() {
            return Vec::new();
        }
        let named = match answering {
            Some(message_id) => match self.outstanding.remove(message_id) {
                Some(subscription_id) => format!(" '{subscription_id}'"),
                None => return Vec::new(),
            },
            None if self.outstanding.is_empty() => return Vec::new(),
            None => String::new(),
        };
        self.latch_fault(format!("CultNet subscription{named} was refused by the peer{detail}."))
    }

    fn snapshot(&mut self, message_id: &str, documents: Vec<SelectionDocumentRecord>) -> Vec<SubscriptionEvent> {
        let Some(subscription_id) = self.outstanding.remove(message_id) else {
            return Vec::new();
        };
        let Some(subscription) = self.subscriptions.get_mut(&subscription_id) else {
            return Vec::new();
        };
        subscription.snapshotted = true;
        let mut events = vec![SubscriptionEvent::Snapshot { subscription_id: subscription_id.clone(), documents }];
        events.extend(subscription.waiting.drain(..).map(|changes| SubscriptionEvent::Commit {
            subscription_id: subscription_id.clone(),
            changes,
        }));
        events
    }

    fn change(
        &mut self,
        message_id: String,
        subscription_id: String,
        change: Change,
        commit_id: Option<String>,
        commit_count: Option<u32>,
    ) -> Vec<SubscriptionEvent> {
        // A straggler of a subscription that was ended, or never made, is not buffered.
        if !self.subscriptions.contains_key(&subscription_id) {
            return Vec::new();
        }
        let complete = match (commit_id, commit_count) {
            (Some(commit_id), Some(count)) if count > 1 => {
                match self.add_to_commit(&subscription_id, commit_id, count, message_id, change) {
                    Ok(Some(complete)) => complete,
                    Ok(None) => return Vec::new(),
                    Err(refusal) => {
                        return self.latch_fault(format!("CultNet subscription '{subscription_id}': {refusal}."));
                    }
                }
            }
            _ => vec![change],
        };
        let subscription = self.subscriptions.get_mut(&subscription_id).expect("checked live above");
        if subscription.snapshotted {
            vec![SubscriptionEvent::Commit { subscription_id, changes: complete }]
        } else {
            subscription.waiting.push(complete);
            Vec::new()
        }
    }

    /// Adds one part; returns the whole commit once its last part arrives, a refusal text when a bound or a
    /// consistency check fails. The buffered total is derived from the announced counts of the incomplete commits.
    fn add_to_commit(
        &mut self,
        subscription_id: &str,
        commit_id: String,
        count: u32,
        message_id: String,
        change: Change,
    ) -> std::result::Result<Option<Vec<Change>>, String> {
        let held = (subscription_id.to_owned(), commit_id);
        match self.commits.get(&held) {
            None => {
                if self.commits.len() >= MAX_PENDING_COMMITS {
                    return Err(format!("more than {MAX_PENDING_COMMITS} commits are incomplete at once"));
                }
                let announced: u64 = self.commits.values().map(|commit| u64::from(commit.announced)).sum();
                if u64::from(count) + announced > MAX_BUFFERED_CHANGES {
                    return Err(format!(
                        "commit '{}' announces {count} changes; the incomplete commits may announce {MAX_BUFFERED_CHANGES} between them",
                        held.1
                    ));
                }
            }
            Some(pending) => {
                if pending.announced != count {
                    return Err(format!(
                        "commit '{}' announces {} and {count} changes",
                        held.1, pending.announced
                    ));
                }
                if pending.ids.contains(&message_id) {
                    return Err(format!("commit '{}' delivered message '{message_id}' twice", held.1));
                }
            }
        }
        let pending = self.commits.entry(held.clone()).or_insert_with(|| PendingCommit {
            announced: count,
            ids: HashSet::new(),
            changes: Vec::new(),
        });
        pending.ids.insert(message_id);
        pending.changes.push(change);
        if pending.changes.len() < count as usize {
            return Ok(None);
        }
        Ok(self.commits.remove(&held).map(|commit| commit.changes))
    }

    /// The one fault path: drop what was waiting, latch, say so once. A driver whose own bound is exceeded uses it
    /// too, so that the replica a consumer holds and its source never silently differ.
    pub fn latch_fault(&mut self, reason: String) -> Vec<SubscriptionEvent> {
        if self.fault.is_some() {
            return Vec::new();
        }
        self.commits.clear();
        for subscription in self.subscriptions.values_mut() {
            subscription.waiting.clear();
        }
        self.fault = Some(reason.clone());
        vec![SubscriptionEvent::Faulted { reason }]
    }
}
