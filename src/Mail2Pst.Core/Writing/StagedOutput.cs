// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Mail2Pst.Core.Reporting;

namespace Mail2Pst.Core.Writing;

public enum StagedState { Running, AwaitingAcceptance, Withheld }

/// <summary>One output while it is being written: a folder "Name.partial-[id]" beside the final files. Files
/// get their final names only through <see cref="Publish"/> or, when only the source
/// was damaged or not all on this computer, <see cref="Accept"/>. Whatever else happens, the folder name says that the content is not finished.</summary>
internal sealed class StagedOutput
{
    private const string StateFile = "state.json";
    private static readonly Regex FolderPattern = new(@"^(?<name>.+)\.partial-[0-9a-f]{32}$", RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true, Converters = { new JsonStringEnumConverter() },
    };

    private sealed record Content(StagedState State, string Name, IReadOnlyList<string> Files, string? Report);

    private readonly string _destination;
    private Content _content;

    private StagedOutput(string directory, Content content)
    {
        DirectoryPath = directory;
        _destination = Path.GetDirectoryName(directory)!;
        _content = content;
    }

    public string DirectoryPath { get; }
    public StagedState State => _content.State;

    public static StagedOutput Create(string destinationDirectory, string name)
    {
        string folder = Path.Combine(Path.GetFullPath(destinationDirectory), $"{name}.partial-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        var staged = new StagedOutput(folder, new Content(StagedState.Running, name, Array.Empty<string>(), null));
        staged.Save();
        return staged;
    }

    /// <summary>Folders an earlier run left behind. They are reported, never touched.</summary>
    public static IReadOnlyList<string> FindLeftovers(string destinationDirectory, string? name = null)
    {
        if (!Directory.Exists(destinationDirectory)) return Array.Empty<string>();
        return Directory.EnumerateDirectories(Path.GetFullPath(destinationDirectory), "*.partial-*")
            .Where(d => FolderPattern.Match(Path.GetFileName(d)) is { Success: true } match &&
                (name is null || string.Equals(match.Groups["name"].Value, name, StringComparison.OrdinalIgnoreCase)))
            .Order(StringComparer.Ordinal).ToArray();
    }

    public void SetState(StagedState state)
    {
        _content = _content with { State = state, Files = Entries() };
        Save();
    }

    /// <summary>The saved report that lists what is missing. Without it the output cannot be accepted.</summary>
    public void SetReport(string path)
    {
        _content = _content with { Report = Path.GetFullPath(path) };
        Save();
    }

    private string[] Entries() => Directory.EnumerateFileSystemEntries(DirectoryPath).Select(p => Path.GetFileName(p)!)
        .Where(n => !n.StartsWith(StateFile, StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal).ToArray();

    private void Save()
    {
        string path = Path.Combine(DirectoryPath, StateFile), temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_content, Json));
        TransientFileRetry.Run(() => File.Move(temp, path, overwrite: true));
    }

    public IReadOnlyList<string> Publish(IReadOnlyList<string> relativeFiles) => Publish(relativeFiles, name => name);

    /// <summary>Moves the entries beside this folder without ever replacing anything, then removes the folder.
    /// If a move or <paramref name="commit"/> fails, the moves already made are undone.</summary>
    internal IReadOnlyList<string> Publish(IReadOnlyList<string> entries, Func<string, string> finalName,
        Action? commit = null, Action<string, string>? moveDirectory = null)
    {
        var moved = new List<(string From, string To)>();
        try
        {
            foreach (string entry in entries)
            {
                string from = Path.Combine(DirectoryPath, entry), to = Path.Combine(_destination, finalName(entry));
                if (Directory.Exists(from)) (moveDirectory ?? Directory.Move)(from, to);
                else if (Path.Exists(to)) throw new IOException($"'{to}' already exists.").Shown();
                else TransientFileRetry.Run(() => File.Move(from, to));
                moved.Add((from, to));
            }
            commit?.Invoke();
        }
        catch (Exception ex)
        {
            var stuck = new List<string>();
            foreach (var (from, to) in Enumerable.Reverse(moved))
            {
                try
                {
                    if (Directory.Exists(to)) Directory.Move(to, from);
                    else TransientFileRetry.Run(() => File.Move(to, from));
                }
                catch (Exception undo) when (undo is IOException or UnauthorizedAccessException) { stuck.Add(to); }
            }
            if (stuck.Count > 0)
                throw new IOException($"Publishing failed, and these files could not be moved back: {string.Join(", ", stuck)}. " +
                    $"The rest is in '{DirectoryPath}'. Do not use an incomplete set.", ex).Shown();
            throw;
        }
        RemoveEmptyFolder();
        return moved.Select(m => m.To).ToArray();
    }

