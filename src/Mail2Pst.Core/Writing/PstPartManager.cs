// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Mail2Pst.Core;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.OutlookCategories;
using Mail2Pst.Core.Reporting;
using PSTFileFormat;

namespace Mail2Pst.Core.Writing;

/// <summary>One folder to pre-create, with the leaf container class it must carry.</summary>
internal readonly record struct FolderToPrecreate(IReadOnlyList<string> Path, FolderItemTypeName Type);

/// <summary>
/// Owns the output-PST part lifecycle for a single WritePlan call: the current PSTFile
/// handle, part numbering, rename-on-first-split, the per-part folder cache, the per-part
/// size estimate/counters, and the predictive + checkpoint splits. Behaviour is a 1:1
/// extraction of logic previously inline in PstWriter.WritePlan. The write itself is
/// supplied as a delegate so this class never depends on PstWriter and PSTFile stays
/// encapsulated.
/// </summary>
internal sealed class PstPartManager
{
    private readonly string _groupName;
    internal string PartMark { get; init; } = "-";
    private readonly string _outputDirectory;
    private readonly long? _maxSizeBytes;
    private readonly int _checkIntervalMessages;
    private readonly Action<PSTFile, PSTFolder, MailMessage> _writeMessage;
    private readonly Action<PSTFile, PSTFolder, ContactRecord> _writeContact;
    private readonly Action<PSTFile, PSTFolder, TaskRecord> _writeTask;
    private readonly Action<PSTFile, PSTFolder, AppointmentRecord> _writeAppointment;
    private readonly long _emptyStoreSize;

    private readonly List<string> _outputFiles = new();
    private readonly Dictionary<string, PSTFolder> _folders = new();
    private readonly Dictionary<uint, Dictionary<string, NodeID>> _names = new();     // by the ID of the folder that they are in
    // Every call of TopOfPersonalFolders gives a copy of its own, and one would undo the changes of the other.
    private PSTFolder? _top;
    private PSTFolder Top => _top ??= _file!.TopOfPersonalFolders;
    private readonly HashSet<PSTFolder> _dirtyFolders = new(ReferenceEqualityComparer.Instance);
    private PSTFile? _file;
    private string _currentPath = "";
    private int _partNumber = 1;
    private long _estimatedContentBytes;   // per-part; reset on split
    private int _messagesInCurrentPart;
    private bool _fullAtCheckpoint;
    private int _messagesSinceCheck;

    public PstPartManager(string groupName, string outputDirectory,
        long? maxSizeBytes, int checkIntervalMessages,
        Action<PSTFile, PSTFolder, MailMessage> writeMessage,
        Action<PSTFile, PSTFolder, ContactRecord> writeContact,
        Action<PSTFile, PSTFolder, TaskRecord>? writeTask = null,
        Action<PSTFile, PSTFolder, AppointmentRecord>? writeAppointment = null)
    {
        _groupName = groupName;
        _outputDirectory = outputDirectory;
        _maxSizeBytes = maxSizeBytes;
        _checkIntervalMessages = checkIntervalMessages;
        _writeMessage = writeMessage;
        _writeContact = writeContact;
        _writeTask = writeTask ?? ((_, _, _) => { });
        _writeAppointment = writeAppointment ?? ((_, _, _) => { });
        // From-scratch creation (PSTFile.CreateNewStore) seeds every part; the template
        // copy is retired. The initial on-disk size is the constant empty-store size.
        _emptyStoreSize = PSTFile.EmptyStoreSizeBytes;
    }

