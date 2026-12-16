import { isNullOrWhiteSpaceCSharp } from "./cultmesh-authority";
import type { DocumentPayload } from "@gamecult/cultcache-ts/document";
import Ajv2020, { type ValidateFunction } from "ajv/dist/2020.js";

import documentRecordSchema from "../contracts/cultnet/cultnet.document-record.schema.json";
import helloSchema from "../contracts/cultnet/cultnet.hello.schema.json";
import loginSchema from "../contracts/cultnet/cultnet.login.schema.json";
import registerSchema from "../contracts/cultnet/cultnet.register.schema.json";
import verifySchema from "../contracts/cultnet/cultnet.verify.schema.json";
import loginSuccessSchema from "../contracts/cultnet/cultnet.login-success.schema.json";
import errorSchema from "../contracts/cultnet/cultnet.error.schema.json";
import errorV1Schema from "../contracts/cultnet/interop/cultnet.error.v1.schema.json";
import { DEFAULT_IGNORABLE, LETTER_OR_NUMBER } from "./unicode-messageid-tables";
import writeAdmittedSchema from "../contracts/cultnet/interop/cultnet.write-admitted.schema.json";
import sampleChangeNameSchema from "../contracts/cultnet/cultnet.sample-change-name.schema.json";
import sampleChatSchema from "../contracts/cultnet/cultnet.sample-chat.schema.json";
import documentPutSchema from "../contracts/cultnet/cultnet.document-put.schema.json";
import documentDeleteSchema from "../contracts/cultnet/cultnet.document-delete.schema.json";
import rawDocumentRecordSchema from "../contracts/cultnet/cultnet.raw-document-record.schema.json";
import documentPutRawSchema from "../contracts/cultnet/cultnet.document-put-raw.schema.json";
import documentMutationContractSchema from "../contracts/cultnet/cultnet.document-mutation-contract.schema.json";
import transportProfileSchema from "../contracts/cultnet/cultnet.transport-profile.schema.json";
import snapshotRequestSchema from "../contracts/cultnet/cultnet.snapshot-request.schema.json";
import snapshotResponseSchema from "../contracts/cultnet/cultnet.snapshot-response.schema.json";
import snapshotResponseRawSchema from "../contracts/cultnet/cultnet.snapshot-response-raw.schema.json";
import databaseSubscribeSchema from "../contracts/cultnet/cultnet.database-subscribe.schema.json";
import databaseUnsubscribeSchema from "../contracts/cultnet/cultnet.database-unsubscribe.schema.json";
import databaseChangeRawSchema from "../contracts/cultnet/cultnet.database-change-raw.schema.json";
import schemaDescriptorSchema from "../contracts/cultnet/cultnet.schema-descriptor.schema.json";
import schemaCatalogRequestSchema from "../contracts/cultnet/cultnet.schema-catalog-request.schema.json";
import schemaCatalogResponseSchema from "../contracts/cultnet/cultnet.schema-catalog-response.schema.json";
import shardCatalogRequestSchema from "../contracts/cultnet/cultnet.shard-catalog-request.schema.json";
import shardCatalogResponseSchema from "../contracts/cultnet/cultnet.shard-catalog-response.schema.json";
import operationRequestSchema from "../contracts/cultnet/cultnet.operation-request.schema.json";
import operationResponseSchema from "../contracts/cultnet/cultnet.operation-response.schema.json";
import verseCatalogRequestSchema from "../contracts/cultnet/cultmesh.verse-catalog-request.schema.json";
import verseCatalogResponseSchema from "../contracts/cultnet/cultmesh.verse-catalog-response.schema.json";
import sessionOpenSchema from "../contracts/cultnet/cultmesh.session-open.schema.json";
import sessionAcceptedSchema from "../contracts/cultnet/cultmesh.session-accepted.schema.json";
import selectionSchema from "../contracts/cultnet/cultnet.selection.schema.json";
import rawDocumentHeaderSchema from "../contracts/cultnet/cultnet.raw-document-header.schema.json";
import snapshotRequestV1Schema from "../contracts/cultnet/cultnet.snapshot-request.v1.schema.json";
import snapshotResponseRawV1Schema from "../contracts/cultnet/cultnet.snapshot-response-raw.v1.schema.json";
import databaseSubscribeV1Schema from "../contracts/cultnet/cultnet.database-subscribe.v1.schema.json";
import ghostlightAgentStateSchema from "../contracts/cultnet/ghostlight.agent-state.schema.json";

import {
  encodeSelectionCarrierForWire,
  normalizeSelectionCarrierNulls,
  type CultNetSelectionCarrier,
} from "./selection-carriers";
import {
  validateSelectionShape,
  type CultNetEdge,
  type CultNetRawDocumentHeader,
  type CultNetSelection,
} from "./selection";

export type CultNetWireContract = "cultnet.schema.v0" | "gamecult.networking.v0";

export type CultNetSchemaVersion =
  | "cultnet.hello.v0"
  | "cultnet.login.v0"
  | "cultnet.register.v0"
  | "cultnet.verify.v0"
  | "cultnet.login_success.v0"
  | "cultnet.error.v0"
  | "cultnet.error.v1"
  | "cultnet.write_admitted.v0"
  | "cultnet.sample.change_name.v0"
  | "cultnet.sample.chat.v0"
  | "cultnet.document_put.v0"
  | "cultnet.document_delete.v0"
  | "cultnet.document_put_raw.v0"
  | "cultnet.snapshot_request.v0"
  | "cultnet.snapshot_response.v0"
  | "cultnet.snapshot_response_raw.v0"
  | "cultnet.database_subscribe.v0"
  | "cultnet.snapshot_request.v1"
  | "cultnet.snapshot_response_raw.v1"
  | "cultnet.database_subscribe.v1"
  | "cultnet.database_unsubscribe.v0"
  | "cultnet.database_change_raw.v0"
  | "cultnet.schema_catalog_request.v0"
  | "cultnet.schema_catalog_response.v0"
  | "cultnet.shard_catalog_request.v0"
  | "cultnet.shard_catalog_response.v0"
  | "cultnet.operation_request.v0"
  | "cultnet.operation_response.v0"
  | "cultmesh.verse_catalog_request.v0"
  | "cultmesh.verse_catalog_response.v0"
  | "cultmesh.session_open.v2"
  | "cultmesh.session_accepted.v2";

export type CultNetSchemaKind = "wire_message" | "document_payload" | "shared_contract";
export type CultNetRawPayloadEncoding = "messagepack";

export interface CultNetDocumentMutationContract {
  documentType: string;
  payloadSchemaVersion?: string;
  operations: string[];
  authority: "readOnly" | "localUser" | "coordinator" | "runtime" | "denied";
  intentDocumentTypes?: string[];
  receiptDocumentTypes?: string[];
  notes?: string[];
}

export interface CultNetTransportProfile {
  schemaVersion: "cultnet.transport_profile.v0";
  runtimeId: string;
  transports: CultNetTransportDescriptor[];
}

export interface CultNetTransportDescriptor {
  transportId: string;
  protocol: "tcp_framed" | "litenetlib" | "websocket" | "rudp" | "quic";
  host?: string;
  port?: number;
  path?: string;
  discoveryGroup?: string;
  wireContracts?: string[];
  reconnectPolicy?: {
    schemaVersion: "cultnet.reconnect_policy.v0";
    policyId: string;
    baseDelayMs: number;
    maxDelayMs: number;
    maxJitterMs: number;
    maxAttempts?: number;
  };
  channels: CultNetTransportChannel[];
}

export interface CultNetTransportChannel {
  channelId: string;
  delivery: "reliable" | "unreliable";
  ordering: "ordered" | "unordered" | "sequenced";
  maxPayloadBytes?: number;
  maxFragmentBytes?: number;
  maxPendingReliablePackets?: number;
}

export interface CultNetDocumentRecord<TPayload = unknown> {
  schemaId: string;
  recordKey: string;
  storedAt: string;
  payload: TPayload;
  sourceRuntimeId?: string;
  sourceAgentId?: string;
  sourceRole?: string;
  tags?: string[];
}

