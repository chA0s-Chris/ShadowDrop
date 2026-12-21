# Upgrade Chaos.Mongo to 1.0.0 and migrate blob storage to Chaos.Mongo.GridFS

> Issue: [#265](https://github.com/chA0s-Chris/ShadowDrop/issues/265)

## Rationale

ShadowDrop uses Chaos.Mongo 0.9.0 for MongoDB persistence and the driver's GridFS bucket for encrypted blobs.
Adopting Chaos.Mongo.GridFS lets the package manage streaming and upload cleanup while existing deployments keep
their collections, blob keys and download links. The upgrade also needs an explicit driver version because relying
on the new transitive minimum would downgrade MongoDB.Driver. Chaos.Mongo 1.0 raises the supported MongoDB
server minimum to 7.0. Older deployments must upgrade their server first.

The shared upload service owns the decision to remove a saved blob. Across all providers, a lost reply during
reservation completion must never cause deletion of content that a committed metadata record may reference.

## Acceptance Criteria

- [x] The API and its tests resolve Chaos.Mongo and Chaos.Mongo.GridFS 1.0.0 and the latest stable MongoDB.Driver
  release available at implementation time. Both graphs resolve System.IO.Hashing 10.0.11 or later.
- [x] Deployment guidance and the minimum-version integration fixture agree on MongoDB 7.0. Persistence tests pass
  on 7.0 standalone and the existing latest-stable standalone and replica set fixtures.
- [x] Concurrent calls to `MongoSerialization.EnsureConfigured()` return only after verifying the Standard
  GUID serializer. Both registration orders work and incompatible serializers fail startup.
- [x] Existing share links return the expected plaintext for full and empty GridFS files and an HTTP
  range reaching the final encryption chunk.
- [x] Both direct HTTP EOF checks reject extra bytes returned by an async-only stream.
- [x] A legacy custom-bucket HTTP range spans stored GridFS chunks and returns the expected bytes and
  range headers. CLI ranges return the expected encrypted chunks and metadata.
- [x] Legacy blobs support cross-chunk seeks without data or key changes. Successful deletion removes
  both the files document and all chunks for the GUID.
- [x] Missing reads throw `FileNotFoundException`. Missing and repeated deletes return `false` without removing
  chunks that lack a files document. Malformed keys are still rejected.
- [x] GridFS corruption or a concurrent change or deletion detected on open or read yields the existing invalid-data
  response during resolution. Detection during streaming fails the transfer without reporting a successful EOF.
- [x] Cancellation before a GridFS delete prevents the call. Once started, the bucket delete completes
  independently of caller cancellation.
- [x] New uploads stream from non-seekable sources and preserve the supplied GUID, blob key, filename, exact
  encrypted bytes and reported length.
- [x] GridFS source failure or cancellation through the final check before completion triggers an
  abort or compensation as applicable. Successful abort or compensation leaves no GridFS file or chunks for that upload.
  Duplicate IDs leave the original files document and chunks unchanged.
- [x] An ambiguous GridFS save retains the claim until expiry. The same applies if the source wrapper
  fails or observes cancellation after returning data to GridFS, even if the package cleans up successfully.
- [x] Across providers, cancellation at the final check skips completion and starts uncancelled cleanup.
- [x] For a returned blob, release the claim only after confirmed compensation. Retain the claim if
  compensation throws or returns an uncertain result, or if a failed filesystem save leaves cleanup uncertain.
- [x] A missing GridFS files document during compensation retains the claim and leaves residual chunks untouched.
- [x] Retained claims cause HTTP 400 before any same-ID write. A fresh reservation can proceed.
  The CLI keeps its current retry policy.
- [x] Expired reservations cannot be claimed or completed. On release LiteDB removes expired claims.
  MongoDB prunes them at the next reservation request.
- [x] Request cancellation cannot interrupt reservation completion once started. A confirmed rejection
  triggers compensation. Indeterminate completion preserves the blob and any claim.
- [x] An error after confirmed completion leaves the committed record and blob intact, with no
  compensation or claim release.
- [x] If claim release throws, the service logs the uncertain release outcome at Error with the file ID
  and release exception and propagates the original upload exception.
- [x] ShadowDrop logs ambiguous writes and failed service cleanup at Error without masking the original
  exception. The GridFS adapter rethrows wrapper-reported source failures and cancellations unchanged
  without logging them at Error.
- [x] GridFS works with LiteDB and MongoDB metadata. Filesystem and S3 register no GridFS bucket or
  `IGridFSBucketProvider` and run no GridFS configurator.
  Provider-combination, MongoDB startup, readiness, cleanup-lease and sweep tests pass.
- [x] Fresh and populated buckets accept GUID uploads after startup creates the missing non-partial unique
  chunks index.
- [x] `docs/DEPLOYMENT.md` covers server upgrades, acknowledged writes, driver timeouts and pre-traffic checks.
- [x] The deployment guide distinguishes application privileges from index repair privileges, explains
  when to create or unhide a chunks index and halts rollout on duplicate chunk pairs.
- [x] Read-only investigation guidance covers ShadowDrop errors and GridFS abort warnings.
  `docs/CLI.md` explains HTTP 400 on a retained claim and retry with a fresh reservation.
- [x] Automated tests cover the changed storage and reservation behavior, including diagnostics and
  retries by both share cleanup and the upload sweep after interrupted deletes.
- [x] Tests exercise production startup and an upload and read with LiteDB metadata and a custom GridFS
  bucket. A user with only database `readWrite` passes startup, readiness and an upload, read and delete check.
- [x] Scoped `./inspect_code.sh` on uncommitted changes reports no warnings or errors.
  `dotnet build -c Release ShadowDrop.slnx` and `dotnet test ShadowDrop.slnx` pass with Docker available.

## Technical Details

**Dependencies and registration.** Check NuGet for the latest stable MongoDB.Driver at implementation time.
Pin the exact version alongside both Chaos packages in `Directory.Packages.props`, reference all three directly
from `ShadowDrop.Api.csproj` and check the restored API and API test dependency graphs. Include a centrally versioned
direct API reference to System.IO.Hashing at 10.0.11 or later to prevent the new 8.0.0 minimum from downgrading
the shipped dependency. Verify both graphs.

Align `MongoDbTestImages.MinimumSupported`, its Renovate dependency name and the matching patch rule in
`renovate.json` with 7.0.x. Keep uploads transaction-free. In `docs/DEPLOYMENT.md`, require the server
upgrade before deploying ShadowDrop. From 5.0, upgrade through 6.0 and set feature compatibility to 6.0 before
moving to 7.0. After validating the 7.0 binaries, explain enabling feature compatibility 7.0 with `confirm: true`
and its downgrade implications. Link MongoDB's standalone and replica set instructions for each step.

In `CompositionRoot/DependencyInjection.cs`, call `WithGridFS` on the existing Mongo builder only for
`BlobStorageProvider.MongoGridFs`. Register `WithBucket<BsonDocument, Guid>` under `Storage.GridFsBucketName`
to accept absent or unstructured document metadata. Mirror this in `MongoPersistenceIntegrationTests`.
Preserve the five explicit mappings and manual startup configurators. Start the API with LiteDB metadata
and verify that it writes to and reads from the configured custom bucket.

Replace the early `Interlocked.Exchange` flag in `MongoSerialization.EnsureConfigured()`. Synchronize
`TryRegisterSerializer` and verification of the effective `GuidRepresentation.Standard` serializer.
Publish success only after verification. An incompatible registration must fail every caller. Test both
registration orders with `WithGridFS` and concurrent first callers in isolation from the process-wide
serializer state. Hold the first initializer before verification and assert no other caller returns early.

**Blob storage.** Inject `IGridFSBucket<BsonDocument, Guid>` into `MongoGridFsBlobStorage`. Keep the 32-character
N-format GUID as both key and filename. Pass the caller's ID and wrapped encrypted stream to
`UploadFromStreamAsync`. Use the returned file's `Length` for `UploadBlobDescriptor` and remove `CountingWriteStream`.
Use the package's seekable download stream for range requests. Map its `GridFSFileNotFoundException` to
`FileNotFoundException` on open and `false` on delete.

The seekable GridFS stream only supports asynchronous reads. In `DownloadFileService.DirectHttpDecryptingStream`,
replace both `ReadByte()` probes (empty file and final encryption chunk) with a cancellation-aware one-byte
`ReadAsync`. Zero bytes read indicates EOF. Preserve trailing-data rejection and length validation.

The EOF probes check the stream's output. GridFS skips chunk lookup for empty files and validates only
the chunks read after a seek. Neither path establishes the absence of extra stored chunks.

Map `GridFSCorruptFileException` and `GridFSFileChangedException` on open or async read to
`InvalidDataException`, preserving the inner exception, seeking and disposal. A change after open can mean
replacement or deletion. During resolution use the existing `InvalidRequest` response (400). Seed a negative
GridFS `length` to verify translation at open, including the inner exception and HTTP 400. Test direct HTTP
with a missing first chunk and with deletion of the files document between open and first read for empty and
single-chunk files. Keep the 404 path for a file already missing at open.

Test a separate multi-chunk transfer with enough valid initial data to start the response before encountering
a missing later GridFS chunk. Verify the stream exposes the original corruption exception as the cause and
the response copy fails after writing bytes. Never replace a started response or accept a truncated body as EOF.

**Cancellation and ownership.** Pass `CancellationToken.None` to `UploadFromStreamAsync`. A new non-owning source
wrapper checks the request token before and after each read, including EOF, and forwards it to the underlying
async read. A running database batch finishes before the next read observes cancellation. This lets GridFS abort
on a source error instead of faulting an in-flight write. If cancellation arrives after EOF, let finalization finish.
Explain in `docs/DEPLOYMENT.md` that driver and connection timeouts govern uncancelled operations.
Request cancellation alone places no upper bound on the wait.

Remove the driver-specific close, abort and delete sequence. Never delete by ID on an unconfirmed save.
Test these adapter outcomes with a hand-written bucket double, preserving the original exception in each case.

Use an internal `Exception.Data` key to tell the persistence service to retain the claim. Track read attempts,
positive byte counts actually returned to GridFS, and exceptions thrown by the wrapper.

- For a wrapper failure, including cancellation, preserve the exception and leave abort cleanup and its
  Warning to GridFS. The adapter emits no Error. Mark the exception if any bytes have already reached GridFS.
  Version 1.0.0 hides abort failures, so even a successful cleanup looks the same to the caller. Accept
  conservative retention for buffered data. Before any bytes reach GridFS a source failure permits release.
- If the package never attempted a read, keep existing service logging and permit release.
- Mark any other failure after a read attempt (including EOF). Log the exception, blob key and possible
  orphan risk at Error. This includes duplicate IDs and unsuitable indexes because exception types and
  messages cannot establish when a write failed.

**Reservation completion across providers.** In `UploadPersistenceService` retain the descriptor,
validate length and prepare the record. Check cancellation once after saving, immediately before
`TryCompleteReservationAsync`. Use `CancellationToken.None` for completion, compensation and release.

- If saving throws, never delete by ID in the service. Retain the claim until expiry for marked exceptions.
  Release it for unmarked exceptions, including S3 save failures. S3 save behavior stays unchanged in #265.
- For a returned blob, compensate on failure or cancellation before completion starts or a confirmed
  `false` completion result. Await compensation before release. A delayed S3 delete could otherwise
  remove a retry's content at the same key.
- A `true` result commits the upload. Never compensate for later cancellation or a subsequent error.
  In `UploadPersistenceServiceTests`, have a logger throw only on the success message after `true`.
  Assert that the completed record and blob survive and neither compensation nor claim release runs.
- If completion throws, preserve the blob and any claim even when a read shows no completed record.
  Log the uncertain outcome and defer cleanup pending verification. Replace the throwing double’s deletion
  expectation. Verify the original exception, logged identifiers and no compensation or release both for
  commit-then-throw and for a throw without a visible record.

**Upload compensation.** Define the result enum and add the method below to `IBlobStorage`.
Implement the method in all three providers and test doubles.

```csharp
public enum UploadCompensationResult { Uncertain = 0, Confirmed = 1 }

// IBlobStorage
Task<UploadCompensationResult> CompensateUploadAsync(String blobKey, CancellationToken cancellationToken);
```

Use this method for returned blobs in `UploadPersistenceService`. Only `Confirmed` permits release.
Keep the Boolean contract of `DeleteIfExistsAsync` for ordinary callers, including the sweep and share cleanup.

- Successful removal returns `Confirmed`. A missing file or object also returns `Confirmed` for filesystem
  and S3. A missing GridFS files document returns `Uncertain` because chunks may remain. Leave them alone.
  Test the different compensation outcomes alongside ordinary missing deletes.
- On `Uncertain` or a compensation exception, retain the claim. Log uncertain completion and failed cleanup at Error
  with file ID, available blob key, risk and any exception. Preserve the original upload failure.
  Verify HTTP 400 before storage on same-ID retries with residual GridFS chunks and after a delete
  times out following dispatch. Assert both failures are logged in the timeout case.
- If `ReleaseClaimAsync` throws, the claim may already have been released. LiteDB updates the record
  before checking file permissions. Simulate failures before and after that update. Assert an Error log
  with the file ID, release exception and uncertain outcome. Propagate the original upload failure and
  never repeat compensation.

In `LocalBlobStorage.DeleteBlobFile`, probe with `File.GetAttributes`. Return `false` on `FileNotFoundException`
or `DirectoryNotFoundException`, including after removal of the parent directory. Propagate
other I/O and access errors. Log directory pruning errors after successful deletion and still return `true`.
Remove both `File.Exists` guards. If `SaveAsync` created the file and then failed, attempt cleanup. On
uncertain removal, log the cleanup exception with file ID and key, mark the original exception for claim
retention and rethrow it unchanged. Never remove a pre-existing file.

Use deterministic filesystem tests independent of runner permissions. Cover absence, removal failures
during and after save, and pruning errors. In `UploadPersistenceServiceTests`, use hand-written doubles
to verify call order and tokens. Cancel just before storage returns a valid descriptor and separately
inside a successful completion. Verify that only the first case invokes compensation. Cover expiry and
pruning on both metadata providers.

Test and document in `docs/CLI.md` that automatic transport retries reuse the GUID. While compensation
is pending or a claim is retained, a retry returns HTTP 400 before storage is called. The CLI treats this
as terminal. Use a fresh reservation and investigate the old ID separately.

**Read-only investigation.** In `docs/DEPLOYMENT.md`, identify suspected orphans after interrupted deletes
or uncertain uploads. Keep Warning or more verbose logging for `Chaos.Mongo.GridFS.GridFSBucketProvider`
to capture skipped or failed abort cleanup. Correlate by file ID with ShadowDrop errors and cleanup
warnings, using bucket and blob key where available. Preserve the sweep's existing redaction of blob
keys and exception payloads. Stop API replicas and background jobs and drain other writers before checking
ownership. Record candidates and preserve all data. This guidance ends at identification.

Check the active metadata store directly, including reservations hidden by repository `GetAsync`.
Protect live reservations, completed uploads, `shares.Files[].FileId` and `share_operation_claims.FileIds`.
Match `uploaded_files` by both `_id` and `BlobKey`, parsing GridFS N-format GUIDs regardless of case.
Use the active LiteDB file offline or the MongoDB primary. Treat incomplete checks, failover or disagreement
between local and majority reads on replica sets as inconclusive.

Distinguish a complete GridFS file from chunks left without a files document. Ordinary missing-file deletes
leave those chunks untouched. For filesystem and S3 storage, identify the exact key beneath `Storage.LocalRoot`
or the configured S3 prefix using `S3ObjectKey.Build`. GridFS removal procedures and the recovery utility
belong to [#266](https://github.com/chA0s-Chris/ShadowDrop/issues/266).

**GridFS deletion.** Check cancellation immediately before calling `DeleteAsync` with `CancellationToken.None`.
While the process is alive, let both writes finish despite caller cancellation. Test cancellation before
dispatch and during the call, verifying the bucket token and result. Driver timeouts and crashes can still
interrupt deletion. In MongoDB integration tests, wrap the real bucket with a hand-written decorator whose
first delete removes the files document and throws before deleting chunks. For both `ShareCleanupService`
and `UploadSweepService`, verify the first run reports failure and retains chunks, metadata, accounting and
claim. Delegate the retry to the real bucket. It counts as missing and cleanup finishes accounting, metadata
and claim removal while leaving the chunks untouched.

**Upgrade tests.** Seed a custom bucket using the native driver in tests only, with standard GUIDs, absent
metadata, valid encrypted content and matching share records. Exercise full and empty HTTP downloads, a
range reaching the final encryption chunk, a later CLI chunk and cross-chunk seeks. Choose the legacy
file and range so a single HTTP request reads ciphertext starting in one stored GridFS chunk and continuing
into the next. Verify 206, exact plaintext, `Content-Range` and `Content-Length`. Compare files and chunks
with their pre-startup snapshots. After adapter deletion, assert zero matches for the GUID in both
`<bucket>.files._id` and `<bucket>.chunks.files_id`. Test both EOF probes with one extra byte.

Keep the shared blob-contract tests passing for GridFS. Unit-test wrapper tracking, claim retention and
adapter logging before and after the first positive read. Reserve failure-path integration coverage for
behavior that depends on real storage, batching or indexes. In MongoDB fixtures confirm a persisted
batch before failing the source or cancelling a pending non-seekable read. For mid-insert cancellation use
more than 32 default chunks. Correlate driver command events via `MongoOptions.ConfigureClientSettings` to
prove the second 16-chunk insert succeeds after cancellation, the next read observes it and no further insert
occurs. Separately cancel at the files insert after EOF. Verify storage returns a descriptor and the service
skips completion, deletes the blob and then releases the live claim. Assert zero matching files and chunks
when cleanup succeeds. Check that wrapper failures after data delivery still retain the claim.

In an isolated MongoDB test with test commands enabled, confirm a persisted batch and arm `failCommand`
for the next delete with a timeout error before failing the source. Verify the original
source exception, the package warning, residual chunks and a retained claim. A same-ID HTTP retry must
return 400 before storage is invoked.

**Indexes.** Keep automatic creation enabled. Seed fresh and populated buckets without indexes before running
`IMongoConfiguratorRunner.RunConfiguratorsAsync` at startup with a fresh service provider. Verify the committed, visible,
non-partial unique `{ files_id: 1, n: 1 }` chunks index before the first GUID upload and prove the upload succeeds. A matching
partial or non-unique index can survive startup and block uploads.
On standalone servers GridFS cannot confirm a hidden unique index. Verify GUID upload rejection, then
repair or unhide the index and verify recovery with a fresh service provider.

Require acknowledged GridFS writes even with LiteDB metadata. Before startup pause writers and check
populated buckets for duplicate `(files_id, n)` pairs. Record affected IDs, preserve every document and
halt the rollout on duplicates. Resolving data conflicts is outside #265.

After a clean check, keep writers paused for index repair. An administrator can unhide an otherwise
suitable index by name with `collMod`. If only partial or non-unique matches exist, use `createIndex`
to add the required visible, non-partial unique index under a distinct name. Keep the existing indexes.
This procedure requires no `dropIndex`. Halt rollout if the required index cannot be verified.
Restart instances after repair to refresh cached checks.

The application needs `listIndexes` and `find` on both bucket collections and `createIndex` for missing
indexes. For restricted roles, pre-provision the chunks index and the files index on
`{ filename: 1, uploadDate: 1 }`. Keep `collMod` with the administrator. `ShadowDropMongoConfigurator`
still needs `createIndex` on `uploaded_files`, `shares`, `share_operation_claims` and `upload_credentials`
whenever MongoDB is enabled, including with LiteDB.
Readiness checks connectivity alone. Before switching traffic verify the index and upload, read and delete
a disposable GUID file through the application with its configured role.

PR/MR description must include:

- A breaking-change notice linking the deployment guide and requiring MongoDB 7.0 before rollout.
- The pre-start duplicate `(files_id, n)` check and the requirement to halt on duplicates.
- The terminal HTTP 400 on retry with a retained claim and the need for a fresh reservation.

Use the `breaking` PR label for Release Drafter.
