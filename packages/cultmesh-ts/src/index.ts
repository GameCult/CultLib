import { createHmac, timingSafeEqual } from "node:crypto";
import { createSocket, type Socket } from "node:dgram";
import { decodeWireValue, encodeWireValue } from "@gamecult/cultnet-ts/wire";

import {
  CultCache,
  SchemaConflictError,
  SingleFileMessagePackBackingStore,
  isStoredAtStamp,
  schemaIdentityOf,
  type AnyCultCacheDocumentDefinition,
  type CacheBackingStore,
  type CultCacheEnvelope,
  type CultCacheDocumentValue,
  type DocumentPayload,
  decodeDocumentPayload,
} from "@gamecult/cultcache-ts";
import {
  CultNetDocumentRegistry,
  CultNetRudpSession,
  CultNetPeer,
  CultNetRudpSocketTransportConnection,
  rudpClientBindHost,
  CultNetSchemaCatalog,
  CULTNET_WRITE_RECEIPT_MESSAGE_VERSIONS,
  WriteTracker,
  helloAdvertisesWriteReceipts,
  resultWindowMs,
  cultNetMessageInvalidError,
  cultNetTextError,
  cultNetWriteNotAuthorizedError,
  CultNetShardCatalog,
  cultNetBuiltinSchemaRegistry,
  decodeRudpPacket,
  defineCultNetDocumentBinding,
  encodeCultNetMessageForWire,
  encodeRudpPacket,
  isPermanentSendError,
  parseCultNetMessage,
  sendRudpDatagram,
  type CultNetErrorMessage,
  type CultNetDocumentBinding,
  type CultNetDocumentDeleteMessage,
  type CultNetMessage,
  type CultNetOperationRequestMessage,
  type CultNetOperationResponseMessage,
  type CultNetRawDocumentRecord,
  type CultNetReconnectPolicy,
  type CultNetRudpPacket,
  type CultNetSchemaCatalogOptions,
  type CultNetSnapshotResponseRawMessage,
  type CultNetWireContract,
  type WriteSettlement,
  type WriteUnconfirmedReason,
} from "@gamecult/cultnet-ts";

import {
  CultMeshQuicRealtimeConnector,
  CultMeshQuicRealtimeProvider,
  CultMeshQuicRealtimeSessionManager,
  parseQuicRealtimeEndpoint,
  type CultMeshQuicRealtimeConnectorOptions,
  type CultMeshQuicRealtimeProviderOptions,
  type CultMeshQuicRealtimeSessionManagerOptions,
} from "./realtime-quic";
import {
  CultMeshQuicNativeRuntime,
  generateQuicRpkIdentity,
  parsePeerIdHex,
  peerIdToHex,
  quicRpkIdentityFromSeed,
  type CultMeshQuicNativeEvent,
  type CultMeshQuicNativeHandle,
  type CultMeshQuicRpkIdentity,
} from "./realtime-quic-native";

export * from "./realtime-wire";
export * from "./realtime-quic";
export {
  CultMeshQuicNativeRuntime,
  generateQuicRpkIdentity,
  parsePeerIdHex,
  peerIdToHex,
  quicRpkIdentityFromSeed,
  type CultMeshQuicNativeEvent,
  type CultMeshQuicNativeHandle,
  type CultMeshQuicRpkIdentity,
};
export * from "./provider-session";
export * from "./provider-session-wire";
export * from "./provider-rudp-transport";
export * from "./provider-session-broker";

export interface CultMeshVec2 {
  readonly x: number;
  readonly y: number;
}

export interface CultMeshRect {
  readonly min: CultMeshVec2;
  readonly max: CultMeshVec2;
}

export interface CultMeshViewportRequest {
  readonly minX: number;
  readonly minY: number;
  readonly maxX: number;
  readonly maxY: number;
  readonly controlledEntityIndices?: readonly number[];
}

export type CultMeshLocalityKind =
  | "automatic"
  | "in-process"
  | "shared-memory"
  | "ipc"
  | "network"
  | "wasm";

export interface CultMeshRouteHint {
  readonly kind: CultMeshLocalityKind;
  readonly description?: string;
}

export interface CultMeshRouteRecord {
  readonly kind: string;
  readonly description: string;
}

/**
 * Consumer view of provider-session publications. The provider-session client
 * owns ordering, replay, and reconnect; document handles only project that
 * live publication state into typed latest/watch semantics.
 */
export interface CultMeshLivePublicationSource {
  latest(schemaId: string, recordKey: string): Promise<unknown>;
  watch(
    schemaId: string,
    recordKey: string,
    callback: (value: unknown) => void,
  ): CultMeshUnsubscribe;
}

export type CultMeshDocumentPublicationSource =
  | {
      readonly kind: "single-file";
      readonly path: string;
    }
  | {
      readonly kind: "store";
      readonly store: CacheBackingStore;
    }
  | {
      readonly kind: "peer-snapshot";
      readonly peer: CultNetPeer | (() => CultNetPeer | Promise<CultNetPeer>);
      readonly endpoint?: string;
    }
  | {
      readonly kind: "live-publication";
      readonly source: CultMeshLivePublicationSource;
      readonly endpoint?: string;
    };

export interface CultMeshPublicationDocumentBinding {
  readonly schema: AnyCultCacheDocumentDefinition;
  readonly recordKey: string;
  readonly documentId?: string;
  readonly sourceId?: string;
  readonly source?: CultMeshDocumentPublicationSource;
}

export type CultMeshDocumentPublicationSourceResolver =
  | CultMeshDocumentPublicationSource
  | ((binding: CultMeshPublicationDocumentBinding) => CultMeshDocumentPublicationSource);

export interface CultMeshAuthorityClaim {
  readonly role: string;
  readonly shardId?: string;
  readonly leaseId?: string;
}

export interface CultMeshVerseContext {
  readonly verseId: string;
  readonly runtimeId: string;
  readonly routeHint: CultMeshRouteHint;
  readonly claims: readonly CultMeshAuthorityClaim[];
}

export interface CultMeshOperationContext {
  readonly runtimeId: string;
  readonly claims: readonly CultMeshAuthorityClaim[];
  readonly routeHint: CultMeshRouteHint;
  readonly idempotencyKey?: string;
}

export interface CultMeshOperationReceipt {
  readonly operationId: string;
  readonly accepted: boolean;
  readonly route: CultMeshRouteHint;
  readonly diagnostic?: string;
}

export interface CultMeshQueryContext {
  readonly runtimeId: string;
  readonly routeHint: CultMeshRouteHint;
}

export type CultMeshUnsubscribe = () => void;

export type CultMeshDocumentWatcher<TDocument> = (
  context: CultMeshQueryContext,
  callback: (value: TDocument) => void,
) => CultMeshUnsubscribe;

export type CultMeshDocumentReplacer<TDocument> = (
  context: CultMeshQueryContext,
  value: TDocument,
) => Promise<void>;

export type CultMeshDocumentPredictionSubmitter<TDocument> = (
  context: CultMeshQueryContext,
  value: TDocument,
) => Promise<void>;

export type CultMeshDocumentUpdater<TDocument> = (
  current: TDocument,
) => TDocument | Promise<TDocument>;

export type CultMeshCollectionSnapshot<TDocument> = readonly TDocument[];

export type CultMeshCollectionChangeKind = "added" | "updated" | "removed" | "reset";

export interface CultMeshCollectionChange<TDocument> {
  readonly kind: CultMeshCollectionChangeKind;
  readonly key?: string;
  readonly value?: TDocument;
}

export type CultMeshCollectionWatcher<TDocument> = (
  context: CultMeshQueryContext,
  callback: (change: CultMeshCollectionChange<TDocument>) => void,
) => CultMeshUnsubscribe;

/**
 * The value type a catalog lookup yields. An explicit type argument wins; otherwise a CultCache document definition
 * names its own value type, and a bare schema descriptor yields `unknown`. The value type is never inferred from a
 * value or an expected result, so a wrong value is an error rather than a new type.
 */
export type CultMeshCatalogValue<TDocument, TSchema> = [TDocument] extends [never]
  ? TSchema extends AnyCultCacheDocumentDefinition ? CultCacheDocumentValue<TSchema> : unknown
  : NoInfer<TDocument>;

export interface CultMeshDocumentSchemaDescriptor {
  readonly type?: string;
  readonly schemaId?: string;
  readonly schemaName?: string;
  readonly schemaVersion?: string;
}

export type CultMeshStatePointerResolver<T> = (
  context: CultMeshQueryContext,
) => Promise<T | undefined>;

export type CultMeshStatePointerWatcher<T> = (
  context: CultMeshQueryContext,
  callback: (value: T) => void,
) => CultMeshUnsubscribe;

export type CultMeshMutableStatePointerReplacer<T> = (
  context: CultMeshQueryContext,
  value: T,
) => Promise<void>;

export type CultMeshQueryWatcher<TParameters, TResult> = (
  parameters: TParameters,
  context: CultMeshQueryContext,
  callback: (value: TResult) => void,
) => CultMeshUnsubscribe;

export type CultMeshLiveFeedWatcher<TParameters, TResult> = (
  parameters: TParameters,
  context: CultMeshQueryContext,
  callback: (value: TResult) => void,
) => CultMeshUnsubscribe;

export interface CultMeshPollingWatchOptions<TResult> {
  readonly intervalMs?: number;
  readonly emitInitial?: boolean;
  readonly equals?: (left: TResult, right: TResult) => boolean;
}

export interface CultMeshReactiveDocumentOptions {
  readonly context?: CultMeshQueryContext | string;
  readonly watch?: boolean;
  readonly debounceMs?: number;
  readonly replaceDirtyCurrentOnCanonicalSnapshot?: boolean;
  readonly onError?: (error: unknown) => void;
}

export type CultMeshReactiveDocumentDelta<TDocument extends object> = Partial<{
  readonly [K in keyof TDocument]: TDocument[K] extends number ? number : TDocument[K];
}>;

export interface CultMeshReactiveDocumentReconciliation<TDocument extends object> {
  readonly version: number;
  readonly canonical: TDocument;
  readonly predicted: TDocument;
  readonly delta: CultMeshReactiveDocumentDelta<TDocument>;
  readonly receivedAtMs: number;
}

export interface CultMeshReactiveDocument<TDocument extends object> {
  readonly writer: CultMeshDocumentWriter<TDocument>;
  readonly snapshot: TDocument;
  readonly dirty: boolean;
  readonly reconciliation: CultMeshReactiveDocumentReconciliation<TDocument> | undefined;
  readonly ready: Promise<TDocument>;
  readonly disposed: boolean;
  update(update: (draft: TDocument) => void | TDocument): TDocument;
  replaceLocal(value: TDocument): TDocument;
  flush(): Promise<void>;
  clearReconciliation(): void;
  refresh(): Promise<TDocument>;
  dispose(): void;
}

export interface CultMeshObservedDocument<TDocument extends object> {
  readonly current: TDocument;
  readonly ready: Promise<TDocument>;
  readonly disposed: boolean;
  refresh(): Promise<TDocument>;
  dispose(): void;
}

export type CultMeshDocumentWriteKind = "authoritative-replacement" | "prediction";

export interface CultMeshNativeSliceColumn {
  readonly name: string;
  readonly valueType: string;
  readonly elementSizeBytes: number;
}

export interface CultMeshNativeSliceViewDescriptor {
  readonly viewId: string;
  readonly schemaId: string;
  readonly rowCount: number;
  readonly columns: readonly CultMeshNativeSliceColumn[];
  readonly route: CultMeshRouteHint;
  readonly nativeHandle?: string;
}

export interface CultMeshProjectionSource {
  readonly sourceId: string;
  readonly schemaId?: string;
  readonly description?: string;
}

export interface CultMeshStateBindingDescriptor {
  readonly targetProp: string;
  readonly pointerId: string;
  readonly sourceId?: string;
  readonly schemaId?: string;
  readonly routeHint: CultMeshRouteHint;
  readonly bindingName?: string;
  readonly documentId?: string;
  readonly fieldPath?: string;
  readonly valueKind?: "string" | "number" | "boolean" | "choice" | "string-list";
  readonly accessMode?: "read" | "write" | "read-write" | "local-draft";
  readonly authority?: string;
  readonly writeCommand?: string;
}

export interface CultMeshStateBindingRecord {
  readonly targetProp: string;
  readonly pointerId: string;
  readonly sourceId: string;
  readonly schemaId: string;
  readonly routeKind: string;
  readonly routeDescription: string;
  readonly bindingName: string;
  readonly documentId: string;
  readonly fieldPath: string;
  readonly valueKind: string;
  readonly accessMode: string;
  readonly authority: string;
  readonly writeCommand: string;
}

export interface CultMeshOperationBindingDescriptor {
  readonly operationId: string;
  readonly label: string;
  readonly schemaId: string;
  readonly routeHint: CultMeshRouteHint;
}

export interface CultMeshOperationBindingRecord {
  readonly operationId: string;
  readonly label: string;
  readonly schemaId: string;
  readonly routeKind: string;
  readonly routeDescription: string;
}

export interface CultMeshOperationInvocationDescriptor {
  readonly operationId: string;
  readonly schemaId: string;
  readonly routeHint: CultMeshRouteHint;
  readonly idempotencyKey?: string;
}

export interface CultMeshOperationInvocationRecord {
  readonly operationId: string;
  readonly schemaId: string;
  readonly routeKind: string;
  readonly routeDescription: string;
  readonly idempotencyKey: string;
}

export interface CultMeshOperationPayload {
  readonly fields: Readonly<Record<string, string>>;
  getString(key: string, defaultValue?: string): string;
  getInt(key: string, defaultValue?: number): number;
  getDouble(key: string, defaultValue?: number): number;
  getBoolean(key: string, defaultValue?: boolean): boolean;
  with(key: string, value: string | number | boolean): CultMeshOperationPayload;
  toRecord(): Readonly<Record<string, string>>;
}

export interface CultMeshQuerySurfaceDiagnostic {
  readonly queryId: string;
  readonly routeHint: CultMeshRouteHint;
  readonly sources: readonly CultMeshProjectionSource[];
}

export interface CultMeshOperationHandleDiagnostic {
  readonly operationId: string;
}

export interface CultMeshStatePointerDiagnostic {
  readonly pointerId: string;
  readonly routeHint: CultMeshRouteHint;
  readonly sources: readonly CultMeshProjectionSource[];
}

export interface CultMeshStateRefResolverDiagnostic {
  readonly resolverId: string;
  readonly routeHint: CultMeshRouteHint;
  readonly sources: readonly CultMeshProjectionSource[];
}

export interface CultMeshProjectionRecipeDiagnostic {
  readonly projectionId: string;
  readonly routeHint: CultMeshRouteHint;
  readonly sources: readonly CultMeshProjectionSource[];
}

export interface CultMeshLiveFeedDiagnostic {
  readonly feedId: string;
  readonly routeHint: CultMeshRouteHint;
  readonly sources: readonly CultMeshProjectionSource[];
}

export type CultMeshSurfaceKind =
  | "query"
  | "projection-recipe"
  | "live-feed"
  | "operation"
  | "document"
  | "collection"
  | "state-pointer"
  | "native-slice-view";

export interface CultMeshSurfaceDiagnostic {
  readonly kind: CultMeshSurfaceKind;
  readonly surfaceId: string;
  readonly routeHint: CultMeshRouteHint;
  readonly sources: readonly CultMeshProjectionSource[];
}

export interface CultMeshSurfaceCatalogDiagnostic {
  readonly catalogId: string;
  readonly surfaces: readonly CultMeshSurfaceDiagnostic[];
}

export interface CultMeshSurfaceCatalogIndexDiagnostic {
  readonly catalogId: string;
  readonly queries: readonly CultMeshSurfaceDiagnostic[];
  readonly projectionRecipes: readonly CultMeshSurfaceDiagnostic[];
  readonly liveFeeds: readonly CultMeshSurfaceDiagnostic[];
  readonly operations: readonly CultMeshSurfaceDiagnostic[];
  readonly documents: readonly CultMeshSurfaceDiagnostic[];
  readonly collections: readonly CultMeshSurfaceDiagnostic[];
  readonly statePointers: readonly CultMeshSurfaceDiagnostic[];
  readonly nativeSliceViews: readonly CultMeshSurfaceDiagnostic[];
}

export interface CultMeshNativeSliceViewDiagnostic {
  readonly viewId: string;
  readonly schemaId: string;
  readonly rowCount: number;
  readonly columns: readonly CultMeshNativeSliceColumn[];
  readonly route: CultMeshRouteHint;
  readonly nativeHandle?: string;
  readonly denseRowStrideBytes: number;
}

export class CultMeshOperationContextBuilder {
  readonly #runtimeId: string;
  #claims: CultMeshAuthorityClaim[] = [];
  #routeHint: CultMeshRouteHint = cultMeshRouteHint();
  #idempotencyKey: string | undefined;

  public constructor(runtimeId: string) {
    requireNonEmpty(runtimeId, "runtimeId");
    this.#runtimeId = runtimeId;
  }

  public claim(
    role: string,
    options: { shardId?: string; leaseId?: string } = {},
  ): this {
    this.#claims.push(cultMeshAuthorityClaim(role, options));
    return this;
  }

  public claims(claims: readonly CultMeshAuthorityClaim[]): this {
    this.#claims.push(...claims);
    return this;
  }

  public route(kind: CultMeshLocalityKind, description?: string): this {
    this.#routeHint = cultMeshRouteHint(kind, description);
    return this;
  }

  public idempotency(key: string): this {
    requireNonEmpty(key, "idempotencyKey");
    this.#idempotencyKey = key;
    return this;
  }

  public build(): CultMeshOperationContext {
    return cultMeshOperationContext(this.#runtimeId, {
      claims: this.#claims,
      routeHint: this.#routeHint,
      idempotencyKey: this.#idempotencyKey,
    });
  }
}

export class CultMeshQueryContextBuilder {
  readonly #runtimeId: string;
  #routeHint: CultMeshRouteHint = cultMeshRouteHint();

  public constructor(runtimeId: string) {
    requireNonEmpty(runtimeId, "runtimeId");
    this.#runtimeId = runtimeId;
  }

  public route(kind: CultMeshLocalityKind, description?: string): this {
    this.#routeHint = cultMeshRouteHint(kind, description);
    return this;
  }

  public build(): CultMeshQueryContext {
    return cultMeshQueryContext(this.#runtimeId, {
      routeHint: this.#routeHint,
    });
  }
}

export class CultMeshVerse {
  public constructor(public readonly context: CultMeshVerseContext) {
    requireNonEmpty(context.verseId, "verseId");
    requireNonEmpty(context.runtimeId, "runtimeId");
  }

  public get verseId(): string {
    return this.context.verseId;
  }

  public get runtimeId(): string {
    return this.context.runtimeId;
  }

  public use<TSchema>(schemaFactory: (context: CultMeshVerseContext) => TSchema): TSchema {
    return schemaFactory(this.context);
  }

  public withRoute(kind: CultMeshLocalityKind, description?: string): CultMeshVerse {
    return new CultMeshVerse({
      ...this.context,
      routeHint: cultMeshRouteHint(kind, description),
    });
  }

  public withClaim(role: string, options: { shardId?: string; leaseId?: string } = {}): CultMeshVerse {
    return new CultMeshVerse({
      ...this.context,
      claims: [...this.context.claims, cultMeshAuthorityClaim(role, options)],
    });
  }

  public operationContext(options: { idempotencyKey?: string } = {}): CultMeshOperationContext {
    return cultMeshOperationContextFromVerse(this.context, options);
  }

  public queryContext(): CultMeshQueryContext {
    return cultMeshQueryContextFromVerse(this.context);
  }

  public bindOperation<TRequest, TResponse>(
    operation: CultMeshOperationHandle<TRequest, TResponse>,
  ): CultMeshBoundOperationHandle<TRequest, TResponse> {
    return cultMeshBindOperation(this.context, operation);
  }

  public bindQuery<TParameters, TResult>(
    query: CultMeshQuerySurface<TParameters, TResult>,
  ): CultMeshBoundQuerySurface<TParameters, TResult> {
    return cultMeshBindQuery(this.context, query);
  }

  public bindLiveFeed<TParameters, TResult>(
    feed: CultMeshLiveFeed<TParameters, TResult>,
  ): CultMeshBoundLiveFeed<TParameters, TResult> {
    return cultMeshBindLiveFeed(this.context, feed);
  }

  public bindDocument<TDocument>(
    document: CultMeshDocumentHandle<TDocument>,
  ): CultMeshBoundDocumentHandle<TDocument> {
    return cultMeshBindDocument(this.context, document);
  }

  public bindCollection<TDocument>(
    collection: CultMeshCollectionHandle<TDocument>,
  ): CultMeshBoundCollectionHandle<TDocument> {
    return cultMeshBindCollection(this.context, collection);
  }

  public bindStatePointer<T>(
    pointer: CultMeshStatePointer<T>,
  ): CultMeshBoundStatePointer<T> {
    return cultMeshBindStatePointer(this.context, pointer);
  }

  public bindMutableStatePointer<T>(
    pointer: CultMeshMutableStatePointer<T>,
  ): CultMeshBoundMutableStatePointer<T> {
    return cultMeshBindMutableStatePointer(this.context, pointer);
  }
}

export class CultMeshOperationHandle<TRequest, TResponse> {
  public constructor(
    public readonly operationId: string,
    private readonly invokeOperation: (
      request: TRequest,
      context: CultMeshOperationContext,
    ) => Promise<TResponse>,
  ) {
    requireNonEmpty(operationId, "operationId");
  }

  public invoke(
    request: TRequest,
    context: CultMeshOperationContext | string,
  ): Promise<TResponse> {
    return this.invokeOperation(
      request,
      typeof context === "string" ? cultMeshOperationContext(context) : context,
    );
  }

  public bind(
    verse: CultMeshVerseContext | CultMeshVerse,
  ): CultMeshBoundOperationHandle<TRequest, TResponse> {
    return cultMeshBindOperation(verse, this);
  }
}

export class CultMeshBoundOperationHandle<TRequest, TResponse> {
  public constructor(
    public readonly verse: CultMeshVerseContext,
    public readonly operation: CultMeshOperationHandle<TRequest, TResponse>,
  ) {}

  public get operationId(): string {
    return this.operation.operationId;
  }

  public invoke(
    request: TRequest,
    options: { idempotencyKey?: string } = {},
  ): Promise<TResponse> {
    return this.operation.invoke(
      request,
      cultMeshOperationContextFromVerse(this.verse, options),
    );
  }
}

export class CultMeshQuerySurface<TParameters, TResult> {
  public readonly sources: readonly CultMeshProjectionSource[];
  public readonly routeHint: CultMeshRouteHint;

  public constructor(
    public readonly queryId: string,
    private readonly executeQuery: (
      parameters: TParameters,
      context: CultMeshQueryContext,
    ) => Promise<TResult>,
    options: {
      sources?: readonly CultMeshProjectionSource[];
      routeHint?: CultMeshRouteHint;
      watchQuery?: CultMeshQueryWatcher<TParameters, TResult>;
    } = {},
  ) {
    requireNonEmpty(queryId, "queryId");
    this.sources = [...(options.sources ?? [])];
    this.routeHint = options.routeHint ?? cultMeshRouteHint();
    this.watchQuery = options.watchQuery;
  }

  private readonly watchQuery: CultMeshQueryWatcher<TParameters, TResult> | undefined;

  public execute(
    parameters: TParameters,
    context: CultMeshQueryContext | string,
  ): Promise<TResult> {
    return this.executeQuery(
      parameters,
      typeof context === "string" ? cultMeshQueryContext(context) : context,
    );
  }

  public query(parameters: TParameters, context: CultMeshQueryContext | string): Promise<TResult> {
    return this.execute(parameters, context);
  }

  public watch(
    parameters: TParameters,
    context: CultMeshQueryContext | string,
    callback: (value: TResult) => void,
  ): CultMeshUnsubscribe {
    if (!this.watchQuery) {
      throw new Error(`Query surface '${this.queryId}' does not support watches.`);
    }

    return this.watchQuery(
      parameters,
      typeof context === "string" ? cultMeshQueryContext(context) : context,
      callback,
    );
  }

  public bind(
    verse: CultMeshVerseContext | CultMeshVerse,
  ): CultMeshBoundQuerySurface<TParameters, TResult> {
    return cultMeshBindQuery(verse, this);
  }
}

export class CultMeshBoundQuerySurface<TParameters, TResult> {
  public constructor(
    public readonly verse: CultMeshVerseContext,
    public readonly query: CultMeshQuerySurface<TParameters, TResult>,
  ) {}

  public get queryId(): string {
    return this.query.queryId;
  }

  public get sources(): readonly CultMeshProjectionSource[] {
    return this.query.sources;
  }

  public get routeHint(): CultMeshRouteHint {
    return this.query.routeHint;
  }

  public execute(parameters: TParameters): Promise<TResult> {
    return this.query.execute(parameters, cultMeshQueryContextFromVerse(this.verse));
  }

  public queryOnce(parameters: TParameters): Promise<TResult> {
    return this.execute(parameters);
  }

  public watch(
    parameters: TParameters,
    callback: (value: TResult) => void,
  ): CultMeshUnsubscribe {
    return this.query.watch(parameters, cultMeshQueryContextFromVerse(this.verse), callback);
  }
}

export class CultMeshLiveFeed<TParameters, TResult> {
  public readonly sources: readonly CultMeshProjectionSource[];
  public readonly routeHint: CultMeshRouteHint;

  public constructor(
    public readonly feedId: string,
    private readonly snapshotFeed: (
      parameters: TParameters,
      context: CultMeshQueryContext,
    ) => Promise<TResult>,
    options: {
      sources?: readonly CultMeshProjectionSource[];
      routeHint?: CultMeshRouteHint;
      watchFeed?: CultMeshLiveFeedWatcher<TParameters, TResult>;
    } = {},
  ) {
    requireNonEmpty(feedId, "feedId");
    this.sources = [...(options.sources ?? [])];
    this.routeHint = options.routeHint ?? cultMeshRouteHint();
    this.watchFeed = options.watchFeed;
  }

  private readonly watchFeed: CultMeshLiveFeedWatcher<TParameters, TResult> | undefined;

  public snapshot(
    parameters: TParameters,
    context: CultMeshQueryContext | string,
  ): Promise<TResult> {
    return this.snapshotFeed(
      parameters,
      this.resolveContext(typeof context === "string" ? cultMeshQueryContext(context) : context),
    );
  }

  public watch(
    parameters: TParameters,
    context: CultMeshQueryContext | string,
    callback: (value: TResult) => void,
  ): CultMeshUnsubscribe {
    if (!this.watchFeed) {
      throw new Error(`Live feed '${this.feedId}' does not support watches.`);
    }

    return this.watchFeed(
      parameters,
      this.resolveContext(typeof context === "string" ? cultMeshQueryContext(context) : context),
      callback,
    );
  }

  public bind(
    verse: CultMeshVerseContext | CultMeshVerse,
  ): CultMeshBoundLiveFeed<TParameters, TResult> {
    return cultMeshBindLiveFeed(verse, this);
  }

  private resolveContext(context: CultMeshQueryContext): CultMeshQueryContext {
    if (context.routeHint.kind !== "automatic" || this.routeHint.kind === "automatic") {
      return context;
    }

    return cultMeshQueryContext(context.runtimeId, {
      routeHint: this.routeHint,
    });
  }
}

export class CultMeshBoundLiveFeed<TParameters, TResult> {
  public constructor(
    public readonly verse: CultMeshVerseContext,
    public readonly feed: CultMeshLiveFeed<TParameters, TResult>,
  ) {}

  public get feedId(): string {
    return this.feed.feedId;
  }

  public get sources(): readonly CultMeshProjectionSource[] {
    return this.feed.sources;
  }

  public get routeHint(): CultMeshRouteHint {
    return this.feed.routeHint;
  }

  public snapshot(parameters: TParameters): Promise<TResult> {
    return this.feed.snapshot(parameters, cultMeshQueryContextFromVerse(this.verse));
  }

  public watch(
    parameters: TParameters,
    callback: (value: TResult) => void,
  ): CultMeshUnsubscribe {
    return this.feed.watch(parameters, cultMeshQueryContextFromVerse(this.verse), callback);
  }
}

export class CultMeshDocumentHandle<TDocument> {
  public readonly schema: CultMeshDocumentSchemaDescriptor;
  public readonly sources: readonly CultMeshProjectionSource[];
  public readonly routeHint: CultMeshRouteHint;

  public constructor(
    public readonly documentId: string,
    schema: CultMeshDocumentSchemaDescriptor,
    private readonly snapshotDocument: (context: CultMeshQueryContext) => Promise<TDocument>,
    options: {
      sources?: readonly CultMeshProjectionSource[];
      routeHint?: CultMeshRouteHint;
      watchDocument?: CultMeshDocumentWatcher<TDocument>;
      replaceDocument?: CultMeshDocumentReplacer<TDocument>;
      submitPrediction?: CultMeshDocumentPredictionSubmitter<TDocument>;
    } = {},
  ) {
    requireNonEmpty(documentId, "documentId");
    this.schema = normalizeCultMeshDocumentSchema(schema);
    this.sources = [...(options.sources ?? [])];
    this.routeHint = options.routeHint ?? cultMeshRouteHint();
    this.watchDocument = options.watchDocument;
    this.replaceDocument = options.replaceDocument;
    this.submitPredictionDocument = options.submitPrediction;
  }

  private readonly watchDocument: CultMeshDocumentWatcher<TDocument> | undefined;
  private readonly replaceDocument: CultMeshDocumentReplacer<TDocument> | undefined;
  private readonly submitPredictionDocument:
    | CultMeshDocumentPredictionSubmitter<TDocument>
    | undefined;

  public get canReplace(): boolean {
    return this.replaceDocument !== undefined;
  }

  public get canSubmitPrediction(): boolean {
    return this.submitPredictionDocument !== undefined;
  }

  public latest(context: CultMeshQueryContext | string = "local"): Promise<TDocument> {
    return this.snapshotDocument(
      this.resolveContext(typeof context === "string" ? cultMeshQueryContext(context) : context),
    );
  }

  public read(context: CultMeshQueryContext | string = "local"): Promise<TDocument> {
    return this.latest(context);
  }

  public watch(callback: (value: TDocument) => void): CultMeshUnsubscribe;
  public watch(context: CultMeshQueryContext | string, callback: (value: TDocument) => void): CultMeshUnsubscribe;
  public watch(
    contextOrCallback: CultMeshQueryContext | string | ((value: TDocument) => void),
    maybeCallback?: (value: TDocument) => void,
  ): CultMeshUnsubscribe {
    if (!this.watchDocument) {
      throw new Error(`Document '${this.documentId}' does not support watches.`);
    }

    const callback =
      typeof contextOrCallback === "function" ? contextOrCallback : maybeCallback;
    if (!callback) {
      throw new Error(`Document '${this.documentId}' requires a watch callback.`);
    }

    const context =
      typeof contextOrCallback === "function"
        ? cultMeshQueryContext("local")
        : typeof contextOrCallback === "string"
          ? cultMeshQueryContext(contextOrCallback)
          : contextOrCallback;

    return this.watchDocument(this.resolveContext(context), callback);
  }

