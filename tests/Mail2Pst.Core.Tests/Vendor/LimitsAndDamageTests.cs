// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using PSTFileFormat;
using Xunit;
using Pst = global::PSTFileFormat.PSTFile;

namespace Mail2Pst.Core.Tests.Vendor;

/// <summary>Large, damaged and slow files. An error is right where the file is wrong; a wrong value or the end of the process is not.</summary>
public class LimitsAndDamageTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"m2p-limits-{Guid.NewGuid():N}.pst");
    private Pst? _file;
    public void Dispose() { _file?.CloseFile(); try { File.Delete(_path); } catch (IOException) { } }

    private Pst Writer()
    {
        _file = new Pst(_path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
        _file.BeginSavingChanges();
        return _file;
    }

    private void Finish() { _file!.EndSavingChanges(); _file.CloseFile(); }

    private Pst NewStore() { Pst.CreateEmptyStore(_path); return Writer(); }

    private void Store(int mails)
    {
        Add(NewStore().TopOfPersonalFolders.CreateChildFolder("A", FolderItemTypeName.Note), 0, mails);
        Finish();
    }

    private static void Add(PSTFolder folder, int from, int count)
    {
        for (int i = from; i < from + count; i++)
        {
            Note note = Note.CreateNewNote(folder.File, folder.NodeID);
            note.PC.SetStringProperty(PropertyID.PidTagSubject, $"mail {i}");
            note.PC.SetStringProperty(PropertyID.PidTagBody, new string((char)('a' + i % 26), 6000));
            note.SaveChanges();
            folder.AddMessage(note);
        }
        folder.SaveChanges();
    }

    private static PSTFolder Folder(Pst file) => file.TopOfPersonalFolders.FindChildFolder("A");

    private static IEnumerable<string> Wanted(int mails) => Enumerable.Range(0, mails).Select(i => $"mail {i}" + new string((char)('a' + i % 26), 6000));

    private static List<string> Mails(Pst file)
    {
        PSTFolder folder = Folder(file);
        return [.. Enumerable.Range(0, folder.GetContentsTable().RowCount).Select(i => folder.GetMessage(i).PC)
            .Select(pc => pc.GetStringProperty(PropertyID.PidTagSubject) + pc.GetStringProperty(PropertyID.PidTagBody))];
    }

    private List<string> Mails()
    {
        _file = new Pst(_path, FileAccess.Read);
        try { return Mails(_file); } finally { _file.CloseFile(); }
    }

    [Fact]
    public void TheOnlyValue_CanBeSetAgain()
    {
        var pc = PropertyContext.CreateNewPropertyContext(NewStore());
        for (int value = 1; value <= 3; value++)
        {
            pc.SetInt32Property(PropertyID.PidTagImportance, value);
            Assert.Equal(value, pc.GetInt32Property(PropertyID.PidTagImportance));
            Assert.Single(pc.GetAllProperties());
        }
    }

    [Fact]
    public void FullHeap_IsAnError()
    {
        HeapOnNode heap = HeapOnNode.CreateNewHeap(NewStore());
        Assert.Equal(65536, heap.MostBlocks);       // hidBlockIndex has 16 bits
        heap.MostBlocks = 3;
        var ids = new List<HeapID>();
        Assert.Throws<InvalidOperationException>(() => { while (ids.Count < 100) ids.Add(heap.AddItemToHeap([.. Enumerable.Repeat((byte)ids.Count, 3500)])); });
        Assert.Equal(3, heap.DataTree.DataBlockCount);
        for (int i = 0; i < ids.Count; i++) Assert.All(heap.GetHeapItem(ids[i]), b => Assert.Equal(i, b));
    }

    [Theory]
    [InlineData(0xFFFFFFF0UL)]
    [InlineData(0x1_0000_0100UL)]
    public void BlockNumbersAbove32Bits(ulong next)
    {
        Store(1);
        Pst file = Writer();
        typeof(PSTHeader).GetField("bidNextB", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(file.Header, new BlockID(next));
        Add(Folder(file), 1, 20);
        Finish();
        Assert.Equal(Wanted(21), Mails());
    }

    private sealed class Slow(string path, int most) : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 0)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, most));
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, most)]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4096)]
    public void ReadsThatGiveLess(int most)
    {
        Store(5);
        _file = new Pst(_path, FileAccess.Read);
        FieldInfo stream = typeof(Pst).GetField("m_stream", BindingFlags.NonPublic | BindingFlags.Instance)!;
        ((FileStream)stream.GetValue(_file)!).Dispose();
        stream.SetValue(_file, new Slow(_path, most));
        Assert.Equal(Wanted(5), Mails(_file));
    }

    [Fact]
    public void DamagedHeader_LeavesTheFileFree()
    {
        Pst.CreateEmptyStore(_path);
        byte[] all = File.ReadAllBytes(_path);
        all[20] ^= 1;
        File.WriteAllBytes(_path, all);
        Assert.ThrowsAny<Exception>(() => new Pst(_path, FileAccess.Read));
        using var free = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public void DamagedNames_AreAnErrorEveryTime()
    {
        Pst file = NewStore();
        PSTNode node = file.GetNode((uint)InternalNodeName.NID_NAME_TO_ID_MAP);
        file.NameToIDMap.ObtainIDFromName(new PropertyName(PropertyLongID.PidLidReminderTime, PropertySetGuid.PSETID_Common));
        node = file.GetNode((uint)InternalNodeName.NID_NAME_TO_ID_MAP);
        byte[] names = node.PC.GetBytesProperty(PropertyID.PidTagNameidStreamEntry);
        node.PC.SetBytesProperty(PropertyID.PidTagNameidStreamEntry, [.. names, .. names[..8]]);     // the first one twice
        node.SaveChanges();
        Finish();
        _file = new Pst(_path, FileAccess.Read);
        for (int i = 0; i < 2; i++) Assert.ThrowsAny<Exception>(() => _file.NameToIDMap.GetIDFromName(new PropertyName("x", Guid.Empty)));
    }

    [Fact]
    public void BytesBehindThePst_DoNotMoveTheMaps()
    {
        Store(1);
        using (var more = new FileStream(_path, FileMode.Append)) more.Write(new byte[1000]);
        Add(Folder(Writer()), 1, 60);
        Finish();
        Assert.Equal(Wanted(61), Mails());
        byte[] all = File.ReadAllBytes(_path);
        Assert.Equal(0, (all.Length - AllocationMapPage.FirstPageOffset) % AllocationMapPage.MapppedLength);
        for (int at = AllocationMapPage.FirstPageOffset; at < all.Length; at += AllocationMapPage.MapppedLength) Assert.Equal((0x84, 0x84), (all[at + 496], all[at + 497]));
    }

    [Fact]
    public void MapOutsideTheFile_IsAnError()
    {
        Pst file = NewStore();
        file.Header.root.ibAMapLast = AllocationMapPage.FirstPageOffset + 100_000UL * AllocationMapPage.MapppedLength;
        Assert.Throws<InvalidDataException>(() => AllocationHelper.AllocateSpaceForPage(file));
    }

    [Fact]
    public async System.Threading.Tasks.Task MapThatCallsItselfFree_IsAnError()
    {
        Pst.CreateEmptyStore(_path);
        byte[] all = File.ReadAllBytes(_path);
        all[AllocationMapPage.FirstPageOffset] = 0;
        File.WriteAllBytes(_path, all);
        Pst file = Writer();
        var error = System.Threading.Tasks.Task.Run(() => Record.Exception(() => AllocationHelper.AllocateSpaceForPage(file)));
        Assert.True(error == await System.Threading.Tasks.Task.WhenAny(error, System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(20))), "it does not end");
        Assert.IsType<InvalidDataException>(await error);
    }
}