export interface CultNetHelloMessage {
  schemaVersion: "cultnet.hello.v0";
  runtimeId: string;
  runtimeKind: string;
  agentId?: string;
  role?: string;
  displayName?: string;
  supportedDocumentTypes?: string[];
  supportedMutationContracts?: CultNetDocumentMutationContract[];
  supportedMessageVersions?: string[];
  transportProfiles?: CultNetTransportProfile[];
  supportsSchemaCatalog?: boolean;
}

export interface CultNetLoginMessage {
  schemaVersion: "cultnet.login.v0";
  nonce: string;
  auth: string;
  password: string;
}

export interface CultNetRegisterMessage {
  schemaVersion: "cultnet.register.v0";
  nonce: string;
  email: string;
  password: string;
  name: string;
}

export interface CultNetVerifyMessage {
  schemaVersion: "cultnet.verify.v0";
  nonce: string;
  session: string;
}

export interface CultNetLoginSuccessMessage {
  schemaVersion: "cultnet.login_success.v0";
  nonce: string;
  session: string;
}

/** The closed refusal-code set of cultnet.error.v0 (contracts/cultnet/cultnet.error.schema.json). */
export const CULTNET_ERROR_CODES = [
  "selection_invalid",
  "cursor_stale",
  "cursor_invalid",
  "reference_outside_target",
  "variant_unsupported",
  "unowned_schema",
  "write_not_authorized",
  "unsupported_schema_version",
  "message_invalid",
] as const;

export type CultNetErrorCode = (typeof CULTNET_ERROR_CODES)[number];

/** The closed refusal-code set of cultnet.error.v1 (contracts/cultnet/interop/cultnet.error.v1.schema.json): v0's codes plus `limit_reached`. */
export const CULTNET_ERROR_V1_CODES = [...CULTNET_ERROR_CODES, "limit_reached"] as const;

export type CultNetErrorV1Code = (typeof CULTNET_ERROR_V1_CODES)[number];

/** A refusal that carries text only: `routingHint`, `code` and `details` are written as null, as the reference writes an absent member. */
export function cultNetTextError(error: string): CultNetErrorMessage {
  return { schemaVersion: "cultnet.error.v0", error, routingHint: null, code: null, details: null };
}

/**
 * The refusal for a peer write its server's authority did not grant (C# `CultNetErrorMessage.ForRemoteWriteRefused`):
 * code `write_not_authorized`, `details` naming the record in `recordKey`. A blank `reason` leaves the text bare.
 */
export function cultNetWriteNotAuthorizedError(recordKey: string, reason?: string | null): CultNetErrorMessage {
  return {
    schemaVersion: "cultnet.error.v0",
    error: typeof reason === "string" && !isNullOrWhiteSpaceCSharp(reason) ? `write_not_authorized: ${reason}` : "write_not_authorized",
    routingHint: null,
    code: "write_not_authorized",
    details: { field: "recordKey", value: recordKey, asOf: null, current: null },
  };
}

/**
 * The refusal for a request that lacks a required field or carries an ill-typed one (C# `CultNetErrorMessage.ForMessageInvalid`):
 * code `message_invalid`, `details.field` naming that request field.
 */
export function cultNetMessageInvalidError(field: string, reason: string): CultNetErrorMessage {
  return {
    schemaVersion: "cultnet.error.v0",
    error: `message_invalid: ${reason}`,
    routingHint: null,
    code: "message_invalid",
    details: { field, value: null, asOf: null, current: null },
  };
}

export interface CultNetErrorRoutingHint {
  shard: Record<string, unknown> | null;
  reason: string;
}

export interface CultNetErrorDetails {
  field: string | null;
  value: string | null;
  asOf: number | null;
  current: number | null;
}

/** Every key is written on the wire, null included (the C# map formatter never omits a key). */
export interface CultNetErrorMessage {
  schemaVersion: "cultnet.error.v0";
  error: string;
  routingHint: CultNetErrorRoutingHint | null;
  code: CultNetErrorCode | null;
  details: CultNetErrorDetails | null;
}

/**
 * cultnet.error.v0 plus the `messageId` of the request it answers (nil when no id could be read). Sent only to a
 * connection whose hello listed both receipt frames (contracts/cultnet/interop/write-receipt.md).
 */
export interface CultNetErrorV1Message extends Omit<CultNetErrorMessage, "schemaVersion" | "code"> {
  schemaVersion: "cultnet.error.v1";
  code: CultNetErrorV1Code | null;
  messageId: string | null;
}

/** The receipt for one admitted put or delete: every key written, the write's `messageId` echoed byte for byte. */
export interface CultNetWriteAdmittedMessage {
  schemaVersion: "cultnet.write_admitted.v0";
  messageId: string;
  operation: "put" | "delete";
  schemaId: string;
  recordKey: string;
}

/** The two frames a receipt-capable hello lists in `supportedMessageVersions`; a peer lists both or neither. */
export const CULTNET_WRITE_RECEIPT_MESSAGE_VERSIONS = ["cultnet.write_admitted.v0", "cultnet.error.v1"] as const;

/** True when a hello lists both receipt frames: the only thing that makes a connection receipt-capable. */
export function helloAdvertisesWriteReceipts(hello: Pick<CultNetHelloMessage, "supportedMessageVersions">): boolean {
  const listed = hello.supportedMessageVersions ?? [];
  return CULTNET_WRITE_RECEIPT_MESSAGE_VERSIONS.every((version) => listed.includes(version));
}

export interface CultNetSampleChangeNameMessage {
  schemaVersion: "cultnet.sample.change_name.v0";
  name: string;
}

export interface CultNetSampleChatMessage {
  schemaVersion: "cultnet.sample.chat.v0";
  text: string;
}

export interface CultNetDocumentPutMessage<TPayload = unknown> {
  schemaVersion: "cultnet.document_put.v0";
  messageId: string;
  document: CultNetDocumentRecord<TPayload>;
}

export interface CultNetDocumentDeleteMessage {
  schemaVersion: "cultnet.document_delete.v0";
  messageId: string;
  schemaId: string;
  recordKey: string;
}

export interface CultNetRawDocumentRecord {
  schemaId: string;
  schemaName?: string;
  schemaVersion?: string;
  schemaContentHash?: string;
  recordKey: string;
  storedAt: string;
  payloadEncoding: CultNetRawPayloadEncoding;
  payload: DocumentPayload;
  sourceRuntimeId?: string;
  sourceAgentId?: string;
  sourceRole?: string;
  tags?: string[];
}

export interface CultNetDocumentPutRawMessage {
  schemaVersion: "cultnet.document_put_raw.v0";
  messageId: string;
  document: CultNetRawDocumentRecord;
}

export interface CultNetSnapshotRequestMessage {
  schemaVersion: "cultnet.snapshot_request.v0";
  messageId: string;
  schemaIds?: string[];
  recordKeys?: string[];
  shardId?: string;
  shardEpoch?: number;
}

export interface CultNetSnapshotResponseMessage<TPayload = unknown> {
  schemaVersion: "cultnet.snapshot_response.v0";
  messageId: string;
  documents: CultNetDocumentRecord<TPayload>[];
}

export interface CultNetSnapshotResponseRawMessage {
  schemaVersion: "cultnet.snapshot_response_raw.v0";
  messageId: string;
  documents: CultNetRawDocumentRecord[];
}

export interface CultNetDatabaseSubscribeMessage {
  schemaVersion: "cultnet.database_subscribe.v0";
  messageId: string;
  subscriptionId: string;
  schemaIds?: string[];
  recordKeys?: string[];
  includeSnapshot: boolean;
  consumerRuntimeId?: string;
  bodyIds?: string[];
  supportedBodyTransports?: string[];
}

/** A document snapshot through a typed selection (docs/cultnet-selection-cut.md). */
export interface CultNetSnapshotRequestV1Message {
  schemaVersion: "cultnet.snapshot_request.v1";
  messageId: string;
  selection: CultNetSelection;
  shardId?: string;
  shardEpoch?: number;
}

