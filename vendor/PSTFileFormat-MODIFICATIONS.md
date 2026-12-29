# Local modifications to PSTFileFormat

This project vendors [`ROM-Knowledgeware/PSTFileFormat`](https://github.com/ROM-Knowledgeware/PSTFileFormat)
(upstream unmaintained since 2019), licensed under the GNU Lesser General Public License v3
(see `vendor/LICENSE-PSTFileFormat.txt`). The component remains LGPLv3; the complete corresponding
source — including the modifications listed below — is in `vendor/PSTFileFormat/`. Users may modify
that component and rebuild the application from source.

## Modifications (ContinuMail Converter, 2026)

Commit references are from the source repository history where available. Source snapshots
or public archives may not preserve the same history, so the summaries below are the
authoritative description of the local PSTFileFormat modifications.

- Added property IDs for transport headers, Internet references and In-Reply-To for PST mail export.
- Added `CreateNewStore` for exclusive file creation during conversion.
- Update the parent XXBlock after copy-on-write changes a child block ID during deletion.
- Check data tree, subnode and message size conversions for integer overflow.
- Added `PidTagNativeBody` property ID, used to tag HTML native bodies (`42ca02f`).
- Allocation-map free-space helpers + AMap-page caching to improve PST write throughput:
  `AllocationMapPage.GetMaxAlignedContiguousSpace` and an `AllocationHelper` free-space
  index/cache (`74dc446`, `6e41d6c`).
- Write correct To/Cc/Bcc recipient types and grouped display columns on written messages
  (`7129962`).
- Gmail-Takeout fidelity tweaks: NDR (non-delivery-report) suppression, unread-count
  handling, and locale handling (`e558191`).
- Added string-named (MNID_STRING) property support to `PropertyNameToIDMap`/`PropertyName`
  (register/read/round-trip; corrected string-id hash-bucket index `(wGuid<<1)|N`) + MV-Unicode
  multi-string setter on `PropertyContext` (ContinuMail, 2026).

- From-scratch empty-store creation: new file `PSTFile.Create.cs` adds `PSTFile.CreateEmptyStore` /
  `WriteRawScaffold` — builds a valid empty Unicode store (header + first AMap/PMap + empty NBT/BBT
  root leaves + Density List page) so the converter no longer needs to copy the retired blank-PST
  seed asset at startup (ContinuMail, 2026).
- `DefaultStoreTemplates` (new file `DefaultStoreTemplates.cs` + generated partial
  `DefaultStoreTemplates.Blueprint.g.cs`): replays a 1:1 node blueprint of a real Outlook empty
  store (43 nodes, byte-for-byte) into the raw scaffold, with per-store fresh-GUID substitution and
  English default-folder names, so Outlook accepts the from-scratch store without re-provisioning
  (ContinuMail, 2026).
- `PSTHeader.cs`: added `CreateNew` factory (allocates a zeroed header with correct magic/version
  fields), `EnsureNodeIndexAtLeast` (advances per-type NID high-water marks), and initialises
  `rgbFM`/`rgbFP` bytes to the post-scanpst pattern expected by the runtime allocator (ContinuMail, 2026).
- `RootStructure.cs`: added parameterless create-time constructor for use during from-scratch scaffold
  initialisation (ContinuMail, 2026).
- `AllocationHelper.cs` (`GrowPST`): marks the AMap page for each newly grown span as used in
  `rgbFM`, keeping the free-map consistent with the scanner's expectations (ContinuMail, 2026).
- `BTree/NodeBTreeLeafPage.cs`, `BTree/BlockBTreeLeafPage.cs`: added `CreateEmptyRoot` factory on
  each, producing a zeroed BTree leaf page with a valid page trailer (ContinuMail, 2026).
- `Pages/DensityListPage.cs`: added `CreateEmpty` factory, producing the empty Density List page
  that Outlook expects at offset 0x4200 in every store (ContinuMail, 2026).
- `HeapOnNode.cs`: replaced the linear free-space scan in `AddItemToHeap` with a maintained best-fit
  free-space index — a `SortedSet<(availableSpace, blockIndex)>` over not-provably-full blocks plus a
  per-block available-space map, queried in O(log n) and verified against the real block before use,
  maintained on every heap-item mutation and populated lazily at first allocation. This makes
  allocation cost independent of block count and item-size mix (fixes the O(n²) growth in
  `PSTFolder.AddMessage`'s per-row external columns). Allocation placement changes from first-fit to
  best-fit (valid PSTs; not byte-identical to prior output) (ContinuMail, 2026).

- Removed dead reader-only code with zero references from the converter: the appointment/calendar
  message family (`Appointment`, `SingleAppointment`, `RecurringAppointment`,
  `ModifiedAppointmentInstance`, `CalendarFolder`, `MeetingType`), the recurrence-pattern structures
  (`Messaging/Messages/RecurrencePatternStructure/`), the time-zone structures and helpers
  (`TimeZoneStructure/`, `TimeZoneDefinitionStructure/`, `Utils/TimeZoneInfoUtils*`,
  `Utils/RegistryTimeZoneUtils.Win32`, `Utils/AdjustmentRuleUtils.Win32`), and
  `InvalidRecurrencePatternException`. Also dropped the appointment-only members that referenced them
  (`AttachmentObject.StoreModifiedInstance` / `CreateNewExceptionAttachmentObject`) and the
  `CalendarFolder` branch in `PSTFolder.GetFolder` (an `IPF.Appointment` folder now returns a base
  `PSTFolder`). The write path (search-update queue included) is untouched; output PSTs are byte-for-byte
  unchanged and pass the round-trip + independent-reader gates (ContinuMail, 2026).

- Streaming of large attachments — new public APIs added to `BufferedBlockStore` and `DataTree` for streaming
  large-attachment writes with bounded resident memory (ContinuMail, 2026):
  - `BufferedBlockStore.PersistLeafBlocks(IEnumerable<ulong>)`: flush named leaf blocks to the BBT
    without clearing the pending-write set wholesale, leaving the spine pending for in-place updates.
  - `BufferedBlockStore.TryEvictLeaf(ulong, Func<ulong,bool>)`: residency-only eviction of a
    persisted, full leaf DataBlock from the in-memory buffer so block count stays bounded.
  - `BufferedBlockStore.ReadDataLeafWithoutCaching(ulong)`: read a persisted data leaf by BID without
    re-adding it to the resident buffer.
  - `BufferedBlockStore.PendingWriteCountForTest`: for tests — current pending (unwritten)
    block count.
  - `BufferedBlockStore.BufferedBlockCountForTest`: for tests — current resident block count.
  - `BufferedBlockStore.BlockReallocationsForTest`: for tests — BID reallocation counter
    (incremented in the non-pending `UpdateBlock` branch); used by the scaling gate to assert the spine
    is updated in-place across many batch boundaries.
  - `DataTree.AppendData(Stream, long)`: streaming append of `length` bytes from a `Stream` across
    leaf blocks with batched persist+evict, so resident memory is independent of attachment size.
  - `DataTree.IsRootPendingWriteForTest()`: for tests — whether the current root/spine
    block is still in the pending-write set.

- Streaming in the production write path — streaming-write APIs wired into the production write path,
  removing the writer-side OOM cliff on large attachments (ContinuMail, 2026):
  - `DataTree.SaveChanges()`: hoisted `DataBlockCount - 1` out of the zero-fill loop (the
    `DataBlockCount` getter clones the last XBlock/XXBlock for multi-level trees, so evaluating it
    on every iteration was wasteful). Behaviour-preserving performance fix; a modification to an
    existing method, not a new API.
  - `DataTree.AppendData(Stream, long, CancellationToken)`: cancellation-aware streaming append
    overload. Checks the token at the top of each leaf iteration (~8 KB); an
    `OperationCanceledException` propagates before the final spine `SaveChanges()`, leaving the
    tree partial+pending for the caller to discard with the in-progress PST part. The two-argument
    `AppendData(Stream, long)` overload (listed above) delegates to this with
    `CancellationToken.None`.
  - `NodeStorageHelper.StoreExternalProperty(PSTFile, HeapOnNode, ref SubnodeBTree, Stream, long,
    CancellationToken)` (`internal`): INSERT-only streaming store path. Routes small payloads
    (≤ `HeapOnNode.MaximumAllocationLength`) through the existing heap path after buffering them
    from the stream; routes large payloads into a fresh `DataTree` via
    `AppendData(stream, length, cancellationToken)` followed by a new subnode entry. No streaming
    UPDATE overload is provided — the converter writes `PidTagAttachData` exactly once per
    attachment, so an UPDATE path is never reached.
  - `PropertyContext.SetExternalProperty(PropertyID, PropertyTypeName, Stream, long,
    CancellationToken)`: INSERT-only streaming seam on the property context. Delegates to
    `NodeStorageHelper.StoreExternalProperty(…, Stream, long, CancellationToken)`. Throws
    `NotSupportedException` if a record for `propertyID` already exists (UPDATE not supported);
    the production write path never triggers this because `PidTagAttachData` is written once.

- Memory measurement — read-only residency snapshot APIs added for durable-memory
  measurement (measurement-only; no production behaviour change; each accessor is a property or
  method returning current in-memory counts/sizes and is never called on the hot write path)
  (ContinuMail, 2026):
  - `BufferedBlockStore.BlockBufferResidencyForTest(ulong? liveRootBid)`: returns
    `(int count, long payload, long pending, long evictable)` summarising the resident block
    buffer (count of buffered blocks, payload bytes, pending-write bytes, and evictable-leaf
    bytes). Read-only snapshot; does not mutate buffer state.
  - `BufferedBTreePageStore.PageBufferResidencyForTest()`: returns `(int count, long bytes,
    long pending)` for the resident BTree-page buffer. Read-only snapshot.
  - `HeapOnNode.HeapResidencyForTest()`: returns `(int bufferCount, long decodedBytes,
    int freeIndexEntries, int blockAvailEntries)` for the decoded-heap-block cache and
    free-space index entry counts. Read-only snapshot; does not mutate heap state.
  - `PSTFile.AMapResidencyForTest()`: returns `(int pageCount, long bytes,
    int maxFreeGeneral, int maxFreeAligned)` for in-memory AMap pages and free-index list
    lengths cached on the file object. Read-only snapshot.

- Cross-platform hygiene — removed the dead Windows-only Desktop-Search service probe
  (ContinuMail, 2026):
  - `SearchManagementQueue.cs`: deleted the unreachable static helpers
    `IsWindowsDesktopSearchIndexingEnabled()` and `FindService(string)` (the only
    `System.ServiceProcess.ServiceController` callers) and the `using System.ServiceProcess;`.
    They were reachable only from a commented-out ctor line; the ctor hardcodes
    `m_isWindowsDesktopSearchQueuing = false`, so WDS update-queuing is permanently disabled and
    the `SearchDomainObject.ContainsNode`-driven queue path is unchanged. This lets the
    Windows-only `System.ServiceProcess.ServiceController` NuGet ref be dropped from
    `Mail2Pst.Core.csproj` for the Linux/macOS port. The vestigial `System.ServiceProcess`
    `<Reference>` in the non-building upstream `PSTFileFormat.csproj` (the legacy old-style
    project file, not part of the Mail2Pst build) was also cleared for consistency.

- `PropertySetGuid.cs`: added `PSETID_Address = {00062004-0000-0000-C000-000000000046}` after
  `PSETID_Appointment` (ContinuMail addition 2026: contacts property set, required for
  `PidLidEmail1EmailAddress` / `PidLidEmail2EmailAddress` / `PidLidEmail3EmailAddress` and
  all other contact-address LIDs). Proved working by a write/reopen/read round-trip test
  via `PropertyNameToIDMap.ObtainIDFromName` + `PropertyContext.SetStringProperty` (see
  `tests/Mail2Pst.Core.Tests/PSTFileFormat/NumericNamedPropertyTests.cs`).

- `Messaging/Messages/ContactMessage.cs` (new file): `IPM.Contact` item factory mirroring `Note.cs`.
  `ContactMessage.CreateNewContact(PSTFile, NodeID)` calls `CreateNewMessage(file,
  FolderItemTypeName.Contact, parentNodeID, searchKey)` (sets `PidTagMessageClass` to `"IPM.Contact"`
  via `GetMessageClass(Contact)`), wraps the result via `ContactMessage(PSTNode)`, and sets
  `MSGFLAG_READ`, `InternetCodepage=65001` (UTF-8 — not Note's 1255 Hebrew default), and normal
  importance/priority. Also exposes `GetContact(PSTFile, NodeID)` for round-trip reads (ContinuMail,
  2026).

- `ListsTablesAndProperties/Enums/PropertyID.cs`: added 25 tagged contact `PidTag*` constants
  (ContinuMail addition 2026: contact props) — `PidTagGivenName`, `PidTagSurname`,
  `PidTagMiddleName`, `PidTagNickname`, `PidTagCompanyName`, `PidTagTitle`,
  `PidTagDepartmentName`, `PidTagBusinessTelephoneNumber`, `PidTagHomeTelephoneNumber`,
  `PidTagMobileTelephoneNumber`, `PidTagBusinessFaxNumber`, `PidTagPagerTelephoneNumber`,
  `PidTagBusinessHomePage`, `PidTagBirthday`, `PidTagHomeAddressStreet`,
  `PidTagHomeAddressCity`, `PidTagHomeAddressStateOrProvince`, `PidTagHomeAddressPostalCode`,
  `PidTagHomeAddressCountry`, `PidTagBusinessAddressStreet`, `PidTagBusinessAddressCity`,
  `PidTagBusinessAddressStateOrProvince`, `PidTagBusinessAddressPostalCode`,
  `PidTagBusinessAddressCountry`. All were absent from the upstream enum; none conflict with
  existing names or values (ContinuMail, 2026).

- `Messaging/Enums/PropertyLongID.cs`: added 12 email-address named-property LID constants
  (ContinuMail addition 2026: contact props) — `PidLidEmail1DisplayName`,
  `PidLidEmail1AddressType`, `PidLidEmail1EmailAddress`, `PidLidEmail1OriginalDisplayName`,
  `PidLidEmail2DisplayName`, `PidLidEmail2AddressType`, `PidLidEmail2EmailAddress`,
  `PidLidEmail2OriginalDisplayName`, `PidLidEmail3DisplayName`, `PidLidEmail3AddressType`,
  `PidLidEmail3EmailAddress`, `PidLidEmail3OriginalDisplayName`. All were absent from the
  upstream enum; none conflict with existing names or values. Used with `PSETID_Address` (already
  added, see previous entry) to write contact email addresses as MAPI named properties
  (ContinuMail, 2026).

- `ListsTablesAndProperties/Enums/PropertyID.cs`: added `PidTagProfession = 0x3A46` and
  `PidTagPersonalHomePage = 0x3A50` (ContinuMail addition 2026: vCard ROLE and home-page URL fields
  for contact write; neither name nor value existed in the upstream enum or the earlier ContinuMail
  batch; verified against a real Outlook contact PST).

- `Messaging/Enums/PropertyLongID.cs`: added `PidLidHasPicture = 0x8015` (ContinuMail addition
  2026: contact-photo presence flag, used with `PSETID_Address`; absent from the upstream enum and
  the earlier ContinuMail batch; verified against MS-OXPROPS specification and a real Outlook
  contact PST with embedded photo).

- Round-tripped recipient track status (`PidTagRecipientTrackStatus`) via `MessageRecipient.ResponseStatus` (written in `AddRecipient`, read in `GetRecipient`), and registered `PidLidResponseStatus` (0x8218, PSETID_Appointment) for meeting recipients (ContinuMail, 2026).

- `Messaging/Messages/RecurringAppointment.cs` (`GetRecurrencePattern`, end-by-date branch): compute
  `OccurrenceCount` for an end-by-date (UNTIL) recurring series via
  `CalendarHelper.CalculateNumberOfOccurences(...)` instead of the upstream hard-coded sentinel `10`
  (ContinuMail addition 2026: appointment recurrence write). Real classic-Outlook output writes the
  actual occurrence count even for end-by-date series, so the previous fixed `10` produced a
  `PidLidAppointmentRecur` blob that did not match Outlook byte-for-byte (e.g. the "2nd Tuesday until
  31 Jan 2027" ground-truth blob has `OccurrenceCount = 7`, not `10`). The computed count is always
  `>= 1`, preserving the upstream invariant that it must not be `0` (else Outlook 2003's recurrence
  window fails to load). Proven against the Outlook-authored ground-truth dump by
  `tests/Mail2Pst.Core.Tests/Vendor/RecurringAppointmentBlobTests.Monthly_2ndTuesday_full_blob_matches_dump`
  (full-blob byte equality). The end-after-N and never-end branches are unchanged.

- `Messaging/Messages/RecurringAppointment.cs` (`OriginalTimeZone` getter + `SetOriginalTimeZone` +
  new `m_originalTimeZone` field): cache the zone supplied to `SetOriginalTimeZone` and return it
  directly from the `OriginalTimeZone` getter on the write path, instead of re-deriving it from the
  serialized `PidLidTimeZoneStruct` blob via `RegistryTimeZoneUtils` (ContinuMail addition 2026:
  cross-platform recurrence write). The getter is read repeatedly while writing (the `StartDTUtc` and
  `LastInstanceStartDate` setters and `SaveChanges`); the upstream blob-derivation path calls
  `Microsoft.Win32.Registry`, which throws `PlatformNotSupportedException` on Linux/macOS (and, for a
  zone whose key name is absent from the registry, silently falls back to the local system zone). The
  cached field is null when the object is constructed by reading an existing file, so the read path is
  unchanged. Output PSTs are byte-for-byte unchanged (all `RecurringAppointmentBlobTests` full-blob
  gates still pass); proven by `RecurringAppointmentBlobTests.SetOriginalTimeZone_is_cached_not_re_derived_from_registry`.

- `Messaging/Messages/RecurringAppointment.cs` (new nullable `OccurrenceCount` field +
  `GetRecurrencePattern` end-after-N branch): when the caller supplies an explicit occurrence count
  (`OccurrenceCount > 0`), write it verbatim as the blob's `OccurrenceCount` instead of the date-span
  heuristic `CalendarHelper.CalculateNumberOfOccurences(...)` (ContinuMail addition 2026: appointment
  recurrence write, pre-merge review #5). The heuristic overcounts period-skipping COUNT series (e.g.
  `FREQ=MONTHLY;BYMONTHDAY=31;COUNT=5` spans 7 months → wrote 8; Feb-29 yearly `COUNT=3` → wrote 9),
  producing phantom occurrences in Outlook. The field is null for callers that do not set it (the
  vendor blob tests set `EndAfterNumberOfOccurences` directly), so those keep the heuristic and stay
  byte-identical. The end-by-date (UNTIL) branch is unchanged (it still uses the heuristic, which
  matches Outlook there). Proven by `AppointmentWriterRecurrenceTests.Count_series_month_overflow_writes_exact_occurrence_count`.

- `Messaging/Messages/RecurrencePatternStructure/AppointmentRecurrencePatternStructure.cs` (`GetBytes`):
  emit the `ExceptionInfo` and `ExtendedException` arrays sorted ascending by `NewStartDT` (a sorted copy;
  caller state untouched) instead of in insertion order (ContinuMail addition 2026: appointment recurrence
  write, pre-merge review #10). `WriteRecurrencePattern` already writes `ModifiedInstanceDates` sorted, and
  MS-OXOCAL 2.2.1.44 requires the exception arrays to be in the same ascending order and to correspond
  positionally. Overrides can arrive in arbitrary (SQLite row) order, which desynced the two arrays and
  risked scanpst `RepairRequired`. Single-exception and already-ordered cases sort to the same bytes, so
  existing blob gates are unaffected. Proven by
  `AppointmentWriterRecurrenceTests.Out_of_order_overrides_keep_exception_and_modified_date_arrays_corresponding`.

- `Messaging/Messages/RecurrencePatternStructure/AppointmentRecurrencePatternStructure.cs`: extracted the
  RecurrencePattern prefix bytes (ReaderVersion … EndDate) of `GetBytes` into a private
  `WriteRecurrencePattern(MemoryStream)` and added a public `byte[] GetRecurrencePatternBytes()` that emits
  ONLY that prefix — the bare MS-OXOCAL RecurrencePattern with no AppointmentRecurrencePattern tail
  (ContinuMail addition 2026: needed because `PidLidTaskRecurrence` (0x8116, PSETID_Task) stores a bare
  RecurrencePattern). `GetBytes` delegates the prefix to `WriteRecurrencePattern` and stays byte-identical
  for every appointment path. Supporting: `Messaging/Enums/PropertyLongID.cs` added
  `PidLidTaskRecurrence = 0x00008116`; `Messaging/NamedProperties/PropertyNames.cs` registered
  `PidLidTaskFRecurring` + `PidLidTaskRecurrence` under `PSETID_Task`. Byte-gated by
  `tests/Mail2Pst.Core.Tests/Vendor/RecurringAppointmentBlobTests.cs`
  (`GetRecurrencePatternBytes_is_the_prefix_of_GetBytes` + `Bare_pattern_matches_task_GT_oracle`).

- Cross-platform PST read path — the timezone reconstruction used when READING a recurring/single appointment
  back from a store (`OriginalTimeZone` getter -> `TimeZoneStructure.ToTimeZoneInfo` /
  `TimeZoneDefinitionRecurStructure.ToTimeZoneInfo` / `TimeZoneInfoUtils.GetSystemStaticTimeZone`) called the
  Windows registry via `RegistryTimeZoneUtils`, which returns `null` from `Registry.LocalMachine.OpenSubKey`
  on Linux/macOS and then dereferenced it, throwing `NullReferenceException` (ContinuMail addition 2026;
  surfaced by CI: the calendar tests read appointments back to assert blob bytes and failed on ubuntu/macOS
  while passing on Windows). Fixes (all null-guards / fallbacks; Windows behaviour is byte-for-byte unchanged
  because the registry keys are present there):
  - `Utils/RegistryTimeZoneUtils.Win32.cs`: `GetStaticTimeZoneInformation`, `GetDisplayName`, and
    `IsDaylightSavingsEnabled` now return gracefully (null / default) when the registry root key is absent.
  - `Utils/AdjustmentRuleUtils.Win32.cs` (`GetStaticAdjustmentRule`): returns null when the registry info is null.
  - `Messaging/Messages/TimeZoneStructure/TimeZoneStructure.cs` (`ToTimeZoneInfo`) and
    `Messaging/Messages/TimeZoneDefinitionStructure/TimeZoneDefinitionRecurStructure.cs` (`ToTimeZoneInfo`):
    fall back to the zone id when the registry display names are null, so `CreateCustomTimeZone` (which rejects
    null names) still succeeds — the zone's offset and DST transitions come from the structure bytes, not the
    registry, so this is display-only.
  - `Utils/TimeZoneInfoUtils.Win32.cs` (`GetSystemStaticTimeZone`): when the registry info is null, reconstruct
    from the runtime's own zone database (`TimeZoneInfo.FindSystemTimeZoneById`, cross-platform via ICU),
    falling back to UTC. The production WRITE path is registry-free already (the zone is cached at
    `SetOriginalTimeZone`); this makes the READ path (tests / any cross-platform reader use) equally safe.
  Regression test: `RecurringAppointmentBlobTests.ToTimeZoneInfo_without_registry_display_names_does_not_throw`
  (runs on Windows too, by using an unknown zone id whose registry key is absent — the same null path as Linux).

- Cross-platform PST write path — `Messaging/Messages/TimeZoneStructure/AdjustmentRuleHelper.cs`
  (`FromTransitionTime`): some non-Windows (ICU) `TimeZoneInfo` rules express a DST transition as a fixed
  calendar date over a multi-year span (e.g. "Romance Standard Time"/Europe zones on Linux/macOS), which the
  one-time `SYSTEMTIME` absolute form cannot hold. Upstream threw
  `"Cannot create transition time with absolute date that spans multiple years"`, which aborted writing ANY
  appointment (single or recurring) in such a zone off-Windows (ContinuMail addition 2026; CI-surfaced). It now
  converts the fixed date to the equivalent relative-yearly rule (Nth weekday of the month) instead of throwing
  — approximate but valid. Only reached off-Windows (Windows rules are floating, so Windows byte output is
  unchanged). Regression test:
  `RecurringAppointmentBlobTests.FromTransitionTime_multi_year_fixed_date_becomes_relative_rule`.

- `ListsTablesAndProperties/Enums/PropertyID.cs`: added `PidTagRoamingXmlStream = 0x7C08` (MS-OXOCFG
  category-list config stream, `PT_BINARY`); absent from the upstream enum, no name/value conflict
  (ContinuMail addition 2026: PST-baked category colours).
- `Messaging/Folders/PSTFolder.cs`: added `AddAssociatedMessage(MessageObject)`,
  `AssociatedMessageCount`, and `GetAssociatedMessage(int)` — write/enumerate FAI (associated) messages
  in a folder's associated contents table. `AddAssociatedMessage` guarantees `MSGFLAG_ASSOCIATED` (0x40)
  on the message. Mirrors `AddMessage`/`GetMessage`/`MessageCount` but omits
  PidTagContentCount/unread/SearchManagementQueue bookkeeping (an FAI is not a visible folder item) and
  saves the associated table immediately. The regular `AddMessage` path is untouched (ContinuMail
  addition 2026: PST-baked category colours). Proven by
  `tests/Mail2Pst.Core.Tests/PSTFileFormat/AssociatedMessageTests.cs`.

- scanpst-clean writer fixes (ContinuMail, 2026 — root-caused via differential scanpst
  repair-diff/poke experiments; before these, EVERY written message failed scanpst's
  contents-table cross-check with "row doesn't match sub-object" → RepairRequired):
  - `Messaging/Messages/MessageObject.cs` (`SaveChanges`): compute `PidTagMessageSize` as the
    on-disk size (data tree + all subnodes) unconditionally, removing the pre-Outlook2007SP2
    legacy branch (`GetTotalLengthOfAllProperties + attachments`) that undercounts — scanpst
    recomputes the on-disk size and validates each folder contents-table row against it.
    Guarded by `tests/Mail2Pst.Integration.Tests/MessageSizeFidelityTests.cs`.
  - `NodeDatabse/DataTree/DataTree.cs`: extracted the zero-fill loop of `SaveChanges` into a public,
    idempotent `ZeroFillPendingBlocks()` (`SaveChanges` calls it, behaviour unchanged).
    `Messaging/Messages/MessageObject.cs` (`SaveChanges`) and
    `Messaging/Messages/ModifiedAppointmentInstance.cs` (`SaveChanges`) call it before reading
    `TotalDataLength` for `PidTagMessageSize`. When a message's property heap spans more than one
    data block, `DataTree.SaveChanges` zero-fills every block but the last to the full 8176 bytes,
    so a length read before that fill was too small and scanpst reported the contents-table row as
    not matching the sub-object. Guarded by
    `MessageWhosePropertyHeapSpansSeveralBlocks_StoresOnDiskMessageSize` in
    `tests/Mail2Pst.Integration.Tests/MessageSizeFidelityTests.cs`.
  - `Messaging/Attachments/AttachmentObject.cs` (`StoreModifiedInstance`) and
    `Messaging/Messages/ModifiedAppointmentInstance.cs` (`SaveChanges`): same fix for
    recurrence-exception sub-objects — the PtypObject record size, `PidTagAttachSize`, and the
    instance's own `PidTagMessageSize` now use the on-disk data length unconditionally. Guarded
    by `tests/Mail2Pst.Core.Tests/Writing/ExceptionInstanceSizeFidelityTests.cs`.
  - `Messaging/Messages/MessageObject.cs`: added `CreateNewAssociatedMessage(PSTFile,
    FolderItemTypeName, NodeID)` and extracted a private node-type parameter from
    `CreateNewMessage` (normal-message path unchanged) so FAI messages are allocated with
    `NID_TYPE_ASSOC_MESSAGE` — scanpst rejects a `NID_TYPE_NORMAL_MESSAGE` nid in an associated
    contents table ("Associated Contents Table has a bad RowID") and orphan-recovers the FAI as
    a visible message. Used by the converter's `CategoryListFaiWriter`. Guarded by
    `tests/Mail2Pst.Core.Tests/OutlookCategories/CategoryListFaiWriterTests.cs`.

- Large-PST FPMap page-index fix (ContinuMail, 2026-07-08 — surfaced by scanpst on a 3.6 GB
  converted store; only reachable on PSTs larger than ~2 GB, which the earlier scanpst-clean rung
  ladder (1–2-message stores) never grew large enough to hit):
  - `NodeDatabse/Pages/FPMapPage.cs` + `NodeDatabse/AllocationHelper.cs` (`GrowPST`): place the
    first (and every) FPMap page at the **+1024** slot of its AMap interval, not +1536. The FMap is
    always absent at an FPMap interval (FPMap intervals ≡ 256 mod 496, FMap intervals ≡ 128 mod 496
    — they never coincide), so the special pages pack `AMap@+0, PMap@+512, FPMap@+1024`. The vendored
    code used a fixed +1536 slot, which (a) put the FPMap one page past where scanpst validates it
    (`FirstPageOffset` was `0x7C004A00`; corrected to `0x7C004800`) and (b) left +1024 unallocated,
    so a message block overwrote it → scanpst Sig/PTYPE/CRC/BID mismatches on the FPMap page. Also
    fixed `GetFPMapPageIndex` to scale ×64 (`(n-128*64)/(496*64)`, was FMap's `(n-128)/496`) so the
    trailer BID resolves to the page's own offset. Only reachable on PSTs > ~2 GB. Verified
    scanpst-clean on a source-grown >2 GB store; guarded by
    `tests/Mail2Pst.Core.Tests/PSTFileFormat/AllocationPageOffsetTests.cs` and
    `tests/Mail2Pst.Integration.Tests/LargeStoreFPMapTests.cs`.
  - `NodeDatabse/Pages/AllocationMapPage.cs` (`GetFreeByteCount`, new) +
    `NodeDatabse/AllocationHelper.cs` (`ValidateAllocationMap`): recompute the header's
    `cbAMapFree` from the actual AMap bitmaps at finalize instead of trusting the running
    `-=`/`+=` counter, which accumulates drift over the millions of allocations a large store
    performs (scanpst: "Computed cbAMapFree of X, but header has Y"). Small stores were already
    self-consistent, so their output is byte-unchanged; only large (multi-GB) stores are corrected.

- Reading large data without holding it in memory (ContinuMail, 2026-12-23):
  - `NodeDatabse/DataTree/DataTreeStream.cs` (new), `NodeDatabse/DataTree/DataTree.cs` (`OpenRead`,
    `ReadDataBlockWithoutCaching`, `CheckedDataLength` taken out of `GetData`) and
    `ListsTablesAndProperties/PropertyContext/PropertyContext.cs` (`OpenExternalRecordData`): a
    seekable stream that reads one block at a time and keeps none, with the same checks as `GetData`.
    `BufferedBlockStore` keeps every block it reads, so an attachment was in memory several times.
    Guarded by `tests/Mail2Pst.Integration.Tests/Reverse/ExportMemoryTests.cs`.

- Faster reading (ContinuMail, 2026-12-23). The bytes and the checks are the same:
  - `NodeDatabse/DataTree/DataBlock.cs`, `NodeDatabse/Block/Block.cs`,
    `NodeDatabse/Block/BufferedBlockStore.cs` (`GetBlockForReading`), `NodeDatabse/DataTree/DataTree.cs`
    (`GetData`, `ReadDataBlockWithoutCaching`) and `ListsTablesAndProperties/HeapOnNode/HeapOnNode.cs`:
    a block that is only read is no longer copied, cached and cloned. Reading a large property took
    more than nine times its size in memory. Code that writes still gets its own copy.
    Guarded by `tests/Mail2Pst.Core.Tests/PSTFileFormat/BlockReadingCostTests.cs`.
  - `NodeDatabse/PSTCRCCalculation.cs`: the CRC uses the PCLMULQDQ instruction where the processor has
    it, and the tables elsewhere. Guarded for every length by
    `tests/Mail2Pst.Core.Tests/PSTFileFormat/CrcTests.cs`.
  - `ListsTablesAndProperties/BTreeOnHeap/BTreeOnHeapDataRecord.cs`: records are created directly, not
    through reflection.
  - `ListsTablesAndProperties/PropertyContext/PropertyContext.cs`: `DecodeString8`, set by the caller, reads
    8-bit texts, and `DeserializeMultiString` takes a decoder for lists of them.
    `Enums/PropertyTypeName.cs`: added `PtypMultiString8 = 0x101E`.
  - `Messaging/Messages/RecurringAppointment.cs`: added `FirstDayOfWeek`. `AddModifiedInstanceAttachment` takes an
    action for further properties of a changed date, and a location that is null stays that of the series.
    `RecurrencePatternStructure/AppointmentRecurrencePatternStructure.cs`: `CalculateFirstDateTimeInDays`
    takes the first day of the week.
  - `RecurringAppointment.cs`: `SetWholeDays`. The rule of whole days counts from 00:00 and in days of 1440 minutes, as in
    Outlook. A first or last day without midnight no longer throws (`TimeZoneInfoUtils.SafeConvertToUtc`, which uses the
    offset before the change).
  - `RecurringAppointment.cs`: `SetClockLength`. The rule of a series has the minutes that the clock counts, while other
    minutes pass in the first date when the clock changes within it.
  - `ExceptionInfoStructure.cs`: reading `IsReminderSet` gave the opposite.
  - `PropertyContext.cs`: `GetAllProperties` reads more than one leaf. It gave nothing for an item with more than about
    440 properties, so the size of the item was wrong too.
  - `MessageObject.cs`: `SourceModified` keeps the time of the last change from the source when an item is saved.
  - `ModifiedAppointmentInstance.cs`, `RecurringAppointment.cs`: the same for a changed date of a series. Guarded by `tests/Mail2Pst.Core.Tests/Reverse/Items/AppointmentsBackTests.cs`.
  - Long values in table rows (2026-12-24). scanpst.exe compares a value over 2,048 bytes in a row with the one in the object by
    block number, so both now use the same blocks, as Outlook writes it:
    `ListsTablesAndProperties/NodeStorageHelper.cs` (`MaximumUnsharedLength`, `MoveLongValueToSubnode`, and a short value that
    replaces a long one goes back to the heap), `PropertyContext.cs` (`MoveLongValueToSubnode`, `GetSharedValue`),
    `Tables/TableContext.cs` (`ShareValue`), `Tables/TableContextHelper.cs`, `Messaging/Folders/PSTFolder.cs`,
    `Messaging/Messages/MessageObject.cs` and `Messaging/Attachments/AttachmentTable.cs`.
    `NodeDatabse/DataTree/DataTree.cs`: `Delete` lowers the count of a shared root and leaves the blocks below it alone.
    `NodeDatabse/SubnodeBTree/SubnodeBTree.cs`: a new entry at the end starts a new block, so a folder has room for about 173,000
    long values and not half of it. Deleting the first entry of a block updates the key in the parent.
    Guarded by `tests/Mail2Pst.Core.Tests/Writing/PstWriterSubjectTests.cs`.

- `ListsTablesAndProperties/Tables/TableContext.cs`: rows get a node of their own from 1,009 bytes on, as in Outlook, and not
    from 3,581. After Outlook deleted a row from a larger table in the heap, the folder still showed the mail.
    Guarded by `tests/Mail2Pst.Core.Tests/Vendor/RowPlaceTests.cs`.
- `Messaging/Messages/MessageObject.cs`, `Note.cs`, `Attachments/AttachmentObject.cs`, `NodeDatabse/PSTNode.cs`: a mail attached to
    another one as a message (`CreateAttachedNote`, `StoreMessage`, `OpenMessage`).
- `NodeDatabse/Node.cs`, `Block/BufferedBlockStore.cs`, `DataTree/DataTree.cs`, `SubnodeBTree/SubnodeBTree.cs`: `Unshare`, for a PST from
    Outlook. A copy of an item uses the same blocks there. Changing one of the two freed what the other still uses, because
    only the block that was replaced was counted. `Messaging/Messages/MessageObject.cs`: `SaveSmaller` writes the sizes and no time.
    Guarded by `tests/Mail2Pst.Integration.Tests/Reverse/CleanCopyTests.cs`.
- `ListsTablesAndProperties/PropertyContext/PropertyContext.cs`: `Restore`, for texts that the import had to store without their NUL characters. It gets the property too.
    Guarded by `tests/Mail2Pst.Core.Tests/Writing/NullCharactersTests.cs`.
- `Messaging/NamedProperties/PropertyNameToIDMap.cs`: `HintOf`, for a property with a name in a set of its own, such as
    `OnlineMeetingInformation` of Exchange. Guarded by `tests/Mail2Pst.Integration.Tests/Reverse/MeetingMailTests.cs`.
- `Messaging/Attachments/AttachmentObject.cs`, `Messaging/Messages/RecurringAppointment.cs`: a changed date names the date that it replaces
    (`PidTagExceptionReplaceTime`), and its `PidTagStartDate` and `PidTagEndDate` are its own. The number of dates can be given for a series that
    ends on a day too. `PidLidClipStart` and `PidLidClipEnd` are midnight of this computer, and 23:59 for a series without an end.
    `Messaging/Enums/IconIndex.cs`: meetings. The message of a changed date can have people and files (`AddModifiedInstanceAttachment`), and
    `Messaging/Messages/RecurrencePatternStructure/ExceptionInfoStructure.cs` reads whether it has files as it is written.
    `Messaging/Messages/MessageObject.cs`: a hidden item (saved search, category list) has no time of sending or delivery.
    `Messaging/Recipients/` and `Messaging/Enums/RecipientFlags.cs`: a person of a changed date can have an answer of its own or not be there.
    Guarded by `tests/Mail2Pst.Core.Tests/Calendar/CalendarLimitsTests.cs` and `tests/Mail2Pst.Core.Tests/Writing/DocumentedValuesTests.cs`.
- `ListsTablesAndProperties/PropertyContext/PropertyContext.cs`: `GetBytesProperty` reads a `PtypGuid` too, so that `CopyGuidProperty` can put it in a table.
    Guarded by `tests/Mail2Pst.Core.Tests/Writing/OutgoingViewsTests.cs`.
- `Messaging/Messages/ContactMessage.cs`, `Messaging/Messages/MessageObject.cs`: `CreateNewContact` can take a node ID that was allocated before, so that two groups can name each other.
    Guarded by `tests/Mail2Pst.Core.Tests/Reverse/GroupLinkTests.cs`.
- `NodeDatabse/PSTEncryptionUtils.cs`, `NodeDatabse/DataTree/DataBlock.cs`: a block is copied and decoded in one pass, eight bytes at a time.
    Guarded by `tests/Mail2Pst.Core.Tests/Vendor/PermuteTests.cs`.
- `NodeDatabse/DataTree/DataTree.cs` (`GetData`): the buffer of a value is not filled with zeros first. It is returned only when every byte was read.
- `ListsTablesAndProperties/PropertyContext/PropertyContext.cs`: the last text of 1,000 letters or more is kept, so that several readers of the header fields read them once.
    Guarded by `tests/Mail2Pst.Core.Tests/Vendor/LongTextTests.cs`.
- `Messaging/Messages/TimeZoneDefinitionStructure/TimeZoneDefinitionRecurStructure.cs` (`FromTimeZoneInfo`): the zone gets the name that Windows has for it, also on Linux and macOS.
    Guarded by `tests/Mail2Pst.Core.Tests/Calendar/ZoneNamesTests.cs`.
- `Messaging/Recipients/RecipientsTable.cs`: `AddRecipient` takes more flags for a person of a changed date.
- `NodeDatabse/Pages/FreeMapPage.cs`, and `vendor/Utilities/ByteUtils/BigEndianReader.cs` and `LittleEndianReader.cs`: a read that gives fewer
    bytes than asked for is repeated. A value that is cut off is an error, not zeros.
- `NodeDatabse/BTree/BufferedBTreePageStore.cs`: at most about 1,000 index pages stay in memory for each of the two trees. The buffer is emptied only
    when every page is in the file. Guarded by `tests/Mail2Pst.Core.Tests/PSTFileFormat/BufferedBTreePageStoreResidencyTests.cs`.
- `ListsTablesAndProperties/BTreeOnHeap/BTreeOnHeap.cs` (`RemoveRecord`): an emptied leaf leaves the cache. The heap gives its ID to the next leaf, which was not found.
    Guarded by `tests/Mail2Pst.Core.Tests/Vendor/LimitsAndDamageTests.cs`.
- `ListsTablesAndProperties/HeapOnNode/HeapOnNode.cs`: an error when a heap needs more than 65,536 blocks. The number began again at 0, so an ID led to another item.
    Guarded by `tests/Mail2Pst.Core.Tests/Vendor/LimitsAndDamageTests.cs`.
- `NodeDatabse/Block/BlockID.cs` (`Internal`): keeps the upper 32 bits of the ID. A PST that has had more than a billion blocks could not be changed.
    Guarded by `tests/Mail2Pst.Core.Tests/Vendor/LimitsAndDamageTests.cs`.
- `NodeDatabse/Block/Block.cs`: a read of a block that gives fewer bytes than asked for is repeated. A sound block was called damaged.
    Guarded by `tests/Mail2Pst.Core.Tests/Vendor/LimitsAndDamageTests.cs`.
- `PSTFile.cs`: a file whose header cannot be read is closed at once. It stayed locked until the garbage collector ran.
    Guarded by `tests/Mail2Pst.Core.Tests/Vendor/LimitsAndDamageTests.cs`.
- `NodeDatabse/SubnodeBTree/SubnodeBTree.cs` (`Delete`, `GetDataLengthOfAllSubnodes`): a node that lies in itself gives an error. It was a stack overflow, which ends the process.
    Guarded by `tests/Mail2Pst.Core.Tests/Vendor/LimitsAndDamageTests.cs`.
- `Messaging/NamedProperties/PropertyNameToIDMap.cs` (`FillMap`): the map is kept only when it is whole. After an error the next caller got a part of it, and values were missing without a word.
    Guarded by `tests/Mail2Pst.Core.Tests/Vendor/LimitsAndDamageTests.cs`.
- `NodeDatabse/AllocationHelper.cs`: a new allocation map is placed by its number, also when more bytes follow the PST. The last map in the header must be inside the file.
    A map that calls its own page free is an error. The search for free space did not end.
    Guarded by `tests/Mail2Pst.Core.Tests/Vendor/LimitsAndDamageTests.cs`.
- `ListsTablesAndProperties/Tables/TableContext.cs` (`OpenRow`, `CloseRow`), `Tables/TableContextHelper.cs`, `Messaging/Folders/PSTFolder.cs`,
    `Messaging/Attachments/AttachmentTable.cs` and `Messaging/Recipients/RecipientsTable.cs`: the cells of a new row are set in memory and stored
    once. A file that is only read keeps one block of rows, and not all of them. The PST has the same bytes.
    Guarded by `tests/Mail2Pst.Core.Tests/Vendor/LargeTableTests.cs`.
- `ListsTablesAndProperties/Tables/TableContext.cs` (`GetRowIndex`): the row of an ID comes from a dictionary, made at the first question,
    and no longer from a search through all rows. Guarded by `LargeTableTests.The_row_of_an_ID_is_right_after_every_change`.
- `ListsTablesAndProperties/HeapOnNode/HeapOnNode.cs`: the items of at most 64 blocks stay in memory when a file is read, and after each save
    when it is written. The table of a large folder was in memory whole, in the writer and in every reader. The PST has the same bytes.
    Guarded by `tests/Mail2Pst.Core.Tests/PSTFileFormat/HeapOnNodeResidencyTests.cs`.
- `Messaging/NamedProperties/PropertyNameToIDMap.cs`: the string names of a file are read once, and not for each lookup.
    Guarded by `StringNamedPropertyTests.A_name_is_looked_up_without_reading_the_list_again`.
- `NodeDatabse/AllocationHelper.cs`: the search for free space looks at groups of 512 pages, then at the pages of one group. The place that it finds is the same.
- `NodeDatabse/AllocationHelper.cs` (`GrowPST`): the file gets its new length instead of 248 KB of zeros, and the new allocation page always
    goes to its fixed place. Guarded by `tests/Mail2Pst.Core.Tests/PSTFileFormat/GrowTests.cs`.
- `NodeDatabse/DataTree/DataTree.cs`, `XBlock.cs`, `XXBlock.cs`, `NodeDatabse/Block/BufferedBlockStore.cs` (`PeekBlock`): code that only reads the list of the
    blocks of a tree over 8.3 MB gets the list itself and no copy. Guarded by `tests/Mail2Pst.Core.Tests/PSTFileFormat/LargeTreeCostTests.cs`.
- `NodeDatabse/AllocationHelper.cs`, `Pages/AllocationMapPage.cs`, `PSTFile.cs`: the allocation pages and the FMap pages are written once for each
    transaction, before the header says that they are valid, and not for every block. All pages without free space share one object, and only changed
    pages are counted again. Guarded by `tests/Mail2Pst.Core.Tests/PSTFileFormat/AllocationPagesTests.cs`.
- `NodeDatabse/Pages/AllocationMapPage.cs`: the searches for free space skip bytes that are all used or all free.
    Guarded by `tests/Mail2Pst.Core.Tests/PSTFileFormat/AllocationMapPageTests.cs`.
- `NodeDatabse/Block/BufferedBlockStore.cs` (`SaveChanges`): a tree with more than 64 blocks in memory lets its data blocks go when they are in the file.
    Guarded by `tests/Mail2Pst.Core.Tests/PSTFileFormat/BufferedBlockStoreResidencyTests.cs`.
- `NodeDatabse/AllocationHelper.cs`: the search for free space looks at many pages at once. The place that it finds is the same.
- `Messaging/Folders/PSTFolder.cs` (`GetHierarchyTable`), `PSTFile.cs`: while changes are saved, the table with the folders of a folder is read
    once and not again for each of them. The PST has the same bytes. Guarded by `tests/Mail2Pst.Core.Tests/Vendor/ManyFoldersTests.cs`.
- `Messaging/Folders/PSTFolder.cs` (`GetAssociatedContentsTable`): in a file that is only read, the table of the hidden items of a folder is read
    once and not again for each item. Guarded by `tests/Mail2Pst.Core.Tests/Vendor/ManyHiddenItemsTests.cs`.
- `ListsTablesAndProperties/HeapOnNode/HeapOnNode.cs` (`UpdateFillLevelMap`): a map of the free space that stays the same is not written again.
    Guarded by `HeapOnNodeResidencyTests.A_map_that_stays_the_same_is_not_written_again`.
- `ListsTablesAndProperties/HeapOnNode/HeapOnNode.cs`: a table that has the most blocks that a PST allows is refused with an error that says so.
    The number of a block has 16 bits, so an item in one more block would be looked for in another one. Guarded by `tests/Mail2Pst.Core.Tests/Vendor/LimitsAndDamageTests.cs`.
- `Messaging/Messages/MessageObject.Properties.cs` (`TopicOf`), `ModifiedAppointmentInstance.MessageProperties.cs`: the conversation topic ends at
    4,088 letters. Outlook 16 refuses to copy an item with a longer one into another PST. The title stays whole. Guarded by
    `tests/Mail2Pst.Core.Tests/Writing/PstWriterSubjectTests.cs`.
- `ListsTablesAndProperties/Tables/TableContext.cs` (`TryAddLastRowID`): a row whose ID comes after all others is added to the last leaf of the index
    without making its records into objects first. The PST has the same bytes. Guarded by `tests/Mail2Pst.Core.Tests/Vendor/RowIndexTests.cs`.
- `NodeDatabse/DataTree/DataTree.cs` (`PeekDataBlock`, `OverwriteInDataBlock`), `Tables/TableContext.cs`, `HeapOnNode/HeapOnNode.cs`: code that only
    reads a block gets no copy, and a row is changed in a block that is not in the file yet. A block that is in the file still gets a new one in its
    place. The PST has the same bytes. Guarded by `tests/Mail2Pst.Core.Tests/Vendor/LargeTableTests.cs`.
- `ListsTablesAndProperties/BTreeOnHeap/BTreeOnHeap.cs`, `BTreeOnHeapLeaf.cs`: a property that is added, changed or removed is put into the bytes of its
    leaf. All other records were written again each time. The PST has the same bytes. Guarded by `tests/Mail2Pst.Core.Tests/Vendor/PropertyLeafTests.cs`.
- `vendor/Utilities/ByteUtils/LittleEndianWriter.cs`, `Conversion/LittleEndianConverter.cs`: a number is written without an array of its own.
- `ListsTablesAndProperties/Tables/TableContext.cs` (`GetRowForCell`): the cells of an open row are set in the row and not in a copy of it.
    Guarded by `LargeTableTests.A_cell_of_an_open_row_does_not_copy_the_row`.
- `NodeDatabse/SubnodeBTree/SubnodeBTree.cs` (`GetLeafEntry`): a lookup copies the entry that it finds, and not its whole block.
    Guarded by `tests/Mail2Pst.Core.Tests/Vendor/SubnodeLookupTests.cs`.
- `Messaging/Messages/MessageObject.cs` (`AttachmentTable`, `RecipientsTable`): in a file that is only read, an item without such a table is not
    asked for it again. Guarded by `tests/Mail2Pst.Core.Tests/Vendor/ReadOnceTests.cs`.
- `ListsTablesAndProperties/Tables/TableContext.cs` (`GetRowToRead`): in a file that is only read, the cells of a row come from one copy of it.
    Guarded by `tests/Mail2Pst.Core.Tests/Vendor/ReadOnceTests.cs`.
- `ListsTablesAndProperties/PropertyContext/PropertyContext.cs` (`GetRecordByPropertyID`): the ID is compared as a number, without an array for each lookup.
    Guarded by `tests/Mail2Pst.Core.Tests/Vendor/PropertyLeafTests.cs`.
- `NodeDatabse/DataTree/DataBlock.cs` (`WriteDataBytes`): the data are coded straight into the block that is written. They were copied twice before.
    Guarded by `tests/Mail2Pst.Core.Tests/Vendor/PermuteTests.cs`.

See the project git history (`git log -- vendor/PSTFileFormat`) for the full diffs.