  public replace(value: TDocument): Promise<void>;
  public replace(context: CultMeshQueryContext | string, value: TDocument): Promise<void>;
  public replace(
    contextOrValue: CultMeshQueryContext | string | TDocument,
    maybeValue?: TDocument,
  ): Promise<void> {
    if (!this.replaceDocument) {
      throw new Error(`Document '${this.documentId}' does not support replacement.`);
    }

    const hasContext =
      typeof contextOrValue === "string" || isCultMeshQueryContext(contextOrValue);
    const context = hasContext
      ? typeof contextOrValue === "string"
        ? cultMeshQueryContext(contextOrValue)
        : contextOrValue as CultMeshQueryContext
      : cultMeshQueryContext("local");
    const value = hasContext ? maybeValue : contextOrValue as TDocument;
    if (value === undefined) {
      throw new Error(`Document '${this.documentId}' requires a replacement value.`);
    }

    return this.replaceDocument(this.resolveContext(context), value);
  }

  public submitPrediction(value: TDocument): Promise<void>;
  public submitPrediction(context: CultMeshQueryContext | string, value: TDocument): Promise<void>;
  public submitPrediction(
    contextOrValue: CultMeshQueryContext | string | TDocument,
    maybeValue?: TDocument,
  ): Promise<void> {
    if (!this.submitPredictionDocument) {
      throw new Error(`Document '${this.documentId}' does not support prediction submission.`);
    }

    const hasContext =
      typeof contextOrValue === "string" || isCultMeshQueryContext(contextOrValue);
    const context = hasContext
      ? typeof contextOrValue === "string"
        ? cultMeshQueryContext(contextOrValue)
        : contextOrValue as CultMeshQueryContext
      : cultMeshQueryContext("local");
    const value = hasContext ? maybeValue : contextOrValue as TDocument;
    if (value === undefined) {
      throw new Error(`Document '${this.documentId}' requires a prediction value.`);
    }

    return this.submitPredictionDocument(this.resolveContext(context), value);
  }

  public authoritativeWriter(
    context: CultMeshQueryContext | string = "local",
  ): CultMeshDocumentWriter<TDocument & object> {
    if (!this.replaceDocument) {
      throw new Error(`Document '${this.documentId}' does not support authoritative replacement.`);
    }
    const resolved = this.resolveContext(
      typeof context === "string" ? cultMeshQueryContext(context) : context,
    );
    return new CultMeshDocumentWriter(
      this as unknown as CultMeshDocumentHandle<TDocument & object>,
      "authoritative-replacement",
      resolved,
      value => this.replaceDocument!(resolved, value as unknown as TDocument),
    );
  }

  public predictionWriter(
    context: CultMeshQueryContext | string = "local",
  ): CultMeshDocumentWriter<TDocument & object> {
    if (!this.submitPredictionDocument) {
      throw new Error(`Document '${this.documentId}' does not support prediction submission.`);
    }
    const resolved = this.resolveContext(
      typeof context === "string" ? cultMeshQueryContext(context) : context,
    );
    return new CultMeshDocumentWriter(
      this as unknown as CultMeshDocumentHandle<TDocument & object>,
      "prediction",
      resolved,
      value => this.submitPredictionDocument!(resolved, value as unknown as TDocument),
    );
  }

  public observe<TObject extends TDocument & object>(
    options: CultMeshReactiveDocumentOptions = {},
  ): CultMeshObservedDocument<TObject> {
    return new CultMeshObservedDocumentHandle<TObject>(
      this as unknown as CultMeshDocumentHandle<TObject>,
      options,
    );
  }

  public bind(verse: CultMeshVerseContext | CultMeshVerse): CultMeshBoundDocumentHandle<TDocument> {
    return cultMeshBindDocument(verse, this);
  }

  private resolveContext(context: CultMeshQueryContext): CultMeshQueryContext {
    if (context.routeHint.kind !== "automatic" || this.routeHint.kind === "automatic") {
      return context;
    }

    return cultMeshQueryContext(context.runtimeId, {
      routeHint: this.routeHint,
    });
  }
}

export class CultMeshDocumentWriter<TDocument extends object> {
  public constructor(
    public readonly document: CultMeshDocumentHandle<TDocument>,
    public readonly kind: CultMeshDocumentWriteKind,
    public readonly context: CultMeshQueryContext,
    private readonly writeDocument: (value: TDocument) => Promise<void>,
  ) {}

  public write(value: TDocument): Promise<void> {
    return this.writeDocument(cloneCultMeshDocument(value));
  }

  public async update(update: CultMeshDocumentUpdater<TDocument>): Promise<TDocument> {
    const next = await update(cloneCultMeshDocument(await this.document.latest(this.context)));
    await this.write(next);
    return next;
  }

  public reactive(
    options: Omit<CultMeshReactiveDocumentOptions, "context"> = {},
  ): CultMeshReactiveDocument<TDocument> {
    return new CultMeshReactiveDocumentHandle(this, options);
  }
}