/** A live subscription through a typed selection. */
export interface CultNetDatabaseSubscribeV1Message {
  schemaVersion: "cultnet.database_subscribe.v1";
  messageId: string;
  subscriptionId: string;
  selection: CultNetSelection;
  /** Default true. */
  includeSnapshot?: boolean;
  consumerRuntimeId?: string;
  bodyIds?: string[];
  supportedBodyTransports?: string[];
}

/** One selection page: exactly one of `headers` / `documents` is present, by projection. */
export interface CultNetSnapshotResponseRawV1Message {
  schemaVersion: "cultnet.snapshot_response_raw.v1";
  messageId: string;
  /** Rows on this page. */
  matched: number;
  /** The snapshot this page is exact as of. */
  asOf: number;
  /** Cursor for the next page, absent on the last page. */
  next?: string;
  headers?: CultNetRawDocumentHeader[];
  documents?: CultNetRawDocumentRecord[];
  edges?: CultNetEdge[];
  shardId?: string;
  shardEpoch?: number;
  shardLogSequence?: number;
}

export interface CultNetDatabaseUnsubscribeMessage {
  schemaVersion: "cultnet.database_unsubscribe.v0";
  messageId: string;
  subscriptionId: string;
}

export interface CultNetDatabaseChangeRawMessage {
  schemaVersion: "cultnet.database_change_raw.v0";
  messageId: string;
  subscriptionId: string;
  changeKind: "added" | "updated" | "removed";
  document?: CultNetRawDocumentRecord;
  recordKey?: string;
  schemaId?: string;
  /** Opaque, one subscription: changes sharing a commitId are the changes of one commit. */
  commitId?: string | null;
  /** How many changes the commit carries, at least two. The C# server sends null on a change outside a grouped commit. */
  commitCount?: number | null;
}

/** One member row of a document-payload schema: the row every store catalog writes for a member. */
export interface CultNetSchemaMember {
  slot: number;
  name: string;
  type: string;
  isReference: boolean;
  isMany: boolean;
  targetSchemaName?: string;
  isName: boolean;
  indexAlias?: string;
}

export interface CultNetSchemaDescriptor {
  schemaId: string;
  kind: CultNetSchemaKind;
  schemaVersion?: string;
  documentType?: string;
  title?: string;
  wireContracts: CultNetWireContract[];
  contentHash: string;
  schemaJson?: string;
  /** Present only on a response to a request that set includeMembers. */
  members?: CultNetSchemaMember[];
}

export interface CultNetSchemaCatalogRequestMessage {
  schemaVersion: "cultnet.schema_catalog_request.v0";
  messageId: string;
  includeSchemaJson?: boolean;
  /** Ask each document-payload descriptor to carry its member rows. */
  includeMembers?: boolean;
  schemaIds?: string[];
  kinds?: CultNetSchemaKind[];
}

export interface CultNetSchemaCatalogResponseMessage {
  schemaVersion: "cultnet.schema_catalog_response.v0";
  messageId: string;
  schemas: CultNetSchemaDescriptor[];
}

export interface CultNetShardDescriptor {
  shardId: string;
  ownerRuntimeId: string;
  epoch: number;
  isPrimary?: boolean;
  schemaIds?: string[];
  keyPrefix?: string;
  primaryEndpoints?: string[];
  replicaEndpoints?: string[];
  readReplicaEndpoints?: string[];
  region?: string;
  authorityLeaseId?: string;
}

export interface CultNetShardCatalogRequestMessage {
  schemaVersion: "cultnet.shard_catalog_request.v0";
  messageId: string;
  schemaIds?: string[];
  recordKeys?: string[];
}

export interface CultNetShardCatalogResponseMessage {
  schemaVersion: "cultnet.shard_catalog_response.v0";
  messageId: string;
  shards: CultNetShardDescriptor[];
}

export interface CultNetOperationRequestMessage {
  schemaVersion: "cultnet.operation_request.v0";
  messageId: string;
  serviceId: string;
  operation: string;
  payloadSchema: string;
  payloadEncoding?: "messagepack-base64";
  payload: string;
  sourceRuntimeId?: string;
  targetRuntimeId?: string;
}

export interface CultNetOperationResponseMessage {
  schemaVersion: "cultnet.operation_response.v0";
  messageId: string;
  serviceId: string;
  operation: string;
  status: string;
  payloadSchema: string;
  payloadEncoding?: "messagepack-base64";
  payload: string;
  diagnostics?: string[];
  sourceRuntimeId?: string;
}

export interface CultMeshVerseCompatibilityMessage {
  transportVersion: string;
  rulesHash: string;
  compatibleVerseIds: string[];
  requiredPluginIds: string[];
  optionalPluginIds: string[];
}

export interface CultMeshVerseDescriptorMessage {
  verseId: string;
  displayName: string;
  authorityModel: string;
  compatibility: CultMeshVerseCompatibilityMessage;
  discoveryEndpoints: string[];
  authorityRuntimeIds: string[];
  authorityRoutes?: CultMeshAuthorityRouteMessage[];
  parentVerseId?: string;
  description?: string;
}

export interface CultMeshAuthorityRouteMessage {
  authorityRuntimeId: string;
  endpoint: string;
  protocolIds: string[];
  priority: number;
  generation: string;
  certificate?: CultMeshRouteCertificateMessage;
}

export interface CultMeshRouteCertificateMessage {
  providerKeyId: string;
  providerPublicKeyX: string;
  providerPublicKeyY: string;
  odinKeyId: string;
  issuedAtUnixMilliseconds: number;
  expiresAtUnixMilliseconds: number;
  signature: string;
}

export interface CultMeshSessionOpenMessage {
  schemaVersion: "cultmesh.session_open.v2";
  messageId: string;
  sourceRuntimeId: string;
  verseId: string;
  authorityRuntimeId: string;
  protocolId: string;
  routeGeneration: string;
  clientNonce: string;
}

export interface CultMeshSessionAcceptedMessage {
  schemaVersion: "cultmesh.session_accepted.v2";
  messageId: string;
  accepted: boolean;
  verseId: string;
  authorityRuntimeId: string;
  protocolId: string;
  routeGeneration: string;
  clientNonce: string;
  providerKeyId: string;
  providerSignature: string;
  error?: string;
}

export interface CultMeshVerseCatalogRequestMessage {
  schemaVersion: "cultmesh.verse_catalog_request.v0";
  messageId: string;
  verseIds?: string[];
  transportVersion?: string;
}

export interface CultMeshVerseCatalogResponseMessage {
  schemaVersion: "cultmesh.verse_catalog_response.v0";
  messageId: string;
  verses: CultMeshVerseDescriptorMessage[];
}

export interface GhostlightPressure {
  pressure_id: string;
  label: string;
  intensity: number;
}

export interface GhostlightWorldTime {
  label: string;
  [key: string]: unknown;
}

export interface GhostlightWorldState {
  world_id: string;
  setting: string;
  time: GhostlightWorldTime;
  canon_context: string[];
  ambient_pressures?: GhostlightPressure[];
}

export interface GhostlightIdentity {
  name: string;
  roles: string[];
  origin: string;
  public_description: string;
  private_notes?: string[];
}

export interface GhostlightStateVariable {
  mean: number;
  plasticity: number;
  current_activation: number;
  evidence?: string[];
}

export type GhostlightVariableMap = Record<string, GhostlightStateVariable>;

export interface GhostlightInferredStateVariable {
  observed_activation: number;
  attributed_disposition: number;
  confidence: number;
  evidence?: string[];
}

export type GhostlightInferredVariableMap = Record<string, GhostlightInferredStateVariable>;

export interface GhostlightValueCommitment {
  value_id: string;
  label: string;
  priority: number;
  unforgivable_if_betrayed: boolean;
}

export type GhostlightGoalScope = "immediate" | "scene" | "case" | "arc" | "life";
export type GhostlightGoalStatus = "active" | "blocked" | "dormant" | "resolved" | "abandoned";

export interface GhostlightGoal {
  goal_id: string;
  description: string;
  scope: GhostlightGoalScope;
  priority: number;
  emotional_stake: string;
  blockers?: string[];
  status: GhostlightGoalStatus;
}