    public IReadOnlyList<string> OutputFiles => _outputFiles;
    internal Action<PlannedMessage>? Seen { get; init; }
    internal Action<PSTFile, PSTFolder, Dictionary<string, PSTFolder>, bool, bool>? WriteSearches { get; init; }
    internal PartCategories? Categories { get; init; }
    internal CalendarColours? CalendarColours { get; init; }
    internal OriginalFolderNames? FolderNames { get; init; }
    internal OutgoingViews? OutgoingViews { get; init; }
    /// <summary>Whether reminders ring and tasks and flags are in the To-Do List when the PST is opened.</summary>
    internal bool ToDoBar { get; init; }
    private readonly List<ToDoBar.Item> _toDo = [];
    private long _toDoBytes;      // of their texts, in the table of the To-Do List
    private const int BytesInBlock = 4096;      // texts of any length fill at least half of a block
    private static readonly PropertyID[] TextsInToDoList = [PropertyID.PidTagMessageClass, PropertyID.PidTagSubject, PropertyID.PidTagSentRepresentingName, (PropertyID)0x0E03, (PropertyID)0x0E04];
    /// <summary>For every finished part. Null for one without a list.</summary>
    internal List<ExpectedCategories?> ExpectedCategories { get; } = [];
    /// <summary>For every finished part: the folders that must have the view with the recipient.</summary>
    internal List<IReadOnlySet<uint>> ExpectedViews { get; } = [];
    public string CurrentPath => _currentPath;
    public bool CheckpointDue => _messagesSinceCheck >= _checkIntervalMessages;