class CultMeshObservedDocumentHandle<TDocument extends object>
  implements CultMeshObservedDocument<TDocument> {
  readonly #document: CultMeshDocumentHandle<TDocument>;
  readonly #context: CultMeshQueryContext | string;
  readonly #onError: (error: unknown) => void;
  #canonicalVersion = 0;
  #current = {} as TDocument;
  #disposed = false;
  #unsubscribe: CultMeshUnsubscribe | undefined;

  public readonly ready: Promise<TDocument>;

  public constructor(
    document: CultMeshDocumentHandle<TDocument>,
    options: CultMeshReactiveDocumentOptions = {},
  ) {
    this.#document = document;
    this.#context = options.context ?? "local";
    this.#onError = options.onError ?? ((error) => {
      queueMicrotask(() => {
        throw error;
      });
    });
    this.ready = this.refresh();
    if (options.watch !== false) {
      try {
        this.#unsubscribe = document.watch(this.#context, value => {
          this.#current = cloneCultMeshDocument(value);
          this.#canonicalVersion++;
        });
      } catch (error) {
        this.#onError(error);
      }
    }
  }

  public get current(): TDocument {
    this.throwIfDisposed();
    return this.#current;
  }

  public get disposed(): boolean {
    return this.#disposed;
  }

  public async refresh(): Promise<TDocument> {
    this.throwIfDisposed();
    const versionBeforeRead = this.#canonicalVersion;
    const latest = cloneCultMeshDocument(await this.#document.latest(this.#context));
    if (versionBeforeRead === this.#canonicalVersion) {
      this.#current = latest;
      this.#canonicalVersion++;
    }
    return this.#current;
  }

  public dispose(): void {
    if (this.#disposed) return;
    this.#disposed = true;
    this.#unsubscribe?.();
    this.#unsubscribe = undefined;
  }

  private throwIfDisposed(): void {
    if (this.#disposed) {
      throw new Error(`Observed document '${this.#document.documentId}' is disposed.`);
    }
  }
}

class CultMeshReactiveDocumentHandle<TDocument extends object>
  implements CultMeshReactiveDocument<TDocument> {
  readonly #writer: CultMeshDocumentWriter<TDocument>;
  readonly #document: CultMeshDocumentHandle<TDocument>;
  readonly #onError: (error: unknown) => void;
  readonly #debounceMs: number;
  readonly #replaceDirtyCurrentOnCanonicalSnapshot: boolean;
  #current = {} as TDocument;
  #disposed = false;
  #pendingSet: Promise<void> = Promise.resolve();
  #flushScheduled = false;
  #cancelScheduledFlush: (() => void) | undefined;
  #unsubscribe: CultMeshUnsubscribe | undefined;
  #dirty = false;
  #lastPredicted: TDocument | undefined;
  #reconciliation: CultMeshReactiveDocumentReconciliation<TDocument> | undefined;
  #reconciliationVersion = 0;
  #canonicalVersion = 0;

  public readonly ready: Promise<TDocument>;

  public constructor(
    writer: CultMeshDocumentWriter<TDocument>,
    options: Omit<CultMeshReactiveDocumentOptions, "context"> = {},
  ) {
    this.#writer = writer;
    this.#document = writer.document;
    this.#debounceMs = options.debounceMs ?? 0;
    this.#replaceDirtyCurrentOnCanonicalSnapshot =
      options.replaceDirtyCurrentOnCanonicalSnapshot ?? false;
    this.#onError = options.onError ?? ((error) => {
      queueMicrotask(() => {
        throw error;
      });
    });
    this.ready = this.refresh();

    if (options.watch !== false) {
      try {
        this.#unsubscribe = this.#document.watch(this.#writer.context, value => {
          this.applySnapshot(value);
        });
      } catch (error) {
        this.#onError(error);
      }
    }
  }

  public get writer(): CultMeshDocumentWriter<TDocument> {
    return this.#writer;
  }

  public get snapshot(): TDocument {
    this.throwIfDisposed();
    return cloneCultMeshDocument(this.#current);
  }

  public get dirty(): boolean {
    return this.#dirty;
  }

  public get reconciliation(): CultMeshReactiveDocumentReconciliation<TDocument> | undefined {
    return this.#reconciliation;
  }

  public get disposed(): boolean {
    return this.#disposed;
  }

  public async refresh(): Promise<TDocument> {
    this.throwIfDisposed();
    const versionBeforeRead = this.#canonicalVersion;
    const latest = await this.#document.latest(this.#writer.context);
    if (versionBeforeRead === this.#canonicalVersion) {
      this.applySnapshot(latest);
    }
    return this.snapshot;
  }

  public update(update: (draft: TDocument) => void | TDocument): TDocument {
    this.throwIfDisposed();
    const draft = cloneCultMeshDocument(this.#current);
    const returned = update(draft);
    this.#current = cloneCultMeshDocument(returned ?? draft);
    this.#dirty = true;
    this.queueSet();
    return this.snapshot;
  }

  public replaceLocal(value: TDocument): TDocument {
    this.throwIfDisposed();
    this.#current = cloneCultMeshDocument(value);
    this.#dirty = true;
    this.queueSet();
    return this.snapshot;
  }

  public async flush(): Promise<void> {
    this.throwIfDisposed();
    this.flushNow();
    await this.#pendingSet;
  }

  public clearReconciliation(): void {
    this.#reconciliation = undefined;
  }

  public dispose(): void {
    this.#disposed = true;
    this.#cancelScheduledFlush?.();
    this.#cancelScheduledFlush = undefined;
    this.#flushScheduled = false;
    this.#unsubscribe?.();
    this.#unsubscribe = undefined;
  }

  private applySnapshot(value: TDocument): void {
    const canonical = cloneCultMeshDocument(value);
    this.#canonicalVersion++;
    this.captureReconciliation(canonical);
    if (this.#dirty && !this.#replaceDirtyCurrentOnCanonicalSnapshot) {
      return;
    }
    this.#current = canonical;
    this.#dirty = false;
  }

  private captureReconciliation(canonical: TDocument): void {
    if (!this.#lastPredicted) {
      return;
    }

    const predicted = this.#lastPredicted;
    const delta = createCultMeshReconciliationDelta(predicted, canonical) as
      CultMeshReactiveDocumentDelta<TDocument>;
    if (Reflect.ownKeys(delta).length === 0) {
      this.#lastPredicted = undefined;
      return;
    }

    this.#reconciliation = {
      version: ++this.#reconciliationVersion,
      canonical: cloneCultMeshDocument(canonical),
      predicted: cloneCultMeshDocument(predicted),
      delta,
      receivedAtMs: Date.now(),
    };
    this.#lastPredicted = undefined;
  }

  private queueSet(): void {
    if (this.#disposed) {
      return;
    }
    if (this.#flushScheduled) {
      return;
    }

    this.#flushScheduled = true;
    const flush = () => this.flushNow();

    const debounceMs = this.#debounceMs;
    if (debounceMs > 0) {
      const timer = setTimeout(flush, debounceMs);
      this.#cancelScheduledFlush = () => clearTimeout(timer);
      return;
    }

    const requestFrame = (globalThis as {
      requestAnimationFrame?: (callback: FrameRequestCallback) => number;
      cancelAnimationFrame?: (handle: number) => void;
    }).requestAnimationFrame;
    if (typeof requestFrame === "function") {
      const frame = requestFrame(() => flush());
      const cancelFrame = (globalThis as {
        cancelAnimationFrame?: (handle: number) => void;
      }).cancelAnimationFrame;
      this.#cancelScheduledFlush = typeof cancelFrame === "function"
        ? () => cancelFrame(frame)
        : undefined;
      return;
    }

    let cancelled = false;
    queueMicrotask(() => {
      if (!cancelled) flush();
    });
    this.#cancelScheduledFlush = () => { cancelled = true; };
  }

  private flushNow(): void {
    if (!this.#flushScheduled && !this.#dirty) return;
    this.#flushScheduled = false;
    this.#cancelScheduledFlush?.();
    this.#cancelScheduledFlush = undefined;
    if (this.#disposed || !this.#dirty) return;
    const snapshot = cloneCultMeshDocument(this.#current);
    this.#dirty = false;
    this.#lastPredicted = snapshot;
    this.#pendingSet = this.#pendingSet
      .catch(() => undefined)
      .then(() => this.#writer.write(snapshot))
      .catch(error => this.#onError(error));
  }

  private throwIfDisposed(): void {
    if (this.#disposed) {
      throw new Error(`Reactive document '${this.#document.documentId}' is disposed.`);
    }
  }
}

function cloneCultMeshDocument<TDocument>(value: TDocument): TDocument {
  if (typeof structuredClone === "function") {
    try {
      return structuredClone(value);
    } catch (error) {
      if ((error as { name?: string }).name !== "DataCloneError") {
        throw error;
      }
    }
  }
  return JSON.parse(JSON.stringify(value)) as TDocument;
}

function createCultMeshReconciliationDelta<TDocument extends object>(
  predicted: TDocument,
  canonical: TDocument,
): Partial<Record<keyof TDocument, unknown>> {
  const delta: Partial<Record<keyof TDocument, unknown>> = {};
  const keys = new Set([
    ...Reflect.ownKeys(predicted),
    ...Reflect.ownKeys(canonical),
  ]);

  for (const key of keys) {
    const predictedValue = Reflect.get(predicted, key);
    const canonicalValue = Reflect.get(canonical, key);
    if (cultMeshValuesEqual(predictedValue, canonicalValue)) {
      continue;
    }

    const deltaKey = key as keyof TDocument;
    delta[deltaKey] =
      typeof predictedValue === "number" && typeof canonicalValue === "number"
        ? predictedValue - canonicalValue
        : predictedValue;
  }

  return delta;
}

function cultMeshValuesEqual(left: unknown, right: unknown): boolean {
  if (Object.is(left, right)) {
    return true;
  }
  if (typeof left !== "object" || left === null ||
      typeof right !== "object" || right === null) {
    return false;
  }

  return JSON.stringify(left) === JSON.stringify(right);
}

export class CultMeshBoundDocumentHandle<TDocument> {
  public constructor(
    public readonly verse: CultMeshVerseContext,
    public readonly document: CultMeshDocumentHandle<TDocument>,
  ) {}

  public get documentId(): string {
    return this.document.documentId;
  }

  public get schema(): CultMeshDocumentSchemaDescriptor {
    return this.document.schema;
  }

  public get canReplace(): boolean {
    return this.document.canReplace;
  }

  public get canSubmitPrediction(): boolean {
    return this.document.canSubmitPrediction;
  }

  public latest(): Promise<TDocument> {
    return this.document.latest(cultMeshQueryContextFromVerse(this.verse));
  }

  public read(): Promise<TDocument> {
    return this.latest();
  }

  public watch(callback: (value: TDocument) => void): CultMeshUnsubscribe {
    return this.document.watch(cultMeshQueryContextFromVerse(this.verse), callback);
  }

  public replace(value: TDocument): Promise<void> {
    return this.document.replace(cultMeshQueryContextFromVerse(this.verse), value);
  }

  public submitPrediction(value: TDocument): Promise<void> {
    return this.document.submitPrediction(cultMeshQueryContextFromVerse(this.verse), value);
  }

  public authoritativeWriter(): CultMeshDocumentWriter<TDocument & object> {
    return this.document.authoritativeWriter(cultMeshQueryContextFromVerse(this.verse));
  }

  public predictionWriter(): CultMeshDocumentWriter<TDocument & object> {
    return this.document.predictionWriter(cultMeshQueryContextFromVerse(this.verse));
  }

  public observe<TObject extends TDocument & object>(
    options: Omit<CultMeshReactiveDocumentOptions, "context"> = {},
  ): CultMeshObservedDocument<TObject> {
    return this.document.observe<TObject>({
      ...options,
      context: cultMeshQueryContextFromVerse(this.verse),
    });
  }

}

export class CultMeshDocumentCatalog {
  readonly #byDocumentId = new Map<string, CultMeshDocumentHandle<any>>();
  readonly #byType = new Map<string, CultMeshDocumentHandle<any>>();
  readonly #bySchemaId = new Map<string, CultMeshDocumentHandle<any>>();
  readonly #bySchemaNameVersion = new Map<string, CultMeshDocumentHandle<any>>();

  public constructor(documents: Iterable<CultMeshDocumentHandle<any>>) {
    for (const document of documents) {
      this.add(document);
    }
  }

  public get documents(): readonly CultMeshDocumentHandle<any>[] {
    return [...this.#byDocumentId.values()];
  }

  public add<TDocument>(document: CultMeshDocumentHandle<TDocument>): this {
    cultMeshRefuseSecondCatalogType(document.schema, this.#byType, this.#bySchemaId, this.#bySchemaNameVersion);
    this.#byDocumentId.set(document.documentId, document as CultMeshDocumentHandle<any>);
    if (document.schema.type) {
      this.#byType.set(document.schema.type, document as CultMeshDocumentHandle<any>);
    }
    if (document.schema.schemaId) {
      this.#bySchemaId.set(document.schema.schemaId, document as CultMeshDocumentHandle<any>);
    }
    const key = cultMeshSchemaNameVersionKey(document.schema);
    if (key) {
      this.#bySchemaNameVersion.set(key, document as CultMeshDocumentHandle<any>);
    }
    return this;
  }

  // A catalog may hold several documents of one type, one per document id. A lookup by schema answers with one of them;
  // a lookup by document id addresses each.
  public tryDocumentById<TDocument = unknown>(documentId: string): CultMeshDocumentHandle<TDocument> | undefined {
    return this.#byDocumentId.get(documentId);
  }

  public documentById<TDocument = unknown>(documentId: string): CultMeshDocumentHandle<TDocument> {
    const document = this.tryDocumentById<TDocument>(documentId);
    if (!document) {
      throw new Error(`Document catalog has no document with id '${documentId}'.`);
    }
    return document;
  }

  public tryDocument<TDocument = never, TSchema extends CultMeshDocumentSchemaDescriptor = CultMeshDocumentSchemaDescriptor>(
    schema: TSchema,
  ): CultMeshDocumentHandle<CultMeshCatalogValue<TDocument, TSchema>> | undefined {
    const descriptor = normalizeCultMeshDocumentSchema(schema);
    // One type owns a schema, so a typed lookup is answered by that type's handle or not at all.
    if (descriptor.type) {
      return this.#byType.get(descriptor.type);
    }
    const key = cultMeshSchemaNameVersionKey(descriptor);
    return (descriptor.schemaId ? this.#bySchemaId.get(descriptor.schemaId) : undefined) ??
      (key ? this.#bySchemaNameVersion.get(key) : undefined);
  }

  public document<TDocument = never, TSchema extends CultMeshDocumentSchemaDescriptor = CultMeshDocumentSchemaDescriptor>(
    schema: TSchema,
  ): CultMeshDocumentHandle<CultMeshCatalogValue<TDocument, TSchema>> {
    return this.#require(schema);
  }

  public latest<TDocument = never, TSchema extends CultMeshDocumentSchemaDescriptor = CultMeshDocumentSchemaDescriptor>(
    schema: TSchema,
    context: CultMeshQueryContext | string = "local",
  ): Promise<CultMeshCatalogValue<TDocument, TSchema>> {
    return this.#require(schema).latest(context);
  }

  public canReplace(schema: CultMeshDocumentSchemaDescriptor): boolean {
    return this.tryDocument(schema)?.canReplace ?? false;
  }

  public replace<TDocument = never, TSchema extends CultMeshDocumentSchemaDescriptor = CultMeshDocumentSchemaDescriptor>(
    schema: TSchema,
    value: CultMeshCatalogValue<TDocument, TSchema>,
    options?: { context?: CultMeshQueryContext | string },
  ): Promise<void>;
  public replace<TDocument = never, TSchema extends CultMeshDocumentSchemaDescriptor = CultMeshDocumentSchemaDescriptor>(
    schema: TSchema,
    context: CultMeshQueryContext | string,
    value: CultMeshCatalogValue<TDocument, TSchema>,
  ): Promise<void>;
  public replace(
    schema: CultMeshDocumentSchemaDescriptor,
    contextOrValue: unknown,
    valueOrOptions?: unknown,
  ): Promise<void> {
    const [context, value] = cultMeshCatalogWriteArguments(contextOrValue, valueOrOptions);
    return this.#require(schema).replace(context, value);
  }

  public canSubmitPrediction(schema: CultMeshDocumentSchemaDescriptor): boolean {
    return this.tryDocument(schema)?.canSubmitPrediction ?? false;
  }

  public submitPrediction<TDocument = never, TSchema extends CultMeshDocumentSchemaDescriptor = CultMeshDocumentSchemaDescriptor>(
    schema: TSchema,
    value: CultMeshCatalogValue<TDocument, TSchema>,
    options?: { context?: CultMeshQueryContext | string },
  ): Promise<void>;
  public submitPrediction<TDocument = never, TSchema extends CultMeshDocumentSchemaDescriptor = CultMeshDocumentSchemaDescriptor>(
    schema: TSchema,
    context: CultMeshQueryContext | string,
    value: CultMeshCatalogValue<TDocument, TSchema>,
  ): Promise<void>;
  public submitPrediction(
    schema: CultMeshDocumentSchemaDescriptor,
    contextOrValue: unknown,
    valueOrOptions?: unknown,
  ): Promise<void> {
    const [context, value] = cultMeshCatalogWriteArguments(contextOrValue, valueOrOptions);
    return this.#require(schema).submitPrediction(context, value);
  }

  public authoritativeWriter<TDocument extends object = never, TSchema extends CultMeshDocumentSchemaDescriptor = CultMeshDocumentSchemaDescriptor>(
    schema: TSchema,
    options: { context?: CultMeshQueryContext | string } = {},
  ): CultMeshDocumentWriter<CultMeshCatalogValue<TDocument, TSchema> & object> {
    return this.#require(schema).authoritativeWriter(options.context ?? "local");
  }

  public predictionWriter<TDocument extends object = never, TSchema extends CultMeshDocumentSchemaDescriptor = CultMeshDocumentSchemaDescriptor>(
    schema: TSchema,
    options: { context?: CultMeshQueryContext | string } = {},
  ): CultMeshDocumentWriter<CultMeshCatalogValue<TDocument, TSchema> & object> {
    return this.#require(schema).predictionWriter(options.context ?? "local");
  }

  public watch<TDocument = never, TSchema extends CultMeshDocumentSchemaDescriptor = CultMeshDocumentSchemaDescriptor>(
    schema: TSchema,
    callback: (value: CultMeshCatalogValue<TDocument, TSchema>) => void,
    options: { context?: CultMeshQueryContext | string } = {},
  ): CultMeshUnsubscribe {
    return this.#require(schema).watch(options.context ?? "local", callback);
  }

  #require(schema: CultMeshDocumentSchemaDescriptor): CultMeshDocumentHandle<any> {
    const document = this.tryDocument(schema);
    if (!document) {
      throw new Error(`Document catalog has no document for ${cultMeshSchemaLabel(schema)}.`);
    }
    return document;
  }
}

export class CultMeshCollectionHandle<TDocument> {
  public readonly schema: CultMeshDocumentSchemaDescriptor;
  public readonly sources: readonly CultMeshProjectionSource[];
  public readonly routeHint: CultMeshRouteHint;

  public constructor(
    public readonly collectionId: string,
    schema: CultMeshDocumentSchemaDescriptor,
    private readonly snapshotCollection: (context: CultMeshQueryContext) => Promise<CultMeshCollectionSnapshot<TDocument>>,
    options: {
      sources?: readonly CultMeshProjectionSource[];
      routeHint?: CultMeshRouteHint;
      watchCollection?: CultMeshCollectionWatcher<TDocument>;
    } = {},
  ) {
    requireNonEmpty(collectionId, "collectionId");
    this.schema = normalizeCultMeshDocumentSchema(schema);
    this.sources = [...(options.sources ?? [])];
    this.routeHint = options.routeHint ?? cultMeshRouteHint();
    this.watchCollection = options.watchCollection;
  }

  private readonly watchCollection: CultMeshCollectionWatcher<TDocument> | undefined;

  public latest(context: CultMeshQueryContext | string = "local"): Promise<CultMeshCollectionSnapshot<TDocument>> {
    return this.snapshotCollection(
      this.resolveContext(typeof context === "string" ? cultMeshQueryContext(context) : context),
    );
  }

  public watchChanges(callback: (change: CultMeshCollectionChange<TDocument>) => void): CultMeshUnsubscribe;
  public watchChanges(
    context: CultMeshQueryContext | string,
    callback: (change: CultMeshCollectionChange<TDocument>) => void,
  ): CultMeshUnsubscribe;
  public watchChanges(
    contextOrCallback:
      | CultMeshQueryContext
      | string
      | ((change: CultMeshCollectionChange<TDocument>) => void),
    maybeCallback?: (change: CultMeshCollectionChange<TDocument>) => void,
  ): CultMeshUnsubscribe {
    if (!this.watchCollection) {
      throw new Error(`Collection '${this.collectionId}' does not support watches.`);
    }

    const callback =
      typeof contextOrCallback === "function" ? contextOrCallback : maybeCallback;
    if (!callback) {
      throw new Error(`Collection '${this.collectionId}' requires a watch callback.`);
    }

    const context =
      typeof contextOrCallback === "function"
        ? cultMeshQueryContext("local")
        : typeof contextOrCallback === "string"
          ? cultMeshQueryContext(contextOrCallback)
          : contextOrCallback;

    return this.watchCollection(this.resolveContext(context), callback);
  }

  public bind(verse: CultMeshVerseContext | CultMeshVerse): CultMeshBoundCollectionHandle<TDocument> {
    return cultMeshBindCollection(verse, this);
  }

  private resolveContext(context: CultMeshQueryContext): CultMeshQueryContext {
    if (context.routeHint.kind !== "automatic" || this.routeHint.kind === "automatic") {
      return context;
    }

    return cultMeshQueryContext(context.runtimeId, {
      routeHint: this.routeHint,
    });
  }
}

export class CultMeshCollectionCatalog {
  readonly #byCollectionId = new Map<string, CultMeshCollectionHandle<any>>();
  readonly #byType = new Map<string, CultMeshCollectionHandle<any>>();
  readonly #bySchemaId = new Map<string, CultMeshCollectionHandle<any>>();
  readonly #bySchemaNameVersion = new Map<string, CultMeshCollectionHandle<any>>();

  public constructor(collections: Iterable<CultMeshCollectionHandle<any>>) {
    for (const collection of collections) {
      this.add(collection);
    }
  }

  public get collections(): readonly CultMeshCollectionHandle<any>[] {
    return [...this.#byCollectionId.values()];
  }

  public add<TDocument>(collection: CultMeshCollectionHandle<TDocument>): this {
    cultMeshRefuseSecondCatalogType(collection.schema, this.#byType, this.#bySchemaId, this.#bySchemaNameVersion);
    this.#byCollectionId.set(collection.collectionId, collection as CultMeshCollectionHandle<any>);
    if (collection.schema.type) {
      this.#byType.set(collection.schema.type, collection as CultMeshCollectionHandle<any>);
    }
    if (collection.schema.schemaId) {
      this.#bySchemaId.set(collection.schema.schemaId, collection as CultMeshCollectionHandle<any>);
    }
    const key = cultMeshSchemaNameVersionKey(collection.schema);
    if (key) {
      this.#bySchemaNameVersion.set(key, collection as CultMeshCollectionHandle<any>);
    }
    return this;
  }

  public tryCollection<TDocument = never, TSchema extends CultMeshDocumentSchemaDescriptor = CultMeshDocumentSchemaDescriptor>(
    schema: TSchema,
  ): CultMeshCollectionHandle<CultMeshCatalogValue<TDocument, TSchema>> | undefined {
    const descriptor = normalizeCultMeshDocumentSchema(schema);
    // One type owns a schema, so a typed lookup is answered by that type's handle or not at all.
    if (descriptor.type) {
      return this.#byType.get(descriptor.type);
    }
    const key = cultMeshSchemaNameVersionKey(descriptor);
    return (descriptor.schemaId ? this.#bySchemaId.get(descriptor.schemaId) : undefined) ??
      (key ? this.#bySchemaNameVersion.get(key) : undefined);
  }

  public collection<TDocument = never, TSchema extends CultMeshDocumentSchemaDescriptor = CultMeshDocumentSchemaDescriptor>(
    schema: TSchema,
  ): CultMeshCollectionHandle<CultMeshCatalogValue<TDocument, TSchema>> {
    return this.#require(schema);
  }

  public latest<TDocument = never, TSchema extends CultMeshDocumentSchemaDescriptor = CultMeshDocumentSchemaDescriptor>(
    schema: TSchema,
    context: CultMeshQueryContext | string = "local",
  ): Promise<CultMeshCollectionSnapshot<CultMeshCatalogValue<TDocument, TSchema>>> {
    return this.#require(schema).latest(context);
  }

  public watchChanges<TDocument = never, TSchema extends CultMeshDocumentSchemaDescriptor = CultMeshDocumentSchemaDescriptor>(
    schema: TSchema,
    callback: (change: CultMeshCollectionChange<CultMeshCatalogValue<TDocument, TSchema>>) => void,
    options: { context?: CultMeshQueryContext | string } = {},
  ): CultMeshUnsubscribe {
    return this.#require(schema).watchChanges(options.context ?? "local", callback);
  }

  #require(schema: CultMeshDocumentSchemaDescriptor): CultMeshCollectionHandle<any> {
    const collection = this.tryCollection(schema);
    if (!collection) {
      throw new Error(`Collection catalog has no collection for ${cultMeshSchemaLabel(schema)}.`);
    }
    return collection;
  }
}

export class CultMeshBoundCollectionHandle<TDocument> {
  public constructor(
    public readonly verse: CultMeshVerseContext,
    public readonly collection: CultMeshCollectionHandle<TDocument>,
  ) {}

  public get collectionId(): string {
    return this.collection.collectionId;
  }

  public get schema(): CultMeshDocumentSchemaDescriptor {
    return this.collection.schema;
  }

  public latest(): Promise<CultMeshCollectionSnapshot<TDocument>> {
    return this.collection.latest(cultMeshQueryContextFromVerse(this.verse));
  }

  public watchChanges(callback: (change: CultMeshCollectionChange<TDocument>) => void): CultMeshUnsubscribe {
    return this.collection.watchChanges(cultMeshQueryContextFromVerse(this.verse), callback);
  }

}

export class CultMeshStatePointer<T> {
  public readonly sources: readonly CultMeshProjectionSource[];
  public readonly routeHint: CultMeshRouteHint;

  public constructor(
    public readonly pointerId: string,
    private readonly resolvePointer: (() => Promise<T | undefined>) | CultMeshStatePointerResolver<T>,
    private readonly watchPointer?:
      | ((callback: (value: T) => void) => CultMeshUnsubscribe)
      | CultMeshStatePointerWatcher<T>,
    options: {
      sources?: readonly CultMeshProjectionSource[];
      routeHint?: CultMeshRouteHint;
    } = {},
  ) {
    requireNonEmpty(pointerId, "pointerId");
    this.sources = [...(options.sources ?? [])];
    this.routeHint = options.routeHint ?? cultMeshRouteHint();
  }

  public resolve(context?: CultMeshQueryContext | string): Promise<T | undefined> {
    return (this.resolvePointer as CultMeshStatePointerResolver<T>)(
      this.resolveContext(
        typeof context === "string" ? cultMeshQueryContext(context) : context,
      ),
    );
  }

  public watch(callback: (value: T) => void): CultMeshUnsubscribe;
  public watch(context: CultMeshQueryContext | string, callback: (value: T) => void): CultMeshUnsubscribe;
  public watch(
    contextOrCallback: CultMeshQueryContext | string | ((value: T) => void),
    maybeCallback?: (value: T) => void,
  ): CultMeshUnsubscribe {
    if (!this.watchPointer) {
      throw new Error(`State pointer '${this.pointerId}' does not support watches.`);
    }

    const callback =
      typeof contextOrCallback === "function" ? contextOrCallback : maybeCallback;
    if (!callback) {
      throw new Error(`State pointer '${this.pointerId}' requires a watch callback.`);
    }

    if (this.watchPointer.length <= 1) {
      return (this.watchPointer as (callback: (value: T) => void) => CultMeshUnsubscribe)(callback);
    }

    const context =
      typeof contextOrCallback === "function"
        ? undefined
        : typeof contextOrCallback === "string"
          ? cultMeshQueryContext(contextOrCallback)
          : contextOrCallback;
    return (this.watchPointer as CultMeshStatePointerWatcher<T>)(
      this.resolveContext(context),
      callback,
    );
  }

  public bind(
    verse: CultMeshVerseContext | CultMeshVerse,
  ): CultMeshBoundStatePointer<T> {
    return cultMeshBindStatePointer(verse, this);
  }

  private resolveContext(context?: CultMeshQueryContext): CultMeshQueryContext {
    const resolved = context ?? cultMeshQueryContext("local");
    if (resolved.routeHint.kind !== "automatic" || this.routeHint.kind === "automatic") {
      return resolved;
    }

    return cultMeshQueryContext(resolved.runtimeId, {
      routeHint: this.routeHint,
    });
  }
}

export class CultMeshBoundStatePointer<T> {
  public constructor(
    public readonly verse: CultMeshVerseContext,
    public readonly pointer: CultMeshStatePointer<T>,
  ) {}

  public get pointerId(): string {
    return this.pointer.pointerId;
  }

  public get sources(): readonly CultMeshProjectionSource[] {
    return this.pointer.sources;
  }

  public get routeHint(): CultMeshRouteHint {
    return this.pointer.routeHint;
  }

  public resolve(): Promise<T | undefined> {
    return this.pointer.resolve(cultMeshQueryContextFromVerse(this.verse));
  }

  public watch(callback: (value: T) => void): CultMeshUnsubscribe {
    return this.pointer.watch(cultMeshQueryContextFromVerse(this.verse), callback);
  }
}

export class CultMeshMutableStatePointer<T> {
  public readonly sources: readonly CultMeshProjectionSource[];
  public readonly routeHint: CultMeshRouteHint;

  public constructor(
    public readonly pointerId: string,
    private readonly resolvePointer: (() => Promise<T | undefined>) | CultMeshStatePointerResolver<T>,
    private readonly watchPointer:
      | ((callback: (value: T) => void) => CultMeshUnsubscribe)
      | CultMeshStatePointerWatcher<T>,
    private readonly replacePointer:
      | ((value: T) => Promise<void>)
      | CultMeshMutableStatePointerReplacer<T>,
    options: {
      sources?: readonly CultMeshProjectionSource[];
      routeHint?: CultMeshRouteHint;
    } = {},
  ) {
    requireNonEmpty(pointerId, "pointerId");
    this.sources = [...(options.sources ?? [])];
    this.routeHint = options.routeHint ?? cultMeshRouteHint();
  }

  public resolve(context?: CultMeshQueryContext | string): Promise<T | undefined> {
    return (this.resolvePointer as CultMeshStatePointerResolver<T>)(
      this.resolveContext(
        typeof context === "string" ? cultMeshQueryContext(context) : context,
      ),
    );
  }

  public read(context?: CultMeshQueryContext | string): Promise<T | undefined> {
    return this.resolve(context);
  }

  public replace(value: T): Promise<void>;
  public replace(context: CultMeshQueryContext | string, value: T): Promise<void>;
  public replace(
    contextOrValue: CultMeshQueryContext | string | T,
    maybeValue?: T,
  ): Promise<void> {
    if (this.replacePointer.length <= 1) {
      return (this.replacePointer as (value: T) => Promise<void>)(
        contextOrValue as T,
      );
    }

    const context =
      typeof contextOrValue === "string"
        ? cultMeshQueryContext(contextOrValue)
        : isCultMeshQueryContext(contextOrValue)
          ? contextOrValue
          : undefined;
    const value = context ? maybeValue : (contextOrValue as T);
    if (value === undefined) {
      throw new Error(`Mutable state pointer '${this.pointerId}' requires a replacement value.`);
    }

    return (this.replacePointer as CultMeshMutableStatePointerReplacer<T>)(
      this.resolveContext(context),
      value,
    );
  }

  public watch(callback: (value: T) => void): CultMeshUnsubscribe;
  public watch(context: CultMeshQueryContext | string, callback: (value: T) => void): CultMeshUnsubscribe;
  public watch(
    contextOrCallback: CultMeshQueryContext | string | ((value: T) => void),
    maybeCallback?: (value: T) => void,
  ): CultMeshUnsubscribe {
    const callback =
      typeof contextOrCallback === "function" ? contextOrCallback : maybeCallback;
    if (!callback) {
      throw new Error(`Mutable state pointer '${this.pointerId}' requires a watch callback.`);
    }

    if (this.watchPointer.length <= 1) {
      return (this.watchPointer as (callback: (value: T) => void) => CultMeshUnsubscribe)(callback);
    }

    const context =
      typeof contextOrCallback === "function"
        ? undefined
        : typeof contextOrCallback === "string"
          ? cultMeshQueryContext(contextOrCallback)
          : contextOrCallback;
    return (this.watchPointer as CultMeshStatePointerWatcher<T>)(
      this.resolveContext(context),
      callback,
    );
  }

  public asStatePointer(): CultMeshStatePointer<T> {
    return cultMeshStatePointer(
      this.pointerId,
      (context) => this.resolve(context),
      (context, callback) => this.watch(context, callback),
      {
        routeHint: this.routeHint,
        sources: this.sources,
      },
    );
  }

  public bind(
    verse: CultMeshVerseContext | CultMeshVerse,
  ): CultMeshBoundMutableStatePointer<T> {
    return cultMeshBindMutableStatePointer(verse, this);
  }

  private resolveContext(context?: CultMeshQueryContext): CultMeshQueryContext {
    const resolved = context ?? cultMeshQueryContext("local");
    if (resolved.routeHint.kind !== "automatic" || this.routeHint.kind === "automatic") {
      return resolved;
    }

    return cultMeshQueryContext(resolved.runtimeId, {
      routeHint: this.routeHint,
    });
  }
}

export class CultMeshBoundMutableStatePointer<T> {
  public constructor(
    public readonly verse: CultMeshVerseContext,
    public readonly pointer: CultMeshMutableStatePointer<T>,
  ) {}

  public get pointerId(): string {
    return this.pointer.pointerId;
  }

  public get sources(): readonly CultMeshProjectionSource[] {
    return this.pointer.sources;
  }

  public get routeHint(): CultMeshRouteHint {
    return this.pointer.routeHint;
  }

  public resolve(): Promise<T | undefined> {
    return this.pointer.resolve(cultMeshQueryContextFromVerse(this.verse));
  }

  public read(): Promise<T | undefined> {
    return this.resolve();
  }

  public replace(value: T): Promise<void> {
    return this.pointer.replace(cultMeshQueryContextFromVerse(this.verse), value);
  }

  public watch(callback: (value: T) => void): CultMeshUnsubscribe {
    return this.pointer.watch(cultMeshQueryContextFromVerse(this.verse), callback);
  }

  public asStatePointer(): CultMeshBoundStatePointer<T> {
    return cultMeshBindStatePointer(this.verse, this.pointer.asStatePointer());
  }
}

export class CultMeshProjectionRecipe<TParameters, TResult> {
  public readonly sources: readonly CultMeshProjectionSource[];
  public readonly routeHint: CultMeshRouteHint;

  public constructor(
    public readonly projectionId: string,
    sources: readonly CultMeshProjectionSource[],
    private readonly projectProjection: (
      parameters: TParameters,
      context: CultMeshQueryContext,
    ) => Promise<TResult>,
    options: {
      routeHint?: CultMeshRouteHint;
      watchProjection?: (
        parameters: TParameters,
        context: CultMeshQueryContext,
        callback: (value: TResult) => void,
      ) => CultMeshUnsubscribe;
    } = {},
  ) {
    requireNonEmpty(projectionId, "projectionId");
    this.sources = [...sources];
    this.routeHint = options.routeHint ?? cultMeshRouteHint();
    this.watchProjection = options.watchProjection;
  }

  private readonly watchProjection:
    | ((
        parameters: TParameters,
        context: CultMeshQueryContext,
        callback: (value: TResult) => void,
      ) => CultMeshUnsubscribe)
    | undefined;

  public project(
    parameters: TParameters,
    context: CultMeshQueryContext | string,
  ): Promise<TResult> {
    return this.projectProjection(
      parameters,
      this.resolveContext(
        typeof context === "string" ? cultMeshQueryContext(context) : context,
      ),
    );
  }

  public watch(
    parameters: TParameters,
    context: CultMeshQueryContext | string,
    callback: (value: TResult) => void,
  ): CultMeshUnsubscribe {
    if (!this.watchProjection) {
      throw new Error(`Projection recipe '${this.projectionId}' does not support watches.`);
    }

    return this.watchProjection(
      parameters,
      this.resolveContext(
        typeof context === "string" ? cultMeshQueryContext(context) : context,
      ),
      callback,
    );
  }

  public asQuerySurface(): CultMeshQuerySurface<TParameters, TResult> {
    return cultMeshQuery(this.projectionId, (parameters, context) =>
      this.project(parameters, context),
      {
        sources: this.sources,
        routeHint: this.routeHint,
        watchQuery: this.watchProjection
          ? (parameters, context, callback) => this.watch(parameters, context, callback)
          : undefined,
      },
    );
  }

  private resolveContext(context: CultMeshQueryContext): CultMeshQueryContext {
    if (context.routeHint.kind !== "automatic" || this.routeHint.kind === "automatic") {
      return context;
    }

    return cultMeshQueryContext(context.runtimeId, {
      routeHint: this.routeHint,
    });
  }
}

export function cultMeshOperationContextFor(runtimeId: string): CultMeshOperationContextBuilder {
  return new CultMeshOperationContextBuilder(runtimeId);
}

export function cultMeshQueryContextFor(runtimeId: string): CultMeshQueryContextBuilder {
  return new CultMeshQueryContextBuilder(runtimeId);
}

export function cultMeshVec2(x: number, y: number): CultMeshVec2 {
  return { x, y };
}

export function cultMeshRect(min: CultMeshVec2, max: CultMeshVec2): CultMeshRect {
  return {
    min: cultMeshVec2(Math.min(min.x, max.x), Math.min(min.y, max.y)),
    max: cultMeshVec2(Math.max(min.x, max.x), Math.max(min.y, max.y)),
  };
}

export function cultMeshRectFromBounds(
  minX: number,
  minY: number,
  maxX: number,
  maxY: number,
): CultMeshRect {
  return cultMeshRect(cultMeshVec2(minX, minY), cultMeshVec2(maxX, maxY));
}

export function cultMeshViewportRequest(
  viewport: CultMeshRect,
  controlledEntityIndices?: readonly number[],
): CultMeshViewportRequest {
  return {
    minX: viewport.min.x,
    minY: viewport.min.y,
    maxX: viewport.max.x,
    maxY: viewport.max.y,
    controlledEntityIndices,
  };
}

export function cultMeshRouteHint(
  kind: CultMeshLocalityKind = "automatic",
  description?: string,
): CultMeshRouteHint {
  return description ? { kind, description } : { kind };
}

export function cultMeshRouteRecord(
  routeHint?: CultMeshRouteHint,
): CultMeshRouteRecord;
export function cultMeshRouteRecord(
  kind?: string,
  description?: string,
): CultMeshRouteRecord;
export function cultMeshRouteRecord(
  routeOrKind?: CultMeshRouteHint | string,
  description = "",
): CultMeshRouteRecord {
  if (typeof routeOrKind === "string" || routeOrKind === undefined) {
    return {
      kind: routeOrKind ?? "",
      description,
    };
  }

  return {
    kind: routeOrKind.kind,
    description: routeOrKind.description ?? "",
  };
}

export function cultMeshRouteFromRecord(
  record: Partial<CultMeshRouteRecord>,
  fallback: CultMeshRouteHint = cultMeshRouteHint(),
): CultMeshRouteHint {
  return cultMeshRouteHint(
    parseCultMeshLocalityKind(record.kind, fallback.kind),
    nonBlankOr(record.description, fallback.description),
  );
}

export function cultMeshAuthorityClaim(
  role: string,
  options: { shardId?: string; leaseId?: string } = {},
): CultMeshAuthorityClaim {
  requireNonEmpty(role, "role");
  return {
    role,
    shardId: options.shardId,
    leaseId: options.leaseId,
  };
}

export function cultMeshVerseContext(
  verseId: string,
  runtimeId: string,
  options: {
    routeHint?: CultMeshRouteHint;
    claims?: readonly CultMeshAuthorityClaim[];
  } = {},
): CultMeshVerseContext {
  requireNonEmpty(verseId, "verseId");
  requireNonEmpty(runtimeId, "runtimeId");
  return {
    verseId,
    runtimeId,
    routeHint: options.routeHint ?? cultMeshRouteHint(),
    claims: options.claims ? [...options.claims] : [],
  };
}

export function cultMeshVerse(
  verseId: string,
  runtimeId: string,
  options: {
    routeHint?: CultMeshRouteHint;
    claims?: readonly CultMeshAuthorityClaim[];
  } = {},
): CultMeshVerse {
  return new CultMeshVerse(cultMeshVerseContext(verseId, runtimeId, options));
}

export function cultMeshOperationContextFromVerse(
  context: CultMeshVerseContext,
  options: { idempotencyKey?: string } = {},
): CultMeshOperationContext {
  return cultMeshOperationContext(context.runtimeId, {
    claims: context.claims,
    routeHint: context.routeHint,
    idempotencyKey: options.idempotencyKey,
  });
}

export function cultMeshQueryContextFromVerse(
  context: CultMeshVerseContext,
): CultMeshQueryContext {
  return cultMeshQueryContext(context.runtimeId, {
    routeHint: context.routeHint,
  });
}

export function cultMeshBindOperation<TRequest, TResponse>(
  verse: CultMeshVerseContext | CultMeshVerse,
  operation: CultMeshOperationHandle<TRequest, TResponse>,
): CultMeshBoundOperationHandle<TRequest, TResponse> {
  return new CultMeshBoundOperationHandle(resolveCultMeshVerseContext(verse), operation);
}

export function cultMeshBindQuery<TParameters, TResult>(
  verse: CultMeshVerseContext | CultMeshVerse,
  query: CultMeshQuerySurface<TParameters, TResult>,
): CultMeshBoundQuerySurface<TParameters, TResult> {
  return new CultMeshBoundQuerySurface(resolveCultMeshVerseContext(verse), query);
}

export function cultMeshBindLiveFeed<TParameters, TResult>(
  verse: CultMeshVerseContext | CultMeshVerse,
  feed: CultMeshLiveFeed<TParameters, TResult>,
): CultMeshBoundLiveFeed<TParameters, TResult> {
  return new CultMeshBoundLiveFeed(resolveCultMeshVerseContext(verse), feed);
}

export function cultMeshBindStatePointer<T>(
  verse: CultMeshVerseContext | CultMeshVerse,
  pointer: CultMeshStatePointer<T>,
): CultMeshBoundStatePointer<T> {
  return new CultMeshBoundStatePointer(resolveCultMeshVerseContext(verse), pointer);
}

export function cultMeshBindMutableStatePointer<T>(
  verse: CultMeshVerseContext | CultMeshVerse,
  pointer: CultMeshMutableStatePointer<T>,
): CultMeshBoundMutableStatePointer<T> {
  return new CultMeshBoundMutableStatePointer(resolveCultMeshVerseContext(verse), pointer);
}

export function cultMeshBindDocument<TDocument>(
  verse: CultMeshVerseContext | CultMeshVerse,
  document: CultMeshDocumentHandle<TDocument>,
): CultMeshBoundDocumentHandle<TDocument> {
  return new CultMeshBoundDocumentHandle(resolveCultMeshVerseContext(verse), document);
}

export function cultMeshBindCollection<TDocument>(
  verse: CultMeshVerseContext | CultMeshVerse,
  collection: CultMeshCollectionHandle<TDocument>,
): CultMeshBoundCollectionHandle<TDocument> {
  return new CultMeshBoundCollectionHandle(resolveCultMeshVerseContext(verse), collection);
}

function resolveCultMeshVerseContext(verse: CultMeshVerseContext | CultMeshVerse): CultMeshVerseContext {
  return verse instanceof CultMeshVerse ? verse.context : verse;
}

// A catalog write takes (value, options?) or (context, value); both resolve to one context and one value.
function cultMeshCatalogWriteArguments(
  contextOrValue: unknown,
  valueOrOptions: unknown,
): [CultMeshQueryContext | string, unknown] {
  if (typeof contextOrValue === "string" || isCultMeshQueryContext(contextOrValue)) {
    return [contextOrValue, valueOrOptions];
  }
  return [(valueOrOptions as { context?: CultMeshQueryContext | string } | undefined)?.context ?? "local", contextOrValue];
}

function isCultMeshQueryContext(value: unknown): value is CultMeshQueryContext {
  if (typeof value !== "object" || value === null) {
    return false;
  }

  const maybeContext = value as Partial<CultMeshQueryContext>;
  return typeof maybeContext.runtimeId === "string" &&
    typeof maybeContext.routeHint === "object" &&
    maybeContext.routeHint !== null;
}

export function cultMeshOperationContext(
  runtimeId: string,
  options: {
    claims?: readonly CultMeshAuthorityClaim[];
    routeHint?: CultMeshRouteHint;
    idempotencyKey?: string;
  } = {},
): CultMeshOperationContext {
  requireNonEmpty(runtimeId, "runtimeId");
  return {
    runtimeId,
    claims: options.claims ? [...options.claims] : [],
    routeHint: options.routeHint ?? cultMeshRouteHint(),
    idempotencyKey: options.idempotencyKey,
  };
}

export function cultMeshQueryContext(
  runtimeId: string,
  options: { routeHint?: CultMeshRouteHint } = {},
): CultMeshQueryContext {
  requireNonEmpty(runtimeId, "runtimeId");
  return {
    runtimeId,
    routeHint: options.routeHint ?? cultMeshRouteHint(),
  };
}

export function cultMeshOperationReceipt(
  operationId: string,
  accepted: boolean,
  options: { route?: CultMeshRouteHint; diagnostic?: string } = {},
): CultMeshOperationReceipt {
  requireNonEmpty(operationId, "operationId");
  return {
    operationId,
    accepted,
    route: options.route ?? cultMeshRouteHint(),
    diagnostic: options.diagnostic,
  };
}

export function cultMeshOperation<TRequest, TResponse>(
  operationId: string,
  invokeOperation: (
    request: TRequest,
    context: CultMeshOperationContext,
  ) => Promise<TResponse>,
): CultMeshOperationHandle<TRequest, TResponse> {
  return new CultMeshOperationHandle(operationId, invokeOperation);
}

export function cultMeshQuery<TParameters, TResult>(
  queryId: string,
  executeQuery: (
    parameters: TParameters,
    context: CultMeshQueryContext,
  ) => Promise<TResult>,
  options: {
    sources?: readonly CultMeshProjectionSource[];
    routeHint?: CultMeshRouteHint;
    watchQuery?: CultMeshQueryWatcher<TParameters, TResult>;
  } = {},
): CultMeshQuerySurface<TParameters, TResult> {
  return new CultMeshQuerySurface(queryId, executeQuery, options);
}

export function cultMeshDescribeQuerySurface(
  query: {
    readonly queryId: string;
    readonly routeHint: CultMeshRouteHint;
    readonly sources: readonly CultMeshProjectionSource[];
  },
): CultMeshQuerySurfaceDiagnostic {
  return {
    queryId: query.queryId,
    routeHint: query.routeHint,
    sources: [...query.sources],
  };
}

export function cultMeshDescribeOperationHandle(
  operation: {
    readonly operationId: string;
  },
): CultMeshOperationHandleDiagnostic {
  return {
    operationId: operation.operationId,
  };
}

export function cultMeshDescribeStatePointer(
  pointer: {
    readonly pointerId: string;
    readonly routeHint?: CultMeshRouteHint;
    readonly sources?: readonly CultMeshProjectionSource[];
  },
): CultMeshStatePointerDiagnostic {
  return {
    pointerId: pointer.pointerId,
    routeHint: pointer.routeHint ?? cultMeshRouteHint(),
    sources: [...(pointer.sources ?? [])],
  };
}

export function cultMeshLiveFeed<TParameters, TResult>(
  feedId: string,
  snapshotFeed: (
    parameters: TParameters,
    context: CultMeshQueryContext,
  ) => Promise<TResult>,
  options: {
    sources?: readonly CultMeshProjectionSource[];
    routeHint?: CultMeshRouteHint;
    watchFeed?: CultMeshLiveFeedWatcher<TParameters, TResult>;
  } = {},
): CultMeshLiveFeed<TParameters, TResult> {
  return new CultMeshLiveFeed(feedId, snapshotFeed, options);
}

export function cultMeshDocument<TDocument>(
  documentId: string,
  schema: CultMeshDocumentSchemaDescriptor,
  snapshotDocument: (context: CultMeshQueryContext) => Promise<TDocument>,
  options: {
    sources?: readonly CultMeshProjectionSource[];
    routeHint?: CultMeshRouteHint;
    watchDocument?: CultMeshDocumentWatcher<TDocument>;
    replaceDocument?: CultMeshDocumentReplacer<TDocument>;
    submitPrediction?: CultMeshDocumentPredictionSubmitter<TDocument>;
  } = {},
): CultMeshDocumentHandle<TDocument> {
  return new CultMeshDocumentHandle(documentId, schema, snapshotDocument, options);
}

export function cultMeshDocumentFromCache<TDefinition extends AnyCultCacheDocumentDefinition>(
  cache: CultCache,
  definition: TDefinition,
  key: string,
  options: {
    documentId?: string;
    routeHint?: CultMeshRouteHint;
    pollMs?: number;
  } = {},
): CultMeshDocumentHandle<CultCacheDocumentValue<TDefinition>> {
  requireNonEmpty(key, "key");
  const documentId = options.documentId ?? `${definition.type}:${key}`;
  const schema = cultMeshSchemaFromDefinition(definition);
  return cultMeshDocument(
    documentId,
    schema,
    async () => cache.getRequired(definition, key),
    {
      routeHint: options.routeHint ?? cultMeshRouteHint("in-process", "CultCache"),
      sources: [cultMeshProjectionSource(documentId, { schemaId: schema.schemaId })],
      watchDocument: cultMeshPollingDocumentWatcher(
        async () => cache.getRequired(definition, key),
        { intervalMs: options.pollMs ?? 50 },
      ),
      replaceDocument: async (_context, value) => {
        await cache.put(definition, key, value);
      },
    },
  );
}

export function cultMeshDocumentFromStore<TDefinition extends AnyCultCacheDocumentDefinition>(
  store: CacheBackingStore,
  definition: TDefinition,
  options: {
    documentId?: string;
    routeHint?: CultMeshRouteHint;
    sourceId?: string;
    pollMs?: number;
  } = {},
): CultMeshDocumentHandle<CultCacheDocumentValue<TDefinition>> {
  const schema = cultMeshSchemaFromDefinition(definition);
  const resolvedSchemaId = schema.schemaId ?? schema.type;
  if (!resolvedSchemaId) {
    throw new Error("CultMesh store document requires a schema id or document type.");
  }
  const documentId = options.documentId ?? resolvedSchemaId;
  const read = async (): Promise<CultCacheDocumentValue<TDefinition>> => {
    const records = await store.pullAll();
    const record = resolveCultMeshStoreDocumentRecord(records, schema, definition);
    if (!record) {
      throw new Error(`CultMesh store document '${documentId}' did not contain schema ${resolvedSchemaId}.`);
    }
    return decodeDocumentPayload(definition, record.payload);
  };

  return cultMeshDocument(
    documentId,
    schema,
    async () => read(),
    {
      routeHint: options.routeHint ?? cultMeshRouteHint("in-process", "CultCache store"),
      sources: [cultMeshProjectionSource(options.sourceId ?? documentId, { schemaId: resolvedSchemaId })],
      watchDocument: cultMeshPollingDocumentWatcher(read, {
        intervalMs: options.pollMs ?? 50,
      }),
    },
  );
}

export function cultMeshDocumentFromSingleFile<TDefinition extends AnyCultCacheDocumentDefinition>(
  path: string,
  definition: TDefinition,
  options: {
    documentId?: string;
    routeHint?: CultMeshRouteHint;
    sourceId?: string;
    pollMs?: number;
  } = {},
): CultMeshDocumentHandle<CultCacheDocumentValue<TDefinition>> {
  requireNonEmpty(path, "path");
  const store = new SingleFileMessagePackBackingStore(path);
  return cultMeshDocumentFromStore(store, definition, {
    ...options,
    routeHint: options.routeHint ?? cultMeshRouteHint("shared-memory", path),
  });
}

export function cultMeshDocumentFromPeerSnapshot<TDefinition extends AnyCultCacheDocumentDefinition>(
  peer: CultNetPeer | (() => CultNetPeer | Promise<CultNetPeer>),
  definition: TDefinition,
  recordKey: string,
  options: {
    documentId?: string;
    routeHint?: CultMeshRouteHint;
    sourceId?: string;
    timeoutMs?: number;
    pollMs?: number;
    messageIdPrefix?: string;
  } = {},
): CultMeshDocumentHandle<CultCacheDocumentValue<TDefinition>> {
  const schema = cultMeshSchemaFromDefinition(definition);
  const resolvedSchemaId = schema.schemaId ?? schema.type;
  if (!resolvedSchemaId) {
    throw new Error("CultMesh peer snapshot document requires a schema id or document type.");
  }
  requireNonEmpty(recordKey, "recordKey");
  const documentId = options.documentId ?? recordKey;
  const read = async (): Promise<CultCacheDocumentValue<TDefinition>> => {
    const record = await requestCultNetRawSnapshotDocument(
      peer,
      cultMeshAcceptedSchemaIds(definition),
      recordKey,
      {
        timeoutMs: options.timeoutMs,
        messageIdPrefix: options.messageIdPrefix ?? documentId,
      },
    );
    return decodeDocumentPayload(definition, record.payload);
  };

  return cultMeshDocument(
    documentId,
    schema,
    async () => read(),
    {
      routeHint: options.routeHint ?? cultMeshRouteHint("network", "CultNet snapshot"),
      sources: [cultMeshProjectionSource(options.sourceId ?? documentId, { schemaId: resolvedSchemaId })],
      watchDocument: cultMeshPollingDocumentWatcher(read, {
        intervalMs: options.pollMs ?? 250,
      }),
    },
  );
}

export function cultMeshDocumentFromPublication<TDefinition extends AnyCultCacheDocumentDefinition>(
  source: CultMeshDocumentPublicationSource,
  definition: TDefinition,
  recordKey: string,
  options: {
    documentId?: string;
    routeHint?: CultMeshRouteHint;
    sourceId?: string;
    timeoutMs?: number;
    pollMs?: number;
    messageIdPrefix?: string;
  } = {},
): CultMeshDocumentHandle<CultCacheDocumentValue<TDefinition>> {
  if (!source) {
    throw new Error("CultMesh publication source is required.");
  }
  requireNonEmpty(recordKey, "recordKey");

  switch (source.kind) {
    case "live-publication": {
      const schema = cultMeshSchemaFromDefinition(definition);
      const schemaId = schema.schemaId ?? schema.type;
      if (!schemaId) {
        throw new Error("CultMesh live publication document requires a schema id or document type.");
      }
      const parse = (value: unknown) => definition.schema.parse(value) as CultCacheDocumentValue<TDefinition>;
      return cultMeshDocument(
        options.documentId ?? recordKey,
        schema,
        async () => parse(await source.source.latest(schemaId, recordKey)),
        {
          routeHint: options.routeHint ?? cultMeshRouteHint(
            "network",
            source.endpoint ?? "CultMesh provider-session publication",
          ),
          sources: [cultMeshProjectionSource(options.sourceId ?? recordKey, { schemaId })],
          watchDocument: (_context, callback) => source.source.watch(
            schemaId,
            recordKey,
            value => callback(parse(value)),
          ),
        },
      );
    }
    case "single-file":
      return cultMeshDocumentFromSingleFile(source.path, definition, {
        documentId: options.documentId ?? recordKey,
        routeHint: options.routeHint,
        sourceId: options.sourceId ?? recordKey,
        pollMs: options.pollMs,
      });
    case "store":
      return cultMeshDocumentFromStore(source.store, definition, {
        documentId: options.documentId ?? recordKey,
        routeHint: options.routeHint,
        sourceId: options.sourceId ?? recordKey,
        pollMs: options.pollMs,
      });
    case "peer-snapshot":
      return cultMeshDocumentFromPeerSnapshot(source.peer, definition, recordKey, {
        documentId: options.documentId ?? recordKey,
        routeHint: options.routeHint ?? cultMeshRouteHint("network", source.endpoint ?? "CultNet snapshot"),
        sourceId: options.sourceId ?? recordKey,
        timeoutMs: options.timeoutMs,
        pollMs: options.pollMs,
        messageIdPrefix: options.messageIdPrefix,
      });
    default:
      throw new Error(`Unsupported CultMesh publication source kind '${(source as { kind?: string }).kind}'.`);
  }
}

export async function cultMeshSyncDocumentFromPublication<TDefinition extends AnyCultCacheDocumentDefinition>(
  node: CultMeshNode,
  source: CultMeshDocumentPublicationSource,
  definition: TDefinition,
  recordKey: string,
  options: {
    timeoutMs?: number;
    messageIdPrefix?: string;
  } = {},
): Promise<CultCacheDocumentValue<TDefinition>> {
  if (!source) {
    throw new Error("CultMesh publication source is required.");
  }
  requireNonEmpty(recordKey, "recordKey");

  if (source.kind === "peer-snapshot") {
    return node.syncDocumentFromPeerSnapshot(source.peer, definition, recordKey, options);
  }

  const value = await cultMeshDocumentFromPublication(
    source,
    definition,
    recordKey,
    {
      timeoutMs: options.timeoutMs,
      messageIdPrefix: options.messageIdPrefix,
    },
  ).latest();
  return node.put(definition, recordKey, value);
}

export async function cultMeshSyncDocumentsFromPublication(
  node: CultMeshNode,
  source: CultMeshDocumentPublicationSourceResolver,
  bindings: readonly CultMeshPublicationDocumentBinding[],
  options: {
    routeHint?: CultMeshRouteHint;
    timeoutMs?: number;
    pollMs?: number;
    messageIdPrefix?: string;
  } = {},
): Promise<CultMeshDocumentCatalog> {
  if (!node) {
    throw new Error("CultMesh node is required.");
  }
  if (!source) {
    throw new Error("CultMesh publication source is required.");
  }
  if (!bindings) {
    throw new Error("CultMesh publication bindings are required.");
  }

  const documents = await Promise.all(bindings.map(async binding => {
    if (!binding) {
      throw new Error("CultMesh publication binding is required.");
    }
    const resolvedSource = binding.source ??
      (typeof source === "function" ? source(binding) : source);
    await node.syncDocumentFromPublication(
      resolvedSource,
      binding.schema,
      binding.recordKey,
      {
        timeoutMs: options.timeoutMs,
        messageIdPrefix: options.messageIdPrefix,
      },
    );
    return node.document(binding.schema, binding.recordKey, {
      documentId: binding.documentId ?? binding.recordKey,
      routeHint: options.routeHint,
      pollMs: options.pollMs,
    });
  }));

  return cultMeshDocuments(...documents);
}

export function cultMeshGlobalDocumentFromCache<TDefinition extends AnyCultCacheDocumentDefinition>(
  cache: CultCache,
  definition: TDefinition,
  options: {
    documentId?: string;
    routeHint?: CultMeshRouteHint;
    pollMs?: number;
  } = {},
): CultMeshDocumentHandle<CultCacheDocumentValue<TDefinition>> {
  const documentId = options.documentId ?? `${definition.type}:global`;
  const schema = cultMeshSchemaFromDefinition(definition);
  return cultMeshDocument(
    documentId,
    schema,
    async () => cache.getRequiredGlobal(definition),
    {
      routeHint: options.routeHint ?? cultMeshRouteHint("in-process", "CultCache"),
      sources: [cultMeshProjectionSource(documentId, { schemaId: schema.schemaId })],
      watchDocument: cultMeshPollingDocumentWatcher(
        async () => cache.getRequiredGlobal(definition),
        { intervalMs: options.pollMs ?? 50 },
      ),
      replaceDocument: async (_context, value) => {
        await cache.putGlobal(definition, value);
      },
    },
  );
}

export function cultMeshDocuments(
  ...documents: readonly CultMeshDocumentHandle<any>[]
): CultMeshDocumentCatalog {
  return new CultMeshDocumentCatalog(documents);
}

export function cultMeshPublicationDocument(
  schema: AnyCultCacheDocumentDefinition,
  recordKey: string,
  options: {
    documentId?: string;
    sourceId?: string;
    source?: CultMeshDocumentPublicationSource;
  } = {},
): CultMeshPublicationDocumentBinding {
  requireNonEmpty(recordKey, "recordKey");
  return {
    schema,
    recordKey,
    documentId: options.documentId,
    sourceId: options.sourceId,
    source: options.source,
  };
}

export function cultMeshDocumentsFromPublication(
  source: CultMeshDocumentPublicationSourceResolver,
  bindings: readonly CultMeshPublicationDocumentBinding[],
  options: {
    routeHint?: CultMeshRouteHint;
    timeoutMs?: number;
    pollMs?: number;
    messageIdPrefix?: string;
  } = {},
): CultMeshDocumentCatalog {
  if (!source) {
    throw new Error("CultMesh publication source is required.");
  }
  if (!bindings) {
    throw new Error("CultMesh publication bindings are required.");
  }

  return cultMeshDocuments(
    ...bindings.map(binding => {
      if (!binding) {
        throw new Error("CultMesh publication binding is required.");
      }
      const resolvedSource = binding.source ??
        (typeof source === "function" ? source(binding) : source);
      return cultMeshDocumentFromPublication(
        resolvedSource,
        binding.schema,
        binding.recordKey,
        {
          documentId: binding.documentId ?? binding.recordKey,
          sourceId: binding.sourceId ?? binding.documentId ?? binding.recordKey,
          routeHint: options.routeHint,
          timeoutMs: options.timeoutMs,
          pollMs: options.pollMs,
          messageIdPrefix: options.messageIdPrefix,
        },
      );
    }),
  );
}

export function cultMeshCollection<TDocument>(
  collectionId: string,
  schema: CultMeshDocumentSchemaDescriptor,
  snapshotCollection: (context: CultMeshQueryContext) => Promise<CultMeshCollectionSnapshot<TDocument>>,
  options: {
    sources?: readonly CultMeshProjectionSource[];
    routeHint?: CultMeshRouteHint;
    watchCollection?: CultMeshCollectionWatcher<TDocument>;
  } = {},
): CultMeshCollectionHandle<TDocument> {
  return new CultMeshCollectionHandle(collectionId, schema, snapshotCollection, options);
}

export function cultMeshCollections(
  ...collections: readonly CultMeshCollectionHandle<any>[]
): CultMeshCollectionCatalog {
  return new CultMeshCollectionCatalog(collections);
}

export function cultMeshCollectionFromCache<TDefinition extends AnyCultCacheDocumentDefinition>(
  cache: CultCache,
  definition: TDefinition,
  options: {
    collectionId?: string;
    routeHint?: CultMeshRouteHint;
    pollMs?: number;
  } = {},
): CultMeshCollectionHandle<CultCacheDocumentValue<TDefinition>> {
  const collectionId = options.collectionId ?? definition.type;
  const schema = cultMeshSchemaFromDefinition(definition);
  return cultMeshCollection(
    collectionId,
    schema,
    async () => cache.getAll(definition),
    {
      routeHint: options.routeHint ?? cultMeshRouteHint("in-process", "CultCache"),
      sources: [cultMeshProjectionSource(collectionId, { schemaId: schema.schemaId })],
      watchCollection: cultMeshPollingCollectionWatcher(
        async () => cache.getAll(definition),
        { intervalMs: options.pollMs ?? 50 },
      ),
    },
  );
}

export function cultMeshDescribeLiveFeed(
  feed: {
    readonly feedId: string;
    readonly routeHint: CultMeshRouteHint;
    readonly sources: readonly CultMeshProjectionSource[];
  },
): CultMeshLiveFeedDiagnostic {
  return {
    feedId: feed.feedId,
    routeHint: feed.routeHint,
    sources: [...feed.sources],
  };
}

export function cultMeshPollingQueryWatcher<TParameters, TResult>(
  executeQuery: (
    parameters: TParameters,
    context: CultMeshQueryContext,
  ) => Promise<TResult>,
  options: CultMeshPollingWatchOptions<TResult> = {},
): CultMeshQueryWatcher<TParameters, TResult> {
  const intervalMs = Math.max(1, options.intervalMs ?? 50);
  const emitInitial = options.emitInitial ?? true;
  return (parameters, context, callback) => {
    let disposed = false;
    let running = false;
    let last: TResult | undefined;
    let hasLast = false;
    let timer: ReturnType<typeof setInterval> | undefined;

    const poll = async () => {
      if (disposed || running) {
        return;
      }

      running = true;
      try {
        const next = await executeQuery(parameters, context);
        const changed = !hasLast || !(options.equals?.(last as TResult, next) ?? Object.is(last, next));
        const shouldEmit = hasLast ? changed : emitInitial;
        last = next;
        hasLast = true;
        if (shouldEmit) {
          callback(next);
        }
      } finally {
        running = false;
      }
    };

    void poll();
    timer = setInterval(() => {
      void poll();
    }, intervalMs);

    return () => {
      disposed = true;
      if (timer) {
        clearInterval(timer);
      }
    };
  };
}

export function cultMeshPollingDocumentWatcher<TDocument>(
  readDocument: (context: CultMeshQueryContext) => Promise<TDocument>,
  options: CultMeshPollingWatchOptions<TDocument> = {},
): CultMeshDocumentWatcher<TDocument> {
  const watch = cultMeshPollingQueryWatcher<void, TDocument>(
    async (_parameters, context) => readDocument(context),
    options,
  );
  return (context, callback) => watch(undefined, context, callback);
}

export function cultMeshPollingCollectionWatcher<TDocument>(
  readCollection: (context: CultMeshQueryContext) => Promise<CultMeshCollectionSnapshot<TDocument>>,
  options: CultMeshPollingWatchOptions<CultMeshCollectionSnapshot<TDocument>> = {},
): CultMeshCollectionWatcher<TDocument> {
  const watch = cultMeshPollingQueryWatcher<void, CultMeshCollectionSnapshot<TDocument>>(
    async (_parameters, context) => readCollection(context),
    {
      ...options,
      equals: options.equals ?? ((left, right) => JSON.stringify(left) === JSON.stringify(right)),
    },
  );
  return (context, callback) => watch(undefined, context, () => callback({
    kind: "reset",
  }));
}

export function cultMeshStatePointer<T>(
  pointerId: string,
  resolvePointer: (() => Promise<T | undefined>) | CultMeshStatePointerResolver<T>,
  watchPointer?:
    | ((callback: (value: T) => void) => CultMeshUnsubscribe)
    | CultMeshStatePointerWatcher<T>,
  options: {
    sources?: readonly CultMeshProjectionSource[];
    routeHint?: CultMeshRouteHint;
  } = {},
): CultMeshStatePointer<T> {
  return new CultMeshStatePointer(pointerId, resolvePointer, watchPointer, options);
}

export function cultMeshMutableStatePointer<T>(
  pointerId: string,
  resolvePointer: (() => Promise<T | undefined>) | CultMeshStatePointerResolver<T>,
  watchPointer:
    | ((callback: (value: T) => void) => CultMeshUnsubscribe)
    | CultMeshStatePointerWatcher<T>,
  replacePointer:
    | ((value: T) => Promise<void>)
    | CultMeshMutableStatePointerReplacer<T>,
  options: {
    sources?: readonly CultMeshProjectionSource[];
    routeHint?: CultMeshRouteHint;
  } = {},
): CultMeshMutableStatePointer<T> {
  return new CultMeshMutableStatePointer(
    pointerId,
    resolvePointer,
    watchPointer,
    replacePointer,
    options,
  );
}

export function cultMeshProjectionSource(
  sourceId: string,
  options: { schemaId?: string; description?: string } = {},
): CultMeshProjectionSource {
  requireNonEmpty(sourceId, "sourceId");
  return {
    sourceId,
    schemaId: options.schemaId,
    description: options.description,
  };
}

export class CultMeshStateRefResolver {
  public readonly sources: readonly CultMeshProjectionSource[];
  public readonly routeHint: CultMeshRouteHint;

  public constructor(
    public readonly resolverId: string,
    private readonly resolveRef: (stateRef: string, context: CultMeshQueryContext) => string | undefined,
    options: {
      sources?: readonly CultMeshProjectionSource[];
      routeHint?: CultMeshRouteHint;
    } = {},
  ) {
    requireNonEmpty(resolverId, "resolverId");
    this.sources = [...(options.sources ?? [])];
    this.routeHint = options.routeHint ?? cultMeshRouteHint();
  }

  public resolve(stateRef: string, context: CultMeshQueryContext | string = "local"): string {
    if (!stateRef.trim()) {
      return "";
    }
    return (
      this.resolveRef(
        stateRef,
        this.resolveContext(typeof context === "string" ? cultMeshQueryContext(context) : context),
      ) ?? ""
    );
  }

  public tryResolve(
    stateRef: string,
    context: CultMeshQueryContext | string = "local",
  ): { resolved: boolean; value: string } {
    const value = this.resolve(stateRef, context);
    return { resolved: value.length > 0, value };
  }

  public or(fallback: CultMeshStateRefResolver): CultMeshStateRefResolver {
    return new CultMeshStateRefResolver(
      `${this.resolverId}|${fallback.resolverId}`,
      (stateRef, context) => {
        const value = this.resolve(stateRef, context);
        return value.length > 0 ? value : fallback.resolve(stateRef, context);
      },
      {
        sources: [...this.sources, ...fallback.sources],
        routeHint: this.routeHint.kind === "automatic" ? fallback.routeHint : this.routeHint,
      },
    );
  }

  public asFunction(): (stateRef: string) => string {
    return (stateRef) => this.resolve(stateRef);
  }

  private resolveContext(context: CultMeshQueryContext): CultMeshQueryContext {
    if (context.routeHint.kind !== "automatic" || this.routeHint.kind === "automatic") {
      return context;
    }
    return cultMeshQueryContext(context.runtimeId, { routeHint: this.routeHint });
  }
}

export function cultMeshStateRefResolver(
  resolverId: string,
  resolveRef:
    | ((stateRef: string) => string | undefined)
    | ((stateRef: string, context: CultMeshQueryContext) => string | undefined),
  options: {
    sources?: readonly CultMeshProjectionSource[];
    routeHint?: CultMeshRouteHint;
  } = {},
): CultMeshStateRefResolver {
  return new CultMeshStateRefResolver(
    resolverId,
    (stateRef, context) =>
      resolveRef.length <= 1
        ? (resolveRef as (stateRef: string) => string | undefined)(stateRef)
        : (resolveRef as (stateRef: string, context: CultMeshQueryContext) => string | undefined)(
            stateRef,
            context,
          ),
    options,
  );
}

export function cultMeshDescribeStateRefResolver(
  resolver: CultMeshStateRefResolver,
): CultMeshStateRefResolverDiagnostic {
  return {
    resolverId: resolver.resolverId,
    routeHint: resolver.routeHint,
    sources: [...resolver.sources],
  };
}

function stateBindingMetadata(
  options: Pick<CultMeshStateBindingDescriptor,
    "bindingName" | "documentId" | "fieldPath" | "valueKind" | "accessMode" | "authority" | "writeCommand">,
): Partial<CultMeshStateBindingDescriptor> {
  return Object.fromEntries(
    Object.entries(options).filter(([, value]) => value !== undefined),
  ) as Partial<CultMeshStateBindingDescriptor>;
}

export function cultMeshStateBinding(
  targetProp: string,
  pointer:
    | {
        readonly pointerId: string;
        readonly routeHint?: CultMeshRouteHint;
        readonly sources?: readonly CultMeshProjectionSource[];
      }
    | string,
  options: {
    sourceId?: string;
    schemaId?: string;
    routeHint?: CultMeshRouteHint;
    bindingName?: string;
    documentId?: string;
    fieldPath?: string;
    valueKind?: CultMeshStateBindingDescriptor["valueKind"];
    accessMode?: CultMeshStateBindingDescriptor["accessMode"];
    authority?: string;
    writeCommand?: string;
  } = {},
): CultMeshStateBindingDescriptor {
  requireNonEmpty(targetProp, "targetProp");
  if (typeof pointer === "string") {
    requireNonEmpty(pointer, "pointerId");
    return {
      targetProp,
      pointerId: pointer,
      sourceId: options.sourceId,
      schemaId: options.schemaId,
      routeHint: options.routeHint ?? cultMeshRouteHint(),
      ...stateBindingMetadata(options),
    };
  }

  requireNonEmpty(pointer.pointerId, "pointerId");
  const source = pointer.sources?.[0];
  return {
    targetProp,
    pointerId: pointer.pointerId,
    sourceId: options.sourceId ?? source?.sourceId,
    schemaId: options.schemaId ?? source?.schemaId,
    routeHint: options.routeHint ?? pointer.routeHint ?? cultMeshRouteHint(),
    ...stateBindingMetadata(options),
  };
}

export function cultMeshStateBindingRecord(
  binding?: Partial<CultMeshStateBindingDescriptor>,
): CultMeshStateBindingRecord;
export function cultMeshStateBindingRecord(
  targetProp?: string,
  pointerId?: string,
  sourceId?: string,
  schemaId?: string,
  routeKind?: string,
  routeDescription?: string,
  bindingName?: string,
  documentId?: string,
  fieldPath?: string,
  valueKind?: string,
  accessMode?: string,
  authority?: string,
  writeCommand?: string,
): CultMeshStateBindingRecord;
export function cultMeshStateBindingRecord(
  bindingOrTargetProp?: Partial<CultMeshStateBindingDescriptor> | string,
  pointerId?: string,
  sourceId?: string,
  schemaId?: string,
  routeKind?: string,
  routeDescription?: string,
  bindingName?: string,
  documentId?: string,
  fieldPath?: string,
  valueKind?: string,
  accessMode?: string,
  authority?: string,
  writeCommand?: string,
): CultMeshStateBindingRecord {
  if (typeof bindingOrTargetProp === "object" || bindingOrTargetProp === undefined) {
    const binding = bindingOrTargetProp;
    const route = cultMeshRouteRecord(binding?.routeHint);
    return {
      targetProp: binding?.targetProp?.trim() || "value",
      pointerId: binding?.pointerId ?? "",
      sourceId: binding?.sourceId ?? "",
      schemaId: binding?.schemaId ?? "",
      routeKind: route.kind,
      routeDescription: route.description,
      bindingName: binding?.bindingName ?? "",
      documentId: binding?.documentId ?? "",
      fieldPath: binding?.fieldPath ?? "",
      valueKind: binding?.valueKind ?? "",
      accessMode: binding?.accessMode ?? "",
      authority: binding?.authority ?? "",
      writeCommand: binding?.writeCommand ?? "",
    };
  }

  return {
    targetProp: bindingOrTargetProp?.trim() || "value",
    pointerId: pointerId ?? "",
    sourceId: sourceId ?? "",
    schemaId: schemaId ?? "",
    routeKind: routeKind ?? "",
    routeDescription: routeDescription ?? "",
    bindingName: bindingName ?? "",
    documentId: documentId ?? "",
    fieldPath: fieldPath ?? "",
    valueKind: valueKind ?? "",
    accessMode: accessMode ?? "",
    authority: authority ?? "",
    writeCommand: writeCommand ?? "",
  };
}

export function cultMeshStateBindingFromRecord(
  record: Partial<CultMeshStateBindingRecord>,
  options: {
    fallbackRouteHint?: CultMeshRouteHint;
    fallbackTargetProp?: string;
  } = {},
): CultMeshStateBindingDescriptor {
  const targetProp = record.targetProp?.trim() || options.fallbackTargetProp?.trim() || "value";
  return {
    targetProp,
    pointerId: record.pointerId?.trim() || `${targetProp}.unknown`,
    sourceId: record.sourceId ?? "",
    schemaId: record.schemaId ?? "",
    routeHint: cultMeshRouteFromRecord(
      {
        kind: record.routeKind,
        description: record.routeDescription,
      },
      options.fallbackRouteHint,
    ),
    ...stateBindingMetadata({
      bindingName: record.bindingName || undefined,
      documentId: record.documentId || undefined,
      fieldPath: record.fieldPath || undefined,
      valueKind: (record.valueKind || undefined) as CultMeshStateBindingDescriptor["valueKind"],
      accessMode: (record.accessMode || undefined) as CultMeshStateBindingDescriptor["accessMode"],
      authority: record.authority || undefined,
      writeCommand: record.writeCommand || undefined,
    }),
  };
}

export function cultMeshOperationBinding(
  operation:
    | {
        readonly operationId: string;
      }
    | string,
  options: {
    label?: string;
    schemaId?: string;
    routeHint?: CultMeshRouteHint;
  } = {},
): CultMeshOperationBindingDescriptor {
  const operationId = typeof operation === "string" ? operation : operation.operationId;
  requireNonEmpty(operationId, "operationId");
  return {
    operationId,
    label: options.label ?? "",
    schemaId: options.schemaId ?? "",
    routeHint: options.routeHint ?? cultMeshRouteHint(),
  };
}

export function cultMeshOperationBindingRecord(
  binding?: Partial<CultMeshOperationBindingDescriptor>,
): CultMeshOperationBindingRecord;
export function cultMeshOperationBindingRecord(
  operationId?: string,
  label?: string,
  schemaId?: string,
  routeKind?: string,
  routeDescription?: string,
): CultMeshOperationBindingRecord;
export function cultMeshOperationBindingRecord(
  bindingOrOperationId?: Partial<CultMeshOperationBindingDescriptor> | string,
  label?: string,
  schemaId?: string,
  routeKind?: string,
  routeDescription?: string,
): CultMeshOperationBindingRecord {
  if (typeof bindingOrOperationId === "object" || bindingOrOperationId === undefined) {
    const binding = bindingOrOperationId;
    const route = cultMeshRouteRecord(binding?.routeHint);
    return {
      operationId: binding?.operationId ?? "",
      label: binding?.label ?? "",
      schemaId: binding?.schemaId ?? "",
      routeKind: route.kind,
      routeDescription: route.description,
    };
  }

  return {
    operationId: bindingOrOperationId ?? "",
    label: label ?? "",
    schemaId: schemaId ?? "",
    routeKind: routeKind ?? "",
    routeDescription: routeDescription ?? "",
  };
}

export function cultMeshOperationBindingFromRecord(
  record: Partial<CultMeshOperationBindingRecord>,
  options: {
    fallbackRouteHint?: CultMeshRouteHint;
    fallbackOperationId?: string;
  } = {},
): CultMeshOperationBindingDescriptor {
  return {
    operationId: record.operationId?.trim() || options.fallbackOperationId || "",
    label: record.label ?? "",
    schemaId: record.schemaId ?? "",
    routeHint: cultMeshRouteFromRecord(
      {
        kind: record.routeKind,
        description: record.routeDescription,
      },
      options.fallbackRouteHint,
    ),
  };
}

export function cultMeshOperationInvocation(
  operation:
    | {
        readonly operationId: string;
        readonly schemaId?: string;
        readonly routeHint?: CultMeshRouteHint;
      }
    | string,
  options: {
    schemaId?: string;
    routeHint?: CultMeshRouteHint;
    idempotencyKey?: string;
  } = {},
): CultMeshOperationInvocationDescriptor {
  const operationId = typeof operation === "string" ? operation : operation.operationId;
  requireNonEmpty(operationId, "operationId");
  return {
    operationId,
    schemaId: options.schemaId ?? (typeof operation === "string" ? "" : operation.schemaId) ?? "",
    routeHint:
      options.routeHint ??
      (typeof operation === "string" ? undefined : operation.routeHint) ??
      cultMeshRouteHint(),
    idempotencyKey: options.idempotencyKey,
  };
}

export function cultMeshOperationInvocationRecord(
  invocation?: CultMeshOperationInvocationDescriptor,
  options: {
    fallbackOperationId?: string;
    fallbackSchemaId?: string;
    fallbackRouteHint?: CultMeshRouteHint;
    fallbackIdempotencyKey?: string;
  } = {},
): CultMeshOperationInvocationRecord {
  const route = cultMeshRouteRecord(invocation?.routeHint ?? options.fallbackRouteHint);
  return {
    operationId: nonBlankOr(invocation?.operationId, options.fallbackOperationId),
    schemaId: nonBlankOr(invocation?.schemaId, options.fallbackSchemaId),
    routeKind: route.kind,
    routeDescription: route.description,
    idempotencyKey: nonBlankOr(invocation?.idempotencyKey, options.fallbackIdempotencyKey),
  };
}

export function cultMeshOperationInvocationFromRecord(
  record: Partial<CultMeshOperationInvocationRecord>,
  options: {
    fallbackOperationId?: string;
    fallbackSchemaId?: string;
    fallbackRouteHint?: CultMeshRouteHint;
    fallbackIdempotencyKey?: string;
  } = {},
): CultMeshOperationInvocationDescriptor {
  const operationId = nonBlankOr(record.operationId, options.fallbackOperationId);
  requireNonEmpty(operationId, "operationId");
  const fallbackRoute = options.fallbackRouteHint ?? cultMeshRouteHint();
  const route = cultMeshRouteFromRecord(
    {
      kind: record.routeKind,
      description: record.routeDescription,
    },
    fallbackRoute,
  );
  return {
    operationId,
    schemaId: nonBlankOr(record.schemaId, options.fallbackSchemaId),
    routeHint: route,
    idempotencyKey: nonBlankOr(record.idempotencyKey, options.fallbackIdempotencyKey) || undefined,
  };
}

export function cultMeshOperationPayload(
  fields: Readonly<Record<string, string | number | boolean | undefined>> = {},
): CultMeshOperationPayload {
  const normalized: Record<string, string> = {};
  for (const [key, value] of Object.entries(fields)) {
    if (!key.trim() || value === undefined) {
      continue;
    }
    normalized[key] = String(value);
  }

  return {
    fields: Object.freeze({ ...normalized }),
    getString(key, defaultValue = "") {
      return normalized[key] ?? defaultValue;
    },
    getInt(key, defaultValue = 0) {
      const raw = normalized[key];
      if (raw === undefined || raw.trim() === "") {
        return defaultValue;
      }
      const parsed = Number.parseInt(raw, 10);
      return Number.isNaN(parsed) ? defaultValue : parsed;
    },
    getDouble(key, defaultValue = 0) {
      const raw = normalized[key];
      if (raw === undefined || raw.trim() === "") {
        return defaultValue;
      }
      const parsed = Number.parseFloat(raw);
      return Number.isNaN(parsed) ? defaultValue : parsed;
    },
    getBoolean(key, defaultValue = false) {
      const raw = normalized[key]?.toLowerCase();
      if (raw === "true" || raw === "1" || raw === "yes" || raw === "on") {
        return true;
      }
      if (raw === "false" || raw === "0" || raw === "no" || raw === "off") {
        return false;
      }
      return defaultValue;
    },
    with(key, value) {
      requireNonEmpty(key, "key");
      return cultMeshOperationPayload({
        ...normalized,
        [key]: value,
      });
    },
    toRecord() {
      return Object.freeze({ ...normalized });
    },
  };
}

export function cultMeshProjectionRecipe<TParameters, TResult>(
  projectionId: string,
  sources: readonly CultMeshProjectionSource[],
  projectProjection: (
    parameters: TParameters,
    context: CultMeshQueryContext,
  ) => Promise<TResult>,
  options: {
    routeHint?: CultMeshRouteHint;
    watchProjection?: (
      parameters: TParameters,
      context: CultMeshQueryContext,
      callback: (value: TResult) => void,
    ) => CultMeshUnsubscribe;
  } = {},
): CultMeshProjectionRecipe<TParameters, TResult> {
  return new CultMeshProjectionRecipe(
    projectionId,
    sources,
    projectProjection,
    options,
  );
}

export function cultMeshDescribeProjectionRecipe(
  recipe: {
    readonly projectionId: string;
    readonly routeHint: CultMeshRouteHint;
    readonly sources: readonly CultMeshProjectionSource[];
  },
): CultMeshProjectionRecipeDiagnostic {
  return {
    projectionId: recipe.projectionId,
    routeHint: recipe.routeHint,
    sources: [...recipe.sources],
  };
}

export function cultMeshDescribeSurface(
  surface:
    | {
        readonly queryId: string;
        readonly routeHint: CultMeshRouteHint;
        readonly sources: readonly CultMeshProjectionSource[];
      }
    | {
        readonly operationId: string;
      }
    | {
        readonly projectionId: string;
        readonly routeHint: CultMeshRouteHint;
        readonly sources: readonly CultMeshProjectionSource[];
      }
    | {
        readonly feedId: string;
        readonly routeHint: CultMeshRouteHint;
        readonly sources: readonly CultMeshProjectionSource[];
      }
    | {
        readonly documentId: string;
        readonly routeHint: CultMeshRouteHint;
        readonly sources: readonly CultMeshProjectionSource[];
      }
    | {
        readonly collectionId: string;
        readonly routeHint: CultMeshRouteHint;
        readonly sources: readonly CultMeshProjectionSource[];
      }
    | {
        readonly pointerId: string;
        readonly routeHint?: CultMeshRouteHint;
        readonly sources?: readonly CultMeshProjectionSource[];
      }
    | CultMeshNativeSliceViewDescriptor,
): CultMeshSurfaceDiagnostic {
  if ("queryId" in surface) {
    return cultMeshSurfaceDiagnostic("query", surface.queryId, {
      routeHint: surface.routeHint,
      sources: surface.sources,
    });
  }

  if ("operationId" in surface) {
    return cultMeshSurfaceDiagnostic("operation", surface.operationId);
  }

  if ("pointerId" in surface) {
    return cultMeshSurfaceDiagnostic("state-pointer", surface.pointerId, {
      routeHint: surface.routeHint,
      sources: surface.sources,
    });
  }

  if ("documentId" in surface) {
    return cultMeshSurfaceDiagnostic("document", surface.documentId, {
      routeHint: surface.routeHint,
      sources: surface.sources,
    });
  }

  if ("collectionId" in surface) {
    return cultMeshSurfaceDiagnostic("collection", surface.collectionId, {
      routeHint: surface.routeHint,
      sources: surface.sources,
    });
  }

  if ("viewId" in surface) {
    return cultMeshSurfaceDiagnostic("native-slice-view", surface.viewId, {
      routeHint: surface.route,
    });
  }

  if ("projectionId" in surface) {
    return cultMeshSurfaceDiagnostic("projection-recipe", surface.projectionId, {
      routeHint: surface.routeHint,
      sources: surface.sources,
    });
  }

  return cultMeshSurfaceDiagnostic("live-feed", surface.feedId, {
    routeHint: surface.routeHint,
    sources: surface.sources,
  });
}

export function cultMeshSurfaceDiagnostic(
  kind: CultMeshSurfaceKind,
  surfaceId: string,
  options: {
    routeHint?: CultMeshRouteHint;
    sources?: readonly CultMeshProjectionSource[];
  } = {},
): CultMeshSurfaceDiagnostic {
  requireNonEmpty(surfaceId, "surfaceId");
  return {
    kind,
    surfaceId,
    routeHint: options.routeHint ?? cultMeshRouteHint(),
    sources: [...(options.sources ?? [])],
  };
}

export function cultMeshDescribeSurfaceCatalog(
  catalogId: string,
  surfaces: readonly CultMeshSurfaceDiagnostic[],
): CultMeshSurfaceCatalogDiagnostic {
  requireNonEmpty(catalogId, "catalogId");
  return {
    catalogId,
    surfaces: surfaces.map(surface => cultMeshSurfaceDiagnostic(surface.kind, surface.surfaceId, {
      routeHint: surface.routeHint,
      sources: surface.sources,
    })),
  };
}

export function cultMeshFindSurface(
  catalog: CultMeshSurfaceCatalogDiagnostic,
  surfaceId: string,
): CultMeshSurfaceDiagnostic | undefined {
  requireNonEmpty(surfaceId, "surfaceId");
  return catalog.surfaces.find(surface => surface.surfaceId === surfaceId);
}

export function cultMeshSurfacesByKind(
  catalog: CultMeshSurfaceCatalogDiagnostic,
  kind: CultMeshSurfaceKind,
): CultMeshSurfaceDiagnostic[] {
  return catalog.surfaces
    .filter(surface => surface.kind === kind)
    .map(surface => cultMeshSurfaceDiagnostic(surface.kind, surface.surfaceId, {
      routeHint: surface.routeHint,
      sources: surface.sources,
    }));
}

export function cultMeshSurfaceCatalogIndex(
  catalog: CultMeshSurfaceCatalogDiagnostic,
): CultMeshSurfaceCatalogIndexDiagnostic {
  return {
    catalogId: catalog.catalogId,
    queries: cultMeshSurfacesByKind(catalog, "query"),
    projectionRecipes: cultMeshSurfacesByKind(catalog, "projection-recipe"),
    liveFeeds: cultMeshSurfacesByKind(catalog, "live-feed"),
    operations: cultMeshSurfacesByKind(catalog, "operation"),
    documents: cultMeshSurfacesByKind(catalog, "document"),
    collections: cultMeshSurfacesByKind(catalog, "collection"),
    statePointers: cultMeshSurfacesByKind(catalog, "state-pointer"),
    nativeSliceViews: cultMeshSurfacesByKind(catalog, "native-slice-view"),
  };
}

export function cultMeshNativeSliceColumn(
  name: string,
  valueType: string,
  elementSizeBytes: number,
): CultMeshNativeSliceColumn {
  requireNonEmpty(name, "name");
  requireNonEmpty(valueType, "valueType");
  if (!Number.isInteger(elementSizeBytes) || elementSizeBytes <= 0) {
    throw new Error("elementSizeBytes must be a positive integer.");
  }

  return { name, valueType, elementSizeBytes };
}

export function cultMeshNativeSliceView(
  viewId: string,
  schemaId: string,
  rowCount: number,
  columns: readonly CultMeshNativeSliceColumn[],
  options: { route?: CultMeshRouteHint; nativeHandle?: string } = {},
): CultMeshNativeSliceViewDescriptor {
  requireNonEmpty(viewId, "viewId");
  requireNonEmpty(schemaId, "schemaId");
  if (!Number.isInteger(rowCount) || rowCount < 0) {
    throw new Error("rowCount must be a non-negative integer.");
  }

  return {
    viewId,
    schemaId,
    rowCount,
    columns: [...columns],
    route: options.route ?? cultMeshRouteHint(),
    nativeHandle: options.nativeHandle,
  };
}

export function cultMeshDenseRowStrideBytes(
  view: CultMeshNativeSliceViewDescriptor,
): number {
  return view.columns.reduce((sum, column) => sum + column.elementSizeBytes, 0);
}

export function cultMeshFindNativeSliceColumn(
  view: CultMeshNativeSliceViewDescriptor,
  name: string,
): CultMeshNativeSliceColumn | undefined {
  requireNonEmpty(name, "name");
  return view.columns.find((column) => column.name === name);
}

export function cultMeshDescribeNativeSliceView(
  view: CultMeshNativeSliceViewDescriptor,
): CultMeshNativeSliceViewDiagnostic {
  return {
    viewId: view.viewId,
    schemaId: view.schemaId,
    rowCount: view.rowCount,
    columns: [...view.columns],
    route: view.route,
    nativeHandle: view.nativeHandle,
    denseRowStrideBytes: cultMeshDenseRowStrideBytes(view),
  };
}

export interface CultMeshNodeOptions {
  documents?: Iterable<AnyCultCacheDocumentDefinition>;
  bindings?: Iterable<CultNetDocumentBinding>;
  store?: CacheBackingStore;
  pullOnStart?: boolean;
}

export class CultMeshNode {
  public constructor(
    public readonly cache: CultCache,
    public readonly store: CacheBackingStore,
    public readonly documents: CultNetDocumentRegistry,
  ) {}

  public get<TDefinition extends AnyCultCacheDocumentDefinition>(
    definition: TDefinition,
    key: string,
  ): CultCacheDocumentValue<TDefinition> | undefined {
    return this.cache.get(definition, key);
  }

  public getRequired<TDefinition extends AnyCultCacheDocumentDefinition>(
    definition: TDefinition,
    key: string,
  ): CultCacheDocumentValue<TDefinition> {
    const value = this.get(definition, key);
    if (value === undefined) {
      throw new Error(`CultMesh node has no "${definition.type}" document at key "${key}".`);
    }

    return value;
  }

  public put<TDefinition extends AnyCultCacheDocumentDefinition>(
    definition: TDefinition,
    key: string,
    value: CultCacheDocumentValue<TDefinition>,
  ): Promise<CultCacheDocumentValue<TDefinition>> {
    return this.cache.put(definition, key, value);
  }

  public delete<TDefinition extends AnyCultCacheDocumentDefinition>(
    definition: TDefinition,
    key: string,
  ): Promise<boolean> {
    return this.cache.delete(definition, key);
  }

  public document<TDefinition extends AnyCultCacheDocumentDefinition>(
    definition: TDefinition,
    key: string,
    options: {
      documentId?: string;
      routeHint?: CultMeshRouteHint;
      pollMs?: number;
    } = {},
  ): CultMeshDocumentHandle<CultCacheDocumentValue<TDefinition>> {
    const documentId = options.documentId ?? `${definition.type}:${key}`;
    return cultMeshDocumentFromCache(this.cache, definition, key, { ...options, documentId });
  }

  public async syncDocumentFromPeerSnapshot<TDefinition extends AnyCultCacheDocumentDefinition>(
    peer: CultNetPeer | (() => CultNetPeer | Promise<CultNetPeer>),
    definition: TDefinition,
    key: string,
    options: {
      timeoutMs?: number;
      messageIdPrefix?: string;
    } = {},
  ): Promise<CultCacheDocumentValue<TDefinition>> {
    const schema = cultMeshSchemaFromDefinition(definition);
    const schemaId = schema.schemaId ?? schema.type;
    if (!schemaId) {
      throw new Error("CultMesh synced document requires a schema id or document type.");
    }
    const document = await requestCultNetRawSnapshotDocument(
      peer,
      [schemaId],
      key,
      {
        timeoutMs: options.timeoutMs,
        messageIdPrefix: options.messageIdPrefix ?? key,
      },
    );
    await this.documents.applyRawDocumentPutMessage(this.cache, {
      schemaVersion: "cultnet.document_put_raw.v0",
      messageId: options.messageIdPrefix ?? `sync:${key}`,
      document,
    });
    return this.cache.getRequired(definition, key);
  }

  public syncDocumentFromPublication<TDefinition extends AnyCultCacheDocumentDefinition>(
    source: CultMeshDocumentPublicationSource,
    definition: TDefinition,
    key: string,
    options: {
      timeoutMs?: number;
      messageIdPrefix?: string;
    } = {},
  ): Promise<CultCacheDocumentValue<TDefinition>> {
    return cultMeshSyncDocumentFromPublication(this, source, definition, key, options);
  }

  public syncDocumentsFromPublication(
    source: CultMeshDocumentPublicationSourceResolver,
    bindings: readonly CultMeshPublicationDocumentBinding[],
    options: {
      routeHint?: CultMeshRouteHint;
      timeoutMs?: number;
      pollMs?: number;
      messageIdPrefix?: string;
    } = {},
  ): Promise<CultMeshDocumentCatalog> {
    return cultMeshSyncDocumentsFromPublication(this, source, bindings, options);
  }

  public globalDocument<TDefinition extends AnyCultCacheDocumentDefinition>(
    definition: TDefinition,
    options: {
      documentId?: string;
      routeHint?: CultMeshRouteHint;
      pollMs?: number;
    } = {},
  ): CultMeshDocumentHandle<CultCacheDocumentValue<TDefinition>> {
    const documentId = options.documentId ?? `${definition.type}:global`;
    return cultMeshGlobalDocumentFromCache(this.cache, definition, { ...options, documentId });
  }

  public collection<TDefinition extends AnyCultCacheDocumentDefinition>(
    definition: TDefinition,
    options: {
      collectionId?: string;
      routeHint?: CultMeshRouteHint;
      pollMs?: number;
    } = {},
  ): CultMeshCollectionHandle<CultCacheDocumentValue<TDefinition>> {
    const collectionId = options.collectionId ?? definition.type;
    return cultMeshCollectionFromCache(this.cache, definition, { ...options, collectionId });
  }

  public async flush(soft = false): Promise<void> {
    const stamps = await this.store.pushAll?.(this.cache.storedSnapshot(), { soft });
    if (stamps && typeof stamps === "object") {
      await this.cache.adoptStoredStamps(stamps);
    }
  }
}

export class CultMeshVerseCatalog<TVerse = unknown> {
  readonly #verses = new Map<string, TVerse>();
  readonly #subscribers = new Set<(verse: TVerse) => void>();

  public get verses(): readonly TVerse[] {
    return [...this.#verses.entries()]
      .sort(([left], [right]) => left.localeCompare(right))
      .map(([, verse]) => verse);
  }

  public watch(callback: (verse: TVerse) => void): () => void {
    this.#subscribers.add(callback);
    return () => {
      this.#subscribers.delete(callback);
    };
  }

  public upsert(verseId: string, verse: TVerse): void {
    requireNonEmpty(verseId, "verseId");
    this.#verses.set(verseId, verse);
    for (const subscriber of [...this.#subscribers]) {
      subscriber(verse);
    }
  }

  public get(verseId: string): TVerse | undefined {
    requireNonEmpty(verseId, "verseId");
    return this.#verses.get(verseId);
  }
}

export interface CultMeshPeerCard {
  peerId: string;
  verseId: string;
  endpoints: readonly string[];
  roles?: readonly string[];
  shardIds?: readonly string[];
  authorityLeaseId?: string;
}

/**
 * A document put as `onDocumentPutRaw` receives it. `decoded` says which read the payload is ready for: `true` when the
 * registry held a definition for `schemaId` and `payload` is the document read through it; `false` when it did not, and
 * `payload` is the opaque `DocumentPayload`, untouched, for a handler that holds the definition itself to read with
 * `decodeDocumentPayload`. Narrowing on `decoded` needs no cast in either branch.
 */
export type CultMeshRudpDocumentPut = {
  schemaId: string;
  recordKey: string;
  storedAt: string;
  sourceRuntimeId: string | null;
  sourceAgentId: string | null;
  sourceRole: string | null;
  tags: string[];
  remote: {
    address: string;
    family: string;
    port: number;
  };
} & (
  | { readonly decoded: true; readonly payload: unknown }
  | { readonly decoded: false; readonly payload: DocumentPayload }
);

/** The peer a write arrived from: the datagram's source, nothing the peer claimed. */
export interface CultMeshRemoteWritePeer {
  address: string;
  family: string;
  port: number;
}

export type CultMeshRemoteWriteOperation = "put" | "delete";

/**
 * One peer write as the authority sees it. `schemaId` is the canonical id the registry resolved for the write (the id
 * as sent when no binding takes it), never an alias the peer used when a binding resolves it. `shardId` and
 * `shardEpoch` are as a put carried them, `null` when it sent none (always `null` for a delete, which has none); a
 * put carrying either with the wrong type is refused before any authority is asked.
 */
export interface CultMeshRemoteWriteRequest {
  peer: CultMeshRemoteWritePeer;
  operation: CultMeshRemoteWriteOperation;
  schemaId: string;
  recordKey: string;
  shardId: string | null;
  shardEpoch: number | null;
}

export interface CultMeshRemoteWriteDecision {
  granted: boolean;
  /** Told to the refused peer after `write_not_authorized:`; keep it free of anything secret. */
  reason?: string;
}

/**
 * The one question a document server asks before it applies a peer's put or delete (C# `ICultNetRemoteWriteAuthority`).
 * A server with no authority refuses every peer write; one whose authority throws, rejects or answers anything but
 * `granted: true` refuses too.
 */
export interface CultMeshRemoteWriteAuthority {
  decide(request: CultMeshRemoteWriteRequest): CultMeshRemoteWriteDecision | Promise<CultMeshRemoteWriteDecision>;
}

/**
 * Grants every peer write. For a host that has already authenticated its peers, or a test rig: it is an explicit
 * choice because serving without an authority refuses writes.
 */
export class CultMeshGrantAllWrites implements CultMeshRemoteWriteAuthority {
  decide(): CultMeshRemoteWriteDecision {
    return { granted: true };
  }
}

/** A delete as `onDocumentDeleteRaw` receives it, after the authority granted it. */
export interface CultMeshRudpDocumentDelete {
  messageId: string;
  schemaId: string;
  recordKey: string;
  remote: CultMeshRemoteWritePeer;
}

export interface CultMeshRudpDocumentReceipt<TDefinition extends AnyCultCacheDocumentDefinition = AnyCultCacheDocumentDefinition> {
  binding: CultNetDocumentBinding<TDefinition>;
  recordKey: string;
  value: CultCacheDocumentValue<TDefinition>;
  messageId?: string;
  sourceRuntimeId?: string;
  sourceAgentId?: string;
  sourceRole?: string;
  tags?: string[];
}

/**
 * Options for `CultMesh.createRudpDocumentServer`.
 *
 * The server fragments its replies by `maxFragmentBytes` (default
 * `CULTMESH_RUDP_DOCUMENT_SERVER_DEFAULT_MAX_FRAGMENT_BYTES`) and sends no
 * reply larger than `maxPayloadBytes`. A put is judged by what serving it
 * would send, not by the size of its own frame: a put whose snapshot reply
 * could never be sent within those limits, 65535 fragments and
 * `maxPendingReliablePackets`, is refused before `onDocumentPutRaw` sees it:
 * `onError` receives a `CultMeshRudpUnservableDocumentError` and the peer a
 * `cultnet.error.v0`.
 *
 * The snapshot reply is sized from the record `documents` would store for the
 * put, serving it alone. The judgement is exact only for an application whose
 * `onDocumentPutRaw` stores the put through that registry
 * (`applyRawDocumentPutMessage`) and whose `getCache` serves that store; a
 * handler that stores another record is judged by the registry's record, not
 * its own. A receipt is not part of the judgement: whether one is sent is the
 * handler's to decide after it stores the put.
 *
 * A reply that cannot be sent all the same, such as a receipt larger than
 * `maxPayloadBytes`, reaches `onError`, and the peer receives a
 * `cultnet.error.v0` in its place.
 */
export interface CultMeshRudpDocumentServerOptions extends CultMeshRudpSocketOptions {
  documents: CultNetDocumentRegistry;
  getCache?: () => Promise<CultCache> | CultCache;
  onError?: (error: Error) => void;
  /**
   * Who may put and delete. Without it every peer put and delete is refused with a typed `write_not_authorized`
   * (and `onDocumentPutRaw` is never called); pass `new CultMeshGrantAllWrites()` to accept them all. The authority is
   * asked before the document is sized, resolved or decoded.
   */
  writeAuthority?: CultMeshRemoteWriteAuthority;
  /**
   * How long the write authority has to answer before the write is refused (default
   * `CULTMESH_RUDP_DOCUMENT_SERVER_DEFAULT_DECIDE_TIMEOUT_MS`). A `decide()` that never settles is a refusal like any
   * other, so it cannot hold up the frames that follow it on the session.
   */
  writeAuthorityTimeoutMs?: number;
  onDocumentPutRaw?: (document: CultMeshRudpDocumentPut) =>
    | CultMeshRudpDocumentReceipt
    | void
    | Promise<CultMeshRudpDocumentReceipt | void>;
  /** Applies a delete the authority granted. Without it a granted delete is answered with a text refusal. */
  onDocumentDeleteRaw?: (request: CultMeshRudpDocumentDelete) => void | Promise<void>;
  onOperationRequest?: (
    request: CultNetOperationRequestMessage,
    session: CultMeshRudpServerSession,
  ) => CultNetOperationResponseMessage | Promise<CultNetOperationResponseMessage>;
  onSessionClosed?: (session: CultMeshRudpServerSession) => void | Promise<void>;
  wireContract?: CultNetWireContract;
  sessionTimeoutMs?: number;
  maxSessions?: number;
}

/** A write authority that has not answered in this long has refused the write. */
export const CULTMESH_RUDP_DOCUMENT_SERVER_DEFAULT_DECIDE_TIMEOUT_MS = 5_000;

/**
 * How many consecutive refused frames of one kind a `createRudpDocumentServer` session may send before it is
 * ended: undecodable frames (reset by any frame that decodes) and deletes the write authority refuses (reset by any
 * decoded frame that is not a refused delete). Fewer are answered with a typed refusal and the session is kept; the
 * frame that reaches this number is answered too, then the session ends. The same number is the cap in every runtime.
 */
export const CULTMESH_RUDP_DOCUMENT_SERVER_MAX_CONSECUTIVE_REFUSED_FRAMES = 8;
/** How long a session whose capped frame was answered waits for the peer to acknowledge the answers before it ends anyway. */
const CULTMESH_RUDP_DOCUMENT_SERVER_CAPPED_ANSWER_GRACE_MS = 2000;

/** Replies larger than one fragment are split into fragments of at most this many bytes. */
export const CULTMESH_RUDP_DOCUMENT_SERVER_DEFAULT_MAX_FRAGMENT_BYTES = 1200;

const RUDP_MAX_FRAGMENTS_PER_MESSAGE = 0xffff;

/** CultNet parses no message id shorter than one character, so no reply is smaller. */
const SHORTEST_MESSAGE_ID = "0";

/**
 * A put the document server refused because it could never serve the document:
 * the snapshot reply carrying it alone (`responseBytes`) would exceed the
 * server's reply limits.
 */
export class CultMeshRudpUnservableDocumentError extends Error {
  constructor(
    readonly messageId: string,
    readonly recordKey: string,
    readonly responseBytes: number,
    readonly maxPayloadBytes: number | undefined,
    readonly fragmentCount: number,
    readonly maxFragmentCount: number,
  ) {
    // The sentence names sizes only: it is sent to the peer, and a record key of
    // any length would make the refusal itself too large to send.
    super(
      `Document can never be served: its reply is ${responseBytes} bytes in `
      + `${fragmentCount} fragments; limits are ${maxPayloadBytes ?? "unbounded"} bytes and `
      + `${maxFragmentCount} fragments.`,
    );
    this.name = "CultMeshRudpUnservableDocumentError";
  }
}

export interface CultMeshRudpServerSession {
  readonly sessionId: string;
  readonly remote: { address: string; family: string; port: number };
  readonly connectPayload?: Uint8Array;
  send(message: CultNetMessage): void;
}

export interface CultMeshRudpDocumentServer {
  readonly bind: { host: string; port: number };
  /**
   * Datagrams that could not be sent to a peer. Each is that peer's lost datagram: a
   * reliable packet stays pending and is resent, and no other peer is affected. A datagram
   * that can never be sent as built is not counted here: it ends that peer's session.
   */
  readonly sendFailures: number;
  start(): Promise<void>;
  close(): void;
}

/**
 * A write the peer refused: the typed `cultnet.error.v0` it answered with (`write_not_authorized`,
 * `message_invalid`, ...), whichever of the transport ack and the result frame came first.
 */
export class CultMeshRudpWriteRefusedError extends Error {
  readonly code: string | undefined;
  readonly response: Extract<CultNetMessage, { schemaVersion: "cultnet.error.v0" | "cultnet.error.v1" }>;
  constructor(response: Extract<CultNetMessage, { schemaVersion: "cultnet.error.v0" | "cultnet.error.v1" }>) {
    super(response.error);
    this.name = "CultMeshRudpWriteRefusedError";
    this.code = response.code ?? undefined;
    this.response = response;
  }
}

/**
 * Nothing settled the write (write-receipt.md, "unconfirmed"): the result window ran out with no answer, the
 * session ended first, or the client's own send failed. Not success and not refusal; a caller that needs admission treats it as not admitted.
 */
export class CultMeshRudpWriteUnconfirmedError extends Error {
  readonly reason: WriteUnconfirmedReason;
  readonly messageId: string;
  constructor(messageId: string, reason: WriteUnconfirmedReason) {
    super(`Write ${messageId} was not confirmed: ${reason}.`);
    this.name = "CultMeshRudpWriteUnconfirmedError";
    this.reason = reason;
    this.messageId = messageId;
  }
}

export interface CultMeshRudpDocumentPublishOptions extends CultMeshRudpPeerOptions {
  /**
   * How long, counted from the send, the put may wait for its result frame. A reliable-transport ack is not
   * admission; the outcome is the peer's result frame. Default: 5000 ms against a server whose hello lists the
   * write-receipt frames, 500 ms otherwise. A put nothing settled within the window is unconfirmed, never
   * published, whatever the server advertised: only a `write_admitted` is admission. The send itself is also
   * bounded by the window (`flushTimeoutMs` is the upper bound); a send not acknowledged by then is
   * unconfirmed as `local_send_failed`.
   */
  resultWindowMs?: number;
  /**
   * Declare the write-receipt capability: send a hello listing `cultnet.write_admitted.v0` and `cultnet.error.v1`
   * before the put. A server that lists both back is receipt-capable: the put then resolves only on its
   * `write_admitted`, rejects with `CultMeshRudpWriteRefusedError` on its `error.v1`, and rejects with
   * `CultMeshRudpWriteUnconfirmedError` when nothing settles it. Unset, no hello is sent and the server answers
   * as it always did.
   */
  writeReceipts?: boolean;
  /** With `writeReceipts`, how long to wait for the server's hello before treating it as legacy. Default 500 ms. */
  helloWaitMs?: number;
  /**
   * Send the put and report only that it was sent: no hello, no wait for a result frame. Resolves `"sent"` once the
   * transport has acknowledged the put (`flushTimeoutMs`), rejects `CultMeshRudpWriteUnconfirmedError`
   * (`local_send_failed`) if it cannot be sent, and never resolves `"admitted"`: whether the server applied or
   * refused it is unknown. For callers whose server cannot answer a write yet. Opt-in per call; not combinable with
   * `writeReceipts`.
   */
  sendOnly?: boolean;
  messageId?: string;
  sourceRuntimeId?: string;
  sourceAgentId?: string;
  sourceRole?: string;
  tags?: string[];
  flushTimeoutMs?: number;
}

export interface CultMeshRudpDocumentReceiptOptions extends CultMeshRudpDocumentPublishOptions {
  receiptTimeoutMs?: number;
}

export interface CultMeshRudpEndpoint {
  host: string;
  port: number;
  uri: string;
}

export interface CultMeshRudpSocketOptions {
  /**
   * Local address to bind. Unset, a server binds loopback, and a client binds
   * loopback for a loopback endpoint and the unspecified address of the
   * endpoint's family otherwise, so it can reach a remote host.
   */
  bindHost?: string;
  bindPort?: number;
  socket?: Socket;
  initialSequence?: number;
  resendDelayMs?: number;
  resendPollMs?: number;
  transportId?: string;
  maxPayloadBytes?: number;
  maxFragmentBytes?: number;
  maxPendingReliablePackets?: number;
  reconnectPolicy?: CultNetReconnectPolicy;
}

export interface CultMeshAuthorizedRudpSocketOptions
  extends CultMeshRudpSocketOptions {
  shardId?: string;
  at?: Date;
}

export interface CultMeshRudpPeerOptions extends CultMeshRudpSocketOptions {
  connectPayload?: Uint8Array;
  connectTimeoutMs?: number;
  wireContract?: CultNetWireContract;
}

export interface CultMeshAuthorizedRudpPeerOptions
  extends CultMeshRudpPeerOptions {
  shardId?: string;
  at?: Date;
}

export class CultMeshPeerCatalog {
  readonly #peers = new Map<string, CultMeshPeerCard>();
  readonly #subscribers = new Set<(peer: CultMeshPeerCard) => void>();

  public get peers(): readonly CultMeshPeerCard[] {
    return [...this.#peers.values()].sort((left, right) =>
      left.peerId.localeCompare(right.peerId),
    );
  }

  public watch(callback: (peer: CultMeshPeerCard) => void): () => void {
    this.#subscribers.add(callback);
    return () => {
      this.#subscribers.delete(callback);
    };
  }

  public upsert(peer: CultMeshPeerCard): void {
    requireNonEmpty(peer.peerId, "peer.peerId");
    requireNonEmpty(peer.verseId, "peer.verseId");
    this.#peers.set(peer.peerId, peer);
    for (const subscriber of [...this.#subscribers]) {
      subscriber(peer);
    }
  }

  public get(peerId: string): CultMeshPeerCard | undefined {
    requireNonEmpty(peerId, "peerId");
    return this.#peers.get(peerId);
  }

  public find(verseId: string, role?: string): readonly CultMeshPeerCard[] {
    requireNonEmpty(verseId, "verseId");
    return this.peers.filter(
      (peer) =>
        peer.verseId === verseId &&
        (!role || peer.roles?.includes(role) === true),
    );
  }

  public findAuthorized(
    verseId: string,
    role: string,
    leases: CultMeshAuthorityLeaseCatalog,
    shardId?: string,
    at = new Date(),
  ): readonly CultMeshPeerCard[] {
    requireNonEmpty(verseId, "verseId");
    requireNonEmpty(role, "role");
    return this.find(verseId, role).filter((peer) =>
      leases.isAuthorized(peer, role, shardId, at),
    );
  }

  public firstAuthorized(
    verseId: string,
    role: string,
    leases: CultMeshAuthorityLeaseCatalog,
    shardId?: string,
    at = new Date(),
  ): CultMeshPeerCard | undefined {
    return this.findAuthorized(verseId, role, leases, shardId, at)[0];
  }
}

export interface CultMeshAuthorityLease {
  leaseId: string;
  verseId: string;
  peerId: string;
  roles: readonly string[];
  shardIds?: readonly string[];
  validFrom: Date;
  expiresAt: Date;
  issuerRuntimeId?: string;
  authorityEpoch?: number;
  signature?: string;
  revoked?: boolean;
}

export type CultMeshAuthorityLeaseVerifier = (lease: CultMeshAuthorityLease) => boolean;

export interface CultMeshAuthorityLeaseCatalogOptions {
  readonly signatureVerifier?: CultMeshAuthorityLeaseVerifier;
  readonly allowUnsignedLocalLeases?: boolean;
}

export class CultMeshHmacAuthorityLeaseVerifier {
  readonly #keysByIssuer = new Map<string, Buffer>();

  public constructor(keysByIssuer: Record<string, Uint8Array | string>) {
    for (const [issuer, key] of Object.entries(keysByIssuer)) {
      requireNonEmpty(issuer, "issuer");
      this.#keysByIssuer.set(
        issuer,
        typeof key === "string" ? Buffer.from(key, "utf8") : Buffer.from(key),
      );
    }
  }

  public static canonicalPayload(lease: CultMeshAuthorityLease): Uint8Array {
    return encodeWireValue([
      "cultmesh.authority_lease.v1",
      lease.leaseId,
      lease.verseId,
      lease.peerId,
      [...lease.roles],
      lease.validFrom.toISOString(),
      lease.expiresAt.toISOString(),
      [...(lease.shardIds ?? [])],
      lease.issuerRuntimeId ?? "local",
      lease.authorityEpoch ?? 0,
    ]);
  }

  public sign(lease: CultMeshAuthorityLease): string {
    const issuer = lease.issuerRuntimeId ?? "local";
    const key = this.#keysByIssuer.get(issuer);
    if (!key) {
      throw new Error(`No HMAC lease key registered for issuer '${issuer}'.`);
    }
    const digest = createHmac("sha256", key)
      .update(CultMeshHmacAuthorityLeaseVerifier.canonicalPayload(lease))
      .digest("base64url");
    return `hmac-sha256:${digest}`;
  }

  public issue(lease: CultMeshAuthorityLease): CultMeshAuthorityLease {
    return { ...lease, signature: this.sign(lease) };
  }

  public verify(lease: CultMeshAuthorityLease): boolean {
    if (!lease.signature || lease.signature.trim().length === 0) {
      return false;
    }
    let expected: string;
    try {
      expected = this.sign(lease);
    } catch {
      return false;
    }
    const actualBuf = Buffer.from(lease.signature, "utf8");
    const expectedBuf = Buffer.from(expected, "utf8");
    return actualBuf.length === expectedBuf.length && timingSafeEqual(actualBuf, expectedBuf);
  }
}

function leaseScopeKey(verseId: string, peerId: string): string {
  return JSON.stringify([verseId, peerId]);
}

export class CultMeshAuthorityLeaseCatalog {
  readonly #leases = new Map<string, CultMeshAuthorityLease>();
  readonly #revokedLeaseIds = new Set<string>();
  readonly #maxEpochByScope = new Map<string, number>();
  readonly #subscribers = new Set<(lease: CultMeshAuthorityLease) => void>();
  readonly #signatureVerifier?: CultMeshAuthorityLeaseVerifier;
  readonly #allowUnsignedLocalLeases: boolean;

  public constructor(options: CultMeshAuthorityLeaseCatalogOptions = {}) {
    this.#signatureVerifier = options.signatureVerifier;
    this.#allowUnsignedLocalLeases = options.allowUnsignedLocalLeases ?? false;
  }

  public get leases(): readonly CultMeshAuthorityLease[] {
    return [...this.#leases.values()].sort((left, right) =>
      left.leaseId.localeCompare(right.leaseId),
    );
  }

  public watch(callback: (lease: CultMeshAuthorityLease) => void): () => void {
    this.#subscribers.add(callback);
    return () => {
      this.#subscribers.delete(callback);
    };
  }

  public revoke(leaseId: string): boolean {
    requireNonEmpty(leaseId, "leaseId");
    const existed = this.#leases.has(leaseId);
    this.#revokedLeaseIds.add(leaseId);
    return existed;
  }

  public upsert(lease: CultMeshAuthorityLease): void {
    requireNonEmpty(lease.leaseId, "lease.leaseId");
    requireNonEmpty(lease.verseId, "lease.verseId");
    requireNonEmpty(lease.peerId, "lease.peerId");
    if (lease.expiresAt <= lease.validFrom) {
      throw new Error("CultMesh authority lease expiry must be after validFrom.");
    }
    if (lease.authorityEpoch !== undefined && (!Number.isInteger(lease.authorityEpoch) || lease.authorityEpoch < 0)) {
      throw new RangeError("CultMesh authority lease authorityEpoch must be a non-negative integer.");
    }

    // Verify proof/signature BEFORE mutating #maxEpochByScope, #revokedLeaseIds, or #leases.
    if (this.#signatureVerifier) {
      if (!lease.signature || lease.signature.trim().length === 0 || !this.#signatureVerifier(lease)) {
        throw new Error("CultMesh authority lease failed signature verification.");
      }
    } else if (!this.#allowUnsignedLocalLeases) {
      throw new Error(
        "CultMesh authority lease catalog requires a signatureVerifier unless allowUnsignedLocalLeases is enabled.",
      );
    }

    if (!this.#allowUnsignedLocalLeases && lease.authorityEpoch === undefined) {
      throw new Error("CultMesh authority lease requires authorityEpoch unless allowUnsignedLocalLeases is enabled.");
    }

    if (lease.authorityEpoch !== undefined) {
      const scopeKey = leaseScopeKey(lease.verseId, lease.peerId);
      const previousEpoch = this.#maxEpochByScope.get(scopeKey);
      if (previousEpoch !== undefined && lease.authorityEpoch < previousEpoch) {
        throw new Error("CultMesh authority lease authorityEpoch must not regress.");
      }
      this.#maxEpochByScope.set(scopeKey, lease.authorityEpoch);
    }
    if (lease.revoked) {
      this.#revokedLeaseIds.add(lease.leaseId);
    }

    this.#leases.set(lease.leaseId, lease);
    for (const subscriber of [...this.#subscribers]) {
      subscriber(lease);
    }
  }

  public get(leaseId: string): CultMeshAuthorityLease | undefined {
    requireNonEmpty(leaseId, "leaseId");
    return this.#leases.get(leaseId);
  }

  public isAuthorized(
    peer: CultMeshPeerCard,
    role: string,
    shardId?: string,
    at = new Date(),
  ): boolean {
    requireNonEmpty(role, "role");
    if (!peer.authorityLeaseId) {
      return false;
    }

    const lease = this.#leases.get(peer.authorityLeaseId);
    if (!lease) {
      return false;
    }
    if (lease.revoked || this.#revokedLeaseIds.has(lease.leaseId)) {
      return false;
    }
    if (lease.authorityEpoch !== undefined) {
      if (!Number.isInteger(lease.authorityEpoch) || lease.authorityEpoch < 0) {
        return false;
      }
      const scopeKey = leaseScopeKey(lease.verseId, lease.peerId);
      const maxEpoch = this.#maxEpochByScope.get(scopeKey);
      if (maxEpoch !== undefined && lease.authorityEpoch < maxEpoch) {
        return false;
      }
    } else if (!this.#allowUnsignedLocalLeases) {
      return false;
    }

    if (this.#signatureVerifier) {
      if (!lease.signature || lease.signature.trim().length === 0) {
        return false;
      }
      if (!this.#signatureVerifier(lease)) {
        return false;
      }
    } else if (!this.#allowUnsignedLocalLeases) {
      return false;
    }

    return (
      at >= lease.validFrom &&
      at < lease.expiresAt &&
      lease.verseId === peer.verseId &&
      lease.peerId === peer.peerId &&
      lease.roles.includes(role) &&
      peer.roles?.includes(role) === true &&
      (!shardId ||
        !lease.shardIds ||
        lease.shardIds.length === 0 ||
        lease.shardIds.includes(shardId))
    );
  }
}

export type CultMeshStreamKind = "audio" | "video" | "tensor" | "bytes";

export type CultMeshStreamBodyTransport =
  | "shared-memory"
  | "shared-d3d12-texture"
  | "shared-d3d11-texture"
  | "dma-buf"
  | "iosurface"
  | "ahardwarebuffer"
  | "cultcache-page"
  | "inline-bytes";

export type CultMeshStreamAccess = "read" | "write" | "read-write";

export interface CultMeshStreamClock {
  clockDomainId: string;
  sourceId?: string;
  sampleRate?: number;
  offsetToVerseTimeNs?: number;
  confidence?: number;
  evidenceKind?: string;
}

export interface CultMeshAudioStreamFormat {
  sampleRate: number;
  channels: number;
  sampleFormat: "float32" | "int16" | "int24" | "int32";
  framesPerPacket?: number;
}

export interface CultMeshVideoStreamFormat {
  width: number;
  height: number;
  pixelFormat: string;
  framesPerSecond?: number;
  planeCount?: number;
}

export interface CultMeshStreamDescriptor {
  streamId: string;
  verseId: string;
  ownerPeerId: string;
  kind: CultMeshStreamKind;
  label?: string;
  clock: CultMeshStreamClock;
  audio?: CultMeshAudioStreamFormat;
  video?: CultMeshVideoStreamFormat;
  preferredTransports: readonly CultMeshStreamBodyTransport[];
  requiredAccess?: CultMeshStreamAccess;
  maxInFlightFrames?: number;
  metadataSchemaId?: string;
}

export interface CultMeshStreamConsumerProfile {
  peerId: string;
  verseId: string;
  supportedTransports: readonly CultMeshStreamBodyTransport[];
  acceptedKinds?: readonly CultMeshStreamKind[];
  canImportGpuHandles?: boolean;
  canMapSharedMemory?: boolean;
  maxInFlightFrames?: number;
}

export interface CultMeshStreamNegotiation {
  streamId: string;
  producerPeerId: string;
  consumerPeerId: string;
  transport: CultMeshStreamBodyTransport;
  access: CultMeshStreamAccess;
  maxInFlightFrames: number;
  copyBudget: "zero-copy-target" | "one-copy-fallback" | "opaque-runtime";
}

export interface CultMeshStreamFrameHandle {
  streamId: string;
  sequence: bigint;
  timestampNs: bigint;
  durationNs?: bigint;
  transport: CultMeshStreamBodyTransport;
  byteLength?: number;
  nativeHandle?: string;
  resourceKey?: string;
  pageRef?: string;
  fenceHandle?: string;
  fenceValue?: bigint;
  unavoidableCopyCount?: number;
  metadata?: Record<string, unknown>;
}

export class CultMeshStreamCatalog {
  readonly #streams = new Map<string, CultMeshStreamDescriptor>();
  readonly #latestFrames = new Map<string, CultMeshStreamFrameHandle>();
  readonly #streamSubscribers = new Set<(stream: CultMeshStreamDescriptor) => void>();
  readonly #frameSubscribers = new Set<(frame: CultMeshStreamFrameHandle) => void>();

  public get streams(): readonly CultMeshStreamDescriptor[] {
    return [...this.#streams.values()].sort((left, right) =>
      left.streamId.localeCompare(right.streamId),
    );
  }

  public watch(callback: (stream: CultMeshStreamDescriptor) => void): () => void {
    this.#streamSubscribers.add(callback);
    return () => {
      this.#streamSubscribers.delete(callback);
    };
  }

  public watchFrames(callback: (frame: CultMeshStreamFrameHandle) => void): () => void {
    this.#frameSubscribers.add(callback);
    return () => {
      this.#frameSubscribers.delete(callback);
    };
  }

  public declare(stream: CultMeshStreamDescriptor): CultMeshStreamDescriptor {
    requireNonEmpty(stream.streamId, "stream.streamId");
    requireNonEmpty(stream.verseId, "stream.verseId");
    requireNonEmpty(stream.ownerPeerId, "stream.ownerPeerId");
    requireNonEmpty(stream.clock.clockDomainId, "stream.clock.clockDomainId");
    if (stream.preferredTransports.length === 0) {
      throw new Error("stream.preferredTransports must not be empty.");
    }

    this.#streams.set(stream.streamId, stream);
    for (const subscriber of [...this.#streamSubscribers]) {
      subscriber(stream);
    }
    return stream;
  }

  public get(streamId: string): CultMeshStreamDescriptor | undefined {
    requireNonEmpty(streamId, "streamId");
    return this.#streams.get(streamId);
  }

  public find(
    verseId: string,
    kind?: CultMeshStreamKind,
  ): readonly CultMeshStreamDescriptor[] {
    requireNonEmpty(verseId, "verseId");
    return this.streams.filter(
      (stream) => stream.verseId === verseId && (!kind || stream.kind === kind),
    );
  }

  public negotiate(
    streamId: string,
    consumer: CultMeshStreamConsumerProfile,
  ): CultMeshStreamNegotiation {
    const stream = this.get(streamId);
    if (!stream) {
      throw new Error(`Unknown CultMesh stream '${streamId}'.`);
    }

    if (consumer.verseId !== stream.verseId) {
      throw new Error("stream and consumer must belong to the same Verse.");
    }

    if (
      consumer.acceptedKinds &&
      !consumer.acceptedKinds.includes(stream.kind)
    ) {
      throw new Error(`consumer does not accept ${stream.kind} streams.`);
    }

    const transport = stream.preferredTransports.find((candidate) =>
      consumer.supportedTransports.includes(candidate),
    );
    if (!transport) {
      throw new Error("stream and consumer have no compatible body transport.");
    }

    return {
      streamId: stream.streamId,
      producerPeerId: stream.ownerPeerId,
      consumerPeerId: consumer.peerId,
      transport,
      access: stream.requiredAccess ?? "read",
      maxInFlightFrames: Math.min(
        stream.maxInFlightFrames ?? Number.MAX_SAFE_INTEGER,
        consumer.maxInFlightFrames ?? Number.MAX_SAFE_INTEGER,
      ),
      copyBudget: copyBudgetFor(transport),
    };
  }

  public publishFrame(frame: CultMeshStreamFrameHandle): CultMeshStreamFrameHandle {
    requireNonEmpty(frame.streamId, "frame.streamId");
    if (!this.#streams.has(frame.streamId)) {
      throw new Error(`Unknown CultMesh stream '${frame.streamId}'.`);
    }

    this.#latestFrames.set(frame.streamId, frame);
    for (const subscriber of [...this.#frameSubscribers]) {
      subscriber(frame);
    }
    return frame;
  }

  public latestFrame(streamId: string): CultMeshStreamFrameHandle | undefined {
    requireNonEmpty(streamId, "streamId");
    return this.#latestFrames.get(streamId);
  }
}

export class CultMesh {
  public static vec2(x: number, y: number): CultMeshVec2 {
    return cultMeshVec2(x, y);
  }

  public static rect(min: CultMeshVec2, max: CultMeshVec2): CultMeshRect {
    return cultMeshRect(min, max);
  }

  public static rectFromBounds(
    minX: number,
    minY: number,
    maxX: number,
    maxY: number,
  ): CultMeshRect {
    return cultMeshRectFromBounds(minX, minY, maxX, maxY);
  }

  public static viewportRequest(
    viewport: CultMeshRect,
    controlledEntityIndices?: readonly number[],
  ): CultMeshViewportRequest {
    return cultMeshViewportRequest(viewport, controlledEntityIndices);
  }

  public static routeHint(
    kind: CultMeshLocalityKind = "automatic",
    description?: string,
  ): CultMeshRouteHint {
    return cultMeshRouteHint(kind, description);
  }

  public static routeRecord(routeHint?: CultMeshRouteHint): CultMeshRouteRecord;
  public static routeRecord(kind?: string, description?: string): CultMeshRouteRecord;
  public static routeRecord(
    routeOrKind?: CultMeshRouteHint | string,
    description = "",
  ): CultMeshRouteRecord {
    return typeof routeOrKind === "string" || routeOrKind === undefined
      ? cultMeshRouteRecord(routeOrKind, description)
      : cultMeshRouteRecord(routeOrKind);
  }

  public static routeFromRecord(
    record: Partial<CultMeshRouteRecord>,
    fallback: CultMeshRouteHint = cultMeshRouteHint(),
  ): CultMeshRouteHint {
    return cultMeshRouteFromRecord(record, fallback);
  }

  public static authorityClaim(
    role: string,
    options: { shardId?: string; leaseId?: string } = {},
  ): CultMeshAuthorityClaim {
    return cultMeshAuthorityClaim(role, options);
  }

  public static verseContext(
    verseId: string,
    runtimeId: string,
    options: {
      routeHint?: CultMeshRouteHint;
      claims?: readonly CultMeshAuthorityClaim[];
    } = {},
  ): CultMeshVerseContext {
    return cultMeshVerseContext(verseId, runtimeId, options);
  }

  public static verse(
    verseId: string,
    runtimeId: string,
    options: {
      routeHint?: CultMeshRouteHint;
      claims?: readonly CultMeshAuthorityClaim[];
    } = {},
  ): CultMeshVerse {
    return cultMeshVerse(verseId, runtimeId, options);
  }

  public static async connectVerse(
    verseId: string,
    runtimeId: string,
    options: {
      routeHint?: CultMeshRouteHint;
      claims?: readonly CultMeshAuthorityClaim[];
    } = {},
  ): Promise<CultMeshVerse> {
    return cultMeshVerse(verseId, runtimeId, options);
  }

  public static operationContextFromVerse(
    context: CultMeshVerseContext,
    options: { idempotencyKey?: string } = {},
  ): CultMeshOperationContext {
    return cultMeshOperationContextFromVerse(context, options);
  }

  public static queryContextFromVerse(
    context: CultMeshVerseContext,
  ): CultMeshQueryContext {
    return cultMeshQueryContextFromVerse(context);
  }

  public static bindOperation<TRequest, TResponse>(
    verse: CultMeshVerseContext | CultMeshVerse,
    operation: CultMeshOperationHandle<TRequest, TResponse>,
  ): CultMeshBoundOperationHandle<TRequest, TResponse> {
    return cultMeshBindOperation(verse, operation);
  }

  public static bindQuery<TParameters, TResult>(
    verse: CultMeshVerseContext | CultMeshVerse,
    query: CultMeshQuerySurface<TParameters, TResult>,
  ): CultMeshBoundQuerySurface<TParameters, TResult> {
    return cultMeshBindQuery(verse, query);
  }

  public static bindLiveFeed<TParameters, TResult>(
    verse: CultMeshVerseContext | CultMeshVerse,
    feed: CultMeshLiveFeed<TParameters, TResult>,
  ): CultMeshBoundLiveFeed<TParameters, TResult> {
    return cultMeshBindLiveFeed(verse, feed);
  }

  public static operationContext(
    runtimeId: string,
    options: {
      claims?: readonly CultMeshAuthorityClaim[];
      routeHint?: CultMeshRouteHint;
      idempotencyKey?: string;
    } = {},
  ): CultMeshOperationContext {
    return cultMeshOperationContext(runtimeId, options);
  }

  public static operationContextFor(runtimeId: string): CultMeshOperationContextBuilder {
    return cultMeshOperationContextFor(runtimeId);
  }

  public static queryContext(
    runtimeId: string,
    options: { routeHint?: CultMeshRouteHint } = {},
  ): CultMeshQueryContext {
    return cultMeshQueryContext(runtimeId, options);
  }

  public static queryContextFor(runtimeId: string): CultMeshQueryContextBuilder {
    return cultMeshQueryContextFor(runtimeId);
  }

  public static operationReceipt(
    operationId: string,
    accepted: boolean,
    options: { route?: CultMeshRouteHint; diagnostic?: string } = {},
  ): CultMeshOperationReceipt {
    return cultMeshOperationReceipt(operationId, accepted, options);
  }

  public static operation<TRequest, TResponse>(
    operationId: string,
    invokeOperation: (
      request: TRequest,
      context: CultMeshOperationContext,
    ) => Promise<TResponse>,
  ): CultMeshOperationHandle<TRequest, TResponse> {
    return cultMeshOperation(operationId, invokeOperation);
  }

  public static query<TParameters, TResult>(
    queryId: string,
    executeQuery: (
      parameters: TParameters,
      context: CultMeshQueryContext,
    ) => Promise<TResult>,
    options: {
      sources?: readonly CultMeshProjectionSource[];
      routeHint?: CultMeshRouteHint;
      watchQuery?: CultMeshQueryWatcher<TParameters, TResult>;
    } = {},
  ): CultMeshQuerySurface<TParameters, TResult> {
    return cultMeshQuery(queryId, executeQuery, options);
  }

  public static describeQuerySurface(
    query: {
      readonly queryId: string;
      readonly routeHint: CultMeshRouteHint;
      readonly sources: readonly CultMeshProjectionSource[];
    },
  ): CultMeshQuerySurfaceDiagnostic {
    return cultMeshDescribeQuerySurface(query);
  }

  public static describeOperationHandle(
    operation: {
      readonly operationId: string;
    },
  ): CultMeshOperationHandleDiagnostic {
    return cultMeshDescribeOperationHandle(operation);
  }

  public static describeStatePointer(
    pointer: {
      readonly pointerId: string;
      readonly routeHint?: CultMeshRouteHint;
      readonly sources?: readonly CultMeshProjectionSource[];
    },
  ): CultMeshStatePointerDiagnostic {
    return cultMeshDescribeStatePointer(pointer);
  }

  public static liveFeed<TParameters, TResult>(
    feedId: string,
    snapshotFeed: (
      parameters: TParameters,
      context: CultMeshQueryContext,
    ) => Promise<TResult>,
    options: {
      sources?: readonly CultMeshProjectionSource[];
      routeHint?: CultMeshRouteHint;
      watchFeed?: CultMeshLiveFeedWatcher<TParameters, TResult>;
    } = {},
  ): CultMeshLiveFeed<TParameters, TResult> {
    return cultMeshLiveFeed(feedId, snapshotFeed, options);
  }

  public static document<TDocument>(
    documentId: string,
    schema: CultMeshDocumentSchemaDescriptor,
    snapshotDocument: (context: CultMeshQueryContext) => Promise<TDocument>,
    options: {
      sources?: readonly CultMeshProjectionSource[];
      routeHint?: CultMeshRouteHint;
      watchDocument?: CultMeshDocumentWatcher<TDocument>;
      replaceDocument?: CultMeshDocumentReplacer<TDocument>;
      submitPrediction?: CultMeshDocumentPredictionSubmitter<TDocument>;
    } = {},
  ): CultMeshDocumentHandle<TDocument> {
    return cultMeshDocument(documentId, schema, snapshotDocument, options);
  }

  public static documentFromCache<TDefinition extends AnyCultCacheDocumentDefinition>(
    cache: CultCache,
    definition: TDefinition,
    key: string,
    options: {
      documentId?: string;
      routeHint?: CultMeshRouteHint;
      pollMs?: number;
    } = {},
  ): CultMeshDocumentHandle<CultCacheDocumentValue<TDefinition>> {
    return cultMeshDocumentFromCache(cache, definition, key, options);
  }

  public static documentFromStore<TDefinition extends AnyCultCacheDocumentDefinition>(
    store: CacheBackingStore,
    definition: TDefinition,
    options: {
      documentId?: string;
      routeHint?: CultMeshRouteHint;
      sourceId?: string;
      pollMs?: number;
    } = {},
  ): CultMeshDocumentHandle<CultCacheDocumentValue<TDefinition>> {
    return cultMeshDocumentFromStore(store, definition, options);
  }

  public static documentFromSingleFile<TDefinition extends AnyCultCacheDocumentDefinition>(
    path: string,
    definition: TDefinition,
    options: {
      documentId?: string;
      routeHint?: CultMeshRouteHint;
      sourceId?: string;
      pollMs?: number;
    } = {},
  ): CultMeshDocumentHandle<CultCacheDocumentValue<TDefinition>> {
    return cultMeshDocumentFromSingleFile(path, definition, options);
  }

  public static documentFromPeerSnapshot<TDefinition extends AnyCultCacheDocumentDefinition>(
    peer: CultNetPeer | (() => CultNetPeer | Promise<CultNetPeer>),
    definition: TDefinition,
    recordKey: string,
    options: {
      documentId?: string;
      routeHint?: CultMeshRouteHint;
      sourceId?: string;
      timeoutMs?: number;
      pollMs?: number;
      messageIdPrefix?: string;
    } = {},
  ): CultMeshDocumentHandle<CultCacheDocumentValue<TDefinition>> {
    return cultMeshDocumentFromPeerSnapshot(peer, definition, recordKey, options);
  }

  public static documentFromPublication<TDefinition extends AnyCultCacheDocumentDefinition>(
    source: CultMeshDocumentPublicationSource,
    definition: TDefinition,
    recordKey: string,
    options: {
      documentId?: string;
      routeHint?: CultMeshRouteHint;
      sourceId?: string;
      timeoutMs?: number;
      pollMs?: number;
      messageIdPrefix?: string;
    } = {},
  ): CultMeshDocumentHandle<CultCacheDocumentValue<TDefinition>> {
    return cultMeshDocumentFromPublication(source, definition, recordKey, options);
  }

  public static globalDocumentFromCache<TDefinition extends AnyCultCacheDocumentDefinition>(
    cache: CultCache,
    definition: TDefinition,
    options: {
      documentId?: string;
      routeHint?: CultMeshRouteHint;
      pollMs?: number;
    } = {},
  ): CultMeshDocumentHandle<CultCacheDocumentValue<TDefinition>> {
    return cultMeshGlobalDocumentFromCache(cache, definition, options);
  }

  public static syncDocumentFromPeerSnapshot<TDefinition extends AnyCultCacheDocumentDefinition>(
    node: CultMeshNode,
    peer: CultNetPeer | (() => CultNetPeer | Promise<CultNetPeer>),
    definition: TDefinition,
    key: string,
    options: {
      timeoutMs?: number;
      messageIdPrefix?: string;
    } = {},
  ): Promise<CultCacheDocumentValue<TDefinition>> {
    return node.syncDocumentFromPeerSnapshot(peer, definition, key, options);
  }

  public static syncDocumentFromPublication<TDefinition extends AnyCultCacheDocumentDefinition>(
    node: CultMeshNode,
    source: CultMeshDocumentPublicationSource,
    definition: TDefinition,
    key: string,
    options: {
      timeoutMs?: number;
      messageIdPrefix?: string;
    } = {},
  ): Promise<CultCacheDocumentValue<TDefinition>> {
    return node.syncDocumentFromPublication(source, definition, key, options);
  }

  public static syncDocumentsFromPublication(
    node: CultMeshNode,
    source: CultMeshDocumentPublicationSourceResolver,
    bindings: readonly CultMeshPublicationDocumentBinding[],
    options: {
      routeHint?: CultMeshRouteHint;
      timeoutMs?: number;
      pollMs?: number;
      messageIdPrefix?: string;
    } = {},
  ): Promise<CultMeshDocumentCatalog> {
    return node.syncDocumentsFromPublication(source, bindings, options);
  }

  public static documents(
    ...documents: readonly CultMeshDocumentHandle<any>[]
  ): CultMeshDocumentCatalog {
    return cultMeshDocuments(...documents);
  }

  public static publicationDocument(
    schema: AnyCultCacheDocumentDefinition,
    recordKey: string,
    options: {
      documentId?: string;
      sourceId?: string;
      source?: CultMeshDocumentPublicationSource;
    } = {},
  ): CultMeshPublicationDocumentBinding {
    return cultMeshPublicationDocument(schema, recordKey, options);
  }

  public static documentsFromPublication(
    source: CultMeshDocumentPublicationSourceResolver,
    bindings: readonly CultMeshPublicationDocumentBinding[],
    options: {
      routeHint?: CultMeshRouteHint;
      timeoutMs?: number;
      pollMs?: number;
      messageIdPrefix?: string;
    } = {},
  ): CultMeshDocumentCatalog {
    return cultMeshDocumentsFromPublication(source, bindings, options);
  }

  public static bindDocument<TDocument>(
    verse: CultMeshVerseContext | CultMeshVerse,
    document: CultMeshDocumentHandle<TDocument>,
  ): CultMeshBoundDocumentHandle<TDocument> {
    return cultMeshBindDocument(verse, document);
  }

  public static collection<TDocument>(
    collectionId: string,
    schema: CultMeshDocumentSchemaDescriptor,
    snapshotCollection: (context: CultMeshQueryContext) => Promise<CultMeshCollectionSnapshot<TDocument>>,
    options: {
      sources?: readonly CultMeshProjectionSource[];
      routeHint?: CultMeshRouteHint;
      watchCollection?: CultMeshCollectionWatcher<TDocument>;
    } = {},
  ): CultMeshCollectionHandle<TDocument> {
    return cultMeshCollection(collectionId, schema, snapshotCollection, options);
  }

  public static collections(
    ...collections: readonly CultMeshCollectionHandle<any>[]
  ): CultMeshCollectionCatalog {
    return cultMeshCollections(...collections);
  }

  public static collectionFromCache<TDefinition extends AnyCultCacheDocumentDefinition>(
    cache: CultCache,
    definition: TDefinition,
    options: {
      collectionId?: string;
      routeHint?: CultMeshRouteHint;
      pollMs?: number;
    } = {},
  ): CultMeshCollectionHandle<CultCacheDocumentValue<TDefinition>> {
    return cultMeshCollectionFromCache(cache, definition, options);
  }

  public static bindCollection<TDocument>(
    verse: CultMeshVerseContext | CultMeshVerse,
    collection: CultMeshCollectionHandle<TDocument>,
  ): CultMeshBoundCollectionHandle<TDocument> {
    return cultMeshBindCollection(verse, collection);
  }

  public static describeLiveFeed(
    feed: {
      readonly feedId: string;
      readonly routeHint: CultMeshRouteHint;
      readonly sources: readonly CultMeshProjectionSource[];
    },
  ): CultMeshLiveFeedDiagnostic {
    return cultMeshDescribeLiveFeed(feed);
  }

  public static pollingQueryWatcher<TParameters, TResult>(
    executeQuery: (
      parameters: TParameters,
      context: CultMeshQueryContext,
    ) => Promise<TResult>,
    options: CultMeshPollingWatchOptions<TResult> = {},
  ): CultMeshQueryWatcher<TParameters, TResult> {
    return cultMeshPollingQueryWatcher(executeQuery, options);
  }

  public static statePointer<T>(
    pointerId: string,
    resolvePointer: (() => Promise<T | undefined>) | CultMeshStatePointerResolver<T>,
    watchPointer?:
      | ((callback: (value: T) => void) => CultMeshUnsubscribe)
      | CultMeshStatePointerWatcher<T>,
    options: {
      sources?: readonly CultMeshProjectionSource[];
      routeHint?: CultMeshRouteHint;
    } = {},
  ): CultMeshStatePointer<T> {
    return cultMeshStatePointer(pointerId, resolvePointer, watchPointer, options);
  }

  public static mutableStatePointer<T>(
    pointerId: string,
    resolvePointer: (() => Promise<T | undefined>) | CultMeshStatePointerResolver<T>,
    watchPointer:
      | ((callback: (value: T) => void) => CultMeshUnsubscribe)
      | CultMeshStatePointerWatcher<T>,
    replacePointer:
      | ((value: T) => Promise<void>)
      | CultMeshMutableStatePointerReplacer<T>,
    options: {
      sources?: readonly CultMeshProjectionSource[];
      routeHint?: CultMeshRouteHint;
    } = {},
  ): CultMeshMutableStatePointer<T> {
    return cultMeshMutableStatePointer(
      pointerId,
      resolvePointer,
      watchPointer,
      replacePointer,
      options,
    );
  }

  public static bindStatePointer<T>(
    verse: CultMeshVerseContext | CultMeshVerse,
    pointer: CultMeshStatePointer<T>,
  ): CultMeshBoundStatePointer<T> {
    return cultMeshBindStatePointer(verse, pointer);
  }

  public static bindMutableStatePointer<T>(
    verse: CultMeshVerseContext | CultMeshVerse,
    pointer: CultMeshMutableStatePointer<T>,
  ): CultMeshBoundMutableStatePointer<T> {
    return cultMeshBindMutableStatePointer(verse, pointer);
  }

  public static projectionSource(
    sourceId: string,
    options: { schemaId?: string; description?: string } = {},
  ): CultMeshProjectionSource {
    return cultMeshProjectionSource(sourceId, options);
  }

  public static stateRefResolver(
    resolverId: string,
    resolveRef:
      | ((stateRef: string) => string | undefined)
      | ((stateRef: string, context: CultMeshQueryContext) => string | undefined),
    options: {
      sources?: readonly CultMeshProjectionSource[];
      routeHint?: CultMeshRouteHint;
    } = {},
  ): CultMeshStateRefResolver {
    return cultMeshStateRefResolver(resolverId, resolveRef, options);
  }

  public static describeStateRefResolver(
    resolver: CultMeshStateRefResolver,
  ): CultMeshStateRefResolverDiagnostic {
    return cultMeshDescribeStateRefResolver(resolver);
  }

  public static stateBinding(
    targetProp: string,
    pointer:
      | {
          readonly pointerId: string;
          readonly routeHint?: CultMeshRouteHint;
          readonly sources?: readonly CultMeshProjectionSource[];
        }
      | string,
    options: {
      sourceId?: string;
      schemaId?: string;
      routeHint?: CultMeshRouteHint;
      bindingName?: string;
      documentId?: string;
      fieldPath?: string;
      valueKind?: CultMeshStateBindingDescriptor["valueKind"];
      accessMode?: CultMeshStateBindingDescriptor["accessMode"];
      authority?: string;
      writeCommand?: string;
    } = {},
  ): CultMeshStateBindingDescriptor {
    return cultMeshStateBinding(targetProp, pointer, options);
  }

  public static stateBindingRecord(
    binding?: Partial<CultMeshStateBindingDescriptor>,
  ): CultMeshStateBindingRecord;
  public static stateBindingRecord(
    targetProp?: string,
    pointerId?: string,
    sourceId?: string,
    schemaId?: string,
    routeKind?: string,
    routeDescription?: string,
    bindingName?: string,
    documentId?: string,
    fieldPath?: string,
    valueKind?: string,
    accessMode?: string,
    authority?: string,
    writeCommand?: string,
  ): CultMeshStateBindingRecord;
  public static stateBindingRecord(
    bindingOrTargetProp?: Partial<CultMeshStateBindingDescriptor> | string,
    pointerId?: string,
    sourceId?: string,
    schemaId?: string,
    routeKind?: string,
    routeDescription?: string,
    bindingName?: string,
    documentId?: string,
    fieldPath?: string,
    valueKind?: string,
    accessMode?: string,
    authority?: string,
    writeCommand?: string,
  ): CultMeshStateBindingRecord {
    return typeof bindingOrTargetProp === "object" || bindingOrTargetProp === undefined
      ? cultMeshStateBindingRecord(bindingOrTargetProp)
      : cultMeshStateBindingRecord(
          bindingOrTargetProp,
          pointerId,
          sourceId,
          schemaId,
          routeKind,
          routeDescription,
          bindingName,
          documentId,
          fieldPath,
          valueKind,
          accessMode,
          authority,
          writeCommand,
        );
  }

  public static stateBindingFromRecord(
    record: Partial<CultMeshStateBindingRecord>,
    options: {
      fallbackRouteHint?: CultMeshRouteHint;
      fallbackTargetProp?: string;
    } = {},
  ): CultMeshStateBindingDescriptor {
    return cultMeshStateBindingFromRecord(record, options);
  }

  public static operationBinding(
    operation:
      | {
          readonly operationId: string;
        }
      | string,
    options: {
      label?: string;
      schemaId?: string;
      routeHint?: CultMeshRouteHint;
    } = {},
  ): CultMeshOperationBindingDescriptor {
    return cultMeshOperationBinding(operation, options);
  }

  public static operationBindingRecord(
    binding?: Partial<CultMeshOperationBindingDescriptor>,
  ): CultMeshOperationBindingRecord;
  public static operationBindingRecord(
    operationId?: string,
    label?: string,
    schemaId?: string,
    routeKind?: string,
    routeDescription?: string,
  ): CultMeshOperationBindingRecord;
  public static operationBindingRecord(
    bindingOrOperationId?: Partial<CultMeshOperationBindingDescriptor> | string,
    label?: string,
    schemaId?: string,
    routeKind?: string,
    routeDescription?: string,
  ): CultMeshOperationBindingRecord {
    return typeof bindingOrOperationId === "object" || bindingOrOperationId === undefined
      ? cultMeshOperationBindingRecord(bindingOrOperationId)
      : cultMeshOperationBindingRecord(
          bindingOrOperationId,
          label,
          schemaId,
          routeKind,
          routeDescription,
        );
  }

  public static operationBindingFromRecord(
    record: Partial<CultMeshOperationBindingRecord>,
    options: {
      fallbackRouteHint?: CultMeshRouteHint;
      fallbackOperationId?: string;
    } = {},
  ): CultMeshOperationBindingDescriptor {
    return cultMeshOperationBindingFromRecord(record, options);
  }

  public static operationInvocation(
    operation:
      | {
          readonly operationId: string;
          readonly schemaId?: string;
          readonly routeHint?: CultMeshRouteHint;
        }
      | string,
    options: {
      schemaId?: string;
      routeHint?: CultMeshRouteHint;
      idempotencyKey?: string;
    } = {},
  ): CultMeshOperationInvocationDescriptor {
    return cultMeshOperationInvocation(operation, options);
  }

  public static operationInvocationRecord(
    invocation?: CultMeshOperationInvocationDescriptor,
    options: {
      fallbackOperationId?: string;
      fallbackSchemaId?: string;
      fallbackRouteHint?: CultMeshRouteHint;
      fallbackIdempotencyKey?: string;
    } = {},
  ): CultMeshOperationInvocationRecord {
    return cultMeshOperationInvocationRecord(invocation, options);
  }

  public static operationInvocationFromRecord(
    record: Partial<CultMeshOperationInvocationRecord>,
    options: {
      fallbackOperationId?: string;
      fallbackSchemaId?: string;
      fallbackRouteHint?: CultMeshRouteHint;
      fallbackIdempotencyKey?: string;
    } = {},
  ): CultMeshOperationInvocationDescriptor {
    return cultMeshOperationInvocationFromRecord(record, options);
  }

  public static operationPayload(
    fields: Readonly<Record<string, string | number | boolean | undefined>> = {},
  ): CultMeshOperationPayload {
    return cultMeshOperationPayload(fields);
  }

  public static projectionRecipe<TParameters, TResult>(
    projectionId: string,
    sources: readonly CultMeshProjectionSource[],
    projectProjection: (
      parameters: TParameters,
      context: CultMeshQueryContext,
    ) => Promise<TResult>,
    options: {
      routeHint?: CultMeshRouteHint;
      watchProjection?: (
        parameters: TParameters,
        context: CultMeshQueryContext,
        callback: (value: TResult) => void,
      ) => CultMeshUnsubscribe;
    } = {},
  ): CultMeshProjectionRecipe<TParameters, TResult> {
    return cultMeshProjectionRecipe(
      projectionId,
      sources,
      projectProjection,
      options,
    );
  }

  public static describeProjectionRecipe(
    recipe: {
      readonly projectionId: string;
      readonly routeHint: CultMeshRouteHint;
      readonly sources: readonly CultMeshProjectionSource[];
    },
  ): CultMeshProjectionRecipeDiagnostic {
    return cultMeshDescribeProjectionRecipe(recipe);
  }

  public static describeSurface(
    surface:
      | {
          readonly queryId: string;
          readonly routeHint: CultMeshRouteHint;
          readonly sources: readonly CultMeshProjectionSource[];
        }
      | {
          readonly operationId: string;
        }
      | {
          readonly projectionId: string;
          readonly routeHint: CultMeshRouteHint;
          readonly sources: readonly CultMeshProjectionSource[];
        }
    | {
        readonly feedId: string;
        readonly routeHint: CultMeshRouteHint;
        readonly sources: readonly CultMeshProjectionSource[];
      }
    | {
        readonly pointerId: string;
      }
    | {
        readonly documentId: string;
        readonly routeHint: CultMeshRouteHint;
        readonly sources: readonly CultMeshProjectionSource[];
      }
    | {
        readonly collectionId: string;
        readonly routeHint: CultMeshRouteHint;
        readonly sources: readonly CultMeshProjectionSource[];
      }
    | CultMeshNativeSliceViewDescriptor,
  ): CultMeshSurfaceDiagnostic {
    return cultMeshDescribeSurface(surface);
  }

  public static surfaceDiagnostic(
    kind: CultMeshSurfaceKind,
    surfaceId: string,
    options: {
      routeHint?: CultMeshRouteHint;
      sources?: readonly CultMeshProjectionSource[];
    } = {},
  ): CultMeshSurfaceDiagnostic {
    return cultMeshSurfaceDiagnostic(kind, surfaceId, options);
  }

  public static describeSurfaceCatalog(
    catalogId: string,
    surfaces: readonly CultMeshSurfaceDiagnostic[],
  ): CultMeshSurfaceCatalogDiagnostic {
    return cultMeshDescribeSurfaceCatalog(catalogId, surfaces);
  }

  public static findSurface(
    catalog: CultMeshSurfaceCatalogDiagnostic,
    surfaceId: string,
  ): CultMeshSurfaceDiagnostic | undefined {
    return cultMeshFindSurface(catalog, surfaceId);
  }

  public static surfacesByKind(
    catalog: CultMeshSurfaceCatalogDiagnostic,
    kind: CultMeshSurfaceKind,
  ): CultMeshSurfaceDiagnostic[] {
    return cultMeshSurfacesByKind(catalog, kind);
  }

  public static surfaceCatalogIndex(
    catalog: CultMeshSurfaceCatalogDiagnostic,
  ): CultMeshSurfaceCatalogIndexDiagnostic {
    return cultMeshSurfaceCatalogIndex(catalog);
  }

  public static nativeSliceColumn(
    name: string,
    valueType: string,
    elementSizeBytes: number,
  ): CultMeshNativeSliceColumn {
    return cultMeshNativeSliceColumn(name, valueType, elementSizeBytes);
  }

  public static nativeSliceView(
    viewId: string,
    schemaId: string,
    rowCount: number,
    columns: readonly CultMeshNativeSliceColumn[],
    options: { route?: CultMeshRouteHint; nativeHandle?: string } = {},
  ): CultMeshNativeSliceViewDescriptor {
    return cultMeshNativeSliceView(viewId, schemaId, rowCount, columns, options);
  }

  public static denseRowStrideBytes(view: CultMeshNativeSliceViewDescriptor): number {
    return cultMeshDenseRowStrideBytes(view);
  }

  public static findNativeSliceColumn(
    view: CultMeshNativeSliceViewDescriptor,
    name: string,
  ): CultMeshNativeSliceColumn | undefined {
    return cultMeshFindNativeSliceColumn(view, name);
  }

  public static describeNativeSliceView(
    view: CultMeshNativeSliceViewDescriptor,
  ): CultMeshNativeSliceViewDiagnostic {
    return cultMeshDescribeNativeSliceView(view);
  }

  public static async createNode(
    cachePath: string,
    options: CultMeshNodeOptions = {},
  ): Promise<CultMeshNode> {
    requireNonEmpty(cachePath, "cachePath");
    const store =
      options.store ?? new SingleFileMessagePackBackingStore(cachePath);
    const cache = CultCache.builder().withGenericStore(store).build();
    const documents = new CultNetDocumentRegistry(options.bindings);

    for (const definition of options.documents ?? []) {
      await cache.registerDocumentType(definition);
      if (!documents.get(definition.type)) {
        documents.register(defineCultNetDocumentBinding({ definition }));
      }
    }

    if (options.pullOnStart !== false) {
      await cache.pullAllBackingStores();
    }

    return new CultMeshNode(cache, store, documents);
  }

  public static startNode(
    cachePath: string,
    options: CultMeshNodeOptions = {},
  ): Promise<CultMeshNode> {
    return CultMesh.createNode(cachePath, options);
  }

  public static createVerseCatalog<TVerse = unknown>(): CultMeshVerseCatalog<TVerse> {
    return new CultMeshVerseCatalog<TVerse>();
  }

  public static createPeerCatalog(): CultMeshPeerCatalog {
    return new CultMeshPeerCatalog();
  }

  public static createAuthorityLeaseCatalog(
    options: CultMeshAuthorityLeaseCatalogOptions = {},
  ): CultMeshAuthorityLeaseCatalog {
    return new CultMeshAuthorityLeaseCatalog(options);
  }

  public static createStreamCatalog(): CultMeshStreamCatalog {
    return new CultMeshStreamCatalog();
  }

  public static createSchemaCatalog(): CultNetSchemaCatalog {
    return new CultNetSchemaCatalog();
  }

  public static createBuiltInSchemaCatalog(
    options: CultNetSchemaCatalogOptions = {},
  ): CultNetSchemaCatalog {
    const catalog = new CultNetSchemaCatalog();
    catalog.applyResponse(cultNetBuiltinSchemaRegistry.createCatalogResponse({
      schemaVersion: "cultnet.schema_catalog_request.v0",
      messageId: "cultmesh-ts-builtins",
      includeSchemaJson: options.includeSchemaJson,
      schemaIds: options.schemaIds ? [...options.schemaIds] : undefined,
      kinds: options.kinds ? [...options.kinds] : undefined,
    }));
    return catalog;
  }

  public static createShardCatalog(): CultNetShardCatalog {
    return new CultNetShardCatalog();
  }

  public static createRudpDocumentServer(
    runtimeId: string,
    connectionId: number,
    options: CultMeshRudpDocumentServerOptions,
  ): CultMeshRudpDocumentServer {
    requireNonEmpty(runtimeId, "runtimeId");
    if (!options.documents) {
      throw new Error("CultMesh RUDP document server requires a document registry.");
    }

    const host = options.bindHost ?? "127.0.0.1";
    const port = options.bindPort ?? 0;
    const bind = { host, port };
    const socket = options.socket ?? createSocket(host.includes(":") ? "udp6" : "udp4");
    type SessionRecord = {
      sessionKey: string;
      sessionId: string;
      remote: { address: string; family: string; port: number };
      session: CultNetRudpSession;
      connectPayload: Uint8Array;
      closed: boolean;
      /** A packet it owed could never be sent, so the session ended. */
      unsendable: boolean;
      /** Consecutive undecodable frames, and consecutive deletes the authority refused. */
      unreadableInARow: number;
      refusedDeletesInARow: number;
      /** Set once the peer's capped frame is answered: the session ends when the answers are acknowledged, or at this time. */
      endingDeadlineMs?: number;
      work: Promise<void>;
    };
    const sessions = new Map<string, SessionRecord>();
    let sessionSequence = 0;
    let sendFailures = 0;
    const resendPollMs = Math.max(10, options.resendPollMs ?? 25);
    const sessionTimeoutMs = Math.max(1_000, options.sessionTimeoutMs ?? 30_000);
    const maxSessions = options.maxSessions ?? 256;
    if (!Number.isInteger(maxSessions) || maxSessions <= 0) {
      throw new RangeError("CultMesh RUDP document server maxSessions must be a positive integer.");
    }
    const decideTimeoutMs = options.writeAuthorityTimeoutMs ?? CULTMESH_RUDP_DOCUMENT_SERVER_DEFAULT_DECIDE_TIMEOUT_MS;
    // A timer past 2^31-1 ms (or NaN) fires after 1 ms in Node, which would refuse every write that is not instant.
    if (!(decideTimeoutMs > 0 && decideTimeoutMs <= 0x7fffffff)) {
      throw new RangeError("CultMesh RUDP document server writeAuthorityTimeoutMs must be greater than zero and at most 2147483647.");
    }
    const wireContract = options.wireContract ?? "cultnet.schema.v0";
    const maxFragmentBytes = options.maxFragmentBytes ?? CULTMESH_RUDP_DOCUMENT_SERVER_DEFAULT_MAX_FRAGMENT_BYTES;
    if (!(maxFragmentBytes > 0)) {
      throw new Error("CultMesh RUDP document server maxFragmentBytes must be greater than zero.");
    }
    const maxPayloadBytes = options.maxPayloadBytes;
    // The most fragments one reply can take: the wire's fragment count, and the
    // reliable queue a reply must fit into whole.
    const maxReplyFragments = Math.min(
      RUDP_MAX_FRAGMENTS_PER_MESSAGE,
      options.maxPendingReliablePackets ?? RUDP_MAX_FRAGMENTS_PER_MESSAGE,
    );
    let resendTimer: NodeJS.Timeout | undefined;

    function reportError(error: unknown): void {
      const normalized = error instanceof Error ? error : new Error(String(error));
      if (options.onError) {
        options.onError(normalized);
        return;
      }
      console.error(`CultMesh RUDP document server error: ${normalized.message}`);
    }

    socket.on("message", (wire, remote) => {
      try {
        const packet = decodeRudpPacket(wire);
        if (packet.connectionId !== connectionId) {
          return;
        }
        const key = `${remote.address}:${remote.port}:${packet.connectionId}`;
        const nowMs = Date.now();
        let record = sessions.get(key);

        if (packet.packetType === "connect") {
          const connectPayload = Uint8Array.from(packet.payload ?? []);
          if (record?.endingDeadlineMs !== undefined) {
            return;
          }
          if (record?.session.connectRepeats(packet)) {
            sendPacket(record, record.session.acceptConnect(packet, nowMs));
            return;
          }
          if (!record && sessions.size >= maxSessions) {
            for (const [existingKey, existing] of sessions) {
              if (existing.session.checkTimeout(nowMs, sessionTimeoutMs)) {
                sessions.delete(existingKey);
                closeSession(existing);
              }
            }
            if (sessions.size >= maxSessions) {
              return;
            }
          }
          const next: SessionRecord = {
            sessionKey: key,
            sessionId: `${runtimeId}:${++sessionSequence}`,
            remote: { address: remote.address, family: remote.family, port: remote.port },
            connectPayload,
            closed: false,
            unsendable: false,
            unreadableInARow: 0,
            refusedDeletesInARow: 0,
            session: new CultNetRudpSession({
              connectionId,
              initialSequence: options.initialSequence,
              resendDelayMs: options.resendDelayMs,
              maxPendingReliablePackets: options.maxPendingReliablePackets,
            }),
            work: Promise.resolve(),
          };
          sendPacket(next, next.session.acceptConnect(packet, nowMs));
          // A peer whose Accept can never be sent cannot be answered: no session
          // starts, and one already there is left as it was.
          if (next.unsendable) return;
          if (record) closeSession(record);
          sessions.set(key, next);
          return;
        }

        if (!record) {
          return;
        }

        let result: ReturnType<CultNetRudpSession["receive"]>;
        try {
          result = record.session.receive(packet, nowMs);
        } catch {
          // receive() has already recorded the packet's reliable sequence, so the
          // session cannot be kept: a retransmit would be acknowledged and the frame
          // silently lost. It ends, never the server, and the peer is told. What a
          // datagram carries is the sender's business, so nothing is reported.
          endRefusedSession(key, record);
          return;
        }
        if (result.reply) {
          sendPacket(record, result.reply);
        }
        for (const ready of result.readyToSend ?? []) {
          sendPacket(record, ready);
        }
        for (const frame of result.delivered) {
          if (frame.channelId !== "schema") {
            continue;
          }
          record.work = record.work
            .then(() => handleDocumentServerFrame(record, frame.payload))
            .catch(reportError);
        }
        if (result.disconnected) {
          sessions.delete(key);
          closeSession(record);
          return;
        }
        if (packet.reliable) {
          sendPacket(record, record.session.createAckForReceived(packet.sequence));
        }
      } catch (error) {
        reportError(error);
      }
    });
    socket.on("error", reportError);

    async function handleDocumentServerFrame(
      record: SessionRecord,
      payload: Uint8Array,
    ): Promise<void> {
      // Nothing after the capped frame is served while its answer is delivered.
      if (record.closed || record.endingDeadlineMs !== undefined) return;
      let decoded: unknown;
      let message: CultNetMessage;
      try {
        decoded = decodeWireValue(payload);
        message = parseCultNetMessage(decoded, wireContract);
      } catch (error) {
        // A frame the server cannot read is judged as the write it looks like (a put when it does not even decode), so
        // an ungranted peer hears the same refusal for it as for any other write, not a parse error.
        const write = readableWrite(decoded);
        record.unreadableInARow += 1;
        if (decoded !== undefined && !write) {
          // It decodes but is no message the parser takes (an unknown schemaVersion, a non-map) and is no write the
          // authority could judge: answered and counted like any other unreadable frame.
          reportError(error);
          sendSchemaMessage(record, cultNetMessageInvalidError("message", "CultMesh RUDP document server could not read the message."));
        } else if (!await writeRefused(record, write?.operation ?? "put", write?.schemaId ?? "", write?.recordKey ?? "", null, null)) {
          reportError(error);
          sendSchemaMessage(record, cultNetMessageInvalidError("message", "CultMesh RUDP document server could not read the write."));
        }
        if (record.unreadableInARow >= CULTMESH_RUDP_DOCUMENT_SERVER_MAX_CONSECUTIVE_REFUSED_FRAMES) endCappedSession(record);
        return;
      }
      record.unreadableInARow = 0;
      if (message.schemaVersion !== "cultnet.document_delete.v0") record.refusedDeletesInARow = 0;
      switch (message.schemaVersion) {
        case "cultnet.snapshot_request.v0": {
          if (!options.getCache) {
            sendSchemaMessage(record, cultNetTextError("CultMesh RUDP document server has no cache for snapshot requests."));
            return;
          }
          let reply: CultNetMessage;
          try {
            const cache = await options.getCache();
            reply = options.documents.createRawSnapshotResponse(cache, message.messageId, message);
          } catch (error) {
            reportError(error);
            refuse(record, "the snapshot source failed");
            return;
          }
          try {
            sendSchemaMessage(record, reply);
          } catch (error) {
            reportError(error);
            refuse(
              record,
              maxPayloadBytes !== undefined && encodeSchemaMessage(reply).byteLength > maxPayloadBytes
                ? "the snapshot response is too large"
                : "the snapshot response could not be queued",
            );
          }
          return;
        }
        case "cultnet.schema_catalog_request.v0":
          sendSchemaMessage(record, cultNetBuiltinSchemaRegistry.createCatalogResponse(message));
          return;
        case "cultnet.document_put_raw.v0":
          {
            // The parser passes shard fields of any type through a put. The authority is asked first, with the shard
            // fields it can trust (null when wrong-typed), so an ungranted peer hears only the refusal; a granted peer
            // whose shard fields are wrong-typed is then refused as malformed.
            const { shardId, shardEpoch } = message as { shardId?: unknown; shardEpoch?: unknown };
            const malformedShard =
              (shardId !== undefined && typeof shardId !== "string") ||
              (shardEpoch !== undefined && !Number.isSafeInteger(shardEpoch));
            if (await writeRefused(
              record, "put", message.document.schemaId, message.document.recordKey,
              malformedShard ? null : (shardId as string | undefined) ?? null,
              malformedShard ? null : (shardEpoch as number | undefined) ?? null,
            )) return;
            if (malformedShard) {
              sendSchemaMessage(record, cultNetMessageInvalidError(
                typeof shardId !== "undefined" && typeof shardId !== "string" ? "shardId" : "shardEpoch",
                "Raw put messages must carry a string shardId and an integer shardEpoch.",
              ));
              return;
            }
            // A peer's put is stored under the stamp it carries: one that is no stamp is refused, after the authority
            // has spoken and before the put is sized, so the size-limited path never measures it. Nothing is minted.
            if (!isStoredAtStamp(message.document.storedAt)) {
              sendSchemaMessage(record, cultNetMessageInvalidError("document", "Raw put documents must carry a storedAt stamp."));
              return;
            }
          }
          if (options.onDocumentPutRaw) {
            const unservable = unservablePut(message);
            if (unservable) {
              reportError(unservable);
              sendSchemaMessage(record, cultNetTextError(unservable.message));
              return;
            }
            const receipt = await options.onDocumentPutRaw(normalizeRudpDocumentPut(message, record.remote, options.documents));
            if (receipt) {
              try {
                sendSchemaMessage(record, receiptMessage(receipt, message.messageId));
              } catch (error) {
                // The put is stored: the peer must hear that its receipt is not coming.
                reportError(error);
                sendSchemaMessage(record, cultNetTextError(`CultMesh RUDP document server stored a put but could not send its receipt.`));
              }
            }
          }
          return;
        case "cultnet.document_delete.v0": {
          if (await writeRefused(record, "delete", message.schemaId, message.recordKey, null, null)) {
            record.refusedDeletesInARow += 1;
            if (record.refusedDeletesInARow >= CULTMESH_RUDP_DOCUMENT_SERVER_MAX_CONSECUTIVE_REFUSED_FRAMES) endCappedSession(record);
            return;
          }
          record.refusedDeletesInARow = 0;
          if (!options.onDocumentDeleteRaw) {
            sendSchemaMessage(record, cultNetTextError("CultMesh RUDP document server has no delete handler."));
            return;
          }
          await options.onDocumentDeleteRaw({
            messageId: message.messageId,
            schemaId: message.schemaId,
            recordKey: message.recordKey,
            remote: { ...record.remote },
          });
          return;
        }
        case "cultnet.operation_request.v0":
          if (!options.onOperationRequest) {
            sendSchemaMessage(record, cultNetTextError("CultMesh RUDP document server has no operation handler."));
            return;
          }
          sendSchemaMessage(record, await options.onOperationRequest(message, publicSession(record)));
          return;
        default:
          sendSchemaMessage(record, cultNetTextError(`Unsupported CultMesh RUDP document request ${message.schemaVersion}.`));
      }
    }

    function clipUtf8(text: string, maxBytes: number): string {
      const bytes = Buffer.from(text, "utf8");
      return bytes.byteLength <= maxBytes ? text : new TextDecoder().decode(bytes.subarray(0, maxBytes)).replace(/\uFFFD+$/, "");
    }

    /** The put or delete a decoded frame claims to be, with the ids it carries when they are strings. */
    function readableWrite(value: unknown): { operation: CultMeshRemoteWriteOperation; schemaId: string; recordKey: string } | undefined {
      if (typeof value !== "object" || value === null) return undefined;
      const frame = value as { schemaVersion?: unknown; schemaId?: unknown; recordKey?: unknown; document?: unknown };
      const str = (v: unknown): string => (typeof v === "string" ? v : "");
      if (frame.schemaVersion === "cultnet.document_delete.v0") {
        return { operation: "delete", schemaId: str(frame.schemaId), recordKey: str(frame.recordKey) };
      }
      if (frame.schemaVersion === "cultnet.document_put_raw.v0") {
        const document = (typeof frame.document === "object" && frame.document !== null ? frame.document : {}) as { schemaId?: unknown; recordKey?: unknown };
        return { operation: "put", schemaId: str(document.schemaId), recordKey: str(document.recordKey) };
      }
      return undefined;
    }

    /**
     * Asks the write authority about a put or delete, before anything of the write is sized, resolved or decoded, and
     * answers a refusal with the typed `write_not_authorized` naming the record. True when the write is refused.
     * No authority refuses; an authority that throws, rejects or does not say `granted: true` refuses too (fail
     * closed), and a failure is reported without quoting it.
     */
    async function writeRefused(
      record: SessionRecord,
      operation: CultMeshRemoteWriteOperation,
      schemaId: string,
      recordKey: string,
      shardId: string | null,
      shardEpoch: number | null,
    ): Promise<boolean> {
      let reason: string | undefined;
      const authority = options.writeAuthority;
      if (!authority) {
        reason = "no remote write authority is configured";
      } else {
        let timer: ReturnType<typeof setTimeout> | undefined;
        try {
          const timedOut = Symbol("decide timeout");
          const decision = await Promise.race([
            Promise.resolve().then(() => authority.decide({
              peer: { ...record.remote },
              operation,
              schemaId: options.documents.canonicalSchemaId(schemaId) ?? schemaId,
              recordKey,
              shardId,
              shardEpoch,
            })),
            new Promise<typeof timedOut>((resolve) => { timer = setTimeout(() => resolve(timedOut), decideTimeoutMs); }),
          ]);
          if (decision === timedOut) {
            reportError(new Error(`CultMesh remote write authority did not answer within ${decideTimeoutMs} ms; the write was refused.`));
            reason = "the write authority timed out";
          } else {
            if (decision?.granted === true) return false;
            reason = typeof decision?.reason === "string" ? decision.reason : undefined;
          }
        } catch (error) {
          reportError(new Error(`CultMesh remote write authority failed (${error instanceof Error ? error.name : typeof error}); the write was refused.`));
          reason = "the write authority failed";
        } finally {
          clearTimeout(timer);
        }
      }
      try {
        // The key is the peer's and the reason the authority's: both are clipped so the refusal fits `maxPayloadBytes`
        // whatever they are (the peer is told the clipped key; a `maxPayloadBytes` under about 512 can still not carry it).
        sendSchemaMessage(record, cultNetWriteNotAuthorizedError(clipUtf8(recordKey, 64), reason === undefined ? undefined : clipUtf8(reason, 96)));
      } catch (error) {
        reportError(error);
      }
      return true;
    }

    function publicSession(record: SessionRecord): CultMeshRudpServerSession {
      return {
        sessionId: record.sessionId,
        remote: { ...record.remote },
        connectPayload: Uint8Array.from(record.connectPayload),
        send: message => {
          if (record.closed) throw new Error(`CultMesh RUDP session ${record.sessionId} is closed.`);
          sendSchemaMessage(record, message);
        },
      };
    }

    function notifySessionClosed(record: SessionRecord): void {
      if (!options.onSessionClosed) return;
      void Promise.resolve(options.onSessionClosed(publicSession(record))).catch(reportError);
    }

    function closeSession(record: SessionRecord): void {
      if (record.closed) return;
      record.closed = true;
      notifySessionClosed(record);
    }

    /**
     * Sends one packet to a session's peer. A failure is that peer's alone: one that may
     * pass (no route, full buffers) is a lost datagram, counted, and resent if it was
     * reliable; one that can never pass as built ends that peer's session. Neither ends
     * the server, a timer or another peer's session.
     */
    function sendPacket(record: SessionRecord, packet: CultNetRudpPacket): void {
      sendRudpDatagram(socket, encodeRudpPacket(packet), record.remote.port, record.remote.address, (error) => {
        if (isPermanentSendError(error)) {
          endUnsendableSession(record, error);
        } else {
          sendFailures += 1;
        }
      });
    }

    function endRefusedSession(key: string, record: SessionRecord): void {
      sessions.delete(key);
      closeSession(record);
      // The goodbye is built after the reset, or its ack field would acknowledge the
      // very frame the session refused.
      record.session.resetPeerState();
      const goodbye = encodeRudpPacket(record.session.createDisconnect(Buffer.from("session refused a packet", "utf8")));
      sendRudpDatagram(socket, goodbye, record.remote.port, record.remote.address, () => {});
    }

    /**
     * A session that reached the cap of consecutive refused frames: its last refusal went out like any reply
     * (reliable, so a lost datagram is resent), and the session ends once the peer has acknowledged every reply or
     * the grace runs out. The resend timer ends it.
     */
    function endCappedSession(record: SessionRecord): void {
      if (sessions.get(record.sessionKey) !== record) return;
      record.endingDeadlineMs ??= Date.now() + CULTMESH_RUDP_DOCUMENT_SERVER_CAPPED_ANSWER_GRACE_MS;
    }

    /** The session owes its peer a packet that can never be sent as built. */
    function endUnsendableSession(record: SessionRecord, error: Error): void {
      if (record.unsendable) return;
      record.unsendable = true;
      // A session that never started, or was already replaced, has nothing to end.
      if (sessions.get(record.sessionKey) !== record) return;
      sessions.delete(record.sessionKey);
      closeSession(record);
      const goodbye = encodeRudpPacket(record.session.endUnsendableSession(error));
      sendRudpDatagram(socket, goodbye, record.remote.port, record.remote.address, () => {});
    }

    function sendSchemaMessage(
      record: SessionRecord,
      message: CultNetMessage,
    ): void {
      if (record.closed) throw new Error(`CultMesh RUDP session ${record.sessionId} is closed.`);
      const payload = encodeSchemaMessage(message);
      if (maxPayloadBytes !== undefined && payload.byteLength > maxPayloadBytes) {
        throw new Error(
          `CultMesh RUDP reply ${message.schemaVersion} is ${payload.byteLength} bytes; `
          + `maxPayloadBytes is ${maxPayloadBytes}.`,
        );
      }
      for (const packet of record.session.sendMany("schema", payload, {
        reliable: true,
        ordered: true,
        nowMs: Date.now(),
        maxFragmentBytes,
      })) {
        sendPacket(record, packet);
      }
    }

    /**
     * Answers a request the server cannot serve with fixed text, never an error's message,
     * which can quote what a peer or the application supplied. The answer is unreliable and
     * unordered, so it needs no room in a reliable queue that may just have refused the reply,
     * and its acknowledgement fields acknowledge nothing, as every runtime's refusal does.
     */
    function refuse(record: SessionRecord, text: string): void {
      if (record.closed) return;
      const payload = encodeSchemaMessage(cultNetTextError(text));
      for (const packet of record.session.sendMany("schema", payload, {
        reliable: false,
        ordered: false,
        nowMs: Date.now(),
        maxFragmentBytes,
      })) {
        sendPacket(record, { ...packet, ack: 0, ackMask: 0 });
      }
    }

    /** The one reply encoder, shared by sends and by put admission. */
    function encodeSchemaMessage(message: CultNetMessage): Uint8Array {
      return encodeWireValue(encodeCultNetMessageForWire(message, wireContract));
    }

    /** Builds the receipt `onDocumentPutRaw` returned, under the put's message id by default. */
    function receiptMessage(receipt: CultMeshRudpDocumentReceipt, putMessageId: string): CultNetMessage {
      return options.documents.createRawDocumentPutMessage(
        receipt.binding, receipt.messageId ?? putMessageId, receipt.recordKey, receipt.value,
        {
          sourceRuntimeId: receipt.sourceRuntimeId ?? runtimeId,
          sourceAgentId: receipt.sourceAgentId,
          sourceRole: receipt.sourceRole ?? "provider",
          tags: receipt.tags ?? ["receipt"],
        },
      );
    }

    /**
     * Refuse a put whose document could never be served: the snapshot reply
     * carrying it alone, under the shortest message id CultNet parses, sized as
     * `sendSchemaMessage` would send it. It is built from the record the
     * registry would store, which is exact only when the application stores
     * through the registry; a document the registry has no binding for is
     * sized as received.
     */
    function unservablePut(message: CultNetMessage): CultMeshRudpUnservableDocumentError | undefined {
      if (message.schemaVersion !== "cultnet.document_put_raw.v0") return undefined;
      let reply: CultNetMessage;
      try {
        reply = options.documents.createRawSnapshotResponseForPut(message, SHORTEST_MESSAGE_ID);
      } catch {
        reply = {
          schemaVersion: "cultnet.snapshot_response_raw.v0",
          messageId: SHORTEST_MESSAGE_ID,
          documents: [message.document],
        };
      }
      const responseBytes = encodeSchemaMessage(reply).byteLength;
      const fragmentCount = Math.max(1, Math.ceil(responseBytes / maxFragmentBytes));
      if ((maxPayloadBytes === undefined || responseBytes <= maxPayloadBytes)
        && fragmentCount <= maxReplyFragments) {
        return undefined;
      }
      return new CultMeshRudpUnservableDocumentError(
        message.messageId,
        message.document.recordKey,
        responseBytes,
        maxPayloadBytes,
        fragmentCount,
        maxReplyFragments,
      );
    }

    return {
      bind,
      get sendFailures() {
        return sendFailures;
      },
      async start(): Promise<void> {
        await new Promise<void>((resolve, reject) => {
          socket.once("error", reject);
          socket.bind(port, host, () => {
            socket.off("error", reject);
            const address = socket.address();
            if (typeof address === "object") {
              bind.port = address.port;
            }
            resolve();
          });
        });
        resendTimer = setInterval(() => {
          const nowMs = Date.now();
          for (const [key, record] of sessions) {
            if (record.session.checkTimeout(nowMs, sessionTimeoutMs)) {
              sessions.delete(key);
              closeSession(record);
              continue;
            }
            if (record.endingDeadlineMs !== undefined
              && (record.session.outstandingReliablePacketCount === 0 || nowMs >= record.endingDeadlineMs)) {
              endRefusedSession(key, record);
              continue;
            }
            for (const packet of record.session.dueResends(nowMs)) {
              sendPacket(record, packet);
            }
          }
        }, resendPollMs);
        resendTimer.unref?.();
      },
      close(): void {
        if (resendTimer) {
          clearInterval(resendTimer);
          resendTimer = undefined;
        }
        for (const record of sessions.values()) closeSession(record);
        sessions.clear();
        socket.close();
      },
    };
  }

  public static resolveRudpEndpoint(
    endpoint: string,
    environment: Record<string, string | undefined> = process.env,
  ): CultMeshRudpEndpoint {
    requireNonEmpty(endpoint, "endpoint");
    const text = endpoint.trim();
    if (text.toLowerCase().startsWith("rudp://")) {
      return CultMesh.parseRudpEndpoint(text);
    }
    if (!text.toLowerCase().startsWith("cultmesh://")) {
      return CultMesh.parseRudpEndpoint(`rudp://${text}`);
    }

    const uri = new URL(text);
    const authority = uri.hostname.trim();
    if (!authority) throw new Error("CultMesh URI must include an authority.");
    const slug = authority
      .replace(/[^a-z0-9]+/gi, "_")
      .replace(/^_+|_+$/g, "")
      .toUpperCase();
    for (const key of [`CULTMESH_URI_${slug}_RUDP`, `${slug}_CULTMESH_RUDP_ENDPOINT`]) {
      const resolved = environment[key]?.trim();
      if (resolved) {
        return CultMesh.parseRudpEndpoint(
          resolved.toLowerCase().startsWith("rudp://") ? resolved : `rudp://${resolved}`,
        );
      }
    }
    throw new Error(`CultMesh URI ${text} did not resolve to a RUDP endpoint.`);
  }

  public static parseRudpEndpoint(endpoint: string): CultMeshRudpEndpoint {
    requireNonEmpty(endpoint, "endpoint");
    const parsed = new URL(endpoint);
    if (parsed.protocol.toLowerCase() !== "rudp:") {
      throw new Error("RUDP endpoint must use the rudp:// scheme.");
    }
    if (!parsed.hostname || !parsed.port) {
      throw new Error("RUDP endpoint must include a host and port.");
    }
    const port = Number.parseInt(parsed.port, 10);
    if (!Number.isInteger(port) || port <= 0 || port > 65535) {
      throw new Error("RUDP endpoint port must be between 1 and 65535.");
    }
    const host = parsed.hostname;
    const uriHost =
      host.includes(":") && !host.startsWith("[") ? `[${host}]` : host;
    return { host, port, uri: `rudp://${uriHost}:${port}` };
  }

  public static async publishRudpDocumentOnce<TDefinition extends AnyCultCacheDocumentDefinition>(
    runtimeId: string,
    connectionId: number,
    endpoint: string | CultMeshRudpEndpoint,
    binding: CultNetDocumentBinding<TDefinition>,
    recordKey: string,
    value: CultCacheDocumentValue<TDefinition>,
    options: CultMeshRudpDocumentPublishOptions = {},
  ): Promise<"admitted" | "sent"> {
    requireNonEmpty(runtimeId, "runtimeId");
    requireNonEmpty(recordKey, "recordKey");
    if (options.sendOnly && options.writeReceipts) throw new TypeError("sendOnly and writeReceipts cannot be combined.");
    const registry = new CultNetDocumentRegistry([binding]);
    const messageId = options.messageId ?? `${runtimeId}:${binding.definition.type}:${recordKey}`;
    // Built before any connection and outside every try: a put that cannot be built is the caller's error, with its cause.
    const put = registry.createRawDocumentPutMessage(
      binding,
      messageId,
      recordKey,
      value,
      {
        sourceRuntimeId: options.sourceRuntimeId ?? runtimeId,
        sourceAgentId: options.sourceAgentId,
        sourceRole: options.sourceRole,
        tags: options.tags,
      },
    );
    const peer = await CultMesh.createRudpPeer(runtimeId, connectionId, endpoint, options);
    let peerError: Error | undefined;
    let onPeerError: ((error: Error) => void) | undefined;
    peer.on("error", (error) => {
      peerError = error instanceof Error ? error : new Error(String(error));
      onPeerError?.(peerError);
    });
    try {
      if (options.sendOnly) {
        try {
          if (peerError) throw peerError;
          peer.send(put);
          await Promise.race([
            peer.flush(options.flushTimeoutMs ?? 30_000),
            new Promise<never>((_, reject) => {
              onPeerError = reject;
              if (peerError) reject(peerError);
            }),
          ]);
        } catch {
          throw new CultMeshRudpWriteUnconfirmedError(messageId, "local_send_failed");
        } finally {
          onPeerError = undefined;
        }
        return "sent";
      }
      // A transport ack is not admission: the put completes on its result frame, and the WriteTracker alone decides
      // how it settles (write-receipt.md, "Client rules"). This function only maps the settlement to resolve/throw.
      let receiptCapable = false;
      let tracker: WriteTracker | undefined;
      let settlement: WriteSettlement | undefined;
      let wake: (() => void) | undefined;
      let serverHello: (() => void) | undefined;
      peer.on("message", (message: CultNetMessage) => {
        if (message.schemaVersion === "cultnet.hello.v0") {
          receiptCapable = helloAdvertisesWriteReceipts(message);
          serverHello?.();
        } else {
          tracker?.frame(message, Date.now());
        }
      });
      peer.on("close", () => tracker?.sessionEnd(Date.now()));
      onPeerError = () => {
        serverHello?.();
        tracker?.sendFailed(messageId, Date.now());
      };
      if (options.writeReceipts && !peerError) {
        const answered = new Promise<void>((resolve) => { serverHello = resolve; });
        peer.sendHello({
          schemaVersion: "cultnet.hello.v0", runtimeId, runtimeKind: "cultmesh-ts",
          supportedMessageVersions: [...CULTNET_WRITE_RECEIPT_MESSAGE_VERSIONS],
        });
        let helloTimer: NodeJS.Timeout | undefined;
        await Promise.race([answered, new Promise<void>((resolve) => { helloTimer = setTimeout(resolve, options.helloWaitMs ?? 500); })]);
        clearTimeout(helloTimer);
      }
      const writeTracker = new WriteTracker({
        windowMs: options.resultWindowMs ?? resultWindowMs(receiptCapable),
        onSettle: (_id, result) => { settlement = result; wake?.(); },
      });
      tracker = writeTracker;
      writeTracker.send(messageId, Date.now());
      if (peerError) {
        writeTracker.sendFailed(messageId, Date.now());
      } else {
        let rejectFlush: ((error: Error) => void) | undefined;
        onPeerError = (error) => {
          rejectFlush?.(error);
          writeTracker.sendFailed(messageId, Date.now());
        };
        try {
          peer.send(put);
          // The flush may not outlast the result window: a send nobody acknowledged by then is a local send failure.
          const windowRemaining = writeTracker.nextDeadlineMs(Date.now()) ?? 0;
          await Promise.race([
            peer.flush(Math.min(options.flushTimeoutMs ?? 30_000, Math.max(windowRemaining, 1))),
            new Promise<never>((_, reject) => {
              rejectFlush = reject;
              if (peerError) reject(peerError);
            }),
          ]);
        } catch {
          // Our own send failed or was never acknowledged: the put may or may not have left. Never a refusal.
          writeTracker.sendFailed(messageId, Date.now());
        } finally {
          rejectFlush = undefined;
        }
      }
      onPeerError = () => writeTracker.sendFailed(messageId, Date.now());
      while (!settlement) {
        const remaining = writeTracker.nextDeadlineMs(Date.now()) ?? 0;
        await new Promise<void>((resolve) => {
          const timer = setTimeout(resolve, remaining);
          wake = () => { clearTimeout(timer); resolve(); };
        });
        writeTracker.tick(Date.now());
      }
      if (settlement.outcome === "refused") throw new CultMeshRudpWriteRefusedError(settlement.response);
      if (settlement.outcome === "unconfirmed") throw new CultMeshRudpWriteUnconfirmedError(messageId, settlement.reason);
      return "admitted";
    } finally {
      onPeerError = undefined;
      peer.close();
    }
  }

  public static async publishRudpDocumentAndWaitForReceipt<TDefinition extends AnyCultCacheDocumentDefinition, TReceiptDefinition extends AnyCultCacheDocumentDefinition>(
    runtimeId: string, connectionId: number, endpoint: string | CultMeshRudpEndpoint,
    binding: CultNetDocumentBinding<TDefinition>, recordKey: string, value: CultCacheDocumentValue<TDefinition>,
    receiptBinding: CultNetDocumentBinding<TReceiptDefinition>, options: CultMeshRudpDocumentReceiptOptions = {},
  ): Promise<CultCacheDocumentValue<TReceiptDefinition>> {
    requireNonEmpty(runtimeId, "runtimeId");
    requireNonEmpty(recordKey, "recordKey");
    const messageId = options.messageId ?? `${runtimeId}:${binding.definition.type}:${recordKey}`;
    const put = new CultNetDocumentRegistry([binding]).createRawDocumentPutMessage(binding, messageId, recordKey, value, {
      sourceRuntimeId: options.sourceRuntimeId ?? runtimeId, sourceAgentId: options.sourceAgentId, sourceRole: options.sourceRole, tags: options.tags,
    });
    const peer = await CultMesh.createRudpPeer(runtimeId, connectionId, endpoint, options);
    let onReceiptError: ((error: Error) => void) | undefined;
    peer.on("error", (error) => {
      onReceiptError?.(error instanceof Error ? error : new Error(String(error)));
    });
    let cleanup: (() => void) | undefined;
    try {
      const receipt = new Promise<CultCacheDocumentValue<TReceiptDefinition>>((resolve, reject) => {
        const timeout = setTimeout(() => { cleanup?.(); reject(new Error(`Timed out waiting for RUDP application receipt for ${recordKey}.`)); }, options.receiptTimeoutMs ?? 5_000);
        const onMessage = (message: CultNetMessage): void => {
          if (message.schemaVersion === "cultnet.error.v0") { cleanup?.(); reject(new CultMeshRudpWriteRefusedError(message)); return; }
          if (message.schemaVersion !== "cultnet.document_put_raw.v0" || message.messageId !== messageId || message.document.schemaId !== receiptBinding.definition.schemaId) return;
          try {
            const decoded = decodeDocumentPayload(receiptBinding.definition, message.document.payload);
            cleanup?.();
            resolve(decoded);
          } catch (error) { cleanup?.(); reject(error); }
        };
        cleanup = (): void => { clearTimeout(timeout); peer.off("message", onMessage); onReceiptError = undefined; };
        onReceiptError = (error) => { cleanup?.(); reject(error); };
        peer.on("message", onMessage);
      });
      receipt.catch(() => {});
      peer.send(put);
      return await receipt;
    } finally {
      cleanup?.();
      onReceiptError = undefined;
      peer.close();
    }
  }

  public static async createRudpServer(
    runtimeId: string,
    connectionId: number,
    options: CultMeshRudpSocketOptions = {},
  ): Promise<CultNetRudpSocketTransportConnection> {
    requireNonEmpty(runtimeId, "runtimeId");
    const socket = options.socket ?? (await bindRudpSocket(options.bindHost ?? "127.0.0.1", options));
    return new CultNetRudpSocketTransportConnection({
      runtimeId,
      socket,
      mode: "server",
      connectionId,
      initialSequence: options.initialSequence,
      resendDelayMs: options.resendDelayMs,
      resendPollMs: options.resendPollMs,
      transportId: options.transportId,
      maxPayloadBytes: options.maxPayloadBytes,
      maxFragmentBytes: options.maxFragmentBytes,
      maxPendingReliablePackets: options.maxPendingReliablePackets,
      reconnectPolicy: options.reconnectPolicy,
    });
  }

  public static async createRudpClient(
    runtimeId: string,
    connectionId: number,
    endpoint: string | CultMeshRudpEndpoint,
    options: CultMeshRudpSocketOptions = {},
  ): Promise<CultNetRudpSocketTransportConnection> {
    requireNonEmpty(runtimeId, "runtimeId");
    const parsedEndpoint =
      typeof endpoint === "string" ? CultMesh.parseRudpEndpoint(endpoint) : endpoint;
    const socket = options.socket ?? (await bindRudpSocket(
      options.bindHost ?? (await rudpClientBindHost(parsedEndpoint.host)),
      options,
    ));
    return new CultNetRudpSocketTransportConnection({
      runtimeId,
      socket,
      mode: "client",
      remoteHost: parsedEndpoint.host,
      remotePort: parsedEndpoint.port,
      connectionId,
      initialSequence: options.initialSequence,
      resendDelayMs: options.resendDelayMs,
      resendPollMs: options.resendPollMs,
      transportId: options.transportId,
      maxPayloadBytes: options.maxPayloadBytes,
      maxFragmentBytes: options.maxFragmentBytes,
      maxPendingReliablePackets: options.maxPendingReliablePackets,
      reconnectPolicy: options.reconnectPolicy,
    });
  }

  public static async createRudpClientForPeer(
    runtimeId: string,
    connectionId: number,
    peer: CultMeshPeerCard,
    options: CultMeshRudpSocketOptions = {},
  ): Promise<CultNetRudpSocketTransportConnection> {
    const endpoint = peer.endpoints.find((value) =>
      value.toLowerCase().startsWith("rudp://"),
    );
    if (!endpoint) {
      throw new Error(`Peer ${peer.peerId} does not advertise a RUDP endpoint.`);
    }
    return CultMesh.createRudpClient(runtimeId, connectionId, endpoint, options);
  }

  public static async createRudpClientForAuthorizedPeer(
    runtimeId: string,
    connectionId: number,
    peers: CultMeshPeerCatalog,
    leases: CultMeshAuthorityLeaseCatalog,
    verseId: string,
    role: string,
    options: CultMeshAuthorizedRudpSocketOptions = {},
  ): Promise<CultNetRudpSocketTransportConnection> {
    const peer = peers.firstAuthorized(
      verseId,
      role,
      leases,
      options.shardId,
      options.at,
    );
    if (!peer) {
      throw new Error(`No authorized RUDP peer for role ${role} in Verse ${verseId}.`);
    }
    return CultMesh.createRudpClientForPeer(runtimeId, connectionId, peer, options);
  }

  public static async createRudpPeer(
    runtimeId: string,
    connectionId: number,
    endpoint: string | CultMeshRudpEndpoint,
    options: CultMeshRudpPeerOptions = {},
  ): Promise<CultNetPeer> {
    const client = await CultMesh.createRudpClient(
      runtimeId,
      connectionId,
      endpoint,
      options,
    );
    const ignoreError = (): void => undefined;
    client.on("error", ignoreError);
    try {
      client.connect(
        options.connectPayload === undefined
          ? undefined
          : Uint8Array.from(options.connectPayload),
      );
      await waitForRudpConnected(
        client,
        options.connectTimeoutMs ?? 1_000,
        `RUDP peer ${runtimeId}`,
      );
      const peer = new CultNetPeer(client, {
        wireContract: options.wireContract ?? "cultnet.schema.v0",
      });
      client.off("error", ignoreError);
      return peer;
    } catch (error) {
      try {
        client.close();
      } catch {
        // Best-effort cleanup; ignoreError stays attached so late socket error events do not go unhandled.
      }
      throw error;
    }
  }

  public static async createRudpPeerForPeer(
    runtimeId: string,
    connectionId: number,
    peer: CultMeshPeerCard,
    options: CultMeshRudpPeerOptions = {},
  ): Promise<CultNetPeer> {
    const endpoint = peer.endpoints.find((value) =>
      value.toLowerCase().startsWith("rudp://"),
    );
    if (!endpoint) {
      throw new Error(`Peer ${peer.peerId} does not advertise a RUDP endpoint.`);
    }
    return CultMesh.createRudpPeer(runtimeId, connectionId, endpoint, options);
  }

  public static async createRudpPeerForAuthorizedPeer(
    runtimeId: string,
    connectionId: number,
    peers: CultMeshPeerCatalog,
    leases: CultMeshAuthorityLeaseCatalog,
    verseId: string,
    role: string,
    options: CultMeshAuthorizedRudpPeerOptions = {},
  ): Promise<CultNetPeer> {
    const peer = peers.firstAuthorized(
      verseId,
      role,
      leases,
      options.shardId,
      options.at,
    );
    if (!peer) {
      throw new Error(`No authorized RUDP peer for role ${role} in Verse ${verseId}.`);
    }
    return CultMesh.createRudpPeerForPeer(runtimeId, connectionId, peer, options);
  }

  public static parseQuicRealtimeEndpoint(endpoint: string): ReturnType<typeof parseQuicRealtimeEndpoint> {
    return parseQuicRealtimeEndpoint(endpoint);
  }

  public static createQuicRealtimeConnector(
    options: CultMeshQuicRealtimeConnectorOptions = {},
  ): CultMeshQuicRealtimeConnector {
    return new CultMeshQuicRealtimeConnector(options);
  }

  public static createQuicRealtimeSessionManager(
    options: CultMeshQuicRealtimeSessionManagerOptions,
  ): CultMeshQuicRealtimeSessionManager {
    return new CultMeshQuicRealtimeSessionManager(options);
  }

  public static createQuicRealtimeProvider(
    options: CultMeshQuicRealtimeProviderOptions,
  ): Promise<CultMeshQuicRealtimeProvider> {
    return CultMeshQuicRealtimeProvider.listen(options);
  }
}

function cultMeshSchemaFromDefinition(
  definition: AnyCultCacheDocumentDefinition,
): CultMeshDocumentSchemaDescriptor {
  const { schemaId, schemaName, schemaVersion } = schemaIdentityOf(definition);
  return { type: definition.type, schemaId, schemaName, schemaVersion };
}

function normalizeCultMeshDocumentSchema(
  schema: CultMeshDocumentSchemaDescriptor,
): CultMeshDocumentSchemaDescriptor {
  const schemaId = schema.schemaId?.trim() || undefined;
  const inferredSchemaName = schema.schemaName?.trim() || inferCultMeshSchemaName(schemaId);
  const normalized = {
    type: schema.type?.trim() || undefined,
    schemaId,
    schemaName: inferredSchemaName,
    schemaVersion: schema.schemaVersion?.trim() || (inferredSchemaName ? schemaId : undefined),
  };

  if (!normalized.type && !normalized.schemaId && !normalized.schemaName) {
    throw new Error("Document schema must include type, schemaId, or schemaName.");
  }

  return normalized;
}

// One type owns a schema in a catalog, as in a registry. A handle whose type differs from the one already holding its
// schema id or schema name and version, or whose type already holds another schema, is refused. Handles of one type
// for one schema may repeat (one per record), and a handle without a type claims no type.
function cultMeshRefuseSecondCatalogType(
  schema: CultMeshDocumentSchemaDescriptor,
  byType: ReadonlyMap<string, { readonly schema: CultMeshDocumentSchemaDescriptor }>,
  bySchemaId: ReadonlyMap<string, { readonly schema: CultMeshDocumentSchemaDescriptor }>,
  bySchemaNameVersion: ReadonlyMap<string, { readonly schema: CultMeshDocumentSchemaDescriptor }>,
): void {
  if (!schema.type) {
    return;
  }
  const key = cultMeshSchemaNameVersionKey(schema);
  const sameType = byType.get(schema.type)?.schema;
  const holder =
    (sameType?.schemaId && schema.schemaId && sameType.schemaId !== schema.schemaId ? sameType : undefined) ??
    [schema.schemaId ? bySchemaId.get(schema.schemaId) : undefined, key ? bySchemaNameVersion.get(key) : undefined]
      .map(held => held?.schema)
      .find(held => held?.type !== undefined && held.type !== schema.type);
  if (holder) {
    const name = (held: CultMeshDocumentSchemaDescriptor) => held.schemaName ?? held.type ?? held.schemaId ?? "";
    throw new SchemaConflictError(schema.schemaId ?? schema.type, [name(holder), name(schema)], "",
      `CultMesh catalog schema ${cultMeshSchemaLabel(schema)} is held by type "${holder.type}" and cannot also be held by type "${schema.type}".`);
  }
}

function cultMeshSchemaNameVersionKey(
  schema: CultMeshDocumentSchemaDescriptor,
): string | undefined {
  return schema.schemaName
    ? `${schema.schemaName}@${schema.schemaVersion ?? ""}`
    : undefined;
}

function inferCultMeshSchemaName(schemaId: string | undefined): string | undefined {
  if (!schemaId) {
    return undefined;
  }
  const marker = schemaId.lastIndexOf(".v");
  if (marker <= 0 || marker + 2 >= schemaId.length) {
    return undefined;
  }
  const version = schemaId.slice(marker + 2);
  return /^\d+$/.test(version) ? schemaId.slice(0, marker) : undefined;
}

// The record a store document reads: the one under the handle's schema id, else one under an id the definition lists as
// compatible, as CultCache resolves it. A record under any other id is not this document, whatever
// its payload parses as.
function resolveCultMeshStoreDocumentRecord(
  records: readonly CultCacheEnvelope[],
  schema: CultMeshDocumentSchemaDescriptor,
  definition: AnyCultCacheDocumentDefinition,
): CultCacheEnvelope | undefined {
  const own = schema.schemaId ?? schema.type;
  const accepted = [own, ...cultMeshAcceptedSchemaIds(definition)];
  return records.find(candidate => candidate.schemaId === own)
    ?? records.find(candidate => candidate.schemaId !== undefined && accepted.includes(candidate.schemaId));
}

// The ids a definition's records may be stored under: its own first, then the ids it declares compatible.
function cultMeshAcceptedSchemaIds(definition: AnyCultCacheDocumentDefinition): readonly string[] {
  return schemaIdentityOf(definition).compatibleSchemaIds;
}

function cultMeshSchemaLabel(schema: CultMeshDocumentSchemaDescriptor): string {
  return schema.schemaId ??
    cultMeshSchemaNameVersionKey(schema) ??
    schema.type ??
    "<anonymous-schema>";
}

function requireNonEmpty(value: string, name: string): void {
  if (!value || value.trim().length === 0) {
    throw new Error(`${name} must be non-empty.`);
  }
}

function normalizeRudpDocumentPut(
  message: CultNetMessage,
  remote: { address: string; family: string; port: number },
  documents: CultNetDocumentRegistry,
): CultMeshRudpDocumentPut {
  if (message.schemaVersion !== "cultnet.document_put_raw.v0") {
    throw new Error(`Expected cultnet.document_put_raw.v0, received ${message.schemaVersion}.`);
  }
  const document: CultNetRawDocumentRecord = message.document;
  if (!document.schemaId || !document.recordKey) {
    throw new Error("Raw document put is missing schemaId or recordKey.");
  }
  if (document.payloadEncoding !== "messagepack") {
    throw new Error(`Unsupported raw payload encoding ${document.payloadEncoding}.`);
  }
  const definition = documents.getBySchemaId(document.schemaId)?.definition;
  return {
    schemaId: document.schemaId,
    recordKey: document.recordKey,
    storedAt: document.storedAt,
    sourceRuntimeId: document.sourceRuntimeId ?? null,
    sourceAgentId: document.sourceAgentId ?? null,
    sourceRole: document.sourceRole ?? null,
    tags: Array.isArray(document.tags) ? document.tags : [],
    remote,
    ...(definition
      ? { decoded: true, payload: decodeDocumentPayload(definition, document.payload) }
      : { decoded: false, payload: document.payload }),
  };
}

// The peer's record at the key under the first schema id, else under another id in the list. A record at the key under any
// other id is another type's, and is never taken in its place, whatever its payload parses as; none is not-found.
async function requestCultNetRawSnapshotDocument(
  peerOrProvider: CultNetPeer | (() => CultNetPeer | Promise<CultNetPeer>),
  schemaIds: readonly string[],
  recordKey: string,
  options: {
    timeoutMs?: number;
    messageIdPrefix?: string;
  } = {},
): Promise<CultNetRawDocumentRecord> {
  const peer = await resolveCultNetPeer(peerOrProvider);
  const messageId = `${options.messageIdPrefix ?? "cultmesh-snapshot"}:${Date.now()}:${Math.random().toString(16).slice(2)}`;
  const response = await requestCultNetRawSnapshot(peer, [recordKey], {
    messageId,
    timeoutMs: options.timeoutMs,
  });
  const atKey = response.documents.filter(candidate => candidate.recordKey === recordKey);
  const document = atKey.find(candidate => candidate.schemaId === schemaIds[0])
    ?? atKey.find(candidate => schemaIds.includes(candidate.schemaId));
  if (!document) {
    throw new Error(`CultMesh peer snapshot did not return ${schemaIds[0]} at ${recordKey}.`);
  }
  return document;
}

async function requestCultNetRawSnapshot(
  peer: CultNetPeer,
  recordKeys: readonly string[],
  options: {
    messageId: string;
    timeoutMs?: number;
  },
): Promise<CultNetSnapshotResponseRawMessage> {
  return new Promise<CultNetSnapshotResponseRawMessage>((resolve, reject) => {
    const cleanup = (): void => {
      clearTimeout(timer);
      peer.off("message", onMessage);
      peer.off("invalidMessage", onInvalidMessage);
      peer.off("error", onError);
      peer.off("close", onClose);
    };
    const rejectWith = (error: Error): void => {
      cleanup();
      reject(error);
    };
    const onMessage = (message: CultNetMessage): void => {
      if (isCultNetErrorMessage(message)) {
        cleanup();
        reject(new Error(message.error));
        return;
      }
      if (message.schemaVersion !== "cultnet.snapshot_response_raw.v0" ||
          message.messageId !== options.messageId) {
        return;
      }

      cleanup();
      resolve(message);
    };
    const onInvalidMessage = (error: Error): void => rejectWith(error);
    const onError = (error: Error): void => rejectWith(error);
    const onClose = (): void => rejectWith(new Error("CultNet peer closed before snapshot response."));
    const timer = setTimeout(
      () => rejectWith(new Error(`Timed out waiting for CultNet snapshot ${options.messageId}.`)),
      options.timeoutMs ?? 4_000,
    );

    peer.on("message", onMessage);
    peer.on("invalidMessage", onInvalidMessage);
    peer.on("error", onError);
    peer.on("close", onClose);
    peer.sendSnapshotRequest({
      schemaVersion: "cultnet.snapshot_request.v0",
      messageId: options.messageId,
      recordKeys: [...recordKeys],
    });
  });
}

async function resolveCultNetPeer(
  peerOrProvider: CultNetPeer | (() => CultNetPeer | Promise<CultNetPeer>),
): Promise<CultNetPeer> {
  return typeof peerOrProvider === "function"
    ? await peerOrProvider()
    : peerOrProvider;
}

function isCultNetErrorMessage(message: CultNetMessage): message is CultNetErrorMessage {
  return message.schemaVersion === "cultnet.error.v0";
}

async function bindRudpSocket(host: string, options: CultMeshRudpSocketOptions): Promise<Socket> {
  const socket = createSocket(host.includes(":") ? "udp6" : "udp4");
  const port = options.bindPort ?? 0;
  await new Promise<void>((resolve, reject) => {
    socket.once("error", reject);
    socket.bind(port, host, () => {
      socket.off("error", reject);
      resolve();
    });
  });
  return socket;
}

async function waitForRudpConnected(
  transport: CultNetRudpSocketTransportConnection,
  timeoutMs: number,
  description: string,
): Promise<void> {
  if (transport.connected) {
    return;
  }
  await new Promise<void>((resolve, reject) => {
    let settled = false;
    const cleanup = (): void => {
      clearInterval(poll);
      clearTimeout(timer);
      transport.off("error", onError);
      transport.off("close", onClose);
    };
    const finish = (error?: Error): void => {
      if (settled) {
        return;
      }
      settled = true;
      cleanup();
      if (error) {
        reject(error);
      } else {
        resolve();
      }
    };
    const check = (): void => {
      if (transport.connected) {
        finish();
      }
    };
    const onError = (error: Error): void => finish(error);
    const onClose = (): void =>
      finish(new Error(`${description} closed before handshake completed.`));
    const poll = setInterval(check, 5);
    const timer = setTimeout(
      () => finish(new Error(`Timed out waiting for ${description} handshake.`)),
      timeoutMs,
    );
    poll.unref?.();
    timer.unref?.();
    transport.once("error", onError);
    transport.once("close", onClose);
    check();
  });
}

function copyBudgetFor(
  transport: CultMeshStreamBodyTransport,
): CultMeshStreamNegotiation["copyBudget"] {
  switch (transport) {
    case "shared-memory":
    case "shared-d3d12-texture":
    case "shared-d3d11-texture":
    case "dma-buf":
    case "iosurface":
    case "ahardwarebuffer":
      return "zero-copy-target";
    case "cultcache-page":
      return "one-copy-fallback";
    case "inline-bytes":
      return "opaque-runtime";
  }
}

function nonBlankOr(value?: string, fallback = ""): string {
  return value && value.trim() ? value : fallback;
}

function parseCultMeshLocalityKind(
  value: string | undefined,
  fallback: CultMeshLocalityKind,
): CultMeshLocalityKind {
  switch ((value ?? "").trim().toLowerCase()) {
    case "automatic":
      return "automatic";
    case "inprocess":
    case "in-process":
      return "in-process";
    case "sharedmemory":
    case "shared-memory":
      return "shared-memory";
    case "ipc":
      return "ipc";
    case "network":
      return "network";
    case "wasm":
      return "wasm";
    default:
      return fallback;
  }
}