export interface GhostlightMemory {
  memory_id: string;
  summary: string;
  salience: number;
  confidence: number;
  linked_event_ids?: string[];
  linked_relationship_id?: string;
}

export interface GhostlightMemoryBundle {
  episodic: GhostlightMemory[];
  semantic: GhostlightMemory[];
  relationship_summaries: GhostlightMemory[];
}

export interface GhostlightCanonicalState {
  underlying_organization: GhostlightVariableMap;
  stable_dispositions: GhostlightVariableMap;
  behavioral_dimensions: GhostlightVariableMap;
  presentation_strategy: GhostlightVariableMap;
  voice_style: GhostlightVariableMap;
  situational_state: GhostlightVariableMap;
  values: GhostlightValueCommitment[];
}

export type GhostlightBeliefClaimType =
  | "fact"
  | "identity_inference"
  | "motive_inference"
  | "prediction"
  | "norm"
  | "value_read"
  | "relationship_read";

export type GhostlightBeliefVisibility = "private" | "shared" | "public" | "rumor";

export interface GhostlightBelief {
  belief_id: string;
  claim: string;
  confidence: number;
  subject_id?: string;
  claim_type?: GhostlightBeliefClaimType;
  evidence_event_ids?: string[];
  visibility?: GhostlightBeliefVisibility;
  emotional_charge?: number;
}

export type GhostlightPerceivedDistortion =
  | "hostile_attribution"
  | "false_reassurance"
  | "overread_warmth"
  | "underread_threat"
  | "false_mask_detection"
  | "missed_mask_detection"
  | "status_injury"
  | "threat_amplification"
  | "institutional_suspicion_transfer"
  | "care_underread"
  | "mask_overfocus";

export interface GhostlightPerceivedStateOverlay {
  observer_agent_id: string;
  target_agent_id: string;
  perceived_dimensions: GhostlightInferredVariableMap;
  beliefs: GhostlightBelief[];
  distortions: GhostlightPerceivedDistortion[];
}

export interface GhostlightAgent {
  agent_id: string;
  identity: GhostlightIdentity;
  canonical_state: GhostlightCanonicalState;
  goals: GhostlightGoal[];
  memories: GhostlightMemoryBundle;
  perceived_state_overlays: GhostlightPerceivedStateOverlay[];
}

export interface GhostlightRelationship {
  relationship_id: string;
  source_id: string;
  target_id: string;
  stance: GhostlightVariableMap;
  summary: string;
  unresolved_incident_ids?: string[];
}

export type GhostlightEventKind =
  | "dialogue"
  | "action"
  | "memory"
  | "relationship_shift"
  | "scene_outcome"
  | "author_note";

export interface GhostlightEventExchangeTurn {
  speaker_id: string;
  utterance_summary: string;
  dialogue_function: string;
  observable_cues?: string[];
}

export interface GhostlightEventPrivateInterpretation {
  agent_id: string;
  interpretation: string;
  attributed_motive?: string;
  appraisal_tags?: string[];
  confidence: number;
}

export interface GhostlightStateDelta {
  path: string;
  delta: number;
}

export interface GhostlightEventEffect {
  agent_id: string;
  summary: string;
  state_deltas?: GhostlightStateDelta[];
  new_belief_ids?: string[];
  memory_update_ids?: string[];
}

export interface GhostlightEvent {
  event_id: string;
  kind: GhostlightEventKind;
  summary: string;
  participants: string[];
  pressure_tags: string[];
  observed_exchange?: GhostlightEventExchangeTurn[];
  private_interpretations?: GhostlightEventPrivateInterpretation[];
  event_effects?: GhostlightEventEffect[];
}

export interface GhostlightDialogueContextPack {
  speaker_agent_id: string;
  listener_ids: string[];
  speaker_local_truth: string[];
  speaker_beliefs: string[];
  active_memories: string[];
  active_goals: string[];
  presentation_constraints: string[];
}

export interface GhostlightScene {
  scene_id: string;
  location: string;
  participants: string[];
  public_stakes: string[];
  hidden_stakes: string[];
  dialogue_context_packs: GhostlightDialogueContextPack[];
}

export interface GhostlightAgentStateDocument {
  schema_version: "ghostlight.agent_state.v0";
  world: GhostlightWorldState;
  agents: GhostlightAgent[];
  relationships: GhostlightRelationship[];
  events: GhostlightEvent[];
  scenes: GhostlightScene[];
}

export type CultNetMessage =
  | CultNetHelloMessage
  | CultNetErrorV1Message
  | CultNetWriteAdmittedMessage
  | CultNetLoginMessage
  | CultNetRegisterMessage
  | CultNetVerifyMessage
  | CultNetLoginSuccessMessage
  | CultNetErrorMessage
  | CultNetSampleChangeNameMessage
  | CultNetSampleChatMessage
  | CultNetDocumentPutMessage
  | CultNetDocumentDeleteMessage
  | CultNetDocumentPutRawMessage
  | CultNetSnapshotRequestMessage
  | CultNetSnapshotResponseMessage
  | CultNetSnapshotResponseRawMessage
  | CultNetDatabaseSubscribeMessage
  | CultNetSnapshotRequestV1Message
  | CultNetSnapshotResponseRawV1Message
  | CultNetDatabaseSubscribeV1Message
  | CultNetDatabaseUnsubscribeMessage
  | CultNetDatabaseChangeRawMessage
  | CultNetSchemaCatalogRequestMessage
  | CultNetSchemaCatalogResponseMessage
  | CultNetShardCatalogRequestMessage
  | CultNetShardCatalogResponseMessage
  | CultNetOperationRequestMessage
  | CultNetOperationResponseMessage
  | CultMeshVerseCatalogRequestMessage
  | CultMeshVerseCatalogResponseMessage
  | CultMeshSessionOpenMessage
  | CultMeshSessionAcceptedMessage;

const ajv = new Ajv2020({
  allErrors: true,
  strict: false,
});

const CULTNET_MESSAGE_SCHEMAS = [
  helloSchema,
  loginSchema,
  registerSchema,
  verifySchema,
  loginSuccessSchema,
  errorSchema,
  errorV1Schema,
  writeAdmittedSchema,
  sampleChangeNameSchema,
  sampleChatSchema,
  documentPutSchema,
  documentDeleteSchema,
  documentPutRawSchema,
  snapshotRequestSchema,
  snapshotResponseSchema,
  snapshotResponseRawSchema,
  databaseSubscribeSchema,
  snapshotRequestV1Schema,
  snapshotResponseRawV1Schema,
  databaseSubscribeV1Schema,
  databaseUnsubscribeSchema,
  databaseChangeRawSchema,
  schemaCatalogRequestSchema,
  schemaCatalogResponseSchema,
  shardCatalogRequestSchema,
  shardCatalogResponseSchema,
  operationRequestSchema,
  operationResponseSchema,
  verseCatalogRequestSchema,
  verseCatalogResponseSchema,
  sessionOpenSchema,
  sessionAcceptedSchema,
] as const;

const cultNetValidators = new Map<CultNetSchemaVersion, ValidateFunction>();
for (const schema of [
  documentRecordSchema,
  rawDocumentRecordSchema,
  rawDocumentHeaderSchema,
  selectionSchema,
  documentMutationContractSchema,
  transportProfileSchema,
  schemaDescriptorSchema,
  ...CULTNET_MESSAGE_SCHEMAS,
]) {
  ajv.addSchema(schema);
}

for (const schema of CULTNET_MESSAGE_SCHEMAS) {
  const schemaVersion = schema.properties.schemaVersion.const as CultNetSchemaVersion;
  cultNetValidators.set(schemaVersion, ajv.compile(schema));
}

const ghostlightAgentStateValidator = ajv.compile(ghostlightAgentStateSchema);

