// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Mapping;
using Mail2Pst.Core.Msf;
using PSTFileFormat;

namespace Mail2Pst.Core.Writing;

/// <summary>
/// Thunderbird shows the recipient in folders with outgoing mail, and Outlook the sender. A view in the folder changes that. This
/// is the one that Outlook 16 stored when "From" was replaced with "To" in its own view Compact ([MS-OXOCFG] 2.2.6): a hidden
/// item with the columns twice, for Outlook (0x6835) and as XML (0x683C), and its name on the folder.
/// </summary>
internal sealed class OutgoingViews
{
    internal const string Name = "Compact with recipient", Class = "IPM.Microsoft.FolderDesign.NamedView";
    /// <summary>On the folder: the view that Outlook opens it with.</summary>
    internal const PropertyID ViewOfFolder = (PropertyID)0x36E0;
    internal const PropertyID Kind = (PropertyID)0x6833, Columns = (PropertyID)0x6835, Xml = (PropertyID)0x683C, Time = (PropertyID)0x683D, Id = (PropertyID)0x6842;
    private const PropertyID Flags = PropertyID.PidTagMessageFlags, Status = PropertyID.PidTagMessageStatus, Changed = PropertyID.PidTagLastModificationTime;
    private static readonly PropertyID[] InRow = [PropertyID.PidTagMessageClass, PropertyID.PidTagSubject, Flags, Kind, (PropertyID)0x6834, (PropertyID)0x683A, Id, (PropertyID)0x7003];

    private static readonly byte[] KindOfView = new Guid("00062000-0000-0000-C000-000000000046").ToByteArray();
    private static readonly byte[] ColumnBytes = Resource("bin");
    private static readonly string XmlText = Encoding.UTF8.GetString(Resource("xml")).ReplaceLineEndings("\r\n");
    private static readonly byte[] NameOnFolder = [.. new byte[8], .. Encoding.Unicode.GetBytes(Name + "\0")];

    private static byte[] Resource(string type)
    {
        using Stream stream = typeof(OutgoingViews).Assembly.GetManifestResourceStream("Mail2Pst.Core.Writing.RecipientView." + type)!;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private readonly HashSet<string> _folders = new(StringComparer.Ordinal);

    /// <summary>Finds the folders of each PST that get only outgoing mail. One with other mail in it too keeps Outlook's own view.</summary>
    public static void Prepare(ConversionConfig config, IEnumerable<PstOutputPlan> plans)
    {
        var outgoing = new OutgoingFolders(config.ProfilePath);
        foreach (PstOutputPlan plan in plans)
            foreach (var sources in plan.SourceMappings.GroupBy(m => KeyOf(m.TargetFolderPath), StringComparer.Ordinal))
                // Junk of every folder comes to this one.
                if (sources.Key.Length > 0 && !(config.JunkHandling == JunkHandlingMode.Folder && sources.Key == JunkRouting.DefaultJunkFolderName)
                    && sources.All(m => outgoing.Has(m.Source))) plan.OutgoingViews._folders.Add(sources.Key);
    }

    private static string KeyOf(IReadOnlyList<string> path) =>
        FolderPathKey.Join(path.Count > 0 && FolderSegment.IsInFolderAbove(path[^1]) ? path.SkipLast(1).ToArray() : path);

    /// <summary>Writes the view into the folders of one part.</summary>
    /// <param name="folders">Those of this part, by path.</param>
    /// <returns>The folders that must have it now.</returns>
    public IReadOnlySet<uint> Write(PSTFile file, IReadOnlyDictionary<string, PSTFolder> folders)
    {
        var here = new HashSet<uint>();
        foreach (string key in _folders)
            if (folders.TryGetValue(key, out PSTFolder? folder) && here.Add(folder.NodeID.Value)) Write(file, folder);
        return here;
    }

    private static void Write(PSTFile file, PSTFolder folder)
    {
        MessageObject item = MessageObject.CreateNewAssociatedMessage(file, FolderItemTypeName.Note, folder.NodeID);
        item.PC.RemoveProperty(PropertyID.PidTagConversationIndex);
        DateTime now = DateTime.UtcNow;
        foreach (var (property, value) in Values(now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMinute)), Guid.NewGuid().ToByteArray()))
            switch (value)
            {
                case string text: item.PC.SetStringProperty(property, text); break;
                case int number: item.PC.SetInt32Property(property, number); break;
                case DateTime time: item.PC.SetDateTimeProperty(property, time); break;
                default: item.PC.SetExternalProperty(property, property == Kind ? PropertyTypeName.PtypGuid : PropertyTypeName.PtypBinary, (byte[])value); break;
            }
        item.SaveChanges();