    // Everything is published by now, so a folder that cannot be removed must not turn success into failure.
    private void RemoveEmptyFolder()
    {
        try
        {
            File.Delete(Path.Combine(DirectoryPath, StateFile));
            Directory.Delete(DirectoryPath);   // not recursive: anything unexpected in it stays
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>After a cancelled or failed run: keeps finished files as withheld, or removes the folder when
    /// there are none. Returns whether the folder is still there.</summary>
    internal bool KeepFinishedOrRemove()
    {
        try
        {
            if (Entries().Length > 0) SetState(StagedState.Withheld);
            else RemoveEmptyFolder();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* The original failure matters more. */ }
        return Directory.Exists(DirectoryPath);
    }

    /// <summary>Publishes an output whose source was damaged or not all on this computer, after the user has seen what is missing.
    /// The files are named "(partial)" and the report keeps its outcome and its list for good.</summary>
    public static IReadOnlyList<string> Accept(string partialDirectory)
    {
        static InvalidOperationException Refuse(string reason) => new InvalidOperationException(reason).Shown();

        string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(partialDirectory));
        string stateFile = Path.Combine(folder, StateFile);
        if (!FolderPattern.IsMatch(Path.GetFileName(folder)) || !File.Exists(stateFile))
            throw Refuse($"'{folder}' is not an unfinished ContinuMail output. It may have been accepted already.");

        Content? content;
        try { content = JsonSerializer.Deserialize<Content>(File.ReadAllText(stateFile), Json); }
        catch (JsonException) { content = null; }
        if (content?.Name is null || content.Files is null) throw Refuse($"'{stateFile}' cannot be read.");
        if (content.State == StagedState.Running)
            throw Refuse("This output was never finished, or is still being written. Run the conversion again.");
        if (content.State != StagedState.AwaitingAcceptance)
            throw Refuse("This output was not held back only because mail is damaged or not on this computer, so it cannot be accepted. The report or the error message says why it was not published.");

        var staged = new StagedOutput(folder, content);
        // The state file could have been edited, so take the names only if they are exactly what is there.
        if (content.Files.Count == 0 || !staged.Entries().SequenceEqual(content.Files, StringComparer.Ordinal) ||
            content.Files.Any(f => !f.StartsWith(content.Name, StringComparison.Ordinal)))
            throw Refuse("The files in this folder have changed since the conversion.");

        JsonObject? report = null;
        try { if (content.Report is not null) report = JsonNode.Parse(File.ReadAllText(content.Report)) as JsonObject; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        if (report is null)
            throw Refuse($"The report that lists what is missing cannot be read: {content.Report ?? "it was never saved"}.");

        // A later run can reuse the name of a deleted report. The folder names are unique, also after a move.
        if (report["partials"] is not JsonArray listed || !listed.Any(p => p is JsonObject o && o["folder"] is JsonValue v &&
                v.TryGetValue(out string? path) && string.Equals(Path.GetFileName(path), Path.GetFileName(folder), StringComparison.OrdinalIgnoreCase)))
            throw Refuse($"The report '{content.Report}' is not about this output.");

        string FinalName(string entry) => $"{content.Name} (partial){entry[content.Name.Length..]}";
        report["acceptedPartial"] = true;
        report["acceptedAt"] = DateTimeOffset.UtcNow.ToString("O");
        var outputs = report["acceptedOutputs"] as JsonArray ?? new JsonArray();
        foreach (string file in content.Files) outputs.Add(Path.Combine(staged._destination, FinalName(file)));
        report["acceptedOutputs"] = outputs;

        string temp = content.Report + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, report.ToJsonString(Json));
            foreach (string file in content.Files) Reverse.ThunderbirdProfileWriter.Relocate(Path.Combine(folder, file), Path.Combine(staged._destination, FinalName(file)));
            try { return staged.Publish(content.Files, FinalName, () => TransientFileRetry.Run(() => File.Move(temp, content.Report!, overwrite: true))); }
            catch
            {
                foreach (string file in content.Files) Reverse.ThunderbirdProfileWriter.Relocate(Path.Combine(folder, file), Path.Combine(folder, file));
                throw;
            }
        }
        finally { File.Delete(temp); }
    }
}