export function parseCultNetMessage(input: unknown, wireContract: CultNetWireContract = "cultnet.schema.v0"): CultNetMessage {
  if (wireContract === "gamecult.networking.v0") {
    return parseGameCultNetworkingMessage(input);
  }

  if (!input || typeof input !== "object") {
    throw new Error("CultNet message must be an object.");
  }

  const schemaVersion = (input as { schemaVersion?: string }).schemaVersion as CultNetSchemaVersion | undefined;
  if (!schemaVersion) {
    throw new Error("CultNet message is missing schemaVersion.");
  }

  normalizeCultNetOptionalNulls(input as Record<string, unknown>, schemaVersion);

  const validator = cultNetValidators.get(schemaVersion);
  if (!validator) {
    throw new Error(`Unsupported CultNet schemaVersion "${schemaVersion}".`);
  }

  if (schemaVersion === "cultnet.document_put_raw.v0") {
    validateDocumentPutRawMessage(input);
    return input as CultNetDocumentPutRawMessage;
  }

  if (schemaVersion === "cultnet.snapshot_response_raw.v0") {
    validateSnapshotResponseRawMessage(input);
    return input as CultNetSnapshotResponseRawMessage;
  }

  if (schemaVersion === "cultnet.snapshot_response_raw.v1") {
    validateSnapshotResponseRawV1Message(input);
    return input as CultNetSnapshotResponseRawV1Message;
  }

  if (schemaVersion === "cultnet.snapshot_request.v1" || schemaVersion === "cultnet.database_subscribe.v1") {
    // The door first, so an empty or blank schemas/keys entry is a typed refusal naming its field
    // rather than a generic schema-validation failure.
    const selection = (input as { selection?: unknown }).selection;
    if (selection && typeof selection === "object") {
      validateSelectionShape(selection as CultNetSelection);
    }
  }

  if (schemaVersion === "cultnet.database_change_raw.v0") {
    validateDatabaseChangeRawMessage(input);
    return input as CultNetDatabaseChangeRawMessage;
  }

  if (schemaVersion === "cultnet.write_admitted.v0" && !isValidAdmittedMessageId((input as { messageId?: unknown }).messageId)) {
    throw new Error("Validation failed for cultnet.write_admitted.v0: /messageId: must contain a letter or number and no Default_Ignorable code point");
  }

  if (!validator(input)) {
    const keys = Object.keys(input as Record<string, unknown>).join(",");
    throw new Error(`${renderValidationErrors(schemaVersion, validator)}; keys=${keys}`);
  }

  return input as CultNetMessage;
}

export function encodeCultNetMessageForWire(
  message: CultNetMessage,
  wireContract: CultNetWireContract = "cultnet.schema.v0",
): unknown {
  if (wireContract === "gamecult.networking.v0") {
    return encodeGameCultNetworkingMessage(message);
  }

  switch (message.schemaVersion) {
    case "cultnet.snapshot_request.v1":
    case "cultnet.database_subscribe.v1":
    case "cultnet.snapshot_response_raw.v1":
      return encodeSelectionCarrierForWire(message as CultNetSelectionCarrier);
    default:
      return message;
  }
}

export function validateGhostlightAgentState(input: unknown): GhostlightAgentStateDocument {
  if (!ghostlightAgentStateValidator(input)) {
    throw new Error(renderValidationErrors("ghostlight.agent_state.v0", ghostlightAgentStateValidator));
  }

  return input as unknown as GhostlightAgentStateDocument;
}

function renderValidationErrors(schemaVersion: string, validator: ValidateFunction): string {
  const details = validator.errors?.map((error) => {
    const location = error.instancePath.length > 0 ? error.instancePath : "/";
    return `${location}: ${error.message}`;
  }) ?? ["unknown validation failure"];
  return `Validation failed for ${schemaVersion}: ${details.join("; ")}`;
}

function parseGameCultNetworkingMessage(input: unknown): CultNetMessage {
  if (!Array.isArray(input) || input.length !== 2) {
    throw new Error("gamecult.networking.v0 messages must be a 2-element union array.");
  }

  const [unionTag, payload] = input;
  if (!Number.isInteger(unionTag)) {
    throw new Error("gamecult.networking.v0 message tag must be an integer.");
  }
  if (!Array.isArray(payload)) {
    throw new Error("gamecult.networking.v0 message payload must be an array.");
  }

  switch (unionTag) {
    case 0:
      return {
        schemaVersion: "cultnet.login.v0",
        nonce: requireLegacyBytes(payload[0], "LoginMessage.Nonce"),
        auth: requireLegacyBytes(payload[1], "LoginMessage.Auth"),
        password: requireLegacyBytes(payload[2], "LoginMessage.Password"),
      };
    case 1:
      return {
        schemaVersion: "cultnet.register.v0",
        nonce: requireLegacyBytes(payload[0], "RegisterMessage.Nonce"),
        email: requireLegacyBytes(payload[1], "RegisterMessage.Email"),
        password: requireLegacyBytes(payload[2], "RegisterMessage.Password"),
        name: requireLegacyBytes(payload[3], "RegisterMessage.Name"),
      };
    case 2:
      return {
        schemaVersion: "cultnet.verify.v0",
        nonce: requireLegacyBytes(payload[0], "VerifyMessage.Nonce"),
        session: requireLegacyBytes(payload[1], "VerifyMessage.Session"),
      };
    case 3:
      return {
        schemaVersion: "cultnet.login_success.v0",
        nonce: requireLegacyBytes(payload[0], "LoginSuccessMessage.Nonce"),
        session: requireLegacyBytes(payload[1], "LoginSuccessMessage.Session"),
      };
    case 4:
      // The legacy union ErrorMessage carries only Error; the R-N fields exist on cultnet.schema.v0 alone.
      return cultNetTextError(requireLegacyString(payload[0], "ErrorMessage.Error"));
    case 5:
      return {
        schemaVersion: "cultnet.sample.change_name.v0",
        name: requireLegacyString(payload[0], "ChangeNameMessage.Name"),
      };
    case 6:
      return {
        schemaVersion: "cultnet.sample.chat.v0",
        text: requireLegacyString(payload[0], "ChatMessage.Text"),
      };
    case 7:
      return {
        schemaVersion: "cultnet.schema_catalog_request.v0",
        messageId: requireLegacyString(payload[0], "SchemaCatalogRequestMessage.MessageId"),
        includeSchemaJson: requireLegacyBoolean(payload[1], "SchemaCatalogRequestMessage.IncludeSchemaJson"),
        schemaIds: requireLegacyOptionalStringArray(payload[2], "SchemaCatalogRequestMessage.SchemaIds"),
        kinds: requireLegacyOptionalSchemaKindArray(payload[3], "SchemaCatalogRequestMessage.Kinds"),
      };
    case 8:
      return {
        schemaVersion: "cultnet.schema_catalog_response.v0",
        messageId: requireLegacyString(payload[0], "SchemaCatalogResponseMessage.MessageId"),
        schemas: requireLegacySchemaDescriptorArray(payload[1], "SchemaCatalogResponseMessage.Schemas"),
      };
    default:
      throw new Error(`Unsupported gamecult.networking.v0 union tag "${unionTag}".`);
  }
}

function encodeGameCultNetworkingMessage(message: CultNetMessage): [number, unknown[]] {
  switch (message.schemaVersion) {
    case "cultnet.login.v0":
      return [0, [
        decodeBase64Url(message.nonce, "LoginMessage.Nonce"),
        decodeBase64Url(message.auth, "LoginMessage.Auth"),
        decodeBase64Url(message.password, "LoginMessage.Password"),
      ]];
    case "cultnet.register.v0":
      return [1, [
        decodeBase64Url(message.nonce, "RegisterMessage.Nonce"),
        decodeBase64Url(message.email, "RegisterMessage.Email"),
        decodeBase64Url(message.password, "RegisterMessage.Password"),
        decodeBase64Url(message.name, "RegisterMessage.Name"),
      ]];
    case "cultnet.verify.v0":
      return [2, [
        decodeBase64Url(message.nonce, "VerifyMessage.Nonce"),
        decodeBase64Url(message.session, "VerifyMessage.Session"),
      ]];
    case "cultnet.login_success.v0":
      return [3, [
        decodeBase64Url(message.nonce, "LoginSuccessMessage.Nonce"),
        decodeBase64Url(message.session, "LoginSuccessMessage.Session"),
      ]];
    case "cultnet.error.v0":
      // The gamecult.networking.v0 union's ErrorMessage carries only the text.
      return [4, [message.error]];
    case "cultnet.sample.change_name.v0":
      return [5, [message.name]];
    case "cultnet.sample.chat.v0":
      return [6, [message.text]];
    case "cultnet.schema_catalog_request.v0":
      if (message.includeMembers) {
        // The legacy union's request has no such field: refuse the ask rather than send the request without it.
        throw new Error("includeMembers is not part of gamecult.networking.v0; send cultnet.schema.v0.");
      }
      return [7, [
        message.messageId,
        message.includeSchemaJson ?? false,
        message.schemaIds ?? null,
        message.kinds ?? null,
      ]];
    case "cultnet.schema_catalog_response.v0":
      return [8, [
        message.messageId,
        message.schemas.map((schema) => encodeLegacySchemaDescriptor(schema)),
      ]];
    case "cultnet.document_put_raw.v0":
    case "cultnet.snapshot_response_raw.v0":
      throw new Error(
        `Message "${message.schemaVersion}" is not defined in the gamecult.networking.v0 contract.`,
      );
    default:
      throw new Error(
        `Message "${message.schemaVersion}" is not defined in the gamecult.networking.v0 contract.`,
      );
  }
}