    /// <summary>
    /// Opens the first (un-suffixed) part, begins saving, and pre-creates the given folders with their
    /// correct leaf item types (the IncludeEmptyFolders set + every contact/calendar/task target folder,
    /// so an empty source still appears as an empty typed folder). Call exactly once, before the loop.
    /// Validates the inventory FIRST, so a bad request throws before any PST file is created on disk.
    /// </summary>
    public void Begin(IReadOnlyList<FolderToPrecreate> foldersToPrecreate)
    {
        ValidateFolderInventory(foldersToPrecreate);   // fail before touching the filesystem
        EnsureOutputDoesNotExist(_groupName, _outputDirectory, PartMark);                    // fail before overwriting a pre-existing output PST

        _currentPath = StartNewFile(_groupName, null, _outputDirectory);
        _outputFiles.Add(_currentPath);
        // Outlook2007RTM is load-bearing: it matches the compatibility mode CreateEmptyStore writes
        // (fAMapValid=VALID_AMAP2) and that the independent reader + Outlook validate against. A
        // mismatch here corrupts the AMap marker; the IndependentValidationTests gate would catch it.
        _file = new PSTFile(_currentPath, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        _file.BeginSavingChanges();
        foreach (FolderToPrecreate folder in foldersToPrecreate)
            GetOrCreateFolder(folder.Path, folder.Type);   // GuardLeafClass is the second line of defense
    }

    // Finalize the list only after the last item of this part is known.
    private void StampCategoryFai()
    {
        var list = Categories?.FinishPart();
        ExpectedCategories.Add(list?.Expected);
        if (list is not var (xml, originals, _)) return;
        PSTFolder calendar = EnsureCalendarFolder();
        CategoryListFaiWriter.Stamp(_file!, calendar, xml, originals);
    }

    // Ensure a dedicated TOP-LEVEL "Calendar" (IPF.Appointment) folder to host the FAI, matching the
    // EXACT placement that was seen to work in Outlook (top-level "Calendar"). We do NOT stamp into the
    // appointment EVENT folders: those default to the nested path ["Calendars", CalId] (MappingEngine),
    // so the IPF.Appointment event folder is a grandchild of the root, and whether Outlook reads the
    // master list from a nested (non-top-level) calendar folder is UNPROVEN. So a store with appointments
    // may contain both its "Calendars/<id>" event tree and this "Calendar" FAI host — accepted (same as
    // the empty-Calendar-for-mail-only case). Reuse the top-level "Calendar" if it already exists (e.g. a
    // config whose appointment folder is a single top-level "Calendar" segment, or a prior stamp on this
    // part), else create it.
    // Edge case (rare, accepted): if a mail conversion legitimately produced its own top-level
    // "Calendar" folder (IPF.Note, e.g. mirrored from a source folder literally named "Calendar"),
    // the class check below falls through and creates a second, separate "Calendar" sibling
    // (IPF.Appointment) to host the FAI — two top-level folders sharing a display name but
    // distinguished by container class. Outlook tolerates this; we do not attempt to rename or merge.
    private PSTFolder EnsureCalendarFolder()
    {
        PSTFolder top = Top;
        PSTFolder? existing = top.FindChildFolder("Calendar");
        if (existing is not null &&
            string.Equals(existing.ContainerClass,
                PSTFolder.GetContainerClass(FolderItemTypeName.Appointment), StringComparison.Ordinal))
            return existing;
        return Create(top, "Calendar", FolderItemTypeName.Appointment);
    }

    // Pre-flight: reject an empty path or the same path requested as two different item types BEFORE any
    // file is created, so a bad inventory never leaves a partial PST on disk.
    private static void ValidateFolderInventory(IReadOnlyList<FolderToPrecreate> folders)
    {
        var seen = new Dictionary<string, FolderItemTypeName>(StringComparer.Ordinal);
        foreach (FolderToPrecreate folder in folders)
        {
            if (folder.Path is null || folder.Path.Count == 0)
                throw new ConfigValidationException("Folder path cannot be empty.");
            string key = FolderPathKey.Join(folder.Path);
            if (seen.TryGetValue(key, out FolderItemTypeName existing) && existing != folder.Type)
                throw new ConfigValidationException(
                    $"Folder '{FolderPathDisplay.Join(folder.Path)}' is requested as both {existing} and {folder.Type}.");
            seen[key] = folder.Type;
        }
    }

    /// <summary>Give an early diagnostic for existing outputs. Exclusive creation and
    /// non-replacing renames also protect files that appear after this check.
    /// Checks the single-file name (<c>Name.pst</c>) and — because a prior run may have split into
    /// <c>Name-1.pst</c>, <c>Name-2.pst</c>, … and we cannot know up front how many parts this run
    /// makes — any converter-owned split part by pattern.</summary>
    internal static void EnsureOutputDoesNotExist(string groupName, string outputDirectory, string mark = "-")
    {
        string singlePath = ResolveOutputPath(groupName, partNumber: null, outputDirectory);
        // Also a folder can have that name.
        if (Path.Exists(singlePath))
            throw new ConfigValidationException(
                $"'{singlePath}' already exists. Choose another name or an empty folder. Nothing was changed.");

        string dir = Path.GetDirectoryName(singlePath)!;   // = the resolved full output directory
        string? existingPart = FindExistingSplitPart(dir, groupName, mark);
        if (existingPart is not null)
            throw new ConfigValidationException(
                $"The folder already has '{existingPart}'. A part of this PST could get that name. Choose another name or an empty folder. Nothing was changed.");
    }

    /// <summary>Returns the path of the first existing converter-owned split part
    /// (<c>Name-1.pst</c>, <c>Name-2.pst</c>, …) in <paramref name="dir"/>, or <c>null</c>. Matches
    /// the exact split-naming pattern (a positive integer with no leading zero — parts are numbered
    /// from 1), so unrelated files such as <c>Name-old.pst</c> or <c>Name-0.pst</c> are ignored.
    /// Case-insensitive on Windows and macOS, case-sensitive on Linux (filesystem semantics).</summary>
    private static string? FindExistingSplitPart(string dir, string groupName, string mark)
    {
        if (!Directory.Exists(dir))
            return null;
        foreach (string path in Directory.EnumerateFileSystemEntries(dir, "*.pst"))
            if (IsPartOf(Path.GetFileNameWithoutExtension(path), groupName, mark))
                return path;
        return null;
    }

    /// <summary>Whether a file of this name is what a part of the other output is called.</summary>
    internal static bool IsPartOf(string name, string groupName, string mark) =>
        Regex.IsMatch(name, $"^{Regex.Escape(groupName + mark)}[1-9][0-9]*$", OperatingSystem.IsLinux() ? RegexOptions.None : RegexOptions.IgnoreCase);

    /// <param name="path">The folder of the next item.</param>
    /// <param name="items">How many must be in the same part.</param>
    public bool ShouldSplitBefore(IReadOnlyList<string> path, long messageSize, int items = 1) =>
        _messagesInCurrentPart > 0 && (HasFullTable(path, items) || _maxSizeBytes.HasValue &&
        (_fullAtCheckpoint || _emptyStoreSize + _estimatedContentBytes + messageSize >= _maxSizeBytes));

    /// <summary>So many items of this size together can be in one part.</summary>
    internal bool Fits(long size, int items) => BlocksOfItem * (long)items < MostBlocks && (!_maxSizeBytes.HasValue || _emptyStoreSize + size < _maxSizeBytes);

    /// <summary>The table of a folder cannot have more blocks. A normal mail takes about 400 bytes there, so that is more than a million mails.</summary>
    internal int MostBlocks { get; init; } = ushort.MaxValue + 1;
    // The most that a row can add: up to 18 texts and values of at most 3,580 bytes, two in a block, and the list of the rows.
    private const int BlocksOfItem = 16;

    private bool HasFullTable(IReadOnlyList<string> path, int items)
    {
        // The rows of the To-Do List come from all folders, and are written when the part ends.
        if (_toDoBytes / BytesInBlock + BlocksOfItem * (long)items >= MostBlocks) return true;
        bool above = FolderSegment.IsInFolderAbove(path[^1]);
        PSTFolder? folder = above && path.Count == 1 ? Top : _folders.GetValueOrDefault(FolderPathKey.Join(above ? [.. path.SkipLast(1)] : path));
        return folder?.GetContentsTable() is { } table && table.Heap.DataTree.DataBlockCount + BlocksOfItem * (long)items >= MostBlocks;
    }
    internal PSTFile Current => _file!;

    /// <summary>Predictive split: flushes the current part, then starts the next.</summary>
    public void FlushAndSplit()
    {
        Finish(splitting: true);
        StartNextPartAfterFlush();
    }

    public void Write(IReadOnlyList<string> path, MailMessage message)
    {
        PSTFolder folder = GetOrCreateFolder(path, FolderItemTypeName.Note);
        Categories?.Identify(message);
        _writeMessage(_file!, folder, message);
        Categories?.Add(message);
        if (message.IsFlagged || message.FollowUp is not null || message.Meeting?.Reminder is not null) ToDo(folder);
        _dirtyFolders.Add(folder);
    }

    public void WriteContact(IReadOnlyList<string> path, ContactRecord contact)
    {
        PSTFolder folder = GetOrCreateFolder(path, FolderItemTypeName.Contact);
        _writeContact(_file!, folder, contact);
        if (contact.OfOutlook.Count > 0) ToDo(folder);      // it can have a flag or a reminder of Outlook
        Categories?.AddContact(TagIdentity.Exact(contact.Categories, contact.UserFields));
        _dirtyFolders.Add(folder);
    }

    public void WriteGroup(IReadOnlyList<string> path, ContactGroup group, Action<PSTFile, PSTFolder, ContactGroup> write)
    {
        PSTFolder folder = GetOrCreateFolder(path, FolderItemTypeName.Contact);
        write(_file!, folder, group);
        if (group.OfOutlook.Count > 0) ToDo(folder);
        _dirtyFolders.Add(folder);
    }

    public void WriteTask(IReadOnlyList<string> path, TaskRecord task)
    {
        PSTFolder folder = GetOrCreateFolder(path, FolderItemTypeName.Task);
        _writeTask(_file!, folder, task);
        ToDo(folder);
        Categories?.AddCalendar(TagIdentity.Exact(task.Categories, task.UserFields));
        _dirtyFolders.Add(folder);
    }

    public void WriteAppointment(IReadOnlyList<string> path, AppointmentRecord appt)
    {
        PSTFolder folder = GetOrCreateFolder(path, FolderItemTypeName.Appointment);
        _writeAppointment(_file!, folder, appt);
        ToDo(folder);
        Categories?.AddCalendar(TagIdentity.Exact(appt.Categories, appt.UserFields));
        _dirtyFolders.Add(folder);
    }

    // The item that was just written to this folder.
    private void ToDo(PSTFolder folder)
    {
        if (!ToDoBar || folder.GetContentsTable() is not { RowCount: > 0 } table) return;
        int row = table.RowCount - 1;
        _toDo.Add(new(folder.NodeID.Value, table.GetRowID(row)));
        _toDoBytes += 16 + 2 * folder.DisplayName.Length;
        foreach (PropertyID text in TextsInToDoList)
            if (table.FindColumnIndexByPropertyTag(text, PropertyTypeName.PtypString) is >= 0 and var column) _toDoBytes += Math.Min(HeapOnNode.MaximumAllocationLength, table.GetPropertyValue(row, column)?.Length ?? 0);
    }

    public void OnWritten(long messageSize)
    {
        _estimatedContentBytes += messageSize;
        _messagesInCurrentPart++;
        _messagesSinceCheck++;
    }

    // Flush every folder that received a message since the last save. The vendored library
    // requires folder.SaveChanges() before file.EndSavingChanges() or the contents-table
    // update is lost — batching the per-folder save to each flush boundary (instead of per
    // message) avoids rewriting a folder's whole contents table on every single message.
    // An empty dirty set is a no-op (empty PSTs, pre-created-only folders, finish-with-no-writes).
    private void SaveDirtyFolders()
    {
        foreach (PSTFolder folder in _dirtyFolders)
            folder.SaveChanges();
        _dirtyFolders.Clear();
    }

    /// <summary>Saves dirty folders, then EndSavingChanges — the checkpoint path flushes here so progress can emit before the size decision.</summary>
    public void Flush()
    {
        SaveDirtyFolders();
        _file!.EndSavingChanges();
    }

    // Called after Flush. Defer rotation until ShouldSplitBefore sees another item,
    // otherwise a full final checkpoint creates an empty trailing PST.
    public void ResumeAfterFlush()
    {
        _fullAtCheckpoint = _maxSizeBytes.HasValue && _file!.BaseStream.Length >= _maxSizeBytes.Value;
        _messagesSinceCheck = 0;
        _file!.BeginSavingChanges();
    }

    public void Finish(bool splitting = false)
    {
        SaveDirtyFolders();
        ExpectedViews.Add(OutgoingViews?.Write(_file!, _folders) ?? new HashSet<uint>());
        StampCategoryFai();
        WriteSearches?.Invoke(_file!, Top, _folders, _partNumber == 1, splitting);
        if (ToDoBar) Writing.ToDoBar.Write(_file!, Top, _toDo);
        _file!.EndSavingChanges();
    }

    /// <summary>Closes the current handle. Idempotent: nulls the field first, so a second Close() is a
    /// no-op even when the first one failed (the last buffered write happens on close).</summary>
    public void Close()
    {
        PSTFile? file = _file;
        _file = null;
        file?.CloseFile();
    }

    public bool DeleteCurrentPart() => TryDeletePart(_currentPath);

    /// <summary>Measurement-only: aggregate this part's durable-memory residency from live state.</summary>
    internal Mail2Pst.Core.Diagnostics.DurableMemoryReport SnapshotDurableMemory(int messagesWritten)
    {
        if (_file is null) return new Mail2Pst.Core.Diagnostics.DurableMemoryReport(
            System.Array.Empty<Mail2Pst.Core.Diagnostics.FamilyResidency>(), 0, messagesWritten);
        return Mail2Pst.Core.Diagnostics.DurableMemoryCollector.Collect(_file, _folders.Values, messagesWritten);
    }

    // Closes the current (already-flushed) part and opens the next. PRECONDITION: the
    // caller has just flushed (EndSavingChanges). Once the old part is closed it is COMPLETE,
    // so _currentPath is cleared until the next part opens: if creating the next part throws,
    // the fatal-cleanup DeleteCurrentPart() must delete neither the completed part nor a
    // half-made next part (the orphan template copy is removed here). Builds the next part
    // fully into LOCALS before mutating shared state, so a StartNewFile/PSTFile failure leaves
    // the last-good part intact rather than half-initialised.
    private void StartNextPartAfterFlush()
    {
        Close();   // on failure _currentPath still names this part, so the caller removes it

        // The just-closed part is complete. There is no in-progress part until the next one
        // opens; clear _currentPath so an abort mid-split targets nothing (see DeleteCurrentPart).
        string completedPath = _currentPath;
        _currentPath = "";

        if (_partNumber == 1)
        {
            // First split: the initial "Name.pst" becomes part 1.
            string part1 = ResolveOutputPath(_groupName, 1, _outputDirectory, PartMark);
            try
            {
                TransientFileRetry.Run(() => File.Move(completedPath, part1));
            }
            catch (IOException ex)
            {
                // Any IOException that escapes the retry helper — a transient violation whose
                // retries were exhausted, or a non-transient one surfaced immediately — gets a
                // clear, attributable message instead of a bare File.Move failure. The initial
                // part still exists under its original name (the move failed) and is kept.
                throw new IOException(
                    $"Failed to rename '{completedPath}' to '{part1}' while starting split part 2.", ex).Shown();
            }
            _outputFiles[0] = part1;
        }

        int nextPartNumber = _partNumber + 1;
        string nextPath = "";
        PSTFile? nextFile = null;
        bool opened = false;
        try
        {
            nextPath = StartNewFile(_groupName, nextPartNumber, _outputDirectory);
            // same Outlook2007RTM contract as Begin()
            nextFile = new PSTFile(nextPath, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            nextFile.BeginSavingChanges();

            // New part open and ready — only now mutate shared state.
            _partNumber = nextPartNumber;
            _currentPath = nextPath;
            _outputFiles.Add(nextPath);
            _file = nextFile;
            _folders.Clear();
            _names.Clear();
            _toDo.Clear();
            _toDoBytes = 0;
            _top = null;
            _dirtyFolders.Clear();
            _fullAtCheckpoint = false;
            _estimatedContentBytes = 0;
            _messagesSinceCheck = 0;
            _messagesInCurrentPart = 0;
            opened = true;
        }
        finally
        {
            if (!opened)
            {
                // The split failed after the previous part was completed. Close the orphan
                // handle and delete the orphan template copy (if StartNewFile got that far) so
                // a failed split leaves no stray blank part. _currentPath stays "" so the
                // completed parts already on disk are preserved by the caller's fatal cleanup.
                try { nextFile?.CloseFile(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* The failure that stopped the split is already propagating. */ }
                if (nextPath.Length > 0) TryDeletePart(nextPath);
            }
        }
    }

    private string StartNewFile(string groupName, int? partNumber, string outputDirectory)
    {
        string fullPath = ResolveOutputPath(groupName, partNumber, outputDirectory, PartMark);
        TransientFileRetry.Run(() => PSTFile.CreateNewStore(fullPath));
        return fullPath;
    }

    private static string ResolveOutputPath(string groupName, int? partNumber, string outputDirectory, string mark = "-")
    {
        OutputNameValidator.Validate(groupName);
        string fileName = partNumber is null ? $"{groupName}.pst" : $"{groupName}{mark}{partNumber}.pst";
        string fullDir = Path.GetFullPath(outputDirectory);
        string fullPath = Path.GetFullPath(Path.Combine(fullDir, fileName));
        string relative = Path.GetRelativePath(fullDir, fullPath);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            throw new ConfigValidationException($"Resolved output path escapes the output directory: {fullPath}");
        return fullPath;
    }

    private PSTFolder GetOrCreateFolder(IReadOnlyList<string> path, FolderItemTypeName itemType)
    {
        if (path.Count == 0)
            throw new InvalidOperationException("GetOrCreateFolder requires a non-empty path.");

        PSTFolder current = Top;
        var prefix = new List<string>(path.Count);
        for (int i = 0; i < path.Count; i++)
        {
            string segment = path[i];
            prefix.Add(segment);
            string key = FolderPathKey.Join(prefix);
            bool isLeaf = i == path.Count - 1;
            if (isLeaf && FolderSegment.IsInFolderAbove(segment)) return current;
            // Leaf carries the requested item type; parents are containers (Note default is fine).
            FolderItemTypeName segType = isLeaf ? itemType : FolderItemTypeName.Note;

            if (_folders.TryGetValue(key, out PSTFolder? cached))
            {
                GuardLeafClass(isLeaf, segType, cached, key);
                current = cached; continue;
            }
            // A second folder with this name is always a new one, and is never found in place of the first.
            string name = FolderSegment.Name(segment);
            PSTFolder? existing = FolderSegment.IsNumbered(segment) ? null : Find(current, name);
            if (existing is not null && _folders.Any(f => FolderSegment.IsNumbered(f.Key[(f.Key.LastIndexOf('\0') + 1)..]) && f.Value.NodeID.Value == existing.NodeID.Value)) existing = null;
            if (existing != null) GuardLeafClass(isLeaf, segType, existing, key);
            current = existing ?? Create(current, name, segType);
            _folders[key] = current; // cache EVERY level, not just the leaf
            if (isLeaf) CalendarColours?.Write(_file!, current, key);
            FolderNames?.Write(_file!, current, key);
        }
        return current;
    }

    // The first folder with each name in a folder. To ask the table of the folder each time takes longer the more folders are in it.
    private Dictionary<string, NodeID> NamesIn(PSTFolder folder)
    {
        if (_names.TryGetValue(folder.NodeID.Value, out var names)) return names;
        _names[folder.NodeID.Value] = names = new(StringComparer.Ordinal);
        foreach (PSTFolder child in folder.GetChildFolders()) names.TryAdd(child.DisplayName ?? "", child.NodeID);
        return names;
    }

    private PSTFolder? Find(PSTFolder folder, string name) => NamesIn(folder).TryGetValue(name, out NodeID? id) ? _file!.GetFolder(id) : null;

    private PSTFolder Create(PSTFolder folder, string name, FolderItemTypeName type)
    {
        var names = NamesIn(folder);
        PSTFolder made = folder.CreateChildFolder(name, type);
        names.TryAdd(name, made.NodeID);
        return made;
    }

    // Two-way guard: a reused leaf's container class must match the requested item type
    // (mail asks for IPF.Note, contacts for IPF.Contact). Non-leaf segments are containers
    // and are not type-checked.
    //
    // Exception: a store-seeded special folder (e.g. "Deleted Items") carries an EMPTY
    // PidTagContainerClass — every writer-CREATED folder always gets a real IPF class, so an
    // empty/unset class uniquely marks an untyped seeded special. These are adoptable as any
    // item type (a source folder named "Deleted Items" then lands its mail in the store's
    // Deleted Items — the correct fidelity outcome), so reuse them rather than fail the run.
    private static void GuardLeafClass(bool isLeaf, FolderItemTypeName segType, PSTFolder folder, string key)
    {
        if (!isLeaf) return;
        if (string.IsNullOrEmpty(folder.ContainerClass)) return;   // untyped seeded special — adoptable
        string expected = PSTFolder.GetContainerClass(segType);   // e.g. "IPF.Contact" / "IPF.Note"
        if (!string.Equals(folder.ContainerClass, expected, StringComparison.Ordinal))
            throw new ConfigValidationException(
                $"Folder '{key}' already exists as '{folder.ContainerClass}'; cannot reuse it as '{expected}'.");
    }

    private static bool TryDeletePart(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        try { File.Delete(path); return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