        TableContext table = folder.GetAssociatedContentsTable();
        table.AddPropertyColumnIfNotExist(Changed, PropertyTypeName.PtypTime);
        table.AddPropertyColumnIfNotExist(Kind, PropertyTypeName.PtypGuid);
        table.AddPropertyColumnIfNotExist((PropertyID)0x6834, PropertyTypeName.PtypInteger32);
        table.AddPropertyColumnIfNotExist((PropertyID)0x683A, PropertyTypeName.PtypInteger32);
        table.AddPropertyColumnIfNotExist(Id, PropertyTypeName.PtypBinary);
        table.AddPropertyColumnIfNotExist((PropertyID)0x7003, PropertyTypeName.PtypInteger32);
        table.SaveChanges(folder.GetAssociatedContentsTableNodeID());      // the folder reads it again
        folder.AddAssociatedMessage(item);

        folder.PC.SetBytesProperty(ViewOfFolder, NameOnFolder);
        folder.SaveChanges();
    }

    /// <param name="minute">When the view was made. The XML has it as minutes since 1601.</param>
    /// <param name="id">Of this view alone.</param>
    private static Dictionary<PropertyID, object> Values(DateTime minute, byte[] id) => new()
    {
        [PropertyID.PidTagMessageClass] = Class,
        [PropertyID.PidTagSubject] = Name,
        [Flags] = 0x49,      // read, unsent, hidden
        [Kind] = KindOfView,
        [(PropertyID)0x6834] = 0,
        [Columns] = ColumnBytes,
        [(PropertyID)0x683A] = 8,      // as the version of a view in [MS-OXOCFG] 2.2.6
        [Xml] = Encoding.UTF8.GetBytes(XmlText.Replace("<viewtime>0<", $"<viewtime>{(minute.Ticks - DateTime.FromFileTimeUtc(0).Ticks) / TimeSpan.TicksPerMinute}<")),
        [Time] = minute,
        [(PropertyID)0x683F] = KindOfView,
        [Id] = id,
        [(PropertyID)0x7003] = 0,
    };

    /// <summary>Whether exactly these folders have the view, and each a right one.</summary>
    internal static bool IsRight(PSTFile file, IReadOnlySet<uint> expected)
    {
        var ids = new HashSet<string>();
        int found = 0;
        try { return Visit(file.TopOfPersonalFolders) && found == expected.Count; }
        catch (InvalidPropertyException) { return false; }

        bool Visit(PSTFolder folder)
        {
            int[] views = Enumerable.Range(0, folder.AssociatedMessageCount).Where(i => folder.GetAssociatedMessage(i).PC.GetStringProperty(PropertyID.PidTagMessageClass) == Class).ToArray();
            byte[]? name = folder.PC.GetBytesProperty(ViewOfFolder);
            if (expected.Contains(folder.NodeID.Value))
            {
                if (views.Length != 1 || !ToDoBar.Same(name, NameOnFolder) || !IsView(folder, views[0], ids)) return false;
                found++;
            }
            else if (views.Length > 0 || name is not null) return false;
            return folder.GetChildFolders().All(Visit);
        }
    }

    private static bool IsView(PSTFolder folder, int row, HashSet<string> ids)
    {
        MessageObject item = folder.GetAssociatedMessage(row);
        PropertyContext pc = item.PC;
        if (pc.GetDateTimeProperty(Time) is not { } minute || pc.GetDateTimeProperty(Changed) is not { } changed || pc.GetRecordByPropertyID(Kind)?.wPropType != PropertyTypeName.PtypGuid
            || pc.GetBytesProperty(Id) is not { Length: 16 } id || pc.GetBytesProperty(PropertyID.PidTagSearchKey) is not { Length: 16 } key
            || !ids.Add(Convert.ToHexString(id)) || !ids.Add(Convert.ToHexString(key))) return false;
        Dictionary<PropertyID, object> values = Values(minute, id);
        if (values.Any(v => pc.GetRecordByPropertyID(v.Key) is not { } record || !ToDoBar.Same(ToDoBar.Read(pc, record), v.Value))) return false;
        var cells = InRow.ToDictionary(p => p, p => values[p]);
        cells[Status] = 0;
        cells[Changed] = changed;
        cells[PropertyID.PidTagLtpRowId] = (int)item.NodeID.Value;
        return ToDoBar.RowHolds(folder.GetAssociatedContentsTable(), row, cells);
    }
}