function requireLegacyBytes(input: unknown, fieldName: string): string {
  if (!(input instanceof Uint8Array)) {
    throw new Error(`${fieldName} must be binary data in gamecult.networking.v0.`);
  }

  return encodeBase64Url(input);
}

function requireLegacyString(input: unknown, fieldName: string): string {
  if (typeof input !== "string") {
    throw new Error(`${fieldName} must be a string in gamecult.networking.v0.`);
  }

  return input;
}

function requireLegacyBoolean(input: unknown, fieldName: string): boolean {
  if (typeof input !== "boolean") {
    throw new Error(`${fieldName} must be a boolean in gamecult.networking.v0.`);
  }

  return input;
}

function requireLegacyOptionalStringArray(input: unknown, fieldName: string): string[] | undefined {
  if (input === null || typeof input === "undefined") {
    return undefined;
  }

  if (!Array.isArray(input) || input.some((item) => typeof item !== "string")) {
    throw new Error(`${fieldName} must be an array of strings in gamecult.networking.v0.`);
  }

  return input;
}

function requireLegacyOptionalSchemaKindArray(input: unknown, fieldName: string): CultNetSchemaKind[] | undefined {
  const values = requireLegacyOptionalStringArray(input, fieldName);

  if (!values) {
    return undefined;
  }

  for (const value of values) {
    if (value !== "wire_message" && value !== "document_payload" && value !== "shared_contract") {
      throw new Error(`${fieldName} has unsupported schema kind "${value}".`);
    }
  }

  return values as CultNetSchemaKind[];
}

function requireLegacySchemaDescriptorArray(input: unknown, fieldName: string): CultNetSchemaDescriptor[] {
  if (!Array.isArray(input)) {
    throw new Error(`${fieldName} must be an array in gamecult.networking.v0.`);
  }

  return input.map((value, index) => requireLegacySchemaDescriptor(value, `${fieldName}[${index}]`));
}

function requireLegacySchemaDescriptor(input: unknown, fieldName: string): CultNetSchemaDescriptor {
  if (!input || typeof input !== "object") {
    throw new Error(`${fieldName} must be an object in gamecult.networking.v0.`);
  }

  const candidate = input as Record<string, unknown>;
  const schemaId = requireLegacyString(candidate.schemaId, `${fieldName}.SchemaId`);
  const kind = requireLegacyString(candidate.kind, `${fieldName}.Kind`);
  const wireContracts = requireLegacyOptionalStringArray(candidate.wireContracts, `${fieldName}.WireContracts`) ?? [];
  const contentHash = requireLegacyString(candidate.contentHash, `${fieldName}.ContentHash`);
  const schemaVersion = requireLegacyOptionalString(candidate.schemaVersion, `${fieldName}.SchemaVersion`);
  const documentType = requireLegacyOptionalString(candidate.documentType, `${fieldName}.DocumentType`);
  const title = requireLegacyOptionalString(candidate.title, `${fieldName}.Title`);
  const schemaJson = requireLegacyOptionalString(candidate.schemaJson, `${fieldName}.SchemaJson`);

  if (kind !== "wire_message" && kind !== "document_payload" && kind !== "shared_contract") {
    throw new Error(`${fieldName}.Kind has unsupported schema kind "${kind}".`);
  }

  const normalizedWireContracts = wireContracts.map((value) => {
    if (value !== "cultnet.schema.v0" && value !== "gamecult.networking.v0") {
      throw new Error(`${fieldName}.WireContracts contains unsupported wire contract "${value}".`);
    }

    return value;
  });

  return {
    schemaId,
    kind,
    schemaVersion,
    documentType,
    title,
    wireContracts: normalizedWireContracts as CultNetWireContract[],
    contentHash,
    schemaJson,
  };
}

function requireLegacyOptionalString(input: unknown, fieldName: string): string | undefined {
  if (input === null || typeof input === "undefined") {
    return undefined;
  }

  return requireLegacyString(input, fieldName);
}

function encodeLegacySchemaDescriptor(schema: CultNetSchemaDescriptor): Record<string, unknown> {
  return {
    schemaId: schema.schemaId,
    kind: schema.kind,
    schemaVersion: schema.schemaVersion ?? null,
    documentType: schema.documentType ?? null,
    title: schema.title ?? null,
    wireContracts: schema.wireContracts,
    contentHash: schema.contentHash,
    schemaJson: schema.schemaJson ?? null,
  };
}

function encodeBase64Url(input: Uint8Array): string {
  let binary = "";
  for (let offset = 0; offset < input.length; offset += 0x8000) {
    binary += String.fromCharCode(...input.subarray(offset, offset + 0x8000));
  }
  return btoa(binary)
    .replace(/\+/g, "-")
    .replace(/\//g, "_")
    .replace(/=+$/u, "");
}

function decodeBase64Url(input: string, fieldName: string): Uint8Array {
  if (!input || input.trim().length === 0) {
    throw new Error(`${fieldName} must be a non-empty base64url string.`);
  }

  const normalized = input
    .replace(/-/g, "+")
    .replace(/_/g, "/");
  const remainder = normalized.length % 4;
  const padded = remainder === 0
    ? normalized
    : normalized + "=".repeat(4 - remainder);

  let binary: string;
  try {
    binary = atob(padded);
  } catch (error) {
    throw new Error(`${fieldName} must be valid base64url data.`, { cause: error });
  }
  return Uint8Array.from(binary, character => character.charCodeAt(0));
}

function validateDocumentPutRawMessage(input: unknown): asserts input is CultNetDocumentPutRawMessage {
  const candidate = validateBinaryMessageRoot(input, "cultnet.document_put_raw.v0");
  if (!("document" in candidate)) {
    throw new Error("Validation failed for cultnet.document_put_raw.v0: /document: is required");
  }

  // A peer's put is judged for its stamp by the server and the node (isStoredAtStamp), which answer message_invalid naming
  // `document` after the write authority has spoken; the parser must let such a put through to them.
  validateRawDocumentRecord(candidate.document, "/document", { judgesStoredAt: false });
}

function validateSnapshotResponseRawMessage(
  input: unknown,
): asserts input is CultNetSnapshotResponseRawMessage {
  const candidate = validateBinaryMessageRoot(input, "cultnet.snapshot_response_raw.v0");
  if (!("documents" in candidate) || !Array.isArray(candidate.documents)) {
    throw new Error("Validation failed for cultnet.snapshot_response_raw.v0: /documents: must be an array");
  }

  candidate.documents.forEach((document, index) => {
    validateRawDocumentRecord(document, `/documents/${index}`);
  });
}

function validateSnapshotResponseRawV1Message(
  input: unknown,
): asserts input is CultNetSnapshotResponseRawV1Message {
  const candidate = validateBinaryMessageRoot(input, "cultnet.snapshot_response_raw.v1");
  const fail = (path: string, problem: string): never => {
    throw new Error(`Validation failed for cultnet.snapshot_response_raw.v1: ${path}: ${problem}`);
  };
  for (const counter of ["matched", "asOf"] as const) {
    const value = candidate[counter];
    if (typeof value !== "number" || !Number.isSafeInteger(value) || value < 0) {
      fail(`/${counter}`, "must be a non-negative integer");
    }
  }
  if (typeof candidate.next !== "undefined" && typeof candidate.next !== "string") {
    fail("/next", "must be a string");
  }
  const hasHeaders = typeof candidate.headers !== "undefined";
  const hasDocuments = typeof candidate.documents !== "undefined";
  if (hasHeaders === hasDocuments) {
    fail("/", "exactly one of headers and documents must be present");
  }
  if (hasHeaders) {
    if (!Array.isArray(candidate.headers)) fail("/headers", "must be an array");
    (candidate.headers as unknown[]).forEach((header, index) => validateRawDocumentHeader(header, `/headers/${index}`));
  } else {
    if (!Array.isArray(candidate.documents)) fail("/documents", "must be an array");
    (candidate.documents as unknown[]).forEach((document, index) => validateRawDocumentRecord(document, `/documents/${index}`));
  }
  if (typeof candidate.edges !== "undefined") {
    if (!Array.isArray(candidate.edges)) fail("/edges", "must be an array");
    (candidate.edges as unknown[]).forEach((edge, index) => validateEdge(edge, `/edges/${index}`));
  }
  requireOptionalNonEmptyString(candidate.shardId, "/shardId");
  for (const counter of ["shardEpoch", "shardLogSequence"] as const) {
    const value = candidate[counter];
    if (typeof value !== "undefined" && (typeof value !== "number" || !Number.isSafeInteger(value))) {
      fail(`/${counter}`, "must be an integer");
    }
  }
}

function validateRawDocumentHeader(input: unknown, instancePath: string): void {
  if (!input || typeof input !== "object") {
    throw new Error(`Validation failed for raw CultNet document header: ${instancePath}: must be an object`);
  }
  const candidate = input as Record<string, unknown>;
  requireNonEmptyString(candidate.schemaId, `${instancePath}/schemaId`);
  requireOptionalNonEmptyString(candidate.schemaName, `${instancePath}/schemaName`);
  requireOptionalNonEmptyString(candidate.schemaVersion, `${instancePath}/schemaVersion`);
  requireOptionalNonEmptyString(candidate.schemaContentHash, `${instancePath}/schemaContentHash`);
  requireNonEmptyString(candidate.recordKey, `${instancePath}/recordKey`);
  requireNonEmptyString(candidate.storedAt, `${instancePath}/storedAt`);
  requireOptionalNonEmptyString(candidate.sourceRuntimeId, `${instancePath}/sourceRuntimeId`);
  requireOptionalNonEmptyString(candidate.sourceAgentId, `${instancePath}/sourceAgentId`);
  requireOptionalNonEmptyString(candidate.sourceRole, `${instancePath}/sourceRole`);
  requireOptionalStringArray(candidate.tags, `${instancePath}/tags`);
}

function validateEdge(input: unknown, instancePath: string): void {
  const fail = (path: string, problem: string): never => {
    throw new Error(`Validation failed for cultnet.snapshot_response_raw.v1: ${path}: ${problem}`);
  };
  if (!input || typeof input !== "object") {
    fail(instancePath, "must be an object");
  }
  const candidate = input as Record<string, unknown>;
  for (const end of ["from", "to"] as const) {
    const ref = candidate[end] as Record<string, unknown> | undefined;
    if (!ref || typeof ref !== "object") {
      fail(`${instancePath}/${end}`, "must be an object");
    }
    requireNonEmptyString(ref!.schemaId, `${instancePath}/${end}/schemaId`);
    requireNonEmptyString(ref!.recordKey, `${instancePath}/${end}/recordKey`);
  }
  requireNonEmptyString(candidate.role, `${instancePath}/role`);
  if (typeof candidate.payloadEncoding !== "undefined" && candidate.payloadEncoding !== "messagepack") {
    fail(`${instancePath}/payloadEncoding`, "must equal messagepack");
  }
  if (typeof candidate.payload !== "undefined" && !(candidate.payload instanceof Uint8Array)) {
    fail(`${instancePath}/payload`, "must be a Uint8Array");
  }
}

function validateDatabaseChangeRawMessage(
  input: unknown,
): asserts input is CultNetDatabaseChangeRawMessage {
  const candidate = validateBinaryMessageRoot(input, "cultnet.database_change_raw.v0");
  requireNonEmptyString(candidate.subscriptionId, "/subscriptionId");
  if (candidate.changeKind !== "added" &&
      candidate.changeKind !== "updated" &&
      candidate.changeKind !== "removed") {
    throw new Error(
      "Validation failed for cultnet.database_change_raw.v0: /changeKind: must be added, updated, or removed",
    );
  }

  if (candidate.commitId !== undefined && candidate.commitId !== null &&
      (typeof candidate.commitId !== "string" || candidate.commitId.length === 0)) {
    throw new Error("Validation failed for cultnet.database_change_raw.v0: /commitId: must be a non-empty string");
  }
  if (candidate.commitCount !== undefined && candidate.commitCount !== null &&
      (typeof candidate.commitCount !== "number" || !Number.isInteger(candidate.commitCount) || candidate.commitCount < 2)) {
    throw new Error("Validation failed for cultnet.database_change_raw.v0: /commitCount: must be an integer of at least 2");
  }

  if (candidate.changeKind === "removed") {
    requireNonEmptyString(candidate.recordKey, "/recordKey");
    requireNonEmptyString(candidate.schemaId, "/schemaId");
    return;
  }

  if (!("document" in candidate)) {
    throw new Error(
      "Validation failed for cultnet.database_change_raw.v0: /document: is required for added or updated changes",
    );
  }
  validateRawDocumentRecord(candidate.document, "/document");
}

function validateBinaryMessageRoot(
  input: unknown,
  schemaVersion:
    | "cultnet.document_put_raw.v0"
    | "cultnet.snapshot_response_raw.v0"
    | "cultnet.snapshot_response_raw.v1"
    | "cultnet.database_change_raw.v0",
): Record<string, unknown> {
  if (!input || typeof input !== "object") {
    throw new Error(`Validation failed for ${schemaVersion}: /: must be an object`);
  }

  const candidate = input as Record<string, unknown>;
  if (candidate.schemaVersion !== schemaVersion) {
    throw new Error(`Validation failed for ${schemaVersion}: /schemaVersion: must equal ${schemaVersion}`);
  }
  if (typeof candidate.messageId !== "string" || isBlank(candidate.messageId)) {
    throw new Error(`Validation failed for ${schemaVersion}: /messageId: must be a non-empty string`);
  }

  return candidate;
}

function validateRawDocumentRecord(
  input: unknown,
  instancePath: string,
  { judgesStoredAt = true }: { judgesStoredAt?: boolean } = {},
): asserts input is CultNetRawDocumentRecord {
  if (!input || typeof input !== "object") {
    throw new Error(`Validation failed for raw CultNet document record: ${instancePath}: must be an object`);
  }

  const candidate = input as Record<string, unknown>;
  requireNonEmptyString(candidate.schemaId, `${instancePath}/schemaId`);
  requireOptionalNonEmptyString(candidate.schemaName, `${instancePath}/schemaName`);
  requireOptionalNonEmptyString(candidate.schemaVersion, `${instancePath}/schemaVersion`);
  requireOptionalNonEmptyString(candidate.schemaContentHash, `${instancePath}/schemaContentHash`);
  requireNonEmptyString(candidate.recordKey, `${instancePath}/recordKey`);
  if (judgesStoredAt) {
    requireNonEmptyString(candidate.storedAt, `${instancePath}/storedAt`);
  }
  if (candidate.payloadEncoding !== "messagepack") {
    throw new Error(
      `Validation failed for raw CultNet document record: ${instancePath}/payloadEncoding: must equal messagepack`,
    );
  }
  if (!(candidate.payload instanceof Uint8Array) || candidate.payload.length === 0) {
    throw new Error(
      `Validation failed for raw CultNet document record: ${instancePath}/payload: must be a non-empty Uint8Array`,
    );
  }
  requireOptionalNonEmptyString(candidate.sourceRuntimeId, `${instancePath}/sourceRuntimeId`);
  requireOptionalNonEmptyString(candidate.sourceAgentId, `${instancePath}/sourceAgentId`);
  requireOptionalNonEmptyString(candidate.sourceRole, `${instancePath}/sourceRole`);
  requireOptionalStringArray(candidate.tags, `${instancePath}/tags`);
}

/**
 * A write_admitted messageId is valid iff it holds a Unicode letter (Lu Ll Lt Lm Lo) or number (Nd Nl No) and no
 * Default_Ignorable_Code_Point, as of Unicode 16.0, compared raw (write-receipt.md; the id is echoed byte for byte, so nothing
 * is trimmed). The tables are embedded (unicode-messageid-tables.ts, generated by scripts/gen-unicode-messageid-tables.py), not
 * the regex engine's, so the running Node's Unicode version changes no result; the other four runtimes embed the same tables.
 */
function isValidAdmittedMessageId(value: unknown): boolean {
  if (typeof value !== "string") {
    return false;
  }
  let hasLetterOrNumber = false;
  for (const ch of value) {
    const point = ch.codePointAt(0) as number;
    // The decoded string must be well-formed Unicode: @msgpack/msgpack turns invalid UTF-8 (ED A0 80) into a lone surrogate.
    if ((point >= 0xd800 && point <= 0xdfff) || inRanges(DEFAULT_IGNORABLE, point)) {
      return false;
    }
    hasLetterOrNumber = hasLetterOrNumber || inRanges(LETTER_OR_NUMBER, point);
  }
  return hasLetterOrNumber;
}

/** Whether [point] lies in the flattened, sorted [low, high] pairs. */
function inRanges(ranges: readonly number[], point: number): boolean {
  let low = 0;
  let high = ranges.length / 2 - 1;
  while (low <= high) {
    const mid = (low + high) >> 1;
    if (point < ranges[2 * mid]) {
      high = mid - 1;
    } else if (point > ranges[2 * mid + 1]) {
      low = mid + 1;
    } else {
      return true;
    }
  }
  return false;
}

/** Blank is empty or only Unicode White_Space (write-receipt.md, rule 5), not `trim()`: JS trims U+FEFF and keeps U+0085. */
function isBlank(value: string): boolean {
  return /^\p{White_Space}*$/u.test(value);
}

function requireNonEmptyString(input: unknown, instancePath: string): void {
  if (typeof input !== "string" || isBlank(input)) {
    throw new Error(`Validation failed for raw CultNet document record: ${instancePath}: must be a non-empty string`);
  }
}

function requireOptionalNonEmptyString(input: unknown, instancePath: string): void {
  if (typeof input === "undefined" || input === null) {
    return;
  }
  requireNonEmptyString(input, instancePath);
}

function requireOptionalStringArray(input: unknown, instancePath: string): void {
  if (typeof input === "undefined" || input === null) {
    return;
  }
  if (!Array.isArray(input) || input.some((item) => typeof item !== "string" || isBlank(item))) {
    throw new Error(`Validation failed for raw CultNet document record: ${instancePath}: must be an array of non-empty strings`);
  }
}

function normalizeCultNetOptionalNulls(
  candidate: Record<string, unknown>,
  schemaVersion: CultNetSchemaVersion,
): void {
  switch (schemaVersion) {
    case "cultnet.hello.v0":
      stripNullProperties(candidate, [
        "agentId",
        "role",
        "displayName",
        "supportedDocumentTypes",
        "supportedMutationContracts",
        "supportedMessageVersions",
        "transportProfiles",
      ]);
      return;
    case "cultnet.snapshot_request.v0":
      acceptLegacyPropertyName(candidate, "SchemaIds", "schemaIds");
      acceptLegacyPropertyName(candidate, "RecordKeys", "recordKeys");
      acceptLegacyPropertyName(candidate, "ShardId", "shardId");
      acceptLegacyPropertyName(candidate, "ShardEpoch", "shardEpoch");
      stripNullProperties(candidate, ["schemaIds", "recordKeys", "shardId", "shardEpoch"]);
      return;
    case "cultnet.database_subscribe.v0":
      stripNullProperties(candidate, [
        "schemaIds",
        "recordKeys",
        "consumerRuntimeId",
        "bodyIds",
        "supportedBodyTransports",
      ]);
      return;
    case "cultnet.snapshot_request.v1":
    case "cultnet.database_subscribe.v1":
    case "cultnet.snapshot_response_raw.v1":
      normalizeSelectionCarrierNulls(schemaVersion, candidate);
      return;
    case "cultnet.operation_request.v0":
      stripNullProperties(candidate, ["payloadEncoding", "sourceRuntimeId", "targetRuntimeId"]);
      return;
    case "cultnet.operation_response.v0":
      stripNullProperties(candidate, ["payloadEncoding", "diagnostics", "sourceRuntimeId"]);
      return;
    case "cultmesh.verse_catalog_request.v0":
      stripNullProperties(candidate, ["verseIds", "transportVersion"]);
      return;
    case "cultmesh.verse_catalog_response.v0":
      for (const verse of Array.isArray(candidate.verses) ? candidate.verses : []) {
        if (verse && typeof verse === "object") {
          stripNullProperties(verse as Record<string, unknown>, ["parentVerseId", "description"]);
        }
      }
      return;
    case "cultmesh.session_accepted.v2":
      stripNullProperties(candidate, ["error"]);
      return;
    case "cultnet.schema_catalog_request.v0":
      stripNullProperties(candidate, ["schemaIds", "kinds"]);
      return;
    case "cultnet.schema_catalog_response.v0":
      // The C# writer sets every key of a descriptor and of a member row, nil where unset.
      for (const schema of Array.isArray(candidate.schemas) ? candidate.schemas : []) {
        if (!schema || typeof schema !== "object") continue;
        const descriptor = schema as Record<string, unknown>;
        stripNullProperties(descriptor, ["schemaVersion", "documentType", "title", "schemaJson", "members"]);
        for (const member of Array.isArray(descriptor.members) ? descriptor.members : []) {
          if (member && typeof member === "object") {
            stripNullProperties(member as Record<string, unknown>, ["targetSchemaName", "indexAlias"]);
          }
        }
      }
      return;
    case "cultnet.shard_catalog_request.v0":
      stripNullProperties(candidate, ["schemaIds", "recordKeys"]);
      return;
    default:
      return;
  }
}

function acceptLegacyPropertyName(
  candidate: Record<string, unknown>,
  legacyName: string,
  canonicalName: string,
): void {
  if (typeof candidate[canonicalName] === "undefined" && typeof candidate[legacyName] !== "undefined") {
    candidate[canonicalName] = candidate[legacyName];
  }

  delete candidate[legacyName];
}

function stripNullProperties(candidate: Record<string, unknown>, keys: readonly string[]): void {
  for (const key of keys) {
    if (candidate[key] === null) {
      delete candidate[key];
    }
  }
}

export const cultNetSchemas = {
  helloSchema,
  loginSchema,
  registerSchema,
  verifySchema,
  loginSuccessSchema,
  errorSchema,
  errorV1Schema,
  writeAdmittedSchema,
  sampleChangeNameSchema,
  sampleChatSchema,
  documentPutSchema,
  documentDeleteSchema,
  rawDocumentRecordSchema,
  documentPutRawSchema,
  documentMutationContractSchema,
  transportProfileSchema,
  snapshotRequestSchema,
  snapshotResponseSchema,
  snapshotResponseRawSchema,
  databaseSubscribeSchema,
  selectionSchema,
  rawDocumentHeaderSchema,
  snapshotRequestV1Schema,
  snapshotResponseRawV1Schema,
  databaseSubscribeV1Schema,
  databaseUnsubscribeSchema,
  databaseChangeRawSchema,
  schemaDescriptorSchema,
  schemaCatalogRequestSchema,
  schemaCatalogResponseSchema,
  shardCatalogRequestSchema,
  shardCatalogResponseSchema,
  operationRequestSchema,
  operationResponseSchema,
  ghostlightAgentStateSchema,
} as const;
